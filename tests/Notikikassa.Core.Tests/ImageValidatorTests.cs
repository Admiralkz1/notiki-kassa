using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class ImageValidatorTests
    {
        private static readonly byte[] Jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0 };
        private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        [Fact] public void Detects_jpeg_and_png() { Assert.Equal(ImageFormat.Jpeg, ImageValidator.Detect(Jpeg)); Assert.Equal(ImageFormat.Png, ImageValidator.Detect(Png)); }
        [Fact] public void Rejects_fake_extension_content() => Assert.NotNull(ImageValidator.Validate(new byte[] { 0x4D, 0x5A, 0, 0, 0, 0, 0, 0 }, 100));
        [Fact] public void Rejects_too_large() => Assert.NotNull(ImageValidator.Validate(Jpeg, 11L * 1024 * 1024));
        [Fact] public void Rejects_empty() => Assert.NotNull(ImageValidator.Validate(Jpeg, 0));
        [Fact] public void Accepts_valid() => Assert.Null(ImageValidator.Validate(Png, 1000));
    }
}
