using System.Collections.Generic;
using System.IO;
using System.ServiceModel;
using DmsFormular1.ScanviewWebservice;
using MetasonicDocumentUploadPoC;

namespace Comstruct.Examples.MetasonicWcf
{
    /// <summary>
    /// Example 2: Append a Comstruct-verified and stamped PDF (<c>overlay=true&amp;annotations=true</c>)
    /// as an additional attachment (<c>AddItem</c>) to an existing MetaSonic document without modifying
    /// the original supplier invoice PDF.
    /// </summary>
    public static class AppendStampedPdfExample
    {
        public static void Run(
            string endpointUrl,
            string username,
            string password,
            string database,
            string metasonicDocId,
            string stampedPdfPath,
            string syncedQualifierId = null,
            string urlQualifierId = null)
        {
            var binding = new BasicHttpBinding
            {
                MaxReceivedMessageSize = int.MaxValue,
                MaxBufferSize = int.MaxValue
            };
            var client = new ScanviewWebserviceClient(binding, new EndpointAddress(endpointUrl));

            var loginData = new LoginData
            {
                AutoLogin = true,
                NoSession = true,
                UseSSO = false,
                Username = username,
                Password = password,
                LoginDatabaseName = database
            };
            client.Login(ref loginData);

            byte[] pdfBytes = File.ReadAllBytes(stampedPdfPath);
            string fileName = Path.GetFileNameWithoutExtension(stampedPdfPath) + "_geprueft_von_comstruct.pdf";

            // Append stamped PDF item via AddItem
            MetasonicUploadHelper.AppendDocumentPdfItem(
                client,
                ref loginData,
                metasonicDocId,
                pdfBytes,
                fileName
            );

            // Optionally update qualifiers on the document
            var qualifierUpdates = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(syncedQualifierId))
            {
                qualifierUpdates[syncedQualifierId] = "Ja";
            }
            if (!string.IsNullOrEmpty(urlQualifierId))
            {
                qualifierUpdates[urlQualifierId] = "https://app.comstruct.com/invoices/" + metasonicDocId;
            }
            if (qualifierUpdates.Count > 0)
            {
                MetasonicUploadHelper.SetDocumentQualifiers(client, ref loginData, metasonicDocId, qualifierUpdates);
            }
        }
    }
}
