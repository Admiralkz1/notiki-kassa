using System;
using System.IO;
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

        public BitmapImage LoadThumb(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var p = ThumbPath(name);
            if (!File.Exists(p)) return null; // файл мог быть удалён вручную — не падаем
            var bmp = new BitmapImage();
            bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.UriSource = new Uri(p); bmp.EndInit(); bmp.Freeze();
            return bmp;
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
