using System;
using System.IO;

namespace Notikikassa.Data
{
    public class AppPaths
    {
        public string Root { get; }
        public string DbFile => Path.Combine(Root, "Data", "notiki-kassa.db");
        public string ProductImages => Path.Combine(Root, "Images", "Products");
        public string Backups => Path.Combine(Root, "Backups");
        public string SettingsFile => Path.Combine(Root, "settings.ini");
        public string Temp => Path.Combine(Root, "Temp");
        /// <summary>Токен кассы для CRM (DPAPI), вне базы и резервных копий.</summary>
        public string DeviceKeyFile => Path.Combine(Root, "device.key");
        /// <summary>DPAPI-protected capability secrets; not part of SQLite backups.</summary>
        public string SerializedAssignmentSecretsFile => Path.Combine(Root, "serialized-assignments.dpapi");

        public AppPaths(string root = null)
        {
            Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Notikikassa");
        }

        public void EnsureCreated()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DbFile));
            Directory.CreateDirectory(ProductImages);
            Directory.CreateDirectory(Backups);
        }
    }
}
