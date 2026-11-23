namespace Notikikassa.Core.Services
{
    public enum ImageFormat { Unknown, Jpeg, Png }

    /// <summary>Определяет фактический формат по сигнатуре, а не по расширению.</summary>
    public static class ImageValidator
    {
        public const long DefaultMaxBytes = 10L * 1024 * 1024;

        public static ImageFormat Detect(byte[] head)
        {
            if (head == null) return ImageFormat.Unknown;
            if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return ImageFormat.Jpeg;
            if (head.Length >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47
                && head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A) return ImageFormat.Png;
            return ImageFormat.Unknown;
        }

        public static string Validate(byte[] head, long length, long maxBytes = DefaultMaxBytes)
        {
            if (length <= 0) return "Файл пуст.";
            if (length > maxBytes) return $"Файл больше {maxBytes / 1024 / 1024} МБ.";
            if (Detect(head) == ImageFormat.Unknown) return "Поддерживаются только JPG и PNG.";
            return null;
        }

        public static string Extension(ImageFormat f) => f == ImageFormat.Png ? ".png" : ".jpg";
    }
}
