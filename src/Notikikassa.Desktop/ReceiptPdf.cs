using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace Notikikassa.Desktop
{
    internal sealed class ReceiptPdf : IFontResolver
    {
        public byte[] GetFont(string faceName)
        {
            using var stream = typeof(ReceiptPdf).Assembly.GetManifestResourceStream("DejaVuSans.ttf");
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }

        public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) => new FontResolverInfo("DejaVuSans");

        internal static IEnumerable<string> Wrap(string text, double width, Func<string,double> measure)
        {
            foreach (var line in text.Replace("\r", "").Split('\n'))
            {
                var part = "";
                var chars = StringInfo.GetTextElementEnumerator(line);
                while (chars.MoveNext())
                {
                    var next = chars.GetTextElement();
                    if (part.Length > 0 && measure(part + next) > width)
                    {
                        yield return part;
                        part = "";
                    }
                    part += next;
                }
                yield return part;
            }
        }

        internal static void Save(string path, string text, int mm)
        {
            if (GlobalFontSettings.FontResolver == null) GlobalFontSettings.FontResolver = new ReceiptPdf();
            using var document = new PdfDocument();
            var font = new XFont("DejaVu Sans", 9, XFontStyleEx.Regular, new XPdfFontOptions(PdfFontEncoding.Unicode));
            var width = XUnit.FromMillimeter(mm).Point;
            using var measure = XGraphics.CreateMeasureContext(new XSize(width, 800), XGraphicsUnit.Point, XPageDirection.Downwards);
            using var lines = Wrap(text, width - 18, s => measure.MeasureString(s, font).Width).GetEnumerator();
            var more = lines.MoveNext();
            while (more)
            {
                var block = new List<string>();
                do { block.Add(lines.Current); more = lines.MoveNext(); } while (more && block.Count < 60);
                var page = document.AddPage();
                page.Width = XUnit.FromPoint(width);
                page.Height = XUnit.FromPoint(36 + block.Count * 13);
                using var gfx = XGraphics.FromPdfPage(page);
                gfx.DrawString("КОПИЯ", font, XBrushes.Black, 9, 15);
                for (var i = 0; i < block.Count; i++)
                    if (block[i].Length > 0) gfx.DrawString(block[i], font, XBrushes.Black, 9, 30 + i * 13);
            }
            var tmp = Path.Combine(Path.GetDirectoryName(path), Path.GetRandomFileName());
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, acl))
            {
                try { document.Save(file, false); file.Flush(true); }
                catch { file.Dispose(); File.Delete(tmp); throw; }
            }
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

    }
}
