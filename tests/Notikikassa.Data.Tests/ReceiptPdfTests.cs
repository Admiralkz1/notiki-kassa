using System.IO;
using System.Linq;
using System.Text;
using Notikikassa.Desktop;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class ReceiptPdfTests
    {
        [Theory]
        [InlineData(58)]
        [InlineData(80)]
        public void Export_without_printer_embeds_font_wraps_and_replaces_atomically(int width)
        {
            using var temp = new TempDb();
            var path = Path.Combine(temp.Dir, "чек.pdf");
            File.WriteAllText(path, "old");
            var text = string.Join("\n", Enumerable.Repeat("Переходник " + new string('Я', 100), 70)) + "\nИтого 1 234,56 ₸";
            ReceiptPdf.Save(path, text, width);
            var bytes = Encoding.ASCII.GetString(File.ReadAllBytes(path));
            Assert.StartsWith("%PDF-", bytes);
            Assert.Contains("/FontFile2", bytes);
            Assert.Contains("/ToUnicode", bytes);
            using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            Assert.True(doc.PageCount > 1);
            Assert.InRange(doc.Pages[0].Width.Millimeter, width - 0.1, width + 0.1);
            Assert.Single(Directory.GetFiles(temp.Dir));
        }
    }
}
