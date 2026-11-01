using System;
using System.IO;
using System.ServiceModel;
using DmsFormular1.ScanviewWebservice;
using MetasonicDocumentUploadPoC;

namespace Comstruct.Examples.MetasonicWcf
{
    /// <summary>
    /// Example 3: Create a brand-new document in MetaSonic DMS (<c>SaveDocument</c>) with qualifiers
    /// and an attached PDF file.
    /// </summary>
    public static class CreateNewDocumentExample
    {
        public static string Run(
            string endpointUrl,
            string username,
            string password,
            string database,
            string docClassId,
            string pdfFilePath,
            RequestField[] qualifiers)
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

            ResponseDocument created = MetasonicUploadHelper.SaveNewDocument(
                client,
                ref loginData,
                qualifiers ?? new RequestField[0],
                File.ReadAllBytes(pdfFilePath),
                Path.GetFileName(pdfFilePath),
                docClassId
            );

            Console.WriteLine("Created MetaSonic Document ID: " + created.ID);
            return created.ID;
        }
    }
}
