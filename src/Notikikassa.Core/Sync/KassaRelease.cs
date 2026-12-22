using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Notikikassa.Core.Sync
{
    public sealed class KassaRelease
    {
        public const string Production = "https://crm.notiki.kz";
        public string Number { get; }
        private readonly string _hash;
        public string Url => $"https://github.com/Admiralkz1/notiki-kassa/releases/download/v{Number}/Notikikassa-Setup.exe";

        private KassaRelease(string number, string hash) { Number = number; _hash = hash; }

        public static KassaRelease Newer(string manifest, Version current)
        {
            var match = Regex.Match(manifest.Trim(), @"\A((?:0|[1-9][0-9]{0,3})(?:\.(?:0|[1-9][0-9]{0,3})){2}) ([a-f0-9]{64})\z");
            if (!match.Success) throw new InvalidDataException();
            var number = match.Groups[1].Value;
            return new Version(number) > current ? new KassaRelease(number, match.Groups[2].Value) : null;
        }

        public void Verify(Stream file)
        {
            using var sha = SHA256.Create();
            if (BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant() != _hash)
                throw new InvalidDataException("Контрольная сумма установщика не совпала.");
        }

        public static bool Allowed(SyncStatus status) => status.Registered && status.BaseUrl == Production &&
            !status.TerminalBlocked && !status.ReconcileRequired && status.Pending == 0 && status.Rejected.Count == 0;
    }
}
