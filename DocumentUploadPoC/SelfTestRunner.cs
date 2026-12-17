using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.ServiceModel;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DmsFormular1.ScanviewWebservice;

namespace MetasonicDocumentUploadPoC
{
    /// <summary>
    /// End-to-end and unit test suite for the Comstruct ↔ MetaSonic DMS Bidirectional Sync Worker.
    /// Runs in-process mock WCF (<c>ScanviewWebservice.svc</c>) and Comstruct HTTP servers to verify:
    ///   1. <c>config.env</c> parsing (including special characters) and <c>--dry-run</c> / <c>--live</c> flags.
    ///   2. TIFF-to-PDF conversion (<see cref="MetasonicUploadHelper.EnsurePdfBytes"/>) and file type detection.
    ///   3. Item reordering (<see cref="MetasonicUploadHelper.AppendDocumentPdfItem"/> with <c>placeFirst=true</c>),
    ///      idempotent re-runs, item note preservation, and graceful fallback when <c>DeleteItem</c> is denied.
    ///   4. Full Phase 1 (MetaSonic → Comstruct) and Phase 2 (Comstruct → MetaSonic) sync via <see cref="DmsUploadWorker.Run"/>.
    /// </summary>
    internal static class SelfTestRunner
    {
        public static int RunAll()
        {
            Console.WriteLine("=== Running Comstruct <-> MetaSonic DMS Self-Test Suite ===\n");
            int passed = 0;
            int failed = 0;

            RunTest("1. Environment & config.env Parsing (Special Chars + DryRun/Live Flags)", TestEnvironmentAndFlags, ref passed, ref failed);
            RunTest("2. Multi-Frame TIFF -> PDF Conversion & File Type Detection", TestTiffToPdfAndFileTypes, ref passed, ref failed);
            RunTest("3. Item Reordering (Stamped PDF as 1st Document + Fallback)", TestItemReordering, ref passed, ref failed);
            RunTest("4. End-to-End Bidirectional Sync (Dry-Run + Live Phase 1 & Phase 2)", TestBidirectionalSyncEndToEnd, ref passed, ref failed);
            RunTest("5. BRZ Booking Field Mapping (Header + Account Data)", TestBrzBookingMapping, ref passed, ref failed);

            Console.WriteLine("\n===========================================================");
            Console.WriteLine("Self-Test Summary: " + passed + " passed, " + failed + " failed.");
            Console.WriteLine("===========================================================");
            return failed == 0 ? 0 : 1;
        }

        private static void RunTest(string name, Action test, ref int passed, ref int failed)
        {
            Console.Write("[TEST] " + name + " ... ");
            try
            {
                test();
                Console.WriteLine("PASS");
                passed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL");
                Console.WriteLine("  Error: " + ex.Message);
                Console.WriteLine("  " + ex.StackTrace);
                failed++;
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException("Assertion failed: " + message);
            }
        }

