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
    public class DpapiDeviceKeyStore : IDeviceKeyStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Notikikassa.DeviceToken.v1");
        private readonly string _file;
        public DpapiDeviceKeyStore(string file) { _file = file; }

        public string Load()
        {
            if (!File.Exists(_file)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(_file), Entropy, DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(plain);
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
