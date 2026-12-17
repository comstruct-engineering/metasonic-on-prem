using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using DmsFormular1.ScanviewWebservice;

namespace MetasonicDocumentUploadPoC
{
    /// <summary>
    /// Initial BRZ booking (Erstbuchung) via MetaSonic — runs in addition to the bidirectional PDF-only sync.
    ///
    /// For every Comstruct invoice in status CHECKED (or one given invoice ID) this creates a NEW document in the
    /// MetaSonic booking document class (default: "Buchungen sonstige"), fills its index fields with the invoice
    /// header and account assignment (invoice_accounts: Sachkonto, Kostenstelle, Steuer, Beträge) and attaches the
    /// stamped Comstruct PDF. BRZ picks the booking up from MetaSonic; this worker never writes to BRZ directly.
    ///
    /// Safety:
    ///   - Dry-run by default (DMS_WORKER_DRY_RUN=true): prints the exact index fields that would be written.
    ///   - Each invoice is booked at most once (tracked in BRZ_BOOKING_STATE_FILE, optionally also checked in
    ///     MetaSonic via BRZ_BOOKING_CORRELATION_QUALIFIER_ID).
    ///   - Batch mode refuses to start without BRZ_BOOKING_UPDATED_AFTER (or an existing state file), so a first
    ///     run never books the whole backlog of already-checked invoices.
    ///   - After a successful booking, writes external_status (default SYNCED) and the MetaSonic DocID back to
    ///     Comstruct, so neither brz-booking nor the PDF sync (worker/outbound) processes the invoice again.
    ///     Invoices already at that external_status are skipped.
    /// </summary>
    internal static class BrzBookingWorker
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

        /// <summary>Logical booking values, keyed by the MetaSonic field labels they are written to.</summary>
        internal static readonly string[][] FieldLabels =
        {
            // key                     MetaSonic label candidates (first match wins, compared normalized)
            new[] { "Betriebsnummer",          "Betriebsnummer" },
            new[] { "Verbuchungsbetrieb",      "Verbuchungsbetrieb" },
            new[] { "Buchungskreisnummer",     "Buchungskreisnummer" },
            new[] { "Buchungsart",             "Buchungsart" },
            new[] { "Belegstatus",             "Belegstatus" },
            new[] { "Rechnungsnummer",         "Rechnungsnummer" },
            new[] { "UrsprBelegnummer",        "Urspr. Belegnummer", "Ursprüngliche Belegnummer" },
            new[] { "Rechnungsdatum",          "Rechnungsdatum" },
            new[] { "Eingangsdatum",           "Eingangsdatum" },
            new[] { "Datum",                   "Datum" },
            new[] { "Geschaeftsjahr",          "Geschäftsjahr" },
            new[] { "Periode",                 "Monat/Periode", "Periode" },
            new[] { "Adressnummer",            "Adressnummer" },
            new[] { "Adressenbezeichnung",     "Adressenbezeichnung" },
            new[] { "Kontonummer",             "Kontonummer" },
            new[] { "Kontobezeichnung",        "Kontobezeichnung" },
            new[] { "Gegenkontonummer",        "Gegenkontonummer" },
            new[] { "Gegenkontobezeichnung",   "Gegenkontobezeichnung" },
            new[] { "SollHaben",               "Soll/Haben" },
            new[] { "Betrag",                  "Betrag" },
            new[] { "NettoRechnungssumme",     "Netto Rechnungssumme" },
            new[] { "Steuersatz",              "Steuersatz" },
            new[] { "Steuerkennzeichen",       "Steuerkennzeichen" },
            new[] { "Kostenstellennummer",     "Kostenstellennummer" },
            new[] { "Kostenstellenbezeichnung","Kostenstellenbezeichnung" },
            new[] { "Projektnummer",           "Projektnummer" },
            new[] { "Projektbezeichnung",      "Projektbezeichnung" },
            new[] { "Buchungstext",            "Buchungstext" },
            new[] { "Waehrung",                "Währung" },
            new[] { "Zahlungsbedingungen",     "Zahlungsbedingungen" },
            new[] { "NettoFaelligAm",          "Netto fällig am" },
            new[] { "SkontoProzente1",         "SkontoProzente1" },
            new[] { "FaelligAm1",              "fällig am (1)" },
            new[] { "SkontierfaehigerBetrag",  "SkontierfähigerBetrag", "Skontierfähiger Betrag" },
            new[] { "IBAN",                    "IBAN" },
            new[] { "BIC",                     "BIC" },
            new[] { "Anwendungskuerzel",       "Anwendungskürzel" },
            new[] { "Adressart",               "Adressart" },
            new[] { "Belegkreisnummer",        "Belegkreisnummer" },
            new[] { "Belegkreisbezeichnung",   "Belegkreisbezeichnung" },
            new[] { "Sammelkontotyp",          "Sammelkontotyp" },
            new[] { "Kostenstellenkurzname",   "Kostenstellenkurzname" },
            new[] { "KstVerbBetrieb",          "Kostenstellenverbbetriebsnr" },
            new[] { "Projektkurzname",         "Projektkurzname" },
            new[] { "SkontoBetrag1",           "Skonto Betrag (1)" },
            new[] { "Merkmal",                 "Merkmal" },
            new[] { "Zahlsperre",              "Zahlsperre" },
            new[] { "WorkflowStation",         "Workflow-Station" },
            new[] { "BetreffAnmerkung",        "Betreff/Anmerkung" },
            new[] { "Betriebsbezeichnung",     "Betriebsbezeichnung" }
        };

        // --force: book one explicitly named invoice although a live run would skip it (status, already synced,
        // external_id). Never applies to batch runs. Meant for test transfers.
        private static bool _forceSingle;

