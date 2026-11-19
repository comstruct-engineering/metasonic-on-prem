using System;
using System.IO;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text;
using DmsFormular1.ScanviewWebservice;

namespace MetasonicDocumentUploadPoC
{
    /// <summary>Helper methods for creating/updating MetaSonic documents and appending file attachments via WCF.</summary>
    internal static class MetasonicUploadHelper
    {
        /// <summary>
        /// Ensures <paramref name="fileBytes"/> is a valid PDF document (`%PDF-1.4`).
        /// MetaSonic Scanview frequently archives scanned invoices as multi-page CCITT Group 4 TIFF (`II*\0` or `MM\0*`),
        /// JPEG, or PNG even when the filename ends in `.pdf`. If non-PDF image bytes are detected, this converts
        /// all frames/pages into a standard PDF so Comstruct and PDF viewers can open the file without errors.
        /// </summary>
        public static byte[] EnsurePdfBytes(byte[] fileBytes)
        {
            if (fileBytes == null || fileBytes.Length < 4)
            {
                return fileBytes;
            }

            // Already a valid PDF (%PDF)
            if (fileBytes[0] == 0x25 && fileBytes[1] == 0x50 && fileBytes[2] == 0x44 && fileBytes[3] == 0x46)
            {
                return fileBytes;
            }

            try
            {
                using (var msIn = new MemoryStream(fileBytes))
                using (var img = Image.FromStream(msIn))
                {
                    int frameCount = 1;
                    FrameDimension dim = null;
                    try
                    {
                        if (img.FrameDimensionsList != null && img.FrameDimensionsList.Length > 0)
                        {
                            dim = new FrameDimension(img.FrameDimensionsList[0]);
                            frameCount = Math.Max(1, img.GetFrameCount(dim));
                        }
                    }
                    catch
                    {
                        frameCount = 1;
                    }

                    var pageJpegs = new List<byte[]>();
                    var pageWidthsPt = new List<double>();
                    var pageHeightsPt = new List<double>();

                    for (int i = 0; i < frameCount; i++)
                    {
                        if (dim != null && frameCount > 1)
                        {
                            img.SelectActiveFrame(dim, i);
                        }

                        int wPx = Math.Max(1, img.Width);
                        int hPx = Math.Max(1, img.Height);
                        float dpiX = img.HorizontalResolution > 10f ? img.HorizontalResolution : 200f;
                        float dpiY = img.VerticalResolution > 10f ? img.VerticalResolution : 200f;

                        double widthPt = (wPx / dpiX) * 72.0;
                        double heightPt = (hPx / dpiY) * 72.0;
                        if (widthPt < 72.0 || widthPt > 2000.0 || heightPt < 72.0 || heightPt > 2500.0)
                        {
                            widthPt = 595.28; // A4 width
                            heightPt = 595.28 * hPx / wPx;
                        }

                        // Render 1-bit / indexed TIFF frames onto a 24bpp white canvas before JPEG encoding
                        using (var bmp = new Bitmap(wPx, hPx, PixelFormat.Format24bppRgb))
                        {
                            using (var g = Graphics.FromImage(bmp))
                            {
                                g.Clear(Color.White);
                                g.DrawImage(img, new Rectangle(0, 0, wPx, hPx));
                            }

                            using (var jpegStream = new MemoryStream())
                            {
                                var jpegEncoder = GetJpegEncoder();
                                if (jpegEncoder != null)
                                {
                                    var encParams = new EncoderParameters(1);
                                    encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
                                    bmp.Save(jpegStream, jpegEncoder, encParams);
                                }
                                else
                                {
                                    bmp.Save(jpegStream, ImageFormat.Jpeg);
                                }

                                pageJpegs.Add(jpegStream.ToArray());
                                pageWidthsPt.Add(widthPt);
                                pageHeightsPt.Add(heightPt);
                            }
                        }
                    }

                    if (pageJpegs.Count > 0)
                    {
                        return BuildPdfFromJpegPages(pageJpegs, pageWidthsPt, pageHeightsPt, img.Width, img.Height);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("    Warning: could not convert image to PDF (" + ex.Message + "), sending raw bytes.");
            }

            return fileBytes;
        }

        private static ImageCodecInfo GetJpegEncoder()
        {
            foreach (var codec in ImageCodecInfo.GetImageEncoders())
            {
                if (codec.FormatID == ImageFormat.Jpeg.Guid)
                {
                    return codec;
                }
            }
            return null;
        }

        private static byte[] BuildPdfFromJpegPages(
            List<byte[]> pageJpegs,
            List<double> widthsPt,
            List<double> heightsPt,
            int defaultPixelW,
            int defaultPixelH)
        {
            using (var pdf = new MemoryStream())
            {
                int pageCount = pageJpegs.Count;
                // Object numbering:
                // 1: Catalog
                // 2: Pages
                // For each page i (0..pageCount-1):
                //   3 + i*3     : Page object
                //   3 + i*3 + 1 : Content stream object
                //   3 + i*3 + 2 : Image XObject
                int totalObjects = 2 + pageCount * 3;
                var offsets = new long[totalObjects + 1];

                WriteAscii(pdf, "%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

                // 1: Catalog
                offsets[1] = pdf.Position;
                WriteAscii(pdf, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

                // 2: Pages
                offsets[2] = pdf.Position;
                var kids = new StringBuilder();
                for (int i = 0; i < pageCount; i++)
                {
                    if (i > 0) kids.Append(' ');
                    kids.Append(3 + i * 3).Append(" 0 R");
                }
                WriteAscii(pdf, "2 0 obj\n<< /Type /Pages /Kids [ " + kids + " ] /Count " + pageCount + " >>\nendobj\n");

                for (int i = 0; i < pageCount; i++)
                {
                    int pageObj = 3 + i * 3;
                    int contentObj = pageObj + 1;
                    int imgObj = pageObj + 2;

                    double wPt = widthsPt[i];
                    double hPt = heightsPt[i];
                    string wStr = wPt.ToString("0.##", CultureInfo.InvariantCulture);
                    string hStr = hPt.ToString("0.##", CultureInfo.InvariantCulture);

                    byte[] jpeg = pageJpegs[i];
                    int pxW = defaultPixelW;
                    int pxH = defaultPixelH;
                    TryGetJpegDimensions(jpeg, ref pxW, ref pxH);

                    string contentStr = "q\n" + wStr + " 0 0 " + hStr + " 0 0 cm\n/Im0 Do\nQ\n";
                    byte[] contentBytes = Encoding.ASCII.GetBytes(contentStr);

                    // Page object
                    offsets[pageObj] = pdf.Position;
                    WriteAscii(
                        pdf,
                        pageObj + " 0 obj\n" +
                        "<< /Type /Page /Parent 2 0 R /MediaBox [ 0 0 " + wStr + " " + hStr + " ] " +
                        "/Resources << /XObject << /Im0 " + imgObj + " 0 R >> >> " +
                        "/Contents " + contentObj + " 0 R >>\n" +
                        "endobj\n");

                    // Content stream object
                    offsets[contentObj] = pdf.Position;
                    WriteAscii(pdf, contentObj + " 0 obj\n<< /Length " + contentBytes.Length + " >>\nstream\n");
                    pdf.Write(contentBytes, 0, contentBytes.Length);
                    WriteAscii(pdf, "\nendstream\nendobj\n");

                    // Image XObject
                    offsets[imgObj] = pdf.Position;
                    WriteAscii(
                        pdf,
                        imgObj + " 0 obj\n" +
                        "<< /Type /XObject /Subtype /Image /Width " + pxW + " /Height " + pxH +
                        " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + jpeg.Length + " >>\n" +
                        "stream\n");
                    pdf.Write(jpeg, 0, jpeg.Length);
                    WriteAscii(pdf, "\nendstream\nendobj\n");
                }

                long xrefPos = pdf.Position;
                WriteAscii(pdf, "xref\n0 " + (totalObjects + 1) + "\n");
                WriteAscii(pdf, "0000000000 65535 f \n");
                for (int objId = 1; objId <= totalObjects; objId++)
                {
                    WriteAscii(pdf, offsets[objId].ToString("0000000000", CultureInfo.InvariantCulture) + " 00000 n \n");
                }

                WriteAscii(
                    pdf,
                    "trailer\n<< /Size " + (totalObjects + 1) + " /Root 1 0 R >>\n" +
                    "startxref\n" + xrefPos + "\n%%EOF\n");

                return pdf.ToArray();
            }
        }

        private static void WriteAscii(Stream s, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            s.Write(bytes, 0, bytes.Length);
        }

        private static void TryGetJpegDimensions(byte[] jpeg, ref int width, ref int height)
        {
            if (jpeg == null || jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return;
            int idx = 2;
            while (idx + 8 < jpeg.Length)
            {
                if (jpeg[idx] != 0xFF)
                {
                    idx++;
                    continue;
                }
                byte marker = jpeg[idx + 1];
                if (marker == 0xFF)
                {
                    idx++;
                    continue;
                }
                if (marker == 0xD8 || marker == 0xD9)
                {
                    idx += 2;
                    continue;
                }
                int len = (jpeg[idx + 2] << 8) | jpeg[idx + 3];
                if (len < 2) break;
                if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2)
                {
                    height = (jpeg[idx + 5] << 8) | jpeg[idx + 6];
                    width = (jpeg[idx + 7] << 8) | jpeg[idx + 8];
                    return;
                }
                idx += 2 + len;
            }
        }

        public static int GetItemTypeNumber(string fileName)
        {
            var extRaw = Path.GetExtension(fileName);
            var extension = extRaw != null ? extRaw.ToLowerInvariant() : string.Empty;
            if (extension == ".pdf") return 54;
            if (extension == ".tif" || extension == ".tiff") return 1;
            if (extension == ".jpg" || extension == ".jpeg") return 8;
            if (extension == ".png") return 14;
            if (extension == ".doc") return 50;
            if (extension == ".docx") return 66;
            if (extension == ".xls") return 100;
            if (extension == ".xlsx") return 102;
            if (extension == ".ppt") return 150;
            if (extension == ".pptx") return 151;
            if (extension == ".txt") return 2;
            if (extension == ".rtf") return 59;
            if (extension == ".html" || extension == ".htm") return 57;
            if (extension == ".zip") return 200;
            if (extension == ".xml") return 700;
            if (extension == ".eml") return 800;
            return 54;
        }

        public static string DetectFileExtension(byte[] data)
        {
            if (data == null || data.Length < 4) return ".pdf";

            if (data[0] == 0x25 && data[1] == 0x50 && data[2] == 0x44 && data[3] == 0x46)
                return ".pdf";

            if (data[0] == 0x49 && data[1] == 0x49 && data[2] == 0x2A && data[3] == 0x00)
                return ".tif";

            if (data[0] == 0x4D && data[1] == 0x4D && data[2] == 0x00 && data[3] == 0x2A)
                return ".tif";

            if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
                return ".jpg";

            if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
                return ".png";

            return ".pdf";
        }

        private static string GetInvoiceString(Dictionary<string, object> inv, string key)
        {
            if (inv != null && inv.ContainsKey(key) && inv[key] != null)
            {
                var s = Convert.ToString(inv[key]);
                return s != null ? s.Trim() : null;
            }

            return null;
        }

        public static RequestField[] BuildFieldsFromInvoiceJson(
            Dictionary<string, object> inv,
            string metasonicCorrelationValue,
            string correlationQualifierIdOrNull)
        {
            var fields = new List<RequestField>();
            var qualCreditor = DmsEnvironment.QualifierCreditorName();
            var supplier = GetInvoiceString(inv, "supplier_name");
            if (!string.IsNullOrEmpty(qualCreditor) && !string.IsNullOrEmpty(supplier))
            {
                fields.Add(new RequestField { ID = qualCreditor, Value = supplier });
            }

            var qualInvoiceNo = DmsEnvironment.QualifierInvoiceNumber();
            var beleg = GetInvoiceString(inv, "invoice_number");
            if (string.IsNullOrEmpty(beleg)) beleg = GetInvoiceString(inv, "external_id");
            if (string.IsNullOrEmpty(beleg)) beleg = GetInvoiceString(inv, "id");
            if (!string.IsNullOrEmpty(qualInvoiceNo) && !string.IsNullOrEmpty(beleg))
            {
                fields.Add(new RequestField { ID = qualInvoiceNo, Value = beleg });
            }

            var qualNet = DmsEnvironment.QualifierNetAmount();
            if (!string.IsNullOrEmpty(qualNet))
            {
                if (inv != null && inv.ContainsKey("net_amount") && inv["net_amount"] != null)
                {
                    fields.Add(new RequestField { ID = qualNet, Value = Convert.ToString(inv["net_amount"]) });
                }
                else if (inv != null && inv.ContainsKey("total_amount") && inv["total_amount"] != null)
                {
                    fields.Add(new RequestField { ID = qualNet, Value = Convert.ToString(inv["total_amount"]) });
                }
            }

            if (!string.IsNullOrWhiteSpace(correlationQualifierIdOrNull))
            {
                fields.Add(
                    new RequestField
                    {
                        ID = correlationQualifierIdOrNull.Trim(),
                        Value = metasonicCorrelationValue
                    });
            }

            return fields.ToArray();
        }

        public static RequestField[] BuildCorrelationOnlyFields(
            string metasonicCorrelationValue,
            string correlationQualifierIdOrNull)
        {
            if (string.IsNullOrWhiteSpace(correlationQualifierIdOrNull))
            {
                return new RequestField[0];
            }

            return new[]
            {
                new RequestField
                {
                    ID = correlationQualifierIdOrNull.Trim(),
                    Value = metasonicCorrelationValue ?? string.Empty
                }
            };
        }

        public static ResponseDocument SaveNewDocument(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            RequestField[] fieldList,
            byte[] fileData,
            string fileName,
            string docClassId)
        {
            var item = new RequestItem
            {
                ItemData = fileData,
                ItemName = Path.GetFileNameWithoutExtension(fileName),
                OriginalFileName = fileName,
                ItemTypeNumber = GetItemTypeNumber(fileName)
            };

            var document = new RequestDocument
            {
                ID = null,
                DocClassID = docClassId,
                MainUserFolderID = null,
                FieldList = fieldList,
                ItemList = new[] { item }
            };

            return client.SaveDocument(ref loginData, document);
        }

        public static void SetDocumentQualifiers(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string docId,
            Dictionary<string, string> updates)
        {
            var existing = client.GetDocument(ref loginData, docId, false, false, false, false);

            var fieldMap = new Dictionary<string, string>();
            if (existing != null && existing.FieldList != null)
            {
                foreach (var f in existing.FieldList)
                {
                    if (!string.IsNullOrEmpty(f.ID))
                    {
                        fieldMap[f.ID] = f.Value ?? string.Empty;
                    }
                }
            }

            foreach (var kv in updates)
            {
                fieldMap[kv.Key] = kv.Value;
            }

            var fields = new List<RequestField>();
            foreach (var kv in fieldMap)
            {
                fields.Add(new RequestField { ID = kv.Key, Value = kv.Value });
            }

            var document = new RequestDocument
            {
                ID = docId,
                DocClassID = existing != null ? existing.DocClassID : null,
                MainUserFolderID = null,
                FieldList = fields.ToArray(),
                ItemList = null
            };

            client.SaveDocument(ref loginData, document);
        }

        private sealed class CachedExistingItem
        {
            public string OldItemId;
            public RequestItem Request;
            public ResponseNote[] Notes;
            public bool IsPreviousComstructStamp;
        }

        public static ResponseItem AppendDocumentPdfItem(
            ScanviewWebserviceClient client,
            ref LoginData loginData,
            string docId,
            byte[] fileData,
            string fileName,
            bool placeFirst = true)
        {
            var newItem = new RequestItem
            {
                ItemData = fileData,
                ItemName = Path.GetFileNameWithoutExtension(fileName),
                OriginalFileName = fileName,
                ItemTypeNumber = GetItemTypeNumber(fileName)
            };

            if (!placeFirst)
            {
                return client.AddItem(ref loginData, docId, newItem);
            }

            // Load existing items and their binary content before modifying the document
            // so we can place the new stamped PDF first and re-append the original item(s) after it.
            var cachedExisting = new List<CachedExistingItem>();
            bool canReorder = true;

            try
            {
                var existingItems = client.GetItemList(ref loginData, docId, loadItemData: false, mergeBackgroundImage: false)
                    ?? new ResponseItem[0];

                if (existingItems.Length == 0)
                {
                    return client.AddItem(ref loginData, docId, newItem);
                }

                foreach (var ex in existingItems)
                {
                    if (ex == null || string.IsNullOrWhiteSpace(ex.ID)) continue;

                    var origFileName = !string.IsNullOrWhiteSpace(ex.OriginalFileName)
                        ? ex.OriginalFileName.Trim()
                        : BuildFallbackFileName(ex);
                    var isPrevStamp = origFileName.IndexOf("geprueft_von_comstruct", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      ((ex.ItemName ?? string.Empty).IndexOf("geprueft_von_comstruct", StringComparison.OrdinalIgnoreCase) >= 0);

                    if (isPrevStamp)
                    {
                        cachedExisting.Add(new CachedExistingItem
                        {
                            OldItemId = ex.ID,
                            IsPreviousComstructStamp = true
                        });
                        continue;
                    }

                    var bytes = client.GetItemData(ref loginData, ex.ID, mergeBackgroundImage: false);
                    if (bytes == null || bytes.Length == 0)
                    {
                        Console.WriteLine("    Note: Could not read bytes of existing item " + ex.ID + "; appending stamped PDF at the end.");
                        canReorder = false;
                        break;
                    }

                    ResponseNote[] notes = null;
                    try
                    {
                        notes = client.GetItemNotes(ref loginData, ex.ID);
                    }
                    catch
                    {
                        // Item notes are optional
                    }

                    var itemName = !string.IsNullOrWhiteSpace(ex.ItemName)
                        ? ex.ItemName
                        : Path.GetFileNameWithoutExtension(origFileName);

                    cachedExisting.Add(new CachedExistingItem
                    {
                        OldItemId = ex.ID,
                        IsPreviousComstructStamp = false,
                        Notes = notes,
                        Request = new RequestItem
                        {
                            ItemData = bytes,
                            ItemName = itemName,
                            OriginalFileName = origFileName,
                            ItemTypeNumber = GetItemTypeNumber(origFileName)
                        }
                    });
                }
            }
            catch (Exception prepEx)
            {
                Console.WriteLine("    Note: Could not prepare item reordering (" + prepEx.Message + "); appending stamped PDF at the end.");
                canReorder = false;
            }

            // 1. Add the new stamped PDF item first (ensures the document always has at least one item)
            var addedStamped = client.AddItem(ref loginData, docId, newItem);

            if (!canReorder || cachedExisting.Count == 0)
            {
                return addedStamped;
            }

            // 2. Remove each old item and re-append the non-stamp originals after the new stamped PDF
            foreach (var cached in cachedExisting)
            {
                try
                {
                    bool deleted = client.DeleteItem(ref loginData, cached.OldItemId);
                    if (!deleted)
                    {
                        Console.WriteLine("    Note: DeleteItem returned false for item " + cached.OldItemId + "; keeping remaining item order as-is.");
                        break;
                    }
                }
                catch (Exception delEx)
                {
                    Console.WriteLine("    Note: Could not delete old item " + cached.OldItemId + " for reordering (" + delEx.Message + "); keeping remaining item order as-is.");
                    break;
                }

                if (cached.IsPreviousComstructStamp || cached.Request == null)
                {
                    continue;
                }

                var reAdded = client.AddItem(ref loginData, docId, cached.Request);
                if (reAdded != null && !string.IsNullOrEmpty(reAdded.ID) && cached.Notes != null && cached.Notes.Length > 0)
                {
                    foreach (var n in cached.Notes)
                    {
                        if (n == null || string.IsNullOrWhiteSpace(n.NoteText)) continue;
                        try
                        {
                            client.SaveItemNote(ref loginData, reAdded.ID, new RequestNote { Name = n.Name, NoteText = n.NoteText });
                        }
                        catch
                        {
                            // best-effort note restore
                        }
                    }
                }
            }

            return addedStamped;
        }

        private static string BuildFallbackFileName(ResponseItem item)
        {
            var baseName = !string.IsNullOrWhiteSpace(item.ItemName) ? item.ItemName.Trim() : ("item_" + item.ID);
            var ext = !string.IsNullOrWhiteSpace(item.FileExtension) ? item.FileExtension.Trim() : ".pdf";
            if (!ext.StartsWith(".", StringComparison.Ordinal))
            {
                ext = "." + ext;
            }
            if (baseName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return baseName;
            }
            return baseName + ext;
        }
    }
}
