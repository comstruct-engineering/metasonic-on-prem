using System;
using System.Collections.Generic;

namespace MetasonicDocumentUploadPoC
{
    /// <summary>
    /// CLI entry point for the Comstruct ↔ MetaSonic DMS Bidirectional Sync Worker and DMS Inspection Tools.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            DmsEnvironment.LoadDotEnvIfPresent();

            var positional = new List<string>();
            if (args != null)
            {
                foreach (var a in args)
                {
                    if (string.Equals(a, "--dry-run", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "dry-run", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "dryrun", StringComparison.OrdinalIgnoreCase))
                    {
                        Environment.SetEnvironmentVariable("DMS_WORKER_DRY_RUN", "true", EnvironmentVariableTarget.Process);
                    }
                    else if (string.Equals(a, "--live", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(a, "live", StringComparison.OrdinalIgnoreCase))
                    {
                        Environment.SetEnvironmentVariable("DMS_WORKER_DRY_RUN", "false", EnvironmentVariableTarget.Process);
                    }
                    else if (string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase))
                    {
                        // brz-booking only, and only together with a single invoice ID (checked in BrzBookingWorker).
                        Environment.SetEnvironmentVariable("BRZ_BOOKING_FORCE", "true", EnvironmentVariableTarget.Process);
                    }
                    else if (string.Equals(a, "--rebuild", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(a, "rebuild", StringComparison.OrdinalIgnoreCase))
                    {
                        // Handled by run.bat; ignore if passed through %*
                    }
                    else
                    {
                        positional.Add(a);
                    }
                }
            }

            var mode = positional.Count > 0 ? (positional[0] ?? string.Empty).Trim().ToLowerInvariant() : "worker";

            if (mode == "--help" || mode == "-h" || mode == "help")
            {
                ShowHelp();
                return 0;
            }

            if (mode == "test" || mode == "self-test" || mode == "--test")
            {
                return SelfTestRunner.RunAll();
            }

            if (mode == "worker" || mode == "dms-worker" || mode == "sync" || string.IsNullOrEmpty(mode))
            {
                return DmsUploadWorker.Run();
            }

            if (mode == "inbound" || mode == "dms-inbound")
            {
                return DmsUploadWorker.RunInboundOnly();
            }

            if (mode == "outbound" || mode == "dms-outbound")
            {
                return DmsUploadWorker.RunOutboundOnly();
            }

            if (mode == "resync" || mode == "reset" || mode == "dms-resync")
            {
                var targetId = positional.Count > 1 ? positional[1] : null;
                return DmsUploadWorker.RunResync(targetId);
            }

            if (mode == "brz-booking" || mode == "booking" || mode == "brz-buchung")
            {
                var invoiceId = positional.Count > 1 ? positional[1] : null;
                return BrzBookingWorker.Run(invoiceId);
            }

            if (mode == "dms-find-invoices" || mode == "find-invoices" || mode == "dms-collections")
            {
                return MetasonicInspectHelper.FindInvoiceCollections();
            }

            if (mode == "dms-login" || mode == "dms-test" || mode == "login-test")
            {
                return MetasonicInspectHelper.DiagnoseLogin();
            }

            if (mode == "dms-classes" || mode == "docclasses" || mode == "inspect-classes")
            {
                var dcId = positional.Count > 1 ? positional[1] : null;
                return MetasonicInspectHelper.InspectDocClasses(dcId);
            }

            if (mode == "dms-inspect" || mode == "inspect-doc" || mode == "accounting")
            {
                var docId = positional.Count > 1 ? positional[1] : null;
                return MetasonicInspectHelper.InspectDocumentAndAccounting(docId);
            }

            if (mode == "dms-list" || mode == "dms-elements")
            {
                var dcId = positional.Count > 1 ? positional[1] : DmsEnvironment.MetasonicProjectsDocClassId();
                var csvOut = positional.Count > 2 ? positional[2] : null;
                return MetasonicInspectHelper.ListDocClassElements(dcId, csvOut, syncToComstruct: false);
            }

            if (mode == "dms-sync-projects" || mode == "dms-sync-kst")
            {
                var dcId = positional.Count > 1 ? positional[1] : DmsEnvironment.MetasonicProjectsDocClassId();
                return MetasonicInspectHelper.ListDocClassElements(dcId, null, syncToComstruct: true);
            }

            Console.WriteLine("Unknown command: " + mode);
            ShowHelp();
            return 1;
        }

        private static void ShowHelp()
        {
            Console.WriteLine(@"
Comstruct <-> MetaSonic DMS Sync Worker & Inspector

USAGE:
  run.bat [command] [--dry-run | --live]

SYNC COMMANDS:
  worker                       Run bidirectional sync (Phase 1: MetaSonic -> Comstruct, Phase 2: Comstruct -> MetaSonic)
  inbound                      Run Phase 1 only (import new/updated invoices from MetaSonic into Comstruct)
  outbound                     Run Phase 2 only (append stamped PDFs for checked Comstruct invoices to MetaSonic)
  brz-booking [invoiceId]      Initial BRZ booking: create a MetaSonic 'Buchungen sonstige' document with header +
                               account data (Kontierung) + stamped PDF for checked invoices (writes to MetaSonic only)
  resync [docId]               Reset state and re-sync a specific MetaSonic DocID (or all checked invoices) with 1st-item ordering

INSPECTION & DISCOVERY COMMANDS:
  find-invoices                Find the MetaSonic invoice DocClass ID and list all available qualifier fields
  dms-login                    Test MetaSonic connection and diagnose login configurations
  dms-classes [docClassId]     Inspect MetaSonic document classes and qualifier definitions
  dms-inspect [docId]          Inspect a single MetaSonic document (fields, files, and accounting table)
  dms-list <docClassId> [csv]  List all elements in a MetaSonic document class
  dms-sync-projects [classId]  Sync all cost centers from a MetaSonic document class to Comstruct
");
        }
    }
}
