using System;
using System.Security.Cryptography;

namespace Notikikassa.Data
{
    // Только проверка устройства. Успех сам по себе никогда не разрешает оригинал.
    public sealed class ReceiptDevice
    {
        public interface IKeys
        {
            string Prove(string name, bool create);
        }

        private sealed class PlatformKeys : IKeys
        {
            private static readonly CngProvider Provider = new CngProvider("Microsoft Platform Crypto Provider");

            public string Prove(string name, bool create)
            {
                using (var key = create
                    ? CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
                    {
                        Provider = Provider, ExportPolicy = CngExportPolicies.None,
                        KeyUsage = CngKeyUsages.Signing
                    })
                    : CngKey.Open(name, Provider, CngKeyOpenOptions.Silent))
                {
                    if (key.ExportPolicy != CngExportPolicies.None || key.Algorithm != CngAlgorithm.ECDsaP256)
                        return null;
                    var blob = key.Export(CngKeyBlobFormat.EccPublicBlob);
                    var nonce = new byte[32];
                    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
                    using (var signer = new ECDsaCng(key))
                    using (var publicKey = CngKey.Import(blob, CngKeyBlobFormat.EccPublicBlob))
                    using (var verifier = new ECDsaCng(publicKey))
                    using (var sha = SHA256.Create())
                    {
                        if (!verifier.VerifyHash(nonce, signer.SignHash(nonce))) return null;
                        return Convert.ToBase64String(sha.ComputeHash(blob));
                    }
                }
            }
        }

        private const string Binding = "receipt_device_v1";
        private readonly AppMetaRepository _meta;
        private readonly IKeys _keys;

        public ReceiptDevice(AppMetaRepository meta, IKeys keys = null)
        {
            _meta = meta;
            _keys = keys ?? new PlatformKeys();
        }

        public bool OnStartup(bool newDatabase)
        {
            if (_meta.Get("receipt_originals_suspended") != "1")
                _meta.Set("receipt_originals_suspended", "1"); // до реализации защищённого журнала
            if (newDatabase && string.IsNullOrEmpty(_meta.Get(Binding)))
            {
                var uid = Guid.NewGuid().ToString("N");
                var fingerprint = Proof(uid, true);
                if (!string.IsNullOrEmpty(fingerprint))
                    _meta.Set(Binding, uid + ":1:" + fingerprint);
            }
            return MatchesDevice();
        }

        public bool MatchesDevice()
        {
            var parts = (_meta.Get(Binding) ?? "").Split(':');
            return parts.Length == 3 && parts[1] == "1" && parts[2].Length > 0
                && Proof(parts[0], false) == parts[2];
        }

        private string Proof(string uid, bool create)
        {
            var database = _meta.DatabaseId;
            if (!Guid.TryParseExact(database, "N", out _) || !Guid.TryParseExact(uid, "N", out _))
                return null;
            try
            {
                return _keys.Prove("Notiki.Receipt." + database + "." + uid + ".1", create);
            }
            catch (CryptographicException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }
}