        private static void TestBrzBookingMapping()
        {
            var json = new JavaScriptSerializer();
            var invoice = json.DeserializeObject(
                "{\"id\":42,\"external_id\":\"MS-1\",\"status\":\"CHECKED\",\"document_type\":\"INVOICE\"," +
                "\"invoice_number\":\"RE-7\",\"invoice_date\":\"2026-11-30T00:00:00Z\",\"due_date\":\"2026-12-30\"," +
                "\"currency\":\"EUR\",\"net_amount\":1000.5,\"total_amount\":1190.6,\"supplier_name\":\"Baustoff GmbH\"," +
                "\"supplier\":{\"external_id\":\"70001\"},\"legal_entity\":{\"number\":\"10\"},\"project_number\":\"4711\"," +
                "\"invoice_accounts\":[{\"account\":{\"number\":\"5400\",\"title\":\"Material\"},\"tax_code\":{\"number\":\"V19\",\"rate\":19}," +
                "\"account_type\":\"DEBIT\",\"net_amount\":1000.5,\"gross_amount\":1190.6," +
                "\"invoice_dimension_assignments\":[{\"text_value\":\"KST-9\",\"dimension\":{\"label\":\"Kostenstelle\"}}]}]}")
                as Dictionary<string, object>;

            // Customer-specific values come from config.env; use neutral test values here.
            Environment.SetEnvironmentVariable("BRZ_BOOKING_KREDITOR_KONTO", "1600000", EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("BRZ_BOOKING_BELEGKREIS", "99", EnvironmentVariableTarget.Process);
            Dictionary<string, string> v;
            try { v = BrzBookingWorker.BuildBookingValues(invoice); }
            finally
            {
                Environment.SetEnvironmentVariable("BRZ_BOOKING_KREDITOR_KONTO", null, EnvironmentVariableTarget.Process);
                Environment.SetEnvironmentVariable("BRZ_BOOKING_BELEGKREIS", null, EnvironmentVariableTarget.Process);
            }
            Assert(v["Kontonummer"] == "1600000", "Kontonummer = creditor collective account from config, got " + v["Kontonummer"]);
            Assert(v["Kontobezeichnung"] == "Baustoff GmbH", "Kontobezeichnung = creditor short name");
            Assert(v["Gegenkontonummer"] == "5400", "Gegenkonto = GL account from invoice_accounts[0]");
            Assert(v["Adressnummer"] == "70001", "Adressnummer = creditor number");
            Assert(v["Kostenstellennummer"] == "KST-9", "Kostenstelle from dimension assignment");
            Assert(v["Betrag"] == "1190.60", "Betrag gross with '.' decimals, got " + v["Betrag"]);
            Assert(v["NettoRechnungssumme"] == "1000.50", "Netto with '.' decimals, got " + v["NettoRechnungssumme"]);
            Assert(v["Steuersatz"] == "19,00", "Steuersatz with ',' decimals, got " + v["Steuersatz"]);
            Assert(v["Rechnungsdatum"] == "30.11.2026", "Rechnungsdatum dd.MM.yyyy, got " + v["Rechnungsdatum"]);
            Assert(v["Steuerkennzeichen"] == "V19", "Steuerkennzeichen from tax_code");
            Assert(v["SollHaben"] == "H", "Invoice: creditor account on Haben, got " + v["SollHaben"]);
            Assert(v["Geschaeftsjahr"] == "2026-01" && v["Periode"] == "11-11", "Geschaeftsjahr/Periode, got " + v["Geschaeftsjahr"] + " / " + v["Periode"]);
            Assert(v["Buchungstext"] == "Baustoff GmbH, RE RE-7", "Buchungstext '<Kontobez>, <text>', got " + v["Buchungstext"]);
            Assert(v["Belegkreisnummer"] == "99" && v["Anwendungskuerzel"] == "FI", "Belegkreis from config, Anwendungskuerzel default");
            Assert(!v.ContainsKey("Buchungskreisnummer") && !v.ContainsKey("Belegstatus"), "BRZ-assigned fields are not written by default");

            invoice["document_type"] = "CREDIT_NOTE";
            Assert(BrzBookingWorker.BuildBookingValues(invoice)["SollHaben"] == "S", "Credit note: creditor account on Soll");
            invoice["document_type"] = "INVOICE";

            // Split-booking style: one document, ';'-lists, creditor account from supplier.external_id.
            var split = json.DeserializeObject(
                "{\"id\":43,\"invoice_number\":\"RE-8\",\"invoice_date\":\"2026-12-14T00:00:00Z\",\"net_amount\":100,\"total_amount\":119," +
                "\"supplier_name\":\"Muster Lieferant GmbH\",\"supplier\":{\"external_id\":\"79999\"},\"legal_entity\":{\"number\":\"099999\"}," +
                "\"payment_term\":{\"number\":\"2\",\"title\":\"14 Tage netto\"}," +
                "\"invoice_accounts\":[" +
                "{\"account\":{\"number\":\"4100\",\"title\":\"Material\"},\"tax_code\":{\"number\":\"V19\",\"rate\":19},\"project\":{\"project_number\":\"700001\",\"title\":\"Baustelle A\"}}," +
                "{\"account\":{\"number\":\"4200\",\"title\":\"Fremdleistung\"},\"tax_code\":{\"number\":\"V19\",\"rate\":19},\"project\":{\"project_number\":\"700002\",\"title\":\"Baustelle B\"}}]}")
                as Dictionary<string, object>;
            var envs = new Dictionary<string, string> {
                { "BRZ_BOOKING_MULTI_ROW", "join" }, { "BRZ_BOOKING_CREDITOR_ID_FIELD", "Kontonummer" },
                { "BRZ_BOOKING_TEXT_MODE", "creditor" }, { "BRZ_BOOKING_WRITE_PROJECT", "false" },
                { "BRZ_BOOKING_AMOUNT_FORMAT", "0.##" }, { "BRZ_BOOKING_PAYTERM_FORMAT", "{0}, {1}." },
                { "BRZ_BOOKING_MERKMAL", "none" }, { "BRZ_BOOKING_ZAHLSPERRE", "Zahlsperre" },
                { "BRZ_BOOKING_TEST_MARKER", "TEST - NICHT BUCHEN" }, { "BRZ_BOOKING_DUE_FROM", "invoice_date" } };
            Dictionary<string, string> s2;
            try
            {
                foreach (var e in envs) Environment.SetEnvironmentVariable(e.Key, e.Value, EnvironmentVariableTarget.Process);
                s2 = BrzBookingWorker.BuildBookingValues(split);
            }
            finally
            {
                foreach (var e in envs) Environment.SetEnvironmentVariable(e.Key, null, EnvironmentVariableTarget.Process);
            }
            Assert(s2["Gegenkontonummer"] == "4100;4200", "Split: Gegenkonto list, got " + s2["Gegenkontonummer"]);
            Assert(s2["Kostenstellennummer"] == "700001;700002", "Split: KSt list, got " + s2["Kostenstellennummer"]);
            Assert(s2["Steuersatz"] == "19,00", "Split: distinct tax rates, got " + s2["Steuersatz"]);
            Assert(s2["Kontonummer"] == "79999" && !s2.ContainsKey("Adressnummer"), "Creditor id goes to Kontonummer");
            Assert(s2["Buchungstext"] == "TEST - NICHT BUCHEN " + s2["Kontobezeichnung"], "Text mode creditor + test marker, got " + s2["Buchungstext"]);
            Assert(s2["BetreffAnmerkung"] == "TEST - NICHT BUCHEN", "Test marker in Betreff/Anmerkung");
            Assert(s2["NettoFaelligAm"] == "28.12.2026", "Due = invoice date + 14 days, got " + s2["NettoFaelligAm"]);
            Assert(s2["SkontoBetrag1"] == "0", "Skonto Betrag 0 without discount, got " + s2["SkontoBetrag1"]);
            Assert(!s2.ContainsKey("Projektnummer") && !s2.ContainsKey("Merkmal"), "Project fields and Merkmal switched off");
            Assert(s2["Zahlsperre"] == "Zahlsperre" && s2["Betrag"] == "119" && s2["Zahlungsbedingungen"] == "2, 14 Tage netto.",
                "Zahlsperre/amount/payment term formats, got " + s2["Betrag"] + " / " + s2["Zahlungsbedingungen"]);

            var docClass = new ResponseDocClass
            {
                ID = "890",
                Name = "Buchungen sonstige",
                FieldList = new[]
                {
                    new ResponseField { ID = "89000206", Name = "Kontonummer" },
                    new ResponseField { ID = "89000104", Name = "Kostenstellennummer" },
                    new ResponseField { ID = "89000300", Name = "Soll/Haben" },
                    new ResponseField { ID = "89000301", Name = "Geschäftsjahr" }
                }
            };
            var ids = BrzBookingWorker.ResolveFieldIds(docClass);
            Assert(ids["Kontonummer"] == "89000206" && ids["SollHaben"] == "89000300" && ids["Geschaeftsjahr"] == "89000301", "Field labels resolve to qualifier IDs");
            var fields = BrzBookingWorker.ToRequestFields(v, ids, null, null);
            Assert(fields.Count == 4, "Only mapped fields are written, got " + fields.Count);
        }

        private static void TestEnvironmentAndFlags()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "dms_env_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var origDir = Environment.CurrentDirectory;
            try
            {
                var envPath = Path.Combine(tempDir, "config.env");
                File.WriteAllText(
                    envPath,
                    "METASONIC_PASSWORD=p%a!s=s&word#123\r\n" +
                    "DMS_WORKER_DRY_RUN=true\r\n" +
                    "METASONIC_STAMPED_PDF_FIRST=true\r\n",
                    Encoding.UTF8);

                Environment.CurrentDirectory = tempDir;
                DmsEnvironment.LoadDotEnvIfPresent();

                Assert(DmsEnvironment.MetasonicPassword() == "p%a!s=s&word#123", "Special chars in METASONIC_PASSWORD must be preserved");
                Assert(DmsEnvironment.DmsWorkerDryRun() == true, "DMS_WORKER_DRY_RUN should be true");
                Assert(DmsEnvironment.MetasonicStampedPdfFirst() == true, "METASONIC_STAMPED_PDF_FIRST should default to true");

                Environment.SetEnvironmentVariable("DMS_WORKER_DRY_RUN", "false", EnvironmentVariableTarget.Process);
                Assert(DmsEnvironment.DmsWorkerDryRun() == false, "DMS_WORKER_DRY_RUN=false should disable dry-run");

                Environment.SetEnvironmentVariable("METASONIC_STAMPED_PDF_FIRST", "false", EnvironmentVariableTarget.Process);
                Assert(DmsEnvironment.MetasonicStampedPdfFirst() == false, "METASONIC_STAMPED_PDF_FIRST=false should disable prepend");
                Environment.SetEnvironmentVariable("METASONIC_STAMPED_PDF_FIRST", "true", EnvironmentVariableTarget.Process);
            }
            finally
            {
                Environment.CurrentDirectory = origDir;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestTiffToPdfAndFileTypes()
        {
            byte[] tiffBytes;
            using (var bmp = new Bitmap(200, 100, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    g.FillRectangle(Brushes.Black, 10, 10, 50, 30);
                }
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Tiff);
                    tiffBytes = ms.ToArray();
                }
            }

            Assert(MetasonicUploadHelper.DetectFileExtension(tiffBytes) == ".tif", "TIFF header should be detected as .tif");
            Assert(MetasonicUploadHelper.GetItemTypeNumber("scan.tif") == 1, ".tif item type should be 1");
            Assert(MetasonicUploadHelper.GetItemTypeNumber("invoice.pdf") == 54, ".pdf item type should be 54");

            var pdfBytes = MetasonicUploadHelper.EnsurePdfBytes(tiffBytes);
            Assert(pdfBytes != null && pdfBytes.Length > 100, "Converted PDF bytes should not be empty");
            Assert(MetasonicUploadHelper.DetectFileExtension(pdfBytes) == ".pdf", "Converted bytes must have %PDF header");

            var pdfHeader = Encoding.ASCII.GetString(pdfBytes, 0, 8);
            Assert(pdfHeader.StartsWith("%PDF-1.4", StringComparison.Ordinal), "PDF header should start with %PDF-1.4");
        }

