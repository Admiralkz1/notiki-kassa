using System;
using System.Security.Cryptography;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class ReceiptDeviceTests
    {
        private sealed class Keys : ReceiptDevice.IKeys
        {
            public int Created;
            public string Name;
            public string Fingerprint = "A";
            public bool Offline;

            public string Prove(string name, bool create)
            {
                if (create) { Created++; Name = name; }
                if (Offline || Name != name) throw new CryptographicException();
                return Fingerprint;
            }
        }

        [Fact]
        public void Existing_database_never_provisions_a_key()
        {
            using (var t = new TempDb())
            {
                new MigrationRunner(t.Db).Migrate();
                var meta = new AppMetaRepository(t.Db);
                var keys = new Keys();
                meta.Set("receipt_originals_suspended", "0");
                Assert.False(new ReceiptDevice(meta, keys).OnStartup(false));
                Assert.Equal(0, keys.Created);
                Assert.Equal("1", meta.Get("receipt_originals_suspended"));
            }
        }

        [Fact]
        public void Proof_is_fresh_and_bound_to_database_and_device()
        {
            using (var t = new TempDb())
            {
                new MigrationRunner(t.Db).Migrate();
                var meta = new AppMetaRepository(t.Db);
                var keys = new Keys();
                var device = new ReceiptDevice(meta, keys);
                Assert.True(device.OnStartup(true));
                Assert.True(device.OnStartup(false));
                Assert.Equal("1", meta.Get("receipt_originals_suspended"));
                var other = new Keys();
                Assert.False(new ReceiptDevice(meta, other).OnStartup(false));
                Assert.Equal(0, other.Created);
                keys.Offline = true;
                Assert.False(device.MatchesDevice());
                keys.Offline = false;
                keys.Fingerprint = "B";
                Assert.False(device.MatchesDevice());
                keys.Fingerprint = "A";
                meta.Set("database_id", Guid.NewGuid().ToString("N"));
                Assert.False(device.MatchesDevice());
                Assert.Equal(1, keys.Created);
            }
        }

        [Fact]
        public void Missing_tpm_does_not_retry_provisioning_after_first_start()
        {
            using (var t = new TempDb())
            {
                new MigrationRunner(t.Db).Migrate();
                var meta = new AppMetaRepository(t.Db);
                var keys = new Keys { Offline = true };
                var device = new ReceiptDevice(meta, keys);
                Assert.False(device.OnStartup(true));
                keys.Offline = false;
                Assert.False(device.OnStartup(false));
                Assert.Equal(1, keys.Created);
                Assert.Equal("1", meta.Get("receipt_originals_suspended"));
            }
        }
    }
}
