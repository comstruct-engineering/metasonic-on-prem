using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ServiceModel;
using System.Text;
using System.Web.Script.Serialization;
using DmsFormular1.ScanviewWebservice;

namespace MetasonicDocumentUploadPoC
{
    /// <summary>
    /// Bidirectional MetaSonic ↔ Comstruct Sync Worker:
    /// Phase 1 (MetaSonic → Comstruct):
    ///   - Checks invoices in MetaSonic updated since the last persisted watermark.
    ///   - Checks if each invoice already exists in Comstruct (by external_id = MetaSonic Document ID).
    ///   - Ensures the supplier (keyed by creditor_number) and project exist in Comstruct (upserting them if missing).
    ///   - Submits the invoice via POST /v1/workflows/trigger with the MetaSonic Document ID as external_id,
    ///     creditor_number, creditor_name, project_number, amounts, dates, and optional AccountingTable rows.
    /// Phase 2 (Comstruct → MetaSonic):
    ///   - Fetches all invoices in Comstruct marked as checked (COMSTRUCT_DMS_QUEUE_STATUS, default CHECKED)
    ///     since the last persisted check that do not yet have external_status = SYNCED.
    ///   - Downloads the stamped &amp; annotated PDF from Comstruct and appends it to the MetaSonic document via AddItem.
    ///   - Persists the last successful check watermark in .dms-worker-state.json and sets external_status = SYNCED.
    /// </summary>
    internal static class DmsUploadWorker
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        internal sealed class WorkerState
        {
            public string LastMetasonicCheckAt;
            public string LastComstructCheckAt;
            public HashSet<string> ImportedMetasonicDocIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        public static int Run()
        {
            return RunBidirectional(runPhase1: DmsEnvironment.MetasonicInboundSyncEnabled(), runPhase2: true);
        }

        public static int RunInboundOnly()
        {
            return RunBidirectional(runPhase1: true, runPhase2: false);
        }

        public static int RunOutboundOnly()
        {
            return RunBidirectional(runPhase1: false, runPhase2: true);
        }

        /// <summary>
        /// Resets sync state for a specific MetaSonic Document ID (or Comstruct Invoice ID), or all recent checked
        /// invoices if <paramref name="targetId"/> is null/empty, and re-runs the sync (including placing the
        /// stamped PDF as the 1st document in MetaSonic even if <c>external_status</c> was already <c>SYNCED</c>).
        /// </summary>
        public static int RunResync(string targetId = null)
        {
            var dry = DmsEnvironment.DmsWorkerDryRun();
            var processedStatus = DmsEnvironment.ProcessedExternalStatus();
            var statePath = DmsEnvironment.DmsStateFile();
            var state = LoadState(statePath);
            var cleanTarget = !string.IsNullOrWhiteSpace(targetId) &&
                              !string.Equals(targetId.Trim(), "--all", StringComparison.OrdinalIgnoreCase) &&
                              !string.Equals(targetId.Trim(), "all", StringComparison.OrdinalIgnoreCase)
                ? targetId.Trim()
                : null;

            Console.WriteLine("=== MetaSonic ↔ Comstruct Resync (" + (cleanTarget != null ? ("Target=" + cleanTarget) : "All Checked Invoices") + ", DryRun=" + dry + ") ===\n");

            if (cleanTarget != null)
            {
                state.ImportedMetasonicDocIds.Remove(cleanTarget);
            }
            else
            {
                state.LastMetasonicCheckAt = null;
                state.LastComstructCheckAt = null;
                state.ImportedMetasonicDocIds.Clear();
            }

            if (!dry)
            {
                SaveState(statePath, state);
            }

            using (var comstruct = new ComstructApiClient())
            {
                var client = CreateMetasonicClient();
                var loginData = new LoginData
                {
                    AutoLogin = true,
                    NoSession = true,
                    UseSSO = false,
                    Username = DmsEnvironment.MetasonicUser(),
                    Password = DmsEnvironment.MetasonicPassword(),
                    LoginDatabaseName = DmsEnvironment.MetasonicDatabase()
                };

                Console.WriteLine("[Connect] Logging into MetaSonic (" + DmsEnvironment.MetasonicEndpoint() + ")...");
                client.Login(ref loginData);
                Console.WriteLine("[Connect] Connected to MetaSonic as '" + DmsEnvironment.MetasonicUser() + "'.\n");

                if (!string.IsNullOrEmpty(cleanTarget))
                {
                    var syncedQualId = DmsEnvironment.MetasonicComstructSyncedQualifierId();
                    if (!string.IsNullOrEmpty(syncedQualId) && !dry)
                    {
                        try
                        {
                            MetasonicUploadHelper.SetDocumentQualifiers(
                                client,
                                ref loginData,
                                cleanTarget,
                                new Dictionary<string, string> { { syncedQualId, string.Empty } });
                        }
                        catch
                        {
                            // ignore if targetId is a Comstruct UUID rather than MetaSonic DocID
                        }
                    }
                }

                // Check if the invoice is in Comstruct (CHECKED queue) and force re-upload + reordering in MetaSonic
                var fromApi = comstruct.ListInvoiceRowsForQueue();
                var matchingChecked = fromApi
                    .Where(r =>
                    {
                        var extId = (GetStr(r, "external_id") ?? string.Empty).Trim();
                        var invId = (GetStr(r, "id") ?? string.Empty).Trim();
                        var invNum = (GetStr(r, "invoice_number") ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(extId)) return false;
                        if (cleanTarget == null) return true;
                        return string.Equals(extId, cleanTarget, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(invId, cleanTarget, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(invNum, cleanTarget, StringComparison.OrdinalIgnoreCase);
                    })
                    .ToList();

                if (matchingChecked.Count > 0)
                {
                    Console.WriteLine("Found " + matchingChecked.Count + " checked invoice(s) in Comstruct to re-sync to MetaSonic:");
                    foreach (var row in matchingChecked)
                    {
                        if (dry)
                        {
                            Console.WriteLine("  [dry-run] Would re-upload stamped PDF (as 1st document) for Comstruct invoice " +
                                              GetStr(row, "id") + " -> MetaSonic Doc=" + GetStr(row, "external_id"));
                        }
                        else
                        {
                            ProcessOneCheckedInvoice(comstruct, client, ref loginData, row, processedStatus);
                        }
                    }
                }
                else
                {
                    Console.WriteLine("No matching CHECKED invoice found in Comstruct — running Phase 1 & Phase 2 sync...");
                    RunPhase1MetasonicToComstruct(comstruct, client, ref loginData, state, statePath, dry);
                    RunPhase2ComstructToMetasonic(comstruct, client, ref loginData, state, statePath, dry);
                }
            }

            Console.WriteLine("\n=== Resync completed. ===");
            return 0;
        }

        private static int RunBidirectional(bool runPhase1, bool runPhase2)
        {
            var dry = DmsEnvironment.DmsWorkerDryRun();
            var qs = DmsEnvironment.QueueStatus();
            var statePath = DmsEnvironment.DmsStateFile();
            var state = LoadState(statePath);

            Console.WriteLine("=== MetaSonic ↔ Comstruct Bidirectional Sync Worker ===\n");
            Console.WriteLine(
                "Comstruct=" + DmsEnvironment.ComstructBaseUrl() +
                " | MetaSonic=" + DmsEnvironment.MetasonicEndpoint() +
                " (DB=" + DmsEnvironment.MetasonicDatabase() + ")" +
                " | CheckedStatus=" + qs +
                " | DryRun=" + dry + "\n"
            );

            using (var comstruct = new ComstructApiClient())
            {
                var client = CreateMetasonicClient();
                var loginData = new LoginData
                {
                    AutoLogin = true,
                    NoSession = true,
                    UseSSO = false,
                    Username = DmsEnvironment.MetasonicUser(),
                    Password = DmsEnvironment.MetasonicPassword(),
                    LoginDatabaseName = DmsEnvironment.MetasonicDatabase()
                };

                Console.WriteLine("[Connect] Logging into MetaSonic (" + DmsEnvironment.MetasonicEndpoint() + ")...");
                client.Login(ref loginData);
                Console.WriteLine("[Connect] Connected to MetaSonic as '" + DmsEnvironment.MetasonicUser() + "'.\n");

                if (runPhase1)
                {
                    RunPhase1MetasonicToComstruct(comstruct, client, ref loginData, state, statePath, dry);
                }

                if (runPhase2)
                {
                    RunPhase2ComstructToMetasonic(comstruct, client, ref loginData, state, statePath, dry);
                }

                if (!dry)
                {
                    SaveState(statePath, state);
                }
            }

            Console.WriteLine("\n=== Sync run completed successfully. ===");
            return 0;
        }

        // =====================================================================
        // PHASE 1: MetaSonic → Comstruct (POST /v1/workflows/trigger)
        // =====================================================================
        private static void RunPhase1MetasonicToComstruct(
            ComstructApiClient comstruct,
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            WorkerState state,
            string statePath,
            bool dry)
        {
            var docClassId = DmsEnvironment.MetasonicDocClassId();
            var lastWatermarkStr = state.LastMetasonicCheckAt ?? DmsEnvironment.DmsWorkerInitialUpdatedAfter();
            DateTime? lastWatermarkUtc = ParseFlexibleDateUtc(lastWatermarkStr);

            Console.WriteLine("--- PHASE 1: MetaSonic → Comstruct (DocClass=" + docClassId + ", lastCheck=" + (lastWatermarkStr ?? "initial") + ") ---");

            var fieldNames = LoadDocClassFieldNames(client, ref loginData, docClassId);
            int maxScan = DmsEnvironment.MetasonicScanMaxResults();
            var docs = SearchMetasonicDocuments(client, ref loginData, docClassId, fieldNames, maxScan);
            if (docs.Length > 1)
            {
                docs = docs
                    .OrderByDescending(d =>
                    {
                        var dt = GetDocumentTimestampUtc(d);
                        if (dt.HasValue) return dt.Value.Ticks;
                        long idNum;
                        return long.TryParse(d != null ? d.ID : null, out idNum) ? idNum : 0L;
                    })
                    .Take(maxScan)
                    .ToArray();
            }
            Console.WriteLine("  Scanned " + docs.Length + " latest document(s) in MetaSonic DocClass " + docClassId + " (limit=" + maxScan + ").");

            if (docs.Length == 0)
            {
                return;
            }

            var knownExternalIds = new HashSet<string>(state.ImportedMetasonicDocIds, StringComparer.OrdinalIgnoreCase);
            try
            {
                var recentInComstruct = comstruct.ListInvoices(null, DmsEnvironment.ListLimit());
                foreach (var r in recentInComstruct)
                {
                    var ext = GetStr(r, "external_id");
                    if (!string.IsNullOrWhiteSpace(ext))
                    {
                        knownExternalIds.Add(ext.Trim());
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("  Note: Could not pre-fetch Comstruct invoice list (" + ex.Message + "), will check per document.");
            }

            DateTime maxSeenUtc = lastWatermarkUtc ?? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            int importedCount = 0;
            int skippedExisting = 0;

            foreach (var summaryDoc in docs)
            {
                if (summaryDoc == null || string.IsNullOrWhiteSpace(summaryDoc.ID)) continue;
                var docId = summaryDoc.ID.Trim();

                var docTimeUtc = GetDocumentTimestampUtc(summaryDoc);
                if (lastWatermarkUtc.HasValue && docTimeUtc.HasValue && docTimeUtc.Value < lastWatermarkUtc.Value)
                {
                    continue;
                }

                // 1. Check if invoice already exists in Comstruct with external_id = docId
                if (comstruct.InvoiceExistsByExternalId(docId, knownExternalIds))
                {
                    skippedExisting++;
                    if (docTimeUtc.HasValue && docTimeUtc.Value > maxSeenUtc) maxSeenUtc = docTimeUtc.Value;
                    continue;
                }

                var fullDoc = (summaryDoc.FieldList != null && summaryDoc.FieldList.Length > 0)
                    ? summaryDoc
                    : (client.GetDocument(ref loginData, docId, loadItemData: false, smallDocument: false, smallFieldList: false, mergeBackgroundImage: false) ?? summaryDoc);

                var syncedQualId = DmsEnvironment.MetasonicComstructSyncedQualifierId();
                if (!string.IsNullOrEmpty(syncedQualId))
                {
                    var syncedVal = GetFieldVal(fullDoc, syncedQualId);
                    if (string.Equals(syncedVal, "Ja", StringComparison.OrdinalIgnoreCase))
                    {
                        knownExternalIds.Add(docId);
                        state.ImportedMetasonicDocIds.Add(docId);
                        continue;
                    }
                }

                // Optional filter (configured via METASONIC_FILTER_QUALIFIER_ID and METASONIC_FILTER_EXCLUDE_CONTAINS)
                var filterQualId = DmsEnvironment.QualifierFilterId();
                var filterExclude = DmsEnvironment.QualifierFilterExcludeContains();
                if (!string.IsNullOrWhiteSpace(filterQualId) && !string.IsNullOrWhiteSpace(filterExclude))
                {
                    var fVal = GetFieldVal(fullDoc, filterQualId);
                    if (!string.IsNullOrWhiteSpace(fVal) && fVal.IndexOf(filterExclude.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }
                }

                // 2. Map MetaSonic qualifiers -> Comstruct fields (using configured qualifier IDs or auto-detected field names)
                string creditorNumber = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierCreditorNumber(),
                    "kontonummer", "adressnummer", "krednr", "kreditorennummer", "kreditornr", "lieferantennr", "lieferantennummer");

                string creditorName = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierCreditorName(),
                    "kontobezeichnung", "adressenbezeichnung", "kredbezeichnung", "kreditorname", "kreditor", "lieferant", "geschäftspartner");

                string projectNumber = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierProjectNumber(),
                    "kostenstellennummer", "kostenstelle", "kstnr", "kst", "baustelle", "projektnummer");

                string projectTitle = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierProjectTitle(),
                    "kostenstellenbezeichnung", "baustellenbezeichnung", "projektbezeichnung", "projektname", "kstbezeichnung");

                string invoiceNumber = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierInvoiceNumber(),
                    "rechnungsnummer", "belegnummer", "belegnr", "rechnung", "druckjobid");

                string invoiceDateRaw = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierInvoiceDate(),
                    "rechnungsdatum", "belegdatum", "datum");
                string dueDateRaw = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierDueDate(),
                    "netto fällig am", "fällig", "faellig", "fälligkeitsdatum");
                string receiptDateRaw = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierReceiptDate(),
                    "eingangsdatum", "buchungsdatum", "erfassungsdatum");
                string netAmountStr = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierNetAmount(),
                    "netto rechnungssumme", "netto", "nettobetrag", "betrag netto");
                string grossAmountStr = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierGrossAmount(),
                    "betrag", "brutto", "bruttobetrag", "gesamtbetrag", "rechnungsbetrag");
                string taxAmountStr = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierTaxAmount(),
                    "steuerbetrag", "mehrwertsteuer", "mwst", "ust", "umsatzsteuer");
                string tenantVal = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierTenant(),
                    "betriebsnummer", "betrnr", "mandant", "buchungskreis");
                string paymentTermVal = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierPaymentTerm(),
                    "zahlungsbedingungen", "zahlungsbedingung", "zb", "zahlbed");
                string assigneeVal = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierAssignee(),
                    "rechnungsprüfer", "prüfer", "pruefer", "bauleiter", "bearbeiter");
                string commentVal = ResolveFieldByConfigOrName(fullDoc, fieldNames, DmsEnvironment.QualifierComment(),
                    "buchungstext", "betreff/anmerkung", "bemerkung", "kommentar", "notiz");

                // Resolve effective creditor_number and project_number (falling back to docId if empty on the DMS document)
                var effectiveCreditorNumber = !string.IsNullOrWhiteSpace(creditorNumber) ? creditorNumber.Trim() : docId;
                var effectiveCreditorName = !string.IsNullOrWhiteSpace(creditorName) ? creditorName.Trim() : ("Kreditor " + effectiveCreditorNumber);
                var effectiveProjectNumber = !string.IsNullOrWhiteSpace(projectNumber) ? projectNumber.Trim() : docId;

                Console.WriteLine(
                    "  [New DMS Invoice] DocID=" + docId +
                    " | Creditor=" + effectiveCreditorNumber + " ('" + effectiveCreditorName + "')" +
                    " | Project=" + effectiveProjectNumber +
                    " | BelegNr='" + (invoiceNumber ?? docId) + "'");

                if (dry)
                {
                    Console.WriteLine("    [dry-run] Would ensure supplier (creditor_number='" + effectiveCreditorNumber + "') & project ('" + effectiveProjectNumber + "') exist and trigger workflow with external_id='" + docId + "'");
                    importedCount++;
                    continue;
                }

                try
                {
                    // 3. Ensure Supplier exists in Comstruct keyed by creditor_number (or docId if missing)
                    Console.WriteLine("    [1/4] Ensuring supplier '" + effectiveCreditorNumber + "'...");
                    EnsureSupplierByCreditorNumber(comstruct, effectiveCreditorNumber, effectiveCreditorName);

                    // 4. Ensure Project exists in Comstruct keyed by project_number (or docId if missing)
                    Console.WriteLine("    [2/4] Ensuring project '" + effectiveProjectNumber + "'...");
                    EnsureProjectInComstruct(comstruct, docId, effectiveProjectNumber, projectTitle, null);

                    // 5. Download original invoice PDF/TIFF from MetaSonic
                    Console.WriteLine("    [3/4] Downloading attachment from MetaSonic (DocID=" + docId + ")...");
                    var fileTuple = DownloadPrimaryItemFromMetasonic(client, ref loginData, docId, fullDoc);
                    if (fileTuple == null || fileTuple.Item1 == null || fileTuple.Item1.Length == 0)
                    {
                        Console.WriteLine("    Warning: MetaSonic document " + docId + " has no downloadable file attachment yet — skipping until next run.");
                        continue;
                    }
                    Console.WriteLine("    Downloaded '" + fileTuple.Item2 + "' (" + fileTuple.Item1.Length + " bytes).");

                    // 6. Upload invoice to Comstruct
                    var invoiceDateIso = FormatDateIso(invoiceDateRaw) ?? FormatDateIso(fullDoc.CreationDate) ?? DateTime.UtcNow.ToString("yyyy-MM-dd");
                    var dueDateIso = FormatDateIso(dueDateRaw);
                    var receiptDateIso = FormatDateIso(receiptDateRaw) ?? FormatDateIso(fullDoc.CreationDate);
                    var netAmount = ParseAmount(netAmountStr);
                    var grossAmount = ParseAmount(grossAmountStr);
                    var taxAmount = ParseAmount(taxAmountStr);

                    Console.WriteLine("    [4/4] Uploading invoice to Comstruct (external_id='" + docId + "')...");
                    comstruct.TriggerInvoiceWorkflow(
                        documentId: docId,
                        fileBytes: fileTuple.Item1,
                        creditorNumber: effectiveCreditorNumber,
                        creditorName: effectiveCreditorName,
                        projectNumber: effectiveProjectNumber,
                        invoiceNumber: invoiceNumber,
                        invoiceDateIso: invoiceDateIso,
                        dueDateIso: dueDateIso,
                        receiptDateIso: receiptDateIso,
                        netAmount: netAmount,
                        totalAmount: grossAmount,
                        totalTaxAmount: taxAmount,
                        tenant: !string.IsNullOrWhiteSpace(tenantVal) ? tenantVal : DmsEnvironment.ComstructTenant(),
                        paymentTermNumber: paymentTermVal,
                        assignee: (assigneeVal != null && assigneeVal.Contains("@")) ? assigneeVal : null,
                        comment: commentVal,
                        accounts: null);

                    Console.WriteLine("    ✓ Uploaded MetaSonic doc " + docId + " (external_id='" + docId + "', creditor_number='" + effectiveCreditorNumber + "').");
                    knownExternalIds.Add(docId);
                    state.ImportedMetasonicDocIds.Add(docId);
                    importedCount++;

                    if (docTimeUtc.HasValue && docTimeUtc.Value > maxSeenUtc)
                    {
                        maxSeenUtc = docTimeUtc.Value;
                    }

                    SaveState(statePath, state);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("    ERROR importing MetaSonic document " + docId + ": " + ex.Message);
                }
            }

            if (!dry && maxSeenUtc > new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc))
            {
                state.LastMetasonicCheckAt = maxSeenUtc.ToString("o", CultureInfo.InvariantCulture);
            }
            else if (!dry && string.IsNullOrEmpty(state.LastMetasonicCheckAt))
            {
                state.LastMetasonicCheckAt = DateTime.UtcNow.AddMinutes(-1).ToString("o", CultureInfo.InvariantCulture);
            }

            Console.WriteLine("  Phase 1 summary: imported=" + importedCount + ", alreadyInComstruct=" + skippedExisting + "\n");
        }

        private static List<Dictionary<string, object>> ExtractAccountingRowsFromMetasonic(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string docId,
            ref string projectNumberFallback)
        {
            var list = new List<Dictionary<string, object>>();
            try
            {
                var accTable = client.GetAccountingTable(ref loginData, docId, withFields: true);
                if (accTable == null || accTable.Rows == null || accTable.Rows.Length == 0)
                {
                    return list;
                }

                var colNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (accTable.Fields != null)
                {
                    foreach (var f in accTable.Fields)
                    {
                        if (!string.IsNullOrEmpty(f.ID)) colNames[f.ID] = f.Name ?? string.Empty;
                    }
                }

                foreach (var r in accTable.Rows)
                {
                    if (r.Columns == null) continue;
                    string accNo = null;
                    string projNo = null;
                    string taxCode = null;
                    double? net = null;
                    double? gross = null;
                    double? tax = null;

                    foreach (var c in r.Columns)
                    {
                        if (string.IsNullOrWhiteSpace(c.Value)) continue;
                        string cn;
                        colNames.TryGetValue(c.FieldID ?? "", out cn);
                        var label = (cn ?? c.FieldID ?? "").ToLowerInvariant();
                        var val = c.Value.Trim();

                        if (accNo == null && (label.Contains("konto") || label.Contains("sachkonto") || label.Contains("ktonr")))
                        {
                            accNo = val;
                        }
                        else if (projNo == null && (label.Contains("kostenstelle") || label.Contains("kst") || label.Contains("projekt") || label.Contains("baustelle")))
                        {
                            projNo = val;
                        }
                        else if (taxCode == null && (label.Contains("steuer") || label.Contains("ust") || label.Contains("mwst")))
                        {
                            taxCode = val;
                        }
                        else if (!net.HasValue && label.Contains("netto"))
                        {
                            net = ParseAmount(val);
                        }
                        else if (!gross.HasValue && (label.Contains("brutto") || label.Contains("betrag")))
                        {
                            gross = ParseAmount(val);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(projectNumberFallback) && !string.IsNullOrWhiteSpace(projNo))
                    {
                        projectNumberFallback = projNo;
                    }

                    if (!string.IsNullOrWhiteSpace(accNo))
                    {
                        var netVal = net ?? (gross ?? 0.0);
                        var grossVal = gross ?? netVal;
                        var taxVal = tax ?? Math.Max(0.0, grossVal - netVal);

                        var entry = new Dictionary<string, object>();
                        entry["account_number"] = accNo;
                        entry["net_amount"] = netVal;
                        entry["gross_amount"] = grossVal;
                        entry["tax_amount"] = taxVal;
                        if (!string.IsNullOrWhiteSpace(projNo)) entry["project_number"] = projNo;
                        if (!string.IsNullOrWhiteSpace(taxCode)) entry["tax_code_number"] = taxCode;
                        list.Add(entry);
                    }
                }
            }
            catch
            {
                // AccountingTable is optional
            }

            return list;
        }

        private static void EnsureSupplierByCreditorNumber(
            ComstructApiClient comstruct,
            string creditorNumber,
            string creditorName)
        {
            if (string.IsNullOrWhiteSpace(creditorNumber)) return;

            var sup = new Dictionary<string, object>();
            sup["external_id"] = creditorNumber.Trim();
            sup["title"] = !string.IsNullOrWhiteSpace(creditorName) ? creditorName.Trim() : ("Kreditor " + creditorNumber.Trim());
            sup["country_code"] = "DE";
            sup["is_active"] = true;

            try
            {
                comstruct.UpsertSuppliers(new List<Dictionary<string, object>> { sup });
            }
            catch (Exception ex)
            {
                Console.WriteLine("    Warning: could not upsert supplier '" + creditorNumber + "': " + ex.Message);
            }
        }

        private static void EnsureProjectInComstruct(
            ComstructApiClient comstruct,
            string documentId,
            string projectNumber,
            string projectTitle,
            Dictionary<string, string> masterProjects)
        {
            var projNum = !string.IsNullOrWhiteSpace(projectNumber) ? projectNumber.Trim() : documentId;
            var extId = projNum;

            try
            {
                if (comstruct.ProjectExists(extId, projNum))
                {
                    return;
                }
            }
            catch
            {
                // proceed to upsert if check fails
            }

            var title = projectTitle;
            if (string.IsNullOrWhiteSpace(title) && masterProjects != null)
            {
                masterProjects.TryGetValue(projNum, out title);
            }
            if (string.IsNullOrWhiteSpace(title))
            {
                title = "Baustelle " + projNum;
            }

            var proj = new Dictionary<string, object>();
            proj["external_id"] = extId;
            proj["project_number"] = projNum;
            proj["title"] = title.Trim();
            proj["active"] = true;

            try
            {
                comstruct.UpsertProject(proj);
                Console.WriteLine("    Created missing project in Comstruct: external_id='" + extId + "', project_number='" + projNum + "', title='" + title + "'");
            }
            catch (Exception ex)
            {
                Console.WriteLine("    Warning: could not create project '" + projNum + "': " + ex.Message);
            }
        }

        private static Tuple<byte[], string> DownloadPrimaryItemFromMetasonic(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string docId,
            ResponseDocument doc)
        {
            var items = client.GetItemList(ref loginData, docId, false, false) ?? (doc != null ? doc.ItemList : null) ?? new ResponseItem[0];
            if (items.Length == 0) return null;

            ResponseItem selected = items[0];
            foreach (var it in items)
            {
                var orig = it.OriginalFileName ?? it.ItemName ?? "";
                if (orig.IndexOf("geprueft_von_comstruct", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    selected = it;
                    break;
                }
            }

            var data = client.GetItemData(ref loginData, selected.ID, mergeBackgroundImage: false);
            var name = !string.IsNullOrWhiteSpace(selected.OriginalFileName)
                ? selected.OriginalFileName
                : ("metasonic-" + docId + ".pdf");
            return Tuple.Create(data, name);
        }

        private static Dictionary<string, string> LoadMasterProjectsMapFromMetasonic(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string projectsDocClassId)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var fieldNames = LoadDocClassFieldNames(client, ref loginData, projectsDocClassId);
                var docs = SearchMetasonicDocuments(client, ref loginData, projectsDocClassId, fieldNames, 2000);
                foreach (var d in docs)
                {
                    if (d.FieldList == null) continue;
                    string num = ResolveFieldByConfigOrName(d, fieldNames, null, "kostenstelle", "kst", "nummer", "nr", "code");
                    string bez = ResolveFieldByConfigOrName(d, fieldNames, null, "bezeichnung", "name", "titel", "baustelle");
                    if (!string.IsNullOrWhiteSpace(num) && !string.IsNullOrWhiteSpace(bez))
                    {
                        map[num.Trim()] = bez.Trim();
                    }
                }
            }
            catch
            {
                // optional enrichment only
            }
            return map;
        }

        // =====================================================================
        // PHASE 2: Comstruct → MetaSonic (Checked Invoices + Stamped PDF + externalStatus)
        // =====================================================================
        private static void RunPhase2ComstructToMetasonic(
            ComstructApiClient comstruct,
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            WorkerState state,
            string statePath,
            bool dry)
        {
            var qs = DmsEnvironment.QueueStatus();
            var processedStatus = DmsEnvironment.ProcessedExternalStatus();
            var initialWatermark = state.LastComstructCheckAt ?? DmsEnvironment.DmsWorkerInitialUpdatedAfter();
            var epochIso = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);

            Console.WriteLine("--- PHASE 2: Comstruct → MetaSonic (status=" + qs + ", lastCheck=" + (initialWatermark ?? "initial") + ") ---");

            var fromApi = comstruct.ListInvoiceRowsForQueue();
            var fromApiCount = fromApi.Count;
            var rows = FilterUnprocessedSinceWatermark(fromApi, initialWatermark, processedStatus);
            rows = SortByCursor(rows);

            Console.WriteLine("  Comstruct queue: fetched=" + fromApiCount + ", pendingToSync=" + rows.Count);
            if (rows.Count == 0)
            {
                return;
            }

            if (dry)
            {
                foreach (var r in rows)
                {
                    Console.WriteLine("  [dry-run] Would append stamped PDF for Comstruct invoice " + GetStr(r, "id") + " to MetaSonic doc " + GetStr(r, "external_id"));
                }
                return;
            }

            var maxCursor = string.IsNullOrEmpty(initialWatermark) ? epochIso : initialWatermark;
            foreach (var row in rows)
            {
                var advanceCursor = ProcessOneCheckedInvoice(comstruct, client, ref loginData, row, processedStatus);
                if (advanceCursor)
                {
                    var c = InvoiceCursorTimestamp(row);
                    maxCursor = MaxIso(maxCursor, c);
                    state.LastComstructCheckAt = maxCursor;
                    SaveState(statePath, state);
                }
            }
        }

        private static List<Dictionary<string, object>> FilterUnprocessedSinceWatermark(
            List<Dictionary<string, object>> rows,
            string watermarkIso,
            string processedExternalStatus)
        {
            DateTime? wmUtc = ParseFlexibleDateUtc(watermarkIso);

            return rows
                .Where(r =>
                {
                    var externalId = (GetStr(r, "external_id") ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(externalId))
                    {
                        return false;
                    }

                    var ext = (GetStr(r, "external_status") ?? string.Empty).Trim();
                    if (string.Equals(ext, processedExternalStatus, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ext, "SYNCED", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    if (string.Equals(ext, "FAILED", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (wmUtc.HasValue)
                    {
                        var rowTime = ParseFlexibleDateUtc(InvoiceCursorTimestamp(row: r));
                        if (rowTime.HasValue && rowTime.Value < wmUtc.Value)
                        {
                            return false;
                        }
                    }

                    return true;
                })
                .ToList();
        }

        private static bool ProcessOneCheckedInvoice(
            ComstructApiClient comstruct,
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            Dictionary<string, object> row,
            string processedExternalStatus)
        {
            var invoiceId = GetStr(row, "id");
            if (string.IsNullOrEmpty(invoiceId))
            {
                return true;
            }

            var correlationValue = (GetStr(row, "external_id") ?? string.Empty).Trim();
            var correlationQualId = DmsEnvironment.MetasonicComstructQualifierId();

            if (string.IsNullOrWhiteSpace(correlationValue))
            {
                Console.WriteLine("  Invoice " + invoiceId + ": no external_id set, skipping.");
                return true;
            }

            Console.WriteLine("  [Syncing Checked Invoice " + invoiceId + "] -> MetaSonic Doc=" + correlationValue);

            var download = comstruct.DownloadInvoicePdf(invoiceId);
            if (download == null || download.Item1 == null || download.Item1.Length == 0)
            {
                Console.WriteLine("    No PDF available yet from Comstruct — will retry on next run.");
                return false;
            }

            var pdf = download.Item1;
            var detectedExt = MetasonicUploadHelper.DetectFileExtension(pdf);

            try
            {
                string metasonicDocId = null;

                if (!string.IsNullOrWhiteSpace(correlationQualId))
                {
                    var found = MetasonicSearchHelper.FindExistingByCorrelationValue(
                        client,
                        ref loginData,
                        correlationValue,
                        correlationQualId,
                        DmsEnvironment.MetasonicDocClassId(),
                        DmsEnvironment.MetasonicSearchUserFolderId());

                    if (found != null && !string.IsNullOrEmpty(found.ID))
                    {
                        metasonicDocId = found.ID;
                    }
                    else
                    {
                        metasonicDocId = correlationValue;
                    }
                }
                else
                {
                    metasonicDocId = correlationValue;
                }

                var fileName = BuildPdfFileName(client, ref loginData, metasonicDocId, row, invoiceId, detectedExt);
                var placeFirst = DmsEnvironment.MetasonicStampedPdfFirst();
                MetasonicUploadHelper.AppendDocumentPdfItem(
                    client,
                    ref loginData,
                    metasonicDocId,
                    pdf,
                    fileName,
                    placeFirst: placeFirst);
                Console.WriteLine(
                    "    Added stamped PDF '" + fileName + "' to MetaSonic document " + metasonicDocId +
                    (placeFirst ? " (as 1st document)." : " (appended at end)."));

                var qualUpdates = new Dictionary<string, string>();
                var syncedQualId = DmsEnvironment.MetasonicComstructSyncedQualifierId();
                if (!string.IsNullOrEmpty(syncedQualId))
                {
                    qualUpdates[syncedQualId] = "Ja";
                }

                var urlQualId = DmsEnvironment.MetasonicComstructUrlQualifierId();
                if (!string.IsNullOrEmpty(urlQualId))
                {
                    qualUpdates[urlQualId] = "https://app.comstruct.com/invoices/" + invoiceId;
                }

                if (qualUpdates.Count > 0 && !string.IsNullOrEmpty(metasonicDocId))
                {
                    try
                    {
                        MetasonicUploadHelper.SetDocumentQualifiers(
                            client, ref loginData, metasonicDocId, qualUpdates);
                    }
                    catch (Exception qEx)
                    {
                        Console.WriteLine("    Warning: could not update qualifiers: " + qEx.Message);
                    }
                }

                PatchDms(comstruct, invoiceId, processedExternalStatus, null);
                Console.WriteLine("    Marked Comstruct invoice " + invoiceId + " external_status=" + processedExternalStatus + ".");

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ERROR syncing invoice " + invoiceId + ": " + ex.Message);
                try
                {
                    PatchDms(comstruct, invoiceId, "FAILED", ex.Message);
                }
                catch
                {
                    // ignored
                }

                return false;
            }
        }

        // =====================================================================
        // State Persistence & Helper Methods
        // =====================================================================
        private static WorkerState LoadState(string statePath)
        {
            var state = new WorkerState();
            if (!File.Exists(statePath)) return state;

            try
            {
                var raw = File.ReadAllText(statePath, Encoding.UTF8);
                var st = Json.DeserializeObject(raw) as Dictionary<string, object>;
                if (st == null) return state;

                if (st.ContainsKey("lastMetasonicCheckAt") && st["lastMetasonicCheckAt"] != null)
                {
                    state.LastMetasonicCheckAt = Convert.ToString(st["lastMetasonicCheckAt"]);
                }
                if (st.ContainsKey("lastComstructCheckAt") && st["lastComstructCheckAt"] != null)
                {
                    state.LastComstructCheckAt = Convert.ToString(st["lastComstructCheckAt"]);
                }
                else if (st.ContainsKey("lastCheckedAt") && st["lastCheckedAt"] != null)
                {
                    state.LastComstructCheckAt = Convert.ToString(st["lastCheckedAt"]);
                }

                if (st.ContainsKey("importedMetasonicDocIds") && st["importedMetasonicDocIds"] is System.Collections.IEnumerable)
                {
                    var list = (System.Collections.IEnumerable)st["importedMetasonicDocIds"];
                    foreach (var item in list)
                    {
                        var s = Convert.ToString(item);
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            state.ImportedMetasonicDocIds.Add(s.Trim());
                        }
                    }
                }
            }
            catch
            {
                // ignore corrupted state file
            }

            return state;
        }

        private static void SaveState(string statePath, WorkerState state)
        {
            try
            {
                var stateOut = new Dictionary<string, object>();
                stateOut["lastMetasonicCheckAt"] = state.LastMetasonicCheckAt;
                stateOut["lastComstructCheckAt"] = state.LastComstructCheckAt;
                stateOut["lastCheckedAt"] = state.LastComstructCheckAt;
                stateOut["importedMetasonicDocIds"] = state.ImportedMetasonicDocIds.ToArray();

                var parent = Path.GetDirectoryName(statePath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                File.WriteAllText(statePath, Json.Serialize(stateOut), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Warning: could not persist state file '" + statePath + "': " + ex.Message);
            }
        }

        private static ScanviewWebserviceClient CreateMetasonicClient()
        {
            var binding = new BasicHttpBinding
            {
                MaxReceivedMessageSize = 2147483647,
                MaxBufferSize = 2147483647,
                SendTimeout = TimeSpan.FromMinutes(5),
                ReceiveTimeout = TimeSpan.FromMinutes(5),
                ReaderQuotas = new System.Xml.XmlDictionaryReaderQuotas
                {
                    MaxDepth = 32,
                    MaxStringContentLength = 2147483647,
                    MaxArrayLength = 2147483647,
                    MaxBytesPerRead = 2147483647,
                    MaxNameTableCharCount = 16384
                }
            };
            binding.Security.Mode = BasicHttpSecurityMode.None;

            return new ScanviewWebserviceClient(binding, new EndpointAddress(DmsEnvironment.MetasonicEndpoint()));
        }

        private static Dictionary<string, string> LoadDocClassFieldNames(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string docClassId)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var dc = client.GetDocClassWithFieldProperties(ref loginData, docClassId);
                if (dc != null && dc.FieldList != null)
                {
                    foreach (var f in dc.FieldList)
                    {
                        if (!string.IsNullOrEmpty(f.ID))
                        {
                            map[f.ID] = f.Name ?? string.Empty;
                        }
                    }
                }
            }
            catch
            {
                // optional
            }
            return map;
        }

        private static ResponseDocument[] SearchMetasonicDocuments(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string docClassId,
            Dictionary<string, string> fieldNames,
            int maxResults)
        {
            var ops = new RequestSearchOperators
            {
                MaxResults = maxResults,
                OrSearch = true,
                NoLikeSearch = false,
                RecursiveDocClassSearch = true
            };

            var docs = client.Search(
                ref loginData,
                docClassId,
                DmsEnvironment.MetasonicSearchUserFolderId(),
                string.Empty,
                new RequestField[0],
                ops,
                loadItemList: false,
                smallDocument: false,
                smallFieldList: false) ?? new ResponseDocument[0];

            if (docs.Length == 0 && fieldNames.Count > 0)
            {
                var firstFieldId = fieldNames.Keys.First();
                docs = client.Search(
                    ref loginData,
                    docClassId,
                    DmsEnvironment.MetasonicSearchUserFolderId(),
                    string.Empty,
                    new[] { new RequestField { ID = firstFieldId, Value = "*" } },
                    ops,
                    loadItemList: false,
                    smallDocument: false,
                    smallFieldList: false) ?? new ResponseDocument[0];
            }

            return docs;
        }

        private static string GetFieldVal(ResponseDocument doc, string qualifierId)
        {
            if (doc == null || doc.FieldList == null || string.IsNullOrWhiteSpace(qualifierId)) return null;
            var f = doc.FieldList.FirstOrDefault(x => string.Equals(x.ID, qualifierId.Trim(), StringComparison.OrdinalIgnoreCase));
            return f != null && !string.IsNullOrWhiteSpace(f.Value) ? f.Value.Trim() : null;
        }

        private static string ResolveFieldByConfigOrName(
            ResponseDocument doc,
            Dictionary<string, string> fieldNames,
            string configuredQualifierId,
            params string[] nameKeywords)
        {
            if (!string.IsNullOrWhiteSpace(configuredQualifierId))
            {
                var direct = GetFieldVal(doc, configuredQualifierId);
                if (!string.IsNullOrWhiteSpace(direct)) return direct;
            }

            if (doc == null || doc.FieldList == null) return null;
            foreach (var kw in nameKeywords)
            {
                foreach (var f in doc.FieldList)
                {
                    if (string.IsNullOrWhiteSpace(f.Value)) continue;
                    string fn;
                    fieldNames.TryGetValue(f.ID ?? "", out fn);
                    if (!string.IsNullOrEmpty(fn) && fn.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return f.Value.Trim();
                    }
                }
            }

            return null;
        }

        private static DateTime? GetDocumentTimestampUtc(ResponseDocument doc)
        {
            if (doc == null) return null;
            var mod = ParseFlexibleDateUtc(doc.ModificationDate);
            if (mod.HasValue) return mod;
            return ParseFlexibleDateUtc(doc.CreationDate);
        }

        private static DateTime? ParseFlexibleDateUtc(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            DateTime dt;
            if (DateTime.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
            {
                return dt;
            }
            if (DateTime.TryParse(value.Trim(), CultureInfo.GetCultureInfo("de-DE"), DateTimeStyles.AssumeLocal, out dt))
            {
                return dt.ToUniversalTime();
            }
            return null;
        }

        private static string FormatDateIso(string rawDate)
        {
            var dt = ParseFlexibleDateUtc(rawDate);
            return dt.HasValue ? dt.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        }

        private static double? ParseAmount(string rawAmount)
        {
            if (string.IsNullOrWhiteSpace(rawAmount)) return null;
            var s = rawAmount.Trim();
            if (s.Contains(",") && s.Contains("."))
            {
                s = s.Replace(".", "").Replace(",", ".");
            }
            else
            {
                s = s.Replace(",", ".");
            }

            double d;
            if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out d))
            {
                return d;
            }
            return null;
        }

        private static string InvoiceCursorTimestamp(Dictionary<string, object> row)
        {
            var t = GetStr(row, "updated_at");
            if (string.IsNullOrEmpty(t))
            {
                t = GetStr(row, "created_at");
            }

            if (string.IsNullOrEmpty(t))
            {
                return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    .ToString("o", CultureInfo.InvariantCulture);
            }

            return t;
        }

        private static string GetStr(Dictionary<string, object> row, string key)
        {
            if (row == null || !row.ContainsKey(key) || row[key] == null)
            {
                return null;
            }

            return Convert.ToString(row[key]);
        }

        private static string MetasonicCorrelationValue(Dictionary<string, object> row)
        {
            if (string.Equals("id", DmsEnvironment.MetasonicDmsCorrelationKey(), StringComparison.OrdinalIgnoreCase))
            {
                return GetStr(row, "id");
            }

            return GetStr(row, "external_id");
        }

        private static List<Dictionary<string, object>> SortByCursor(List<Dictionary<string, object>> rows)
        {
            return rows
                .OrderBy(r =>
                {
                    var dt = ParseFlexibleDateUtc(InvoiceCursorTimestamp(r));
                    return dt ?? DateTime.MinValue;
                })
                .ToList();
        }

        private static string MaxIso(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b;
            if (string.IsNullOrEmpty(b)) return a;

            var da = ParseFlexibleDateUtc(a);
            var db = ParseFlexibleDateUtc(b);
            if (da.HasValue && db.HasValue)
            {
                return da.Value >= db.Value ? a : b;
            }

            return b;
        }

        private static void PatchDms(ComstructApiClient com, string invoiceId, string externalStatus, string errOrNull)
        {
            var o = new Dictionary<string, object> { { "external_status", externalStatus } };
            if (!string.IsNullOrEmpty(errOrNull))
            {
                o["dmsLastError"] = errOrNull;
            }

            com.PatchInvoiceDms(invoiceId, Json.Serialize(o));
        }

        private static string BuildPdfFileName(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string docId,
            Dictionary<string, object> row,
            string invoiceId,
            string detectedExt)
        {
            var sourceExt = string.IsNullOrEmpty(detectedExt) ? ".pdf" : detectedExt;

            if (!string.IsNullOrWhiteSpace(docId))
            {
                try
                {
                    var items = client.GetItemList(ref loginData, docId, false, false);
                    if (items != null && items.Length > 0)
                    {
                        var primary = items.FirstOrDefault(it =>
                            it != null &&
                            !string.IsNullOrWhiteSpace(it.OriginalFileName) &&
                            it.OriginalFileName.IndexOf("geprueft_von_comstruct", StringComparison.OrdinalIgnoreCase) < 0)
                            ?? items[0];
                        var firstName = primary.OriginalFileName;
                        if (!string.IsNullOrWhiteSpace(firstName))
                        {
                            var baseName = Path.GetFileNameWithoutExtension(firstName);
                            var suffixIdx = baseName.IndexOf("_geprueft_von_comstruct", StringComparison.OrdinalIgnoreCase);
                            if (suffixIdx > 0)
                            {
                                baseName = baseName.Substring(0, suffixIdx);
                            }
                            return SanitizeFilePart(baseName) + "_geprueft_von_comstruct" + sourceExt;
                        }
                    }
                }
                catch
                {
                    // use fallback filename
                }
            }

            var number = SanitizeFilePart(GetStr(row, "invoice_number"));
            var label = string.IsNullOrEmpty(number) ? invoiceId : number;
            return "Comstruct_Rechnung_" + label + sourceExt;
        }

        private static string SanitizeFilePart(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder();
            foreach (var c in value.Trim())
            {
                switch (c)
                {
                    case 'ä': sb.Append("ae"); break;
                    case 'ö': sb.Append("oe"); break;
                    case 'ü': sb.Append("ue"); break;
                    case 'Ä': sb.Append("Ae"); break;
                    case 'Ö': sb.Append("Oe"); break;
                    case 'Ü': sb.Append("Ue"); break;
                    case 'ß': sb.Append("ss"); break;
                    default:
                        sb.Append(Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c);
                        break;
                }
            }
            return sb.ToString().Trim('_');
        }
    }
}
