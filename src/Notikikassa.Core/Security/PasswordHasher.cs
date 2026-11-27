using System;
using System.Security.Cryptography;
using System.Text;

namespace Notikikassa.Core.Security
{
    /// <summary>PBKDF2-HMAC-SHA256 с индивидуальной солью (собственная реализация: netstandard2.0 не имеет перегрузки с HashAlgorithmName).</summary>
    public static class PasswordHasher
    {
        public const int DefaultIterations = 120000;
        private const int SaltSize = 16;
        private const int KeySize = 32;

        public static void Hash(string password, out string hashBase64, out string saltBase64, int iterations = DefaultIterations)
        {
            if (password == null) throw new ArgumentNullException(nameof(password));
            var salt = new byte[SaltSize];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
            hashBase64 = Convert.ToBase64String(Pbkdf2Sha256(Encoding.UTF8.GetBytes(password), salt, iterations, KeySize));
            saltBase64 = Convert.ToBase64String(salt);
        }

        public static bool Verify(string password, string hashBase64, string saltBase64, int iterations = DefaultIterations)
        {
            if (password == null || hashBase64 == null || saltBase64 == null) return false;
            var expected = Convert.FromBase64String(hashBase64);
            // Пустой хеш (сотрудник из CRM без PIN) не совпадает ни с каким паролем.
            if (expected.Length == 0) return false;
            var actual = Pbkdf2Sha256(Encoding.UTF8.GetBytes(password), Convert.FromBase64String(saltBase64), iterations, expected.Length);
            return ConstantTimeEquals(expected, actual);
        }

        public static byte[] Pbkdf2Sha256(byte[] password, byte[] salt, int iterations, int length)
        {
            using (var hmac = new HMACSHA256(password))
            {
                var hLen = hmac.HashSize / 8;
                var blocks = (length + hLen - 1) / hLen;
                var output = new byte[length];
                var blockInput = new byte[salt.Length + 4];
                Buffer.BlockCopy(salt, 0, blockInput, 0, salt.Length);
                for (var i = 1; i <= blocks; i++)
                {
                    blockInput[salt.Length] = (byte)(i >> 24);
                    blockInput[salt.Length + 1] = (byte)(i >> 16);
                    blockInput[salt.Length + 2] = (byte)(i >> 8);
                    blockInput[salt.Length + 3] = (byte)i;
                    var u = hmac.ComputeHash(blockInput);
                    var t = (byte[])u.Clone();
                    for (var j = 1; j < iterations; j++)
                    {
                        u = hmac.ComputeHash(u);
                        for (var k = 0; k < t.Length; k++) t[k] ^= u[k];
                    }
                    var offset = (i - 1) * hLen;
                    Buffer.BlockCopy(t, 0, output, offset, Math.Min(hLen, length - offset));
                }
                return output;
            }
        }

        private static bool ConstantTimeEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            var diff = 0;
            for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
