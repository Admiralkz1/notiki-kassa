using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;
using Notikikassa.Core.Domain;
using Notikikassa.Data;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace Notikikassa.Desktop
{
    internal sealed class ReceiptOutput : IFontResolver
    {
        public byte[] GetFont(string faceName)
        {
            using var stream = typeof(ReceiptOutput).Assembly.GetManifestResourceStream("DejaVuSans.ttf");
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }

        public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) => new FontResolverInfo("DejaVuSans");

        private static Guid Installation(AppServices ctx)
        {
            if (new ReceiptDevice(ctx.Meta).MatchesDevice())
                return Guid.Parse(ctx.Meta.Get("receipt_device_v1").Split(':')[0]);
            // Идентификатор аудита копий не даёт права на оригинал.
            var file = Path.Combine(ctx.Paths.Root, "receipt-copies.uid");
            if (!File.Exists(file))
            {
                using var writer = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write));
                writer.Write(Guid.NewGuid().ToString("D"));
            }
            return Guid.Parse(File.ReadAllText(file));
        }

        public static void ShowSale(AppServices ctx, User user, long saleId)
        {
            var doc = ctx.Receipts.Documents(user, saleId)[0];
            var window = new Window { Title = "Чек продажи", Width = 460, Height = 580, Owner = Application.Current.MainWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var panel = new DockPanel { Margin = new Thickness(16) };
            var controls = new WrapPanel();
            DockPanel.SetDock(controls, Dock.Bottom);
            panel.Children.Add(controls);
            panel.Children.Add(new ScrollViewer { Content = new TextBlock { Text = doc.Text, TextWrapping = TextWrapping.Wrap } });
            foreach (var width in new[] { 58, 80 })
            {
                void Add(string title, bool pdf, bool original)
                {
                    var button = new Button { Content = title + " · " + width + " мм", Margin = new Thickness(3) };
                    button.Click += (sender, args) =>
                    {
                        Run(ctx, user, doc, width, pdf, original);
                        if (original) window.Close();
                    };
                    controls.Children.Add(button);
                }
                Add("PDF", true, false);
                Add("Копия", false, false);
                if (doc.CanIssue) Add("Оригинал", false, true);
            }
            window.Content = panel;
            window.ShowDialog();
        }

        public static void Run(AppServices ctx, User actor, ReceiptPreview.Document doc, int mm, bool pdf, bool original = false)
        {
            try
            {
                Action<string> send;
                if (pdf)
                {
                    var save = new SaveFileDialog { Filter = "PDF (*.pdf)|*.pdf", DefaultExt = ".pdf", FileName = doc.Uid + "-copy.pdf" };
                    if (save.ShowDialog() != true) return;
                    send = text => Save(save.FileName, text, mm);
                }
                else
                {
                    var dialog = new PrintDialog();
                    if (dialog.ShowDialog() != true) return;
                    send = text => Print(dialog, text, mm, original);
                }
                if (original) ctx.Receipts.OutputOriginal(actor, doc.Uid, Guid.NewGuid(), Installation(ctx), mm, send);
                else ctx.Receipts.OutputCopy(actor, doc.Uid, Guid.NewGuid(), Installation(ctx), mm, pdf, send);
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                MessageBox.Show("Не удалось подтвердить выдачу копии. Проверьте файл или очередь принтера и журнал кассы.", "Чек");
            }
        }

        private static IEnumerable<string> Wrap(string text, double width, Func<string,double> measure)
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

        private static void Save(string path, string text, int mm)
        {
            if (GlobalFontSettings.FontResolver == null) GlobalFontSettings.FontResolver = new ReceiptOutput();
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

        private static void Print(PrintDialog dialog, string text, int mm, bool original)
        {
            var area = dialog.PrintQueue.GetPrintCapabilities(dialog.PrintTicket).PageImageableArea;
            var width = Math.Min(mm * 96 / 25.4, area.ExtentWidth);
            if (width < 120 || area.ExtentHeight < 80) throw new InvalidOperationException();
            var document = new FixedDocument();
            var font = new Typeface("Segoe UI");
            var lines = Wrap(text, width - 16, s => new FormattedText(s, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, font, 12, Brushes.Black, 1).WidthIncludingTrailingWhitespace);
            var capacity = (int)((area.ExtentHeight - 32) / 18);
            using var iterator = lines.GetEnumerator();
            var more = iterator.MoveNext();
            while (more)
            {
                var page = new FixedPage { Width = dialog.PrintableAreaWidth, Height = dialog.PrintableAreaHeight };
                var panel = new StackPanel();
                FixedPage.SetLeft(panel, area.OriginWidth + 8);
                FixedPage.SetTop(panel, area.OriginHeight + 6);
                panel.Children.Add(new TextBlock { Text = original ? "ОРИГИНАЛ" : "КОПИЯ", FontSize = 12, Height = 20 });
                for (var i = 0; more && i < capacity; i++)
                {
                    panel.Children.Add(new TextBlock { Text = iterator.Current, FontFamily = font.FontFamily, FontSize = 12, Height = 18 });
                    more = iterator.MoveNext();
                }
                page.Children.Add(panel);
                var content = new PageContent();
                ((IAddChild)content).AddChild(page);
                document.Pages.Add(content);
            }
            dialog.PrintDocument(document.DocumentPaginator, original ? "Notiki — оригинал" : "Notiki — копия");
        }
    }
}