        private static void TestItemReordering()
        {
            int wcfPort = GetFreeTcpPort();
            var wcfUrl = "http://127.0.0.1:" + wcfPort + "/ScanviewWebservice.svc";
            var mockScanview = new MockScanviewService();

            var origBytes = Encoding.ASCII.GetBytes("%PDF-1.4 Original Invoice Content");
            var stampedBytes1 = Encoding.ASCII.GetBytes("%PDF-1.4 Stamped Invoice Content v1");
            var stampedBytes2 = Encoding.ASCII.GetBytes("%PDF-1.4 Stamped Invoice Content v2");

            mockScanview.SeedDocument(
                docId: "DOC-500",
                docClassId: "89000999",
                fields: new Dictionary<string, string> { { "89000115", "RE-500" } },
                initialFileName: "Eingangsrechnung_500.pdf",
                initialBytes: origBytes,
                initialNote: "Original Scan Note");

            using (var host = CreateWcfHost(mockScanview, wcfUrl))
            {
                var binding = new BasicHttpBinding { MaxReceivedMessageSize = int.MaxValue, MaxBufferSize = int.MaxValue };
                var client = new ScanviewWebserviceClient(binding, new EndpointAddress(wcfUrl));
                var login = new LoginData { Username = "TESTUSER", Password = "secret", LoginDatabaseName = "TESTDB" };
                client.Login(ref login);

                // 1. Place stamped PDF first
                MetasonicUploadHelper.AppendDocumentPdfItem(
                    client,
                    ref login,
                    "DOC-500",
                    stampedBytes1,
                    "Eingangsrechnung_500_geprueft_von_comstruct.pdf",
                    placeFirst: true);

                var itemsAfter1 = client.GetItemList(ref login, "DOC-500", false, false);
                Assert(itemsAfter1.Length == 2, "Document should have 2 items after first stamp, got " + itemsAfter1.Length);
                Assert(itemsAfter1[0].OriginalFileName == "Eingangsrechnung_500_geprueft_von_comstruct.pdf",
                    "1st item must be the stamped PDF, got " + itemsAfter1[0].OriginalFileName);
                Assert(itemsAfter1[1].OriginalFileName == "Eingangsrechnung_500.pdf",
                    "2nd item must be the original invoice, got " + itemsAfter1[1].OriginalFileName);

                var origDataAfter = client.GetItemData(ref login, itemsAfter1[1].ID, false);
                Assert(origDataAfter.SequenceEqual(origBytes), "Original item binary content must be preserved");

                var origNotesAfter = client.GetItemNotes(ref login, itemsAfter1[1].ID);
                Assert(origNotesAfter != null && origNotesAfter.Length == 1 && origNotesAfter[0].NoteText == "Original Scan Note",
                    "Original item notes must be preserved after reordering");

                // 2. Re-run stamped PDF upload (idempotency: replaces previous stamp, keeps 2 items total)
                MetasonicUploadHelper.AppendDocumentPdfItem(
                    client,
                    ref login,
                    "DOC-500",
                    stampedBytes2,
                    "Eingangsrechnung_500_geprueft_von_comstruct.pdf",
                    placeFirst: true);

                var itemsAfter2 = client.GetItemList(ref login, "DOC-500", false, false);
                Assert(itemsAfter2.Length == 2, "Re-stamping must replace previous stamp and keep 2 items, got " + itemsAfter2.Length);
                Assert(itemsAfter2[0].OriginalFileName == "Eingangsrechnung_500_geprueft_von_comstruct.pdf",
                    "1st item must still be the stamped PDF");
                Assert(itemsAfter2[1].OriginalFileName == "Eingangsrechnung_500.pdf",
                    "2nd item must still be the original invoice");

                // 3. Fallback when DeleteItem is denied by permissions
                mockScanview.AllowDeleteItem = false;
                mockScanview.SeedDocument(
                    docId: "DOC-501",
                    docClassId: "89000999",
                    fields: new Dictionary<string, string> { { "89000115", "RE-501" } },
                    initialFileName: "Eingangsrechnung_501.pdf",
                    initialBytes: origBytes,
                    initialNote: null);

                MetasonicUploadHelper.AppendDocumentPdfItem(
                    client,
                    ref login,
                    "DOC-501",
                    stampedBytes1,
                    "Eingangsrechnung_501_geprueft_von_comstruct.pdf",
                    placeFirst: true);

                var itemsDenied = client.GetItemList(ref login, "DOC-501", false, false);
                Assert(itemsDenied.Length == 2, "When DeleteItem is denied, must not duplicate original item (expected 2 items, got " + itemsDenied.Length + ")");
            }
        }

