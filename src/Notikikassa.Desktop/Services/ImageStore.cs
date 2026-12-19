using System;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.Services
{
    /// <summary>Копирует фото в ProgramData под уникальным именем и делает миниатюру. В БД хранится только имя файла.</summary>
    public class ImageStore
    {
        private readonly string _dir;
        public long MaxBytes { get; set; } = ImageValidator.DefaultMaxBytes;
        public ImageStore(string dir) { _dir = dir; Directory.CreateDirectory(dir); }

        public string Import(string sourceFile)
        {
            var info = new FileInfo(sourceFile);
            var head = new byte[8];
            using (var fs = File.OpenRead(sourceFile)) fs.Read(head, 0, head.Length);
            var err = ImageValidator.Validate(head, info.Length, MaxBytes);
            if (err != null) throw new ValidationException(err);

            var name = Guid.NewGuid().ToString("N") + ImageValidator.Extension(ImageValidator.Detect(head));
            File.Copy(sourceFile, Path.Combine(_dir, name));
            SaveThumb(Path.Combine(_dir, name), ThumbPath(name));
            return name;
        }

        public string ThumbPath(string name) => Path.Combine(_dir, "thumb_" + Path.GetFileNameWithoutExtension(name) + ".png");

        // Image names are immutable; keep at most 64 small frozen bitmaps on x86.
        private readonly Dictionary<string, BitmapImage> _thumbs = new Dictionary<string, BitmapImage>();
        private readonly Queue<string> _order = new Queue<string>();
        private readonly SemaphoreSlim _decoder = new SemaphoreSlim(1, 1);

        public async Task<BitmapImage> ThumbnailAsync(string name, CancellationToken token)
        {
            if (string.IsNullOrEmpty(name)) return null;
            await _decoder.WaitAsync(token);
            try
            {
                if (_thumbs.TryGetValue(name, out var cached)) return cached;
                var image = await Task.Run(() => LoadThumb(name), token);
                if (image != null && image.PixelHeight <= 320)
                {
                    if (_order.Count >= 64) _thumbs.Remove(_order.Dequeue());
                    _thumbs.Add(name, image);
                    _order.Enqueue(name);
                }
                return image;
            }
            finally { _decoder.Release(); }
        }

        public BitmapImage LoadThumb(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var p = ThumbPath(name);
            if (!File.Exists(p))
            {
                if (!name.StartsWith("crm-", StringComparison.Ordinal)) return null;
                p = Path.Combine(_dir, Path.GetFileName(name));
                if (!File.Exists(p)) return null;
            }
            var bmp = new BitmapImage();
            try
            {
                bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.DecodePixelWidth = 160;
                bmp.UriSource = new Uri(p); bmp.EndInit(); bmp.Freeze();
                return bmp;
            }
            catch (Exception ex) when (ex is IOException || ex is NotSupportedException || ex is System.IO.FileFormatException)
            {
                return null;
            }
        }

        private static void SaveThumb(string src, string dst)
        {
            var bmp = new BitmapImage();
            bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.DecodePixelWidth = 160; bmp.UriSource = new Uri(src); bmp.EndInit(); bmp.Freeze();
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(dst)) enc.Save(fs);
        }
    }
}
