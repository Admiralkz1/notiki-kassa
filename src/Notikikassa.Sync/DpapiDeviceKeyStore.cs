using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Notikikassa.Core.Sync;

namespace Notikikassa.Sync
{
    /// <summary>
    /// Токен кассы хранится вне базы, в %ProgramData%\Notikikassa\device.key, зашифрованный DPAPI (LocalMachine + энтропия
    /// программы). Поэтому он не попадает в резервные копии и в Git, а база, восстановленная на другом компьютере,
    /// не получает доступа к CRM (план 10.1).
    /// </summary>
    public class DpapiDeviceKeyStore : IBoundDeviceKeyStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Notikikassa.DeviceToken.v1");
        private readonly string _file;
        public DpapiDeviceKeyStore(string file) { _file = file; }

        private const string Prefix = "NB2\0";

        private string[] Read()
        {
            if (!File.Exists(_file)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(_file), Entropy, DataProtectionScope.LocalMachine);
            var value = Encoding.UTF8.GetString(plain);
            if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return new[] { value };
            var fields = value.Substring(Prefix.Length).Split('\0');
            if (fields.Length != 5 || Array.Exists(fields, string.IsNullOrEmpty))
                throw new InvalidDataException("Повреждена привязка кассы.");
            return fields;
        }

        public string Load() => Read()?[0];

        public bool? Matches(string device, string database, string url, string terminal)
        {
            var fields = Read();
            if (fields == null || fields[0] == "") return false;
            if (fields.Length == 1) return null;
            return fields[1] == device && fields[2] == database && fields[3] == url && fields[4] == terminal;
        }

        public void SaveBound(string token, string device, string database, string url, string terminal)
        {
            var fields = new[] { token, device, database, url, terminal };
            if (Array.Exists(fields, v => string.IsNullOrWhiteSpace(v) || v.Contains("\0")))
                throw new ArgumentException("Неполная привязка кассы.");
            Save(Prefix + string.Join("\0", fields));
        }

        public void Save(string token)
        {
            if (string.IsNullOrEmpty(token)) throw new ArgumentException("Пустой токен.");
            Directory.CreateDirectory(Path.GetDirectoryName(_file));
            var tmp = _file + ".tmp";
            File.WriteAllBytes(tmp, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.LocalMachine));
            if (File.Exists(_file)) File.Replace(tmp, _file, null); else File.Move(tmp, _file);
        }

        public void Delete() { if (File.Exists(_file)) File.Delete(_file); }
    }
}