        private static void TestBidirectionalSyncEndToEnd()
        {
            int wcfPort = GetFreeTcpPort();
            int httpPort = GetFreeTcpPort();
            var wcfUrl = "http://127.0.0.1:" + wcfPort + "/ScanviewWebservice.svc";
            var comstructUrl = "http://127.0.0.1:" + httpPort;

            var mockScanview = new MockScanviewService();
            var origInvoiceBytes = Encoding.ASCII.GetBytes("%PDF-1.4 Original Supplier Invoice 1001");
            mockScanview.SeedDocument(
                docId: "1001",
                docClassId: "89000999",
                fields: new Dictionary<string, string>
                {
                    { "89000206", "70001" },
                    { "89000207", "Test Bau GmbH" },
                    { "89000104", "KST-900" },
                    { "89000105", "Neubau Halle 3" },
                    { "89000115", "RE-2026-1001" },
                    { "89000123", "15.11.2026" },
                    { "89000131", "1000,00" },
                    { "89000239", "1190,00" }
                },
                initialFileName: "Rechnung_1001.pdf",
                initialBytes: origInvoiceBytes,
                initialNote: null);

            var stateFile = Path.Combine(Path.GetTempPath(), "dms_state_" + Guid.NewGuid().ToString("N") + ".json");

            try
            {
                using (var wcfHost = CreateWcfHost(mockScanview, wcfUrl))
                using (var comstructServer = new MockComstructHttpServer(comstructUrl))
                {
                    Environment.SetEnvironmentVariable("COMSTRUCT_NEST_URL", comstructUrl, EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("COMSTRUCT_API_KEY", "test-api-key", EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("METASONIC_ENDPOINT", wcfUrl, EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("METASONIC_USER", "TESTUSER", EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("METASONIC_PASSWORD", "test-pass", EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("METASONIC_DB", "TESTDB", EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("METASONIC_DOC_CLASS_ID", "89000999", EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("METASONIC_COMSTRUCT_SYNCED_QUALIFIER_ID", "2", EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("METASONIC_STAMPED_PDF_FIRST", "true", EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("DMS_WORKER_STATE_FILE", stateFile, EnvironmentVariableTarget.Process);

                    // 1. Dry-run mode must not mutate Comstruct or MetaSonic
                    Environment.SetEnvironmentVariable("DMS_WORKER_DRY_RUN", "true", EnvironmentVariableTarget.Process);
                    int dryExit = DmsUploadWorker.Run();
                    Assert(dryExit == 0, "Dry-run sync should exit with 0");
                    Assert(comstructServer.UploadedDocumentIds.Count == 0, "Dry-run must not upload invoices to Comstruct");
                    Assert(!File.Exists(stateFile), "Dry-run must not write state file");

                    // 2. Live mode: Phase 1 (MetaSonic -> Comstruct) + Phase 2 (Comstruct -> MetaSonic)
                    Environment.SetEnvironmentVariable("DMS_WORKER_DRY_RUN", "false", EnvironmentVariableTarget.Process);
                    int liveExit = DmsUploadWorker.Run();
                    Assert(liveExit == 0, "Live sync should exit with 0");

                    Assert(comstructServer.UploadedDocumentIds.Contains("1001"), "Phase 1 must upload MetaSonic doc 1001 to Comstruct");
                    Assert(comstructServer.PatchedStatuses.ContainsKey("INV-1001") &&
                           comstructServer.PatchedStatuses["INV-1001"] == "SYNCED",
                           "Phase 2 must mark Comstruct invoice INV-1001 as SYNCED");

                    var items = mockScanview.GetItemsForDoc("1001");
                    Assert(items.Count == 2, "MetaSonic doc 1001 should have 2 items after Phase 2, got " + items.Count);
                    Assert(items[0].OriginalFileName == "Rechnung_1001_geprueft_von_comstruct.pdf",
                        "Stamped PDF must be placed as the 1st item on MetaSonic doc 1001, got " + items[0].OriginalFileName);
                    Assert(items[1].OriginalFileName == "Rechnung_1001.pdf",
                        "Original PDF must be preserved as the 2nd item on MetaSonic doc 1001, got " + items[1].OriginalFileName);

                    var syncedQual = mockScanview.GetFieldValue("1001", "2");
                    Assert(syncedQual == "Ja", "Qualifier 2 (METASONIC_COMSTRUCT_SYNCED_QUALIFIER_ID) must be set to 'Ja'");
                }
            }
            finally
            {
                try { if (File.Exists(stateFile)) File.Delete(stateFile); } catch { }
            }
        }

        private static int GetFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static ServiceHost CreateWcfHost(MockScanviewService service, string url)
        {
            var host = new ServiceHost(service, new Uri(url));
            var binding = new BasicHttpBinding
            {
                MaxReceivedMessageSize = int.MaxValue,
                MaxBufferSize = int.MaxValue
            };
            host.AddServiceEndpoint(typeof(IMockScanviewContract), binding, "");
            host.Open();
            return host;
        }

        [ServiceContract(Namespace = "http://www.allgeier.com/scanview", Name = "IScanviewWebservice")]
        internal interface IMockScanviewContract
        {
            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/Login", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/LoginResponse")]
            bool Login(ref LoginData loginData);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/GetDocClassWithFieldProperties", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/GetDocClassWithFieldPropertiesResponse")]
            ResponseDocClass GetDocClassWithFieldProperties(ref LoginData loginData, string docClassId);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/Search", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/SearchResponse")]
            ResponseDocument[] Search(ref LoginData loginData, string docClassID, string userFolderID, string fulltextSearchValue, RequestField[] searchFields, RequestSearchOperators searchOperators, bool loadItemList, bool smallDocument, bool smallFieldList);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/GetDocument", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/GetDocumentResponse")]
            ResponseDocument GetDocument(ref LoginData loginData, string documentId, bool loadItemData, bool smallDocument, bool smallFieldList, bool mergeBackgroundImage);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/SaveDocument", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/SaveDocumentResponse")]
            ResponseDocument SaveDocument(ref LoginData loginData, RequestDocument document);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/GetItemList", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/GetItemListResponse")]
            ResponseItem[] GetItemList(ref LoginData loginData, string documentId, bool loadItemData, bool mergeBackgroundImage);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/GetItemData", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/GetItemDataResponse")]
            byte[] GetItemData(ref LoginData loginData, string itemId, bool mergeBackgroundImage);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/AddItem", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/AddItemResponse")]
            ResponseItem AddItem(ref LoginData loginData, string documentId, RequestItem item);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/DeleteItem", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/DeleteItemResponse")]
            bool DeleteItem(ref LoginData loginData, string itemId);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/GetItemNotes", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/GetItemNotesResponse")]
            ResponseNote[] GetItemNotes(ref LoginData loginData, string itemId);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/SaveItemNote", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/SaveItemNoteResponse")]
            bool SaveItemNote(ref LoginData loginData, string itemId, RequestNote note);

            [OperationContract(Action = "http://www.allgeier.com/scanview/IScanviewWebservice/GetAccountingTable", ReplyAction = "http://www.allgeier.com/scanview/IScanviewWebservice/GetAccountingTableResponse")]
            ResponseAccountingTable GetAccountingTable(ref LoginData loginData, string documentId, bool withFields);
        }

        [ServiceBehavior(InstanceContextMode = InstanceContextMode.Single, IncludeExceptionDetailInFaults = true)]
        internal sealed class MockScanviewService : IMockScanviewContract
        {
            public bool AllowDeleteItem = true;
            private int _nextItemId = 100;
            private readonly Dictionary<string, ResponseDocument> _docs = new Dictionary<string, ResponseDocument>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, List<ResponseItem>> _docItems = new Dictionary<string, List<ResponseItem>>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, byte[]> _itemBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, List<ResponseNote>> _itemNotes = new Dictionary<string, List<ResponseNote>>(StringComparer.OrdinalIgnoreCase);

            public void SeedDocument(
                string docId,
                string docClassId,
                Dictionary<string, string> fields,
                string initialFileName,
                byte[] initialBytes,
                string initialNote)
            {
                var fieldList = fields.Select(kv => new ResponseDocumentField { ID = kv.Key, Value = kv.Value }).ToArray();
                var itemId = (++_nextItemId).ToString();
                var item = new ResponseItem
                {
                    ID = itemId,
                    DocumentID = docId,
                    DocClassID = docClassId,
                    ItemName = Path.GetFileNameWithoutExtension(initialFileName),
                    OriginalFileName = initialFileName,
                    FileExtension = Path.GetExtension(initialFileName)
                };

                _docs[docId] = new ResponseDocument
                {
                    ID = docId,
                    DocClassID = docClassId,
                    CreationDate = DateTime.UtcNow.ToString("o"),
                    ModificationDate = DateTime.UtcNow.ToString("o"),
                    FieldList = fieldList,
                    ItemList = new[] { item }
                };
                _docItems[docId] = new List<ResponseItem> { item };
                _itemBytes[itemId] = initialBytes;
                _itemNotes[itemId] = new List<ResponseNote>();
                if (!string.IsNullOrEmpty(initialNote))
                {
                    _itemNotes[itemId].Add(new ResponseNote { ID = "N1", NoteText = initialNote });
                }
            }

            public List<ResponseItem> GetItemsForDoc(string docId)
            {
                return _docItems.ContainsKey(docId) ? _docItems[docId] : new List<ResponseItem>();
            }

            public string GetFieldValue(string docId, string fieldId)
            {
                if (!_docs.ContainsKey(docId) || _docs[docId].FieldList == null) return null;
                var f = _docs[docId].FieldList.FirstOrDefault(x => x.ID == fieldId);
                return f != null ? f.Value : null;
            }

            public bool Login(ref LoginData loginData)
            {
                if (loginData != null) loginData.SessionID = "MOCK-SESSION-1";
                return true;
            }

            public ResponseDocClass GetDocClassWithFieldProperties(ref LoginData loginData, string docClassId)
            {
                return new ResponseDocClass
                {
                    ID = docClassId,
                    Name = "Buchungen sonstige",
                    FieldList = new[]
                    {
                        new ResponseField { ID = "89000206", Name = "Kontonummer" },
                        new ResponseField { ID = "89000207", Name = "Kontobezeichnung" },
                        new ResponseField { ID = "89000104", Name = "Kostenstellennummer" },
                        new ResponseField { ID = "89000115", Name = "Rechnungsnummer" }
                    }
                };
            }

            public ResponseDocument[] Search(ref LoginData loginData, string docClassID, string userFolderID, string fulltextSearchValue, RequestField[] searchFields, RequestSearchOperators searchOperators, bool loadItemList, bool smallDocument, bool smallFieldList)
            {
                return _docs.Values.Where(d => d.DocClassID == docClassID).ToArray();
            }

            public ResponseDocument GetDocument(ref LoginData loginData, string documentId, bool loadItemData, bool smallDocument, bool smallFieldList, bool mergeBackgroundImage)
            {
                ResponseDocument d;
                return _docs.TryGetValue(documentId, out d) ? d : null;
            }

            public ResponseDocument SaveDocument(ref LoginData loginData, RequestDocument document)
            {
                if (document != null && !string.IsNullOrEmpty(document.ID) && _docs.ContainsKey(document.ID))
                {
                    var existing = _docs[document.ID];
                    if (document.FieldList != null)
                    {
                        existing.FieldList = document.FieldList
                            .Select(f => new ResponseDocumentField { ID = f.ID, Value = f.Value })
                            .ToArray();
                    }
                    return existing;
                }
                return null;
            }

            public ResponseItem[] GetItemList(ref LoginData loginData, string documentId, bool loadItemData, bool mergeBackgroundImage)
            {
                List<ResponseItem> list;
                return _docItems.TryGetValue(documentId, out list) ? list.ToArray() : new ResponseItem[0];
            }

            public byte[] GetItemData(ref LoginData loginData, string itemId, bool mergeBackgroundImage)
            {
                byte[] b;
                return _itemBytes.TryGetValue(itemId, out b) ? b : null;
            }

            public ResponseItem AddItem(ref LoginData loginData, string documentId, RequestItem item)
            {
                var newId = (++_nextItemId).ToString();
                var created = new ResponseItem
                {
                    ID = newId,
                    DocumentID = documentId,
                    ItemName = item.ItemName,
                    OriginalFileName = item.OriginalFileName,
                    FileExtension = Path.GetExtension(item.OriginalFileName ?? ".pdf")
                };

                if (!_docItems.ContainsKey(documentId))
                {
                    _docItems[documentId] = new List<ResponseItem>();
                }
                _docItems[documentId].Add(created);
                _itemBytes[newId] = item.ItemData ?? new byte[0];
                _itemNotes[newId] = new List<ResponseNote>();
                return created;
            }

            public bool DeleteItem(ref LoginData loginData, string itemId)
            {
                if (!AllowDeleteItem) return false;
                foreach (var list in _docItems.Values)
                {
                    int removed = list.RemoveAll(x => x.ID == itemId);
                    if (removed > 0)
                    {
                        _itemBytes.Remove(itemId);
                        _itemNotes.Remove(itemId);
                        return true;
                    }
                }
                return false;
            }

            public ResponseNote[] GetItemNotes(ref LoginData loginData, string itemId)
            {
                List<ResponseNote> notes;
                return _itemNotes.TryGetValue(itemId, out notes) ? notes.ToArray() : new ResponseNote[0];
            }

            public bool SaveItemNote(ref LoginData loginData, string itemId, RequestNote note)
            {
                if (!_itemNotes.ContainsKey(itemId)) _itemNotes[itemId] = new List<ResponseNote>();
                _itemNotes[itemId].Add(new ResponseNote
                {
                    ID = Guid.NewGuid().ToString("N"),
                    Name = note != null ? note.Name : null,
                    NoteText = note != null ? note.NoteText : string.Empty
                });
                return true;
            }

            public ResponseAccountingTable GetAccountingTable(ref LoginData loginData, string documentId, bool withFields)
            {
                return null;
            }
        }

        internal sealed class MockComstructHttpServer : IDisposable
        {
            private readonly HttpListener _listener;
            private readonly Thread _thread;
            private volatile bool _running = true;
            private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

            public readonly List<string> UploadedDocumentIds = new List<string>();
            public readonly Dictionary<string, string> PatchedStatuses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public MockComstructHttpServer(string baseUrl)
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add(baseUrl.TrimEnd('/') + "/");
                _listener.Start();
                _thread = new Thread(ListenLoop) { IsBackground = true };
                _thread.Start();
            }

            private void ListenLoop()
            {
                while (_running)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = _listener.GetContext();
                    }
                    catch
                    {
                        break;
                    }

                    try
                    {
                        HandleRequest(ctx);
                    }
                    catch (Exception ex)
                    {
                        ctx.Response.StatusCode = 500;
                        WriteText(ctx.Response, ex.Message, "text/plain");
                    }
                }
            }

            private void HandleRequest(HttpListenerContext ctx)
            {
                var path = ctx.Request.Url.AbsolutePath;
                var method = ctx.Request.HttpMethod.ToUpperInvariant();

                if (method == "GET" && path == "/v1/invoices")
                {
                    var statusFilter = ctx.Request.QueryString["status"];
                    var rows = new List<Dictionary<string, object>>();
                    if (statusFilter == "CHECKED" && UploadedDocumentIds.Contains("1001"))
                    {
                        rows.Add(new Dictionary<string, object>
                        {
                            { "id", "INV-1001" },
                            { "external_id", "1001" },
                            { "invoice_number", "RE-2026-1001" },
                            { "status", "CHECKED" },
                            { "external_status", PatchedStatuses.ContainsKey("INV-1001") ? PatchedStatuses["INV-1001"] : null },
                            { "updated_at", DateTime.UtcNow.ToString("o") }
                        });
                    }
                    WriteText(ctx.Response, _json.Serialize(new Dictionary<string, object> { { "data", rows } }), "application/json");
                    return;
                }

                if (method == "GET" && path.StartsWith("/v1/workflows/status/", StringComparison.OrdinalIgnoreCase))
                {
                    var extId = Uri.UnescapeDataString(path.Substring("/v1/workflows/status/".Length));
                    ctx.Response.StatusCode = UploadedDocumentIds.Contains(extId) ? 200 : 404;
                    WriteText(ctx.Response, "{}", "application/json");
                    return;
                }

                if (method == "GET" && path.StartsWith("/v1/projects/", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 200;
                    WriteText(ctx.Response, "{\"id\":\"PROJ-1\"}", "application/json");
                    return;
                }

                if (method == "POST" && (path == "/v1/suppliers" || path == "/v1/projects"))
                {
                    ctx.Response.StatusCode = 200;
                    WriteText(ctx.Response, "{\"ok\":true}", "application/json");
                    return;
                }

                if (method == "POST" && path == "/v1/invoices/custom")
                {
                    var docId = ctx.Request.Headers["archivdocument"] ?? "unknown";
                    UploadedDocumentIds.Add(docId);
                    ctx.Response.StatusCode = 201;
                    WriteText(ctx.Response, "{\"id\":\"INV-" + docId + "\"}", "application/json");
                    return;
                }

                if (method == "GET" && path == "/v1/invoices/INV-1001/pdf")
                {
                    var stampedPdf = Encoding.ASCII.GetBytes("%PDF-1.4 Stamped by Comstruct for 1001\n%%EOF");
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/pdf";
                    ctx.Response.OutputStream.Write(stampedPdf, 0, stampedPdf.Length);
                    ctx.Response.Close();
                    return;
                }

                if (method == "PATCH" && path == "/v1/invoices/INV-1001/external-status")
                {
                    using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    {
                        var body = sr.ReadToEnd();
                        var parsed = _json.DeserializeObject(body) as Dictionary<string, object>;
                        if (parsed != null && parsed.ContainsKey("external_status"))
                        {
                            PatchedStatuses["INV-1001"] = Convert.ToString(parsed["external_status"]);
                        }
                    }
                    ctx.Response.StatusCode = 200;
                    WriteText(ctx.Response, "{\"ok\":true}", "application/json");
                    return;
                }

                ctx.Response.StatusCode = 404;
                WriteText(ctx.Response, "{\"error\":\"not found\"}", "application/json");
            }

            private static void WriteText(HttpListenerResponse resp, string text, string contentType)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                resp.ContentType = contentType;
                resp.OutputStream.Write(bytes, 0, bytes.Length);
                resp.Close();
            }

            public void Dispose()
            {
                _running = false;
                try { _listener.Stop(); } catch { }
                try { _listener.Close(); } catch { }
            }
        }
    }
}