        public static int Run(string invoiceIdArg)
        {
            var dry = DmsEnvironment.DmsWorkerDryRun();
            _forceSingle = !string.IsNullOrWhiteSpace(invoiceIdArg)
                           && string.Equals(Cfg("BRZ_BOOKING_FORCE", ""), "true", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(invoiceIdArg) && string.Equals(Cfg("BRZ_BOOKING_FORCE", ""), "true", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Refusing: --force only works with a single invoice ID.");
                return 1;
            }
            var statePath = Cfg("BRZ_BOOKING_STATE_FILE", ".brz-booking-state.json");
            var booked = LoadState(statePath);
            var singleId = string.IsNullOrWhiteSpace(invoiceIdArg) ? null : invoiceIdArg.Trim();
            var updatedAfter = Cfg("BRZ_BOOKING_UPDATED_AFTER", "");

            Console.WriteLine("=== Initial BRZ Booking via MetaSonic (" + (singleId != null ? "Invoice=" + singleId : "all CHECKED invoices") + ", DryRun=" + dry + ") ===\n");

            if (singleId == null && string.IsNullOrEmpty(updatedAfter) && !File.Exists(statePath))
            {
                Console.WriteLine("Refusing batch run: set BRZ_BOOKING_UPDATED_AFTER (e.g. 2026-12-10T00:00:00Z) in config.env,");
                Console.WriteLine("or pass a single Comstruct invoice ID: run.bat brz-booking <invoiceId>.");
                Console.WriteLine("This prevents booking all previously checked invoices on the first run.");
                return 1;
            }

            using (var comstruct = new ComstructApiClient())
            {
                var client = MetasonicConnection.CreateClient();
                var loginData = MetasonicConnection.CreateLogin();
                Console.WriteLine("[Connect] Logging into MetaSonic (" + DmsEnvironment.MetasonicEndpoint() + ")...");
                client.Login(ref loginData);

                var docClass = ResolveBookingDocClass(client, ref loginData);
                if (docClass == null)
                {
                    Console.WriteLine("ERROR: Booking document class not found. Set METASONIC_BOOKING_DOC_CLASS_ID or METASONIC_BOOKING_DOC_CLASS_NAME.");
                    return 1;
                }

                var fieldIds = ResolveFieldIds(docClass);
                Console.WriteLine("[Connect] Booking DocClass: " + docClass.ID + " '" + docClass.Name + "' (" + fieldIds.Count + " mapped field(s)).\n");

                var invoiceIds = new List<string>();
                if (singleId != null)
                {
                    invoiceIds.Add(singleId);
                }
                else
                {
                    var cutoff = ParseUtc(updatedAfter);
                    foreach (var row in comstruct.ListInvoices(DmsEnvironment.QueueStatus(), DmsEnvironment.ListLimit()))
                    {
                        var id = Str(row, "id");
                        if (string.IsNullOrEmpty(id) || booked.ContainsKey(id)) continue;
                        if (AlreadyWrittenBack(row)) continue;
                        var ts = ParseUtc(Str(row, "updated_at") ?? Str(row, "created_at"));
                        if (cutoff.HasValue && ts.HasValue && ts.Value < cutoff.Value) continue;
                        invoiceIds.Add(id);
                    }
                }

                Console.WriteLine("Invoices to book: " + invoiceIds.Count);
                int created = 0, skipped = 0, failed = 0;

                foreach (var invoiceId in invoiceIds)
                {
                    try
                    {
                        if (booked.ContainsKey(invoiceId))
                        {
                            Console.WriteLine("  Invoice " + invoiceId + ": already booked as MetaSonic doc " + booked[invoiceId] + ", skipping.");
                            skipped++;
                            continue;
                        }

                        var invoice = comstruct.GetInvoiceById(invoiceId);
                        var r = BookOne(comstruct, client, ref loginData, docClass.ID, fieldIds, invoice, dry);
                        if (r == null)
                        {
                            skipped++;
                            continue;
                        }

                        created++;
                        if (!dry)
                        {
                            booked[invoiceId] = r;
                            SaveState(statePath, booked);
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Console.WriteLine("  ERROR booking invoice " + invoiceId + ": " + ex.Message);
                    }
                }

                Console.WriteLine("\nSummary: " + (dry ? "would create" : "created") + "=" + created + ", skipped=" + skipped + ", failed=" + failed);
                return failed == 0 ? 0 : 1;
            }
        }

        private static string BookOne(
            ComstructApiClient comstruct,
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string docClassId,
            Dictionary<string, string> fieldIds,
            Dictionary<string, object> invoice,
            bool dry)
        {
            var invoiceId = Str(invoice, "id");
            var invoiceNo = Str(invoice, "invoice_number");
            Console.WriteLine("  [Invoice " + invoiceId + " / RE " + invoiceNo + "]");

            var status = Str(invoice, "status");
            if (!string.Equals(status, DmsEnvironment.QueueStatus(), StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("    Status is '" + status + "', not " + DmsEnvironment.QueueStatus() + " — " + (dry ? "a live run would skip it; preview only." : _forceSingle ? "booking anyway (--force)." : "skipping."));
                if (!dry && !_forceSingle) return null;
            }

            if (AlreadyWrittenBack(invoice))
            {
                Console.WriteLine("    Comstruct external_status is '" + Str(invoice, "external_status") + "' — already synced/booked, " + (dry ? "a live run would skip it; preview only." : _forceSingle ? "booking anyway (--force)." : "skipping."));
                if (!dry && !_forceSingle) return null;
            }

            // Invoices that came from MetaSonic (external_id = original DocID) already have a document that BRZ books from
            // (the original scan in the booking class with the stamped PDF attached by the PDF sync).
            // A second booking document would risk a double booking, so these are skipped unless explicitly allowed.
            var originalDocId = Str(invoice, "external_id");
            if (!string.IsNullOrEmpty(originalDocId) && !string.Equals(Cfg("BRZ_BOOKING_ALLOW_WITH_EXTERNAL_ID", "false"), "true", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("    Invoice already has a MetaSonic document (external_id=" + originalDocId + ") — " + (dry ? "a live run would skip it (double booking); preview only." : _forceSingle ? "booking anyway (--force)." : "skipping to avoid a double booking."));
                if (!dry && !_forceSingle) return null;
            }

            var accounts = List(invoice, "invoice_accounts");
            if (accounts.Count == 0)
            {
                Console.WriteLine("    No account assignment (invoice_accounts) in Comstruct — skipping. Assign accounts in Comstruct first.");
                return null;
            }

            // Optional duplicate check directly in MetaSonic.
            var corrQual = Cfg("BRZ_BOOKING_CORRELATION_QUALIFIER_ID", "");
            if (!string.IsNullOrEmpty(corrQual))
            {
                var existing = MetasonicSearchHelper.FindExistingByCorrelationValue(
                    client, ref loginData, CorrelationValue(invoice), corrQual, docClassId, DmsEnvironment.MetasonicSearchUserFolderId());
                if (existing != null && !string.IsNullOrEmpty(existing.ID))
                {
                    Console.WriteLine("    Booking already exists in MetaSonic (doc " + existing.ID + ") — skipping.");
                    return existing.ID;
                }
            }

            if (dry)
            {
                var le = Obj(invoice, "legal_entity");
                Console.WriteLine("    legal_entity: " + (le == null || le.Count == 0 ? "(none)" : string.Join(", ", le.Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, CultureInfo.InvariantCulture)))));
                var leKeys = invoice.Keys.Where(k => k.IndexOf("legal", StringComparison.OrdinalIgnoreCase) >= 0 || k.IndexOf("company", StringComparison.OrdinalIgnoreCase) >= 0 || k.IndexOf("tenant", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                foreach (var pk in new[] { "project" })
                {
                    var pj = Obj(invoice, pk);
                    Console.WriteLine("    " + pk + ": " + (pj == null || pj.Count == 0 ? "(none)"
                        : string.Join(", ", pj.Where(kv => !(kv.Value is Dictionary<string, object>) && !(kv.Value is System.Collections.ICollection))
                            .Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, CultureInfo.InvariantCulture)))));
                    if (pj != null)
                        foreach (var sub in pj.Where(kv => kv.Value is Dictionary<string, object>))
                            Console.WriteLine("      " + pk + "." + sub.Key + ": " + string.Join(", ", ((Dictionary<string, object>)sub.Value)
                                .Where(kv => !(kv.Value is Dictionary<string, object>) && !(kv.Value is System.Collections.ICollection))
                                .Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, CultureInfo.InvariantCulture))));
                }
                var rp = Obj(List(invoice, "invoice_accounts").FirstOrDefault(), "project");
                if (rp != null) Console.WriteLine("    invoice_accounts[0].project: " + string.Join(", ", rp.Where(kv => !(kv.Value is Dictionary<string, object>) && !(kv.Value is System.Collections.ICollection)).Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, CultureInfo.InvariantCulture))));
                if (leKeys.Count > 0) Console.WriteLine("    invoice company keys: " + string.Join(", ", leKeys.Select(k => k + "=" + Convert.ToString(invoice[k] is Dictionary<string, object> ? "{...}" : invoice[k], CultureInfo.InvariantCulture))));
            }

            var values = BuildBookingValues(invoice);
            var fields = ToRequestFields(values, fieldIds, corrQual, CorrelationValue(invoice));

            Console.WriteLine("    Index fields (" + fields.Count + "):");
            foreach (var kv in values)
            {
                string qid;
                var mapped = fieldIds.TryGetValue(kv.Key, out qid);
                Console.WriteLine("      " + (mapped ? qid.PadRight(10) : "(no field)") + " " + kv.Key.PadRight(26) + " = " + kv.Value);
            }
            if (accounts.Count > 1)
            {
                Console.WriteLine("    " + accounts.Count + " account rows: header carries row 1, all rows go to the MetaSonic accounting table (Kontierung).");
            }

            Console.WriteLine("    Kontierung (" + accounts.Count + " row(s)):");
            var rowIsCredit = string.Equals(Str(invoice, "document_type"), "CREDIT_NOTE", StringComparison.OrdinalIgnoreCase);
            for (int i = 0; i < accounts.Count; i++)
            {
                var acc = accounts[i];
                var account = Obj(acc, "account");
                var tax = Obj(acc, "tax_code");
                var proj = Obj(acc, "project");
                var kst = DimensionValue(acc, "kostenstelle", "cost center", "cost centre") ?? Str(proj, "project_number") ?? Str(invoice, "project_number");
                Console.WriteLine("      " + (i + 1) + ". Konto " + Str(account, "number") + " (" + Str(account, "title") + ")"
                    + " | KSt " + kst
                    + " | StKz " + Str(tax, "number") + " " + FormatAmount(Num(tax, "rate")) + "%"
                    + " | Netto " + FormatAmount(Num(acc, "net_amount"))
                    + " | Brutto " + FormatAmount(Num(acc, "gross_amount"))
                    + " | S/H " + SollHaben(Str(acc, "account_type"), rowIsCredit)
                    + " | Text " + BookingText(acc, Str(invoice, "supplier_name"), Str(invoice, "invoice_number")));
            }

            if (dry)
            {
                Console.WriteLine("    [dry-run] Would create booking document in DocClass " + docClassId + " with stamped PDF"
                    + (AttachOriginal() ? " + original PDF (2nd file)." : "."));
                if (WorkflowStart())
                {
                    Console.WriteLine("    [dry-run] Would call AfterDocumentSaveComplete and check the workflow state (BRZ_BOOKING_WORKFLOW_START=true).");
                }
                return "dry-run";
            }

            var download = comstruct.DownloadInvoicePdf(invoiceId);
            if (download == null || download.Item1 == null || download.Item1.Length == 0)
            {
                throw new InvalidOperationException("No PDF available from Comstruct yet — will retry on next run.");
            }

            var pdf = MetasonicUploadHelper.EnsurePdfBytes(download.Item1);
            var fileName = "Buchung_RE_" + SafeFile(string.IsNullOrEmpty(invoiceNo) ? invoiceId : invoiceNo) + ".pdf";
            var doc = MetasonicUploadHelper.SaveNewDocument(client, ref loginData, fields.ToArray(), pdf, fileName, docClassId);
            if (doc == null || string.IsNullOrEmpty(doc.ID))
            {
                throw new InvalidOperationException("MetaSonic SaveDocument returned no document ID.");
            }
            Console.WriteLine("    Created booking document " + doc.ID + " ('" + fileName + "').");

            // BRZ_BOOKING_ATTACH_ORIGINAL=true: 2nd file = invoice without stamp and notes (1st file stays the stamped one).
            if (AttachOriginal())
            {
                try
                {
                    var original = comstruct.DownloadInvoicePdf(invoiceId, false, false);
                    if (original != null && original.Item1 != null && original.Item1.Length > 0)
                    {
                        var origName = SafeFile(string.IsNullOrEmpty(invoiceNo) ? invoiceId : invoiceNo) + ".pdf";
                        MetasonicUploadHelper.AppendDocumentPdfItem(client, ref loginData, doc.ID, MetasonicUploadHelper.EnsurePdfBytes(original.Item1), origName, placeFirst: false);
                        Console.WriteLine("    Attached original PDF ('" + origName + "') as 2nd file.");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("    WARNING: original PDF not attached: " + ex.Message);
                }
            }

            WriteAccountingTable(client, ref loginData, doc.ID, invoice, accounts);
            NotifySaveComplete(client, ref loginData, doc.ID);
            WriteBack(comstruct, invoiceId, doc.ID);
            return doc.ID;
        }

        /// <summary>Maps a Comstruct invoice (GET /v1/invoices/{id}) to booking values keyed by logical field key.</summary>
        internal static Dictionary<string, string> BuildBookingValues(Dictionary<string, object> inv)
        {
            var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var accounts = List(inv, "invoice_accounts");
            var first = accounts.Count > 0 ? accounts[0] : new Dictionary<string, object>();
            var supplier = Obj(inv, "supplier");
            var legal = Obj(inv, "legal_entity");
            var project = Obj(inv, "project");
            var term = Obj(inv, "payment_term");
            var rowProject = Obj(first, "project");
            var rowAccount = Obj(first, "account");
            var rowTax = Obj(first, "tax_code");

            var creditorNo = Str(supplier, "external_id");
            // BRZ_BOOKING_SUPPLIER_NAME=master: creditor name from the supplier master (as in BRZ), else from the invoice.
            var supplierName = string.Equals(Cfg("BRZ_BOOKING_SUPPLIER_NAME", "invoice"), "master", StringComparison.OrdinalIgnoreCase)
                ? (Str(supplier, "title") ?? Str(inv, "supplier_name"))
                : (Str(inv, "supplier_name") ?? Str(supplier, "title"));
            var betrieb = Str(legal, "number") ?? Str(legal, "external_id") ?? Str(legal, "code")
                          ?? Str(inv, "legal_entity_number")
                          ?? ProjectCompanyNumber(rowProject) ?? ProjectCompanyNumber(project)
                          ?? Cfg("BRZ_BOOKING_BETRIEBSNUMMER", "");
            var invoiceDate = ParseUtc(Str(inv, "invoice_date"));
            var isCredit = string.Equals(Str(inv, "document_type"), "CREDIT_NOTE", StringComparison.OrdinalIgnoreCase);

            var costCenterNo = DimensionValue(first, "kostenstelle", "cost center", "cost centre")
                               ?? DimensionValue(inv, "kostenstelle", "cost center", "cost centre")
                               ?? Str(rowProject, "project_number")
                               ?? Str(inv, "project_number");
            var projectTitle = Str(rowProject, "title") ?? Str(project, "title");

            // BRZ booking document conventions:
            //   Konto = creditor (collective) account, Kontobezeichnung = creditor short name,
            //   Gegenkonto = expense/GL account, Soll/Haben refers to Konto -> Haben on invoices,
            //   Adressnummer = creditor number, Betrag = gross with '.' decimals, Steuersatz with ',' decimals.
            //   Belegnummer, Buchungskreisnummer, DruckjobID, Belegstatus and OP-Status are assigned by BRZ/FIBU.
            //   Customer-specific values (accounts, Belegkreis, ...) come from config.env only.
            var creditorShort = Truncate(Str(supplier, "short_name") ?? supplierName, CfgInt("BRZ_BOOKING_KONTOBEZ_MAX_LENGTH", 20));
            var gross = Num(inv, "total_amount");
            var discountRate = Num(inv, "discount_rate") ?? Num(term, "discount_rate1");

            Put(v, "Betriebsnummer", betrieb);
            Put(v, "Betriebsbezeichnung", Str(legal, "title") ?? Str(legal, "name")
                ?? Str(Obj(rowProject, "legal_entity"), "title") ?? Str(Obj(project, "legal_entity"), "title"));
            Put(v, "Verbuchungsbetrieb", betrieb);
            Put(v, "KstVerbBetrieb", betrieb);
            Put(v, "Anwendungskuerzel", CfgOpt("BRZ_BOOKING_ANWENDUNGSKUERZEL", "FI"));
            Put(v, "Adressart", CfgOpt("BRZ_BOOKING_ADRESSART", "AD"));
            Put(v, "Belegkreisnummer", Cfg("BRZ_BOOKING_BELEGKREIS", ""));
            Put(v, "Belegkreisbezeichnung", Cfg("BRZ_BOOKING_BELEGKREIS_BEZEICHNUNG", ""));
            Put(v, "Sammelkontotyp", Cfg("BRZ_BOOKING_SAMMELKONTOTYP", ""));
            // Assigned by BRZ in all observed documents; only written if explicitly configured.
            Put(v, "Buchungskreisnummer", Cfg("BRZ_BOOKING_BUCHUNGSKREIS", ""));
            Put(v, "Buchungsart", Cfg("BRZ_BOOKING_BUCHUNGSART", ""));
            Put(v, "Belegstatus", Cfg("BRZ_BOOKING_BELEGSTATUS", ""));
            Put(v, "Rechnungsnummer", Str(inv, "invoice_number"));
            Put(v, "UrsprBelegnummer", Str(inv, "external_id"));
            Put(v, "Rechnungsdatum", FormatDate(Str(inv, "invoice_date")));
            Put(v, "Eingangsdatum", FormatDate(Str(inv, "receipt_date") ?? Str(inv, "created_at")));
            Put(v, "Datum", FormatDate(Str(inv, "invoice_date")));
            if (invoiceDate.HasValue)
            {
                Put(v, "Geschaeftsjahr", invoiceDate.Value.Year.ToString(CultureInfo.InvariantCulture) + Cfg("BRZ_BOOKING_GESCHAEFTSJAHR_SUFFIX", "-01"));
                Put(v, "Periode", string.Format(CultureInfo.InvariantCulture, Cfg("BRZ_BOOKING_PERIOD_FORMAT", "{0:00}-{0:00}"), invoiceDate.Value.Month));
            }
            // BRZ_BOOKING_CREDITOR_ID_FIELD: where Comstruct supplier.external_id goes.
            //   Adressnummer (default): external_id = BRZ address number, Kontonummer from supplier/config.
            //   Kontonummer: external_id = BRZ creditor (personal) account; Adressnummer only if the supplier carries one.
            if (string.Equals(Cfg("BRZ_BOOKING_CREDITOR_ID_FIELD", "Adressnummer"), "Kontonummer", StringComparison.OrdinalIgnoreCase))
            {
                Put(v, "Kontonummer", creditorNo);
                Put(v, "Adressnummer", Str(supplier, "address_number"));
            }
            else
            {
                Put(v, "Adressnummer", creditorNo);
                Put(v, "Kontonummer", Str(supplier, "account_number") ?? Cfg("BRZ_BOOKING_KREDITOR_KONTO", ""));
            }
            Put(v, "Adressenbezeichnung", supplierName);
            Put(v, "Kontobezeichnung", creditorShort);
            var joinRows = string.Equals(Cfg("BRZ_BOOKING_MULTI_ROW", "first"), "join", StringComparison.OrdinalIgnoreCase) && accounts.Count > 1;
            if (joinRows)
            {
                // Split bookings: one document, ';'-separated lists in row order (as BRZ writes them).
                Put(v, "Gegenkontonummer", JoinRows(accounts, a => Str(Obj(a, "account"), "number")));
                Put(v, "Gegenkontobezeichnung", JoinRows(accounts, a => Str(Obj(a, "account"), "title")));
            }
            else
            {
                Put(v, "Gegenkontonummer", Str(rowAccount, "number"));
                Put(v, "Gegenkontobezeichnung", Str(rowAccount, "title"));
            }
            Put(v, "SollHaben", CreditorSide(isCredit));
            Put(v, "Betrag", FormatPlain(gross));
            Put(v, "NettoRechnungssumme", FormatPlain(Num(inv, "net_amount")));
            Put(v, "Steuersatz", joinRows
                ? JoinRows(accounts, a => FormatAmount(Num(Obj(a, "tax_code"), "rate")), distinct: true)
                : FormatAmount(Num(rowTax, "rate")));
            Put(v, "Steuerkennzeichen", Str(rowTax, "number"));
            if (joinRows)
            {
                Func<Dictionary<string, object>, string> rowKst = a => DimensionValue(a, "kostenstelle", "cost center", "cost centre")
                    ?? Str(Obj(a, "project"), "project_number") ?? Str(inv, "project_number");
                Func<Dictionary<string, object>, string> rowKstTitle = a => Str(Obj(a, "project"), "title") ?? Str(project, "title");
                Put(v, "Kostenstellennummer", JoinRows(accounts, rowKst));
                Put(v, "Kostenstellenbezeichnung", JoinRows(accounts, rowKstTitle));
                Put(v, "Kostenstellenkurzname", JoinRows(accounts, rowKstTitle));
            }
            else
            {
                Put(v, "Kostenstellennummer", costCenterNo);
                Put(v, "Kostenstellenbezeichnung", projectTitle);
                Put(v, "Kostenstellenkurzname", projectTitle);
            }
            // BRZ_BOOKING_WRITE_PROJECT=false when the BRZ Projekt fields hold a different number (e.g. Bauvorhaben)
            // than the Comstruct project, which then only maps to the cost centre.
            if (!string.Equals(Cfg("BRZ_BOOKING_WRITE_PROJECT", "true"), "false", StringComparison.OrdinalIgnoreCase))
            {
                Put(v, "Projektnummer", Str(rowProject, "project_number") ?? Str(inv, "project_number"));
                Put(v, "Projektbezeichnung", projectTitle);
                Put(v, "Projektkurzname", projectTitle);
            }
            // BRZ_BOOKING_TEXT_MODE=creditor: Buchungstext = Kontobezeichnung only; default "<Kontobez>, <comment or RE nr>".
            Put(v, "Buchungstext", string.Equals(Cfg("BRZ_BOOKING_TEXT_MODE", ""), "creditor", StringComparison.OrdinalIgnoreCase)
                ? creditorShort
                : BookingText(first, creditorShort, Str(inv, "invoice_number")));
            Put(v, "Waehrung", Str(inv, "currency") ?? "EUR");
            Put(v, "Zahlungsbedingungen", PaymentTermText(term));
            // BRZ_BOOKING_DUE_FROM=invoice_date: Netto fällig am = Rechnungsdatum + days of the payment term
            // (as BRZ computes it); default: due_date from Comstruct.
            var termDays = TermNetDays(term);
            if (string.Equals(Cfg("BRZ_BOOKING_DUE_FROM", ""), "invoice_date", StringComparison.OrdinalIgnoreCase)
                && invoiceDate.HasValue && termDays.HasValue)
            {
                Put(v, "NettoFaelligAm", invoiceDate.Value.AddDays(termDays.Value).ToString(Cfg("BRZ_BOOKING_DATE_FORMAT", "dd.MM.yyyy"), CultureInfo.InvariantCulture));
            }
            else
            {
                Put(v, "NettoFaelligAm", FormatDate(Str(inv, "due_date")));
            }
            Put(v, "SkontoProzente1", FormatPlain(discountRate));
            Put(v, "FaelligAm1", FormatDate(Str(inv, "discount_date")));
            Put(v, "SkontierfaehigerBetrag", FormatPlain(Num(inv, "discountable_amount") ?? gross));
            if (discountRate.HasValue && discountRate.Value > 0)
            {
                var basis = Num(inv, "discountable_amount") ?? gross;
                if (basis.HasValue) Put(v, "SkontoBetrag1", FormatPlain(Math.Round(basis.Value * discountRate.Value / 100.0, 2, MidpointRounding.AwayFromZero)));
            }
            else
            {
                Put(v, "SkontoBetrag1", FormatPlain(0));
            }
            Put(v, "Merkmal", CfgOpt("BRZ_BOOKING_MERKMAL", "Ohne Merkmale"));
            Put(v, "Zahlsperre", CfgOpt("BRZ_BOOKING_ZAHLSPERRE", "Keine Zahlsperre"));
            // Workflow-Station of a new document; "{betrieb}" = Betriebsnummer. Empty (default): not written.
            var station = Cfg("BRZ_BOOKING_WORKFLOW_STATION", "");
            Put(v, "WorkflowStation", station.Replace("{betrieb}", betrieb ?? ""));
            Put(v, "IBAN", Str(inv, "supplier_iban"));
            Put(v, "BIC", Str(inv, "supplier_bic"));

            // BRZ_BOOKING_TEST_MARKER (e.g. "TEST - NICHT BUCHEN"): marks test documents in Betreff/Anmerkung
            // and at the start of Buchungstext, so accounting sees it in MetaSonic and in BRZ.
            var marker = Cfg("BRZ_BOOKING_TEST_MARKER", "");
            if (!string.IsNullOrEmpty(marker))
            {
                Put(v, "BetreffAnmerkung", marker);
                string text;
                v.TryGetValue("Buchungstext", out text);
                var marked = string.IsNullOrEmpty(text) ? marker : marker + " " + text;
                Put(v, "Buchungstext", marked.Length > 60 ? marked.Substring(0, 60) : marked);
            }

            // Fixed values for this customer: BRZ_BOOKING_STATIC_FIELDS=Belegstatus=Erfasst;Buchungsart=ER
            foreach (var pair in Cfg("BRZ_BOOKING_STATIC_FIELDS", "").Split(';'))
            {
                var idx = pair.IndexOf('=');
                if (idx > 0) v[pair.Substring(0, idx).Trim()] = pair.Substring(idx + 1).Trim();
            }

            return v;
        }

        /// <summary>
        /// Writes all invoice_accounts rows into the MetaSonic accounting table (Kontierung) of the new document,
        /// if the booking document class has one. Columns are matched by name.
        /// </summary>
        private static void WriteAccountingTable(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string docId,
            Dictionary<string, object> invoice,
            List<Dictionary<string, object>> accounts)
        {
            ResponseAccountingTable table;
            try
            {
                table = client.GetAccountingTable(ref loginData, docId, withFields: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine("    Accounting table not available for this DocClass (" + ex.Message + "); header fields only.");
                return;
            }

            if (table == null || table.Fields == null || table.Fields.Length == 0)
            {
                if (accounts.Count > 1)
                {
                    Console.WriteLine("    WARNING: DocClass has no accounting table — only account row 1 of " + accounts.Count + " was booked.");
                }
                return;
            }

            var isCredit = string.Equals(Str(invoice, "document_type"), "CREDIT_NOTE", StringComparison.OrdinalIgnoreCase);
            var supplierName = Str(invoice, "supplier_name");
            var rows = new List<RequestAccountingRow>();
            foreach (var acc in accounts)
            {
                var account = Obj(acc, "account");
                var tax = Obj(acc, "tax_code");
                var proj = Obj(acc, "project");
                var costCenter = DimensionValue(acc, "kostenstelle", "cost center", "cost centre")
                                 ?? Str(proj, "project_number") ?? Str(invoice, "project_number");
                var cols = new List<RequestAccountingValue>();
                foreach (var f in table.Fields)
                {
                    var n = Normalize(f.Name);
                    string val = null;
                    if (n.Contains("gegenkonto")) val = null;
                    else if (n.Contains("kontobez")) val = Str(account, "title");
                    else if (n.Contains("konto")) val = Str(account, "number");
                    else if (n.Contains("kostenstelle") || n == "kst") val = costCenter;
                    else if (n.Contains("projekt")) val = Str(proj, "project_number");
                    else if (n.Contains("steuerkenn") || n.Contains("steuerschl")) val = Str(tax, "number");
                    else if (n.Contains("steuersatz")) val = FormatAmount(Num(tax, "rate"));
                    else if (n.Contains("steuerbetrag") || n.Contains("mwst")) val = FormatAmount(Num(acc, "tax_amount"));
                    else if (n.Contains("netto")) val = FormatAmount(Num(acc, "net_amount"));
                    else if (n.Contains("brutto") || n.Contains("betrag")) val = FormatAmount(Num(acc, "gross_amount"));
                    else if (n.Contains("sollhaben")) val = SollHaben(Str(acc, "account_type"), isCredit);
                    else if (n.Contains("buchungstext") || n.Contains("text")) val = BookingText(acc, supplierName, Str(invoice, "invoice_number"));
                    else if (n.Contains("menge")) val = FormatAmount(Num(acc, "quantity"));
                    if (!string.IsNullOrEmpty(val)) cols.Add(new RequestAccountingValue { FieldID = f.ID, Value = val });
                }
                rows.Add(new RequestAccountingRow { Columns = cols.ToArray() });
            }

            client.SaveAccountingTable(ref loginData, new RequestAccountingTable { DocumentID = docId, Rows = rows.ToArray() });
            Console.WriteLine("    Wrote " + rows.Count + " account row(s) to the MetaSonic accounting table.");
        }

        // =====================================================================
        // MetaSonic doc class & field resolution
        // =====================================================================
        private static ResponseDocClass ResolveBookingDocClass(ScanviewWebserviceClient client, ref LoginData loginData)
        {
            var id = Cfg("METASONIC_BOOKING_DOC_CLASS_ID", "");
            if (string.IsNullOrEmpty(id))
            {
                var name = Normalize(Cfg("METASONIC_BOOKING_DOC_CLASS_NAME", "Buchungen sonstige"));
                var stack = new Stack<ResponseDocClass>(client.GetDocClasses(ref loginData, true, false, true) ?? new ResponseDocClass[0]);
                while (stack.Count > 0)
                {
                    var dc = stack.Pop();
                    if (dc == null) continue;
                    if (Normalize(dc.Name) == name) { id = dc.ID; break; }
                    if (dc.ChildClassList != null) foreach (var c in dc.ChildClassList) stack.Push(c);
                }
                if (string.IsNullOrEmpty(id)) return null;
            }

            return client.GetDocClassWithFieldProperties(ref loginData, id);
        }

        /// <summary>Maps logical keys to MetaSonic qualifier IDs: explicit BRZ_BOOKING_FIELD_&lt;KEY&gt; first, then by label.</summary>
        internal static Dictionary<string, string> ResolveFieldIds(ResponseDocClass docClass)
        {
            var byName = new Dictionary<string, string>();
            if (docClass != null && docClass.FieldList != null)
            {
                foreach (var f in docClass.FieldList)
                {
                    var n = Normalize(f.Name);
                    if (!string.IsNullOrEmpty(f.ID) && n.Length > 0 && !byName.ContainsKey(n)) byName[n] = f.ID;
                }
            }

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in FieldLabels)
            {
                var explicitId = Cfg("BRZ_BOOKING_FIELD_" + entry[0].ToUpperInvariant(), "");
                if (!string.IsNullOrEmpty(explicitId)) { map[entry[0]] = explicitId; continue; }
                for (int i = 1; i < entry.Length; i++)
                {
                    string id;
                    if (byName.TryGetValue(Normalize(entry[i]), out id)) { map[entry[0]] = id; break; }
                }
            }
            return map;
        }

        internal static List<RequestField> ToRequestFields(
            Dictionary<string, string> values,
            Dictionary<string, string> fieldIds,
            string correlationQualifierId,
            string correlationValue)
        {
            var fields = new Dictionary<string, string>();
            foreach (var kv in values)
            {
                string qid;
                if (!string.IsNullOrEmpty(kv.Value) && fieldIds.TryGetValue(kv.Key, out qid)) fields[qid] = kv.Value;
            }
            if (!string.IsNullOrEmpty(correlationQualifierId) && !string.IsNullOrEmpty(correlationValue))
            {
                fields[correlationQualifierId] = correlationValue;
            }
            return fields.Select(kv => new RequestField { ID = kv.Key, Value = kv.Value }).ToList();
        }

        // =====================================================================
        // Helpers
        // =====================================================================
        private static string CorrelationValue(Dictionary<string, object> inv)
        {
            return "comstruct:" + Str(inv, "id");
        }

        private static string SollHaben(string accountType, bool isCredit)
        {
            var soll = Cfg("BRZ_BOOKING_SOLL_VALUE", "S");
            var haben = Cfg("BRZ_BOOKING_HABEN_VALUE", "H");
            var debit = !string.Equals(accountType, "CREDIT", StringComparison.OrdinalIgnoreCase);
            if (isCredit) debit = !debit;
            return debit ? soll : haben;
        }

        /// <summary>
        /// Marks the invoice in Comstruct so neither brz-booking nor the PDF sync (worker/outbound) picks it up again:
        /// external_status = BRZ_BOOKING_WRITEBACK_STATUS (default: COMSTRUCT_DMS_PROCESSED_STATUS = SYNCED), then the
        /// new MetaSonic DocID in BRZ_BOOKING_WRITEBACK_ID_FIELD (best effort; empty value disables it).
        /// The local state file stays the primary guard; a failed write-back is logged, never retried as a new booking.
        /// </summary>
        private static bool WorkflowStart()
        {
            return string.Equals(Cfg("BRZ_BOOKING_WORKFLOW_START", "false"), "true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// BRZ_BOOKING_WORKFLOW_START=true: tells MetaSonic that the new document is complete
        /// (AfterDocumentSaveComplete, as the MetaSonic client does after saving) so that server-side rules
        /// can start the approval workflow, then logs whether the document is in a workflow.
        /// The webservice has no call that starts a workflow itself. Never fails the booking.
        /// </summary>
        private static void NotifySaveComplete(ScanviewWebserviceClient client, ref LoginData loginData, string docId)
        {
            if (!WorkflowStart())
            {
                return;
            }
            try
            {
                client.AfterDocumentSaveComplete(ref loginData, docId);
                Console.WriteLine("    AfterDocumentSaveComplete sent for " + docId + ".");
            }
            catch (Exception ex)
            {
                Console.WriteLine("    WARNING: AfterDocumentSaveComplete failed: " + ex.Message);
                return;
            }
            try
            {
                int waitMs;
                if (!int.TryParse(Cfg("BRZ_BOOKING_WORKFLOW_CHECK_DELAY_MS", "3000"), out waitMs) || waitMs < 0) waitMs = 3000;
                System.Threading.Thread.Sleep(Math.Min(waitMs, 30000));
                var inWorkflow = client.GetWorkflowState(ref loginData, docId);
                Console.WriteLine(inWorkflow
                    ? "    Workflow: document " + docId + " is in a workflow."
                    : "    Workflow: document " + docId + " is NOT in a workflow (no server rule matched yet).");
            }
            catch (Exception ex)
            {
                Console.WriteLine("    WARNING: workflow state not readable: " + ex.Message);
            }
        }

        private static bool AttachOriginal()
        {
            return string.Equals(Cfg("BRZ_BOOKING_ATTACH_ORIGINAL", "false"), "true", StringComparison.OrdinalIgnoreCase);
        }

        private static void WriteBack(ComstructApiClient comstruct, string invoiceId, string docId)
        {
            // BRZ_BOOKING_WRITEBACK=false (test transfers): leave the invoice in Comstruct untouched.
            if (string.Equals(Cfg("BRZ_BOOKING_WRITEBACK", "true"), "false", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("    Comstruct write-back disabled (BRZ_BOOKING_WRITEBACK=false) — invoice " + invoiceId + " left unchanged.");
                return;
            }
            var status = Cfg("BRZ_BOOKING_WRITEBACK_STATUS", DmsEnvironment.ProcessedExternalStatus());
            try
            {
                comstruct.PatchInvoiceDms(invoiceId, Json.Serialize(new Dictionary<string, object> { { "external_status", status } }));
                Console.WriteLine("    Comstruct invoice " + invoiceId + ": external_status=" + status + ".");
            }
            catch (Exception ex)
            {
                Console.WriteLine("    WARNING: booked as MetaSonic doc " + docId + " but status write-back failed: " + ex.Message);
                return;
            }

            var idField = Cfg("BRZ_BOOKING_WRITEBACK_ID_FIELD", "dms_document_id");
            if (string.Equals(idField, "none", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                var body = new Dictionary<string, object> { { "external_status", status }, { idField, docId } };
                comstruct.PatchInvoiceDms(invoiceId, Json.Serialize(body));
                Console.WriteLine("    Comstruct invoice " + invoiceId + ": " + idField + "=" + docId + ".");
            }
            catch (Exception ex)
            {
                Console.WriteLine("    WARNING: DocID write-back (" + idField + ") rejected: " + ex.Message + " — status is set, DocID only in the state file.");
            }
        }

        private static bool AlreadyWrittenBack(Dictionary<string, object> invoice)
        {
            var ext = Str(invoice, "external_status") ?? "";
            return string.Equals(ext, Cfg("BRZ_BOOKING_WRITEBACK_STATUS", DmsEnvironment.ProcessedExternalStatus()), StringComparison.OrdinalIgnoreCase)
                   || string.Equals(ext, DmsEnvironment.ProcessedExternalStatus(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Soll/Haben of the header refers to Kontonummer (creditor): Haben on invoices, Soll on credit notes.</summary>
        private static string CreditorSide(bool isCredit)
        {
            return isCredit ? Cfg("BRZ_BOOKING_SOLL_VALUE", "S") : Cfg("BRZ_BOOKING_HABEN_VALUE", "H");
        }

        /// <summary>BRZ shows payment terms as "&lt;number&gt;,&lt;text&gt;".</summary>
        private static string PaymentTermText(Dictionary<string, object> term)
        {
            var no = Str(term, "number");
            var title = Str(term, "title");
            if (string.IsNullOrEmpty(no)) return title;
            if (string.IsNullOrEmpty(title)) return no;
            // BRZ_BOOKING_PAYTERM_FORMAT: {0} = number, {1} = text without a trailing dot. Default "{0},{1}".
            return string.Format(CultureInfo.InvariantCulture, Cfg("BRZ_BOOKING_PAYTERM_FORMAT", "{0},{1}"), no, title.TrimEnd('.', ' '));
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s) || max <= 0) return s;
            return s.Length > max ? s.Substring(0, max) : s;
        }

        private static int CfgInt(string key, int defaultVal)
        {
            int n;
            return int.TryParse(Cfg(key, ""), out n) && n > 0 ? n : defaultVal;
        }

        private static string BookingText(Dictionary<string, object> row, string supplierName, string invoiceNo)
        {
            var detail = Str(row, "comment");
            if (string.IsNullOrWhiteSpace(detail)) detail = string.IsNullOrEmpty(invoiceNo) ? null : "RE " + invoiceNo;
            var text = string.IsNullOrEmpty(supplierName) ? (detail ?? "")
                : string.IsNullOrEmpty(detail) ? supplierName : supplierName + ", " + detail;
            int max;
            if (!int.TryParse(Cfg("BRZ_BOOKING_TEXT_MAX_LENGTH", "60"), out max) || max <= 0) max = 60;
            return text.Length > max ? text.Substring(0, max) : text;
        }

        private static string DimensionValue(Dictionary<string, object> owner, params string[] labelKeywords)
        {
            foreach (var d in List(owner, "invoice_dimension_assignments"))
            {
                var label = (Str(Obj(d, "dimension"), "label") ?? "").ToLowerInvariant();
                if (!labelKeywords.Any(k => label.Contains(k))) continue;
                var val = Str(d, "text_value") ?? Str(Obj(d, "dimension_option"), "number");
                if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
            }
            return null;
        }

        private static string Cfg(string key, string defaultVal)
        {
            var v = Environment.GetEnvironmentVariable(key);
            return string.IsNullOrWhiteSpace(v) ? defaultVal : v.Trim();
        }

        /// <summary>
        /// Company number (BRZ Betrieb / Buchungskreis) maintained on the project. BRZ_BOOKING_PROJECT_COMPANY_FIELD
        /// names the project field explicitly; otherwise common names are tried.
        /// </summary>
        private static string ProjectCompanyNumber(Dictionary<string, object> project)
        {
            if (project == null) return null;
            var explicitField = Cfg("BRZ_BOOKING_PROJECT_COMPANY_FIELD", "");
            if (!string.IsNullOrEmpty(explicitField)) return Str(project, explicitField);
            return Str(Obj(project, "legal_entity"), "number") ?? Str(project, "legal_entity_number")
                   ?? Str(project, "booking_circle") ?? Str(project, "company_code") ?? Str(project, "buchungskreis");
        }

        /// <summary>Net days of a payment term: numeric field if present, else the number before "Tage"/"days" in its title.</summary>
        private static int? TermNetDays(Dictionary<string, object> term)
        {
            if (term == null) return null;
            var n = Num(term, "net_days") ?? Num(term, "days") ?? Num(term, "due_days") ?? Num(term, "payment_days");
            if (n.HasValue) return (int)n.Value;
            var title = Str(term, "title") ?? string.Empty;
            var m = System.Text.RegularExpressions.Regex.Match(title, @"(\d+)\s*(Tage|Tagen|days)\s*(netto|net)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) m = System.Text.RegularExpressions.Regex.Match(title, @"(\d+)\s*(Tage|Tagen|days)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            int d;
            return m.Success && int.TryParse(m.Groups[1].Value, out d) ? d : (int?)null;
        }

        /// <summary>Like Cfg, but the value "none" switches a default off (field not written).</summary>
        private static string CfgOpt(string key, string defaultVal)
        {
            var v = Cfg(key, defaultVal);
            return string.Equals(v, "none", StringComparison.OrdinalIgnoreCase) ? null : v;
        }

        private static string JoinRows(List<Dictionary<string, object>> rows, Func<Dictionary<string, object>, string> pick, bool distinct = false)
        {
            var vals = rows.Select(pick).Select(x => (x ?? string.Empty).Trim()).ToList();
            if (distinct) vals = vals.Where(x => x.Length > 0).Distinct().ToList();
            return vals.All(x => x.Length == 0) ? null : string.Join(";", vals);
        }

        private static void Put(Dictionary<string, string> v, string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) v[key] = value.Trim();
        }

        internal static string Normalize(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder();
            foreach (var ch in s.ToLowerInvariant()
                         .Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("ß", "ss"))
            {
                if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            }
            return sb.ToString();
        }

        private static string Str(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return null;
            var s = Convert.ToString(d[key], CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        private static double? Num(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return null;
            try { return Convert.ToDouble(d[key], CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        private static Dictionary<string, object> Obj(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key)) return null;
            return d[key] as Dictionary<string, object>;
        }

        private static List<Dictionary<string, object>> List(Dictionary<string, object> d, string key)
        {
            var list = new List<Dictionary<string, object>>();
            if (d == null || !d.ContainsKey(key)) return list;
            var e = d[key] as IEnumerable;
            if (e == null || d[key] is string) return list;
            foreach (var o in e)
            {
                var row = o as Dictionary<string, object>;
                if (row != null) list.Add(row);
            }
            return list;
        }

        private static DateTime? ParseUtc(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            DateTime dt;
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt)) return dt;
            return null;
        }

        private static string FormatDate(string iso)
        {
            // Date-only values (yyyy-MM-dd...) are taken verbatim to avoid timezone shifts.
            if (string.IsNullOrWhiteSpace(iso)) return null;
            DateTime dt;
            if (iso.Length >= 10 && DateTime.TryParseExact(iso.Substring(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
            {
                return dt.ToString(Cfg("BRZ_BOOKING_DATE_FORMAT", "dd.MM.yyyy"), CultureInfo.InvariantCulture);
            }
            return null;
        }

        /// <summary>Comma decimals ("19,00") — used for Steuersatz as stored in BRZ.</summary>
        private static string FormatAmount(double? value)
        {
            return value.HasValue ? value.Value.ToString("0.00", De) : null;
        }

        /// <summary>Amount fields in the booking class use '.' decimals without grouping ("1190.60").</summary>
        private static string FormatPlain(double? value)
        {
            if (!value.HasValue) return null;
            var sep = Cfg("BRZ_BOOKING_DECIMAL_SEPARATOR", ".");
            return value.Value.ToString(Cfg("BRZ_BOOKING_AMOUNT_FORMAT", "0.00"), CultureInfo.InvariantCulture).Replace(".", sep);
        }

        private static string SafeFile(string s)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string((s ?? "").Select(c => Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c).ToArray());
        }

        private static Dictionary<string, string> LoadState(string path)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(path)) return map;
                var root = Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
                var booked = root != null && root.ContainsKey("booked") ? root["booked"] as Dictionary<string, object> : null;
                if (booked != null)
                {
                    foreach (var kv in booked) map[kv.Key] = Convert.ToString(kv.Value);
                }
            }
            catch (Exception ex)
            {
                // A broken state file must not lead to double bookings.
                throw new InvalidOperationException("Cannot read booking state file '" + path + "': " + ex.Message);
            }
            return map;
        }

        private static void SaveState(string path, Dictionary<string, string> booked)
        {
            var root = new Dictionary<string, object>();
            root["booked"] = booked;
            root["updatedAt"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            File.WriteAllText(path, Json.Serialize(root), Encoding.UTF8);
        }
    }

    /// <summary>Shared MetaSonic client/login construction (same settings as the sync worker).</summary>
    internal static class MetasonicConnection
    {
        public static ScanviewWebserviceClient CreateClient()
        {
            var binding = new System.ServiceModel.BasicHttpBinding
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
            binding.Security.Mode = System.ServiceModel.BasicHttpSecurityMode.None;
            return new ScanviewWebserviceClient(binding, new System.ServiceModel.EndpointAddress(DmsEnvironment.MetasonicEndpoint()));
        }

        public static LoginData CreateLogin()
        {
            return new LoginData
            {
                AutoLogin = true,
                NoSession = true,
                UseSSO = false,
                Username = DmsEnvironment.MetasonicUser(),
                Password = DmsEnvironment.MetasonicPassword(),
                LoginDatabaseName = DmsEnvironment.MetasonicDatabase()
            };
        }
    }
}
