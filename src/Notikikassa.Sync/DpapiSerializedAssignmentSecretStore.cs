using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Notikikassa.Core.Sync;

namespace Notikikassa.Sync
{
    /// <summary>Capability назначения защищены DPAPI LocalMachine и не находятся в SQLite, чеках или резервных копиях.</summary>
    public sealed class DpapiSerializedAssignmentSecretStore : ISerializedAssignmentSecretStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Notikikassa.SerializedAssignmentCapability.v1");
        private readonly string _file;

        public DpapiSerializedAssignmentSecretStore(string file) { _file = file; }

        public IDictionary<string, string> Load()
        {
            if (!File.Exists(_file)) return new Dictionary<string, string>(StringComparer.Ordinal);
            var protectedBytes = File.ReadAllBytes(_file);
            var plain = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.LocalMachine);
            var values = JsonConvert.DeserializeObject<Dictionary<string, string>>(Encoding.UTF8.GetString(plain));
            return values ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }

        public void Save(IDictionary<string, string> capabilities)
        {
            if (capabilities == null) throw new ArgumentNullException(nameof(capabilities));
            Directory.CreateDirectory(Path.GetDirectoryName(_file));
            var json = JsonConvert.SerializeObject(capabilities);
            var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.LocalMachine);
            var temp = _file + ".tmp";
            File.WriteAllBytes(temp, protectedBytes);
            if (File.Exists(_file)) File.Replace(temp, _file, null);
            else File.Move(temp, _file);
        }
    }
}
