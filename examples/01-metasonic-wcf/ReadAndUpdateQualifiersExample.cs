using System;
using System.Collections.Generic;
using System.ServiceModel;
using DmsFormular1.ScanviewWebservice;

namespace Comstruct.Examples.MetasonicWcf
{
    /// <summary>
    /// Example 1: Connect to the MetaSonic Scanview WCF service, read all qualifiers of a document,
    /// and update specific qualifier fields via <c>UpdateDocumentFields</c>.
    /// </summary>
    public static class ReadAndUpdateQualifiersExample
    {
        public static void Run(
            string endpointUrl,
            string username,
            string password,
            string database,
            string documentId,
            string syncedQualifierId,
            string urlQualifierId)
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

            // 1. Read all qualifiers on the document
            ResponseDocument doc = client.GetDocument(ref loginData, documentId, false, false, true, false);
            Console.WriteLine("Document ID: " + doc.ID + " (DocClass: " + doc.DocClassID + ")");
            if (doc.FieldList != null)
            {
                foreach (var field in doc.FieldList)
                {
                    if (!string.IsNullOrEmpty(field.Value))
                    {
                        Console.WriteLine("  Qualifier " + field.ID + " = " + field.Value);
                    }
                }
            }

            // 2. Update qualifiers on the document
            var updates = new List<RequestField>
            {
                new RequestField { ID = syncedQualifierId, Value = "Ja" },
                new RequestField { ID = urlQualifierId, Value = "https://app.comstruct.com/invoices/" + documentId }
            };
            client.UpdateDocumentFields(ref loginData, documentId, updates.ToArray());
        }
    }
}
