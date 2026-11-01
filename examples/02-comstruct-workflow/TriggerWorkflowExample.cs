using System;
using System.Collections.Generic;
using System.IO;
using MetasonicDocumentUploadPoC;

namespace Comstruct.Examples.ComstructWorkflow
{
    /// <summary>
    /// Example: Ensure supplier (keyed by <c>creditor_number</c>) and project (<c>project_number</c>)
    /// exist in Comstruct, then submit the invoice to Comstruct (<c>POST /v1/invoices/custom</c>
    /// with fallback to <c>POST /v1/workflows/trigger</c>) with the MetaSonic Document ID as <c>external_id</c>.
    /// </summary>
    public static class TriggerWorkflowExample
    {
        public static void Run(
            string metasonicDocumentId,
            string pdfFilePath,
            string creditorNumber,
            string creditorName,
            string projectNumber,
            string projectTitle,
            string invoiceNumber,
            string invoiceDateIso,
            double netAmount,
            double grossAmount,
            string tenant = "default")
        {
            using (var comstruct = new ComstructApiClient())
            {
                // 1. Ensure Supplier exists in Comstruct (external_id = creditorNumber)
                var supplier = new Dictionary<string, object>();
                supplier["external_id"] = creditorNumber;
                supplier["title"] = creditorName;
                supplier["country_code"] = "DE";
                supplier["is_active"] = true;
                comstruct.UpsertSuppliers(new List<Dictionary<string, object>> { supplier });

                // 2. Ensure Project exists in Comstruct (external_id = projectNumber)
                if (!comstruct.ProjectExists(projectNumber, projectNumber))
                {
                    var project = new Dictionary<string, object>();
                    project["external_id"] = projectNumber;
                    project["project_number"] = projectNumber;
                    project["title"] = projectTitle;
                    project["active"] = true;
                    comstruct.UpsertProject(project);
                }

                // 3. Submit invoice to Comstruct
                byte[] pdfBytes = File.ReadAllBytes(pdfFilePath);
                string response = comstruct.TriggerInvoiceWorkflow(
                    documentId: metasonicDocumentId,
                    fileBytes: pdfBytes,
                    creditorNumber: creditorNumber,
                    creditorName: creditorName,
                    projectNumber: projectNumber,
                    invoiceNumber: invoiceNumber,
                    invoiceDateIso: invoiceDateIso,
                    dueDateIso: null,
                    receiptDateIso: DateTime.UtcNow.ToString("yyyy-MM-dd"),
                    netAmount: netAmount,
                    totalAmount: grossAmount,
                    totalTaxAmount: Math.Max(0.0, grossAmount - netAmount),
                    tenant: tenant
                );

                Console.WriteLine("Invoice submitted: " + response);
            }
        }
    }
}
