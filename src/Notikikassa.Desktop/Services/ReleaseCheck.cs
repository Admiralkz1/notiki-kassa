using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Notikikassa.Core.Sync;

namespace Notikikassa.Desktop.Services
{
    internal static class ReleaseCheck
    {
        private static readonly HttpClient Manifest = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false
        }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 256 };

        public static async Task<KassaRelease> Check()
        {
            var text = await Manifest.GetStringAsync(KassaRelease.Production + "/kassa-release.txt");
            return KassaRelease.Newer(text, typeof(App).Assembly.GetName().Version);
        }

        public static async Task<string> Download(KassaRelease release)
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false })
                { Timeout = TimeSpan.FromMinutes(3), MaxResponseContentBufferSize = 64 * 1024 * 1024 };
            var package = await client.GetByteArrayAsync(release.Url).ConfigureAwait(false);
            using (var input = new MemoryStream(package)) release.Verify(input);
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Notikikassa", "Updates", release.Number);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "Notikikassa-Setup.exe");
            if (!File.Exists(path))
            {
                var tmp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        f.Write(package, 0, package.Length);
                    File.Move(tmp, path);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            using (var file = File.OpenRead(path)) release.Verify(file);
            return path;
        }
    }
}
