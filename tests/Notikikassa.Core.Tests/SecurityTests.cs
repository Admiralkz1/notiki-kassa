using System;
using System.Linq;
using System.Text;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class SecurityTests
    {
        [Fact]
        public void Pbkdf2_matches_known_vector()
        {
            // Известный вектор PBKDF2-HMAC-SHA256: "password"/"salt", 1 итерация, 32 байта.
            var dk = PasswordHasher.Pbkdf2Sha256(Encoding.ASCII.GetBytes("password"), Encoding.ASCII.GetBytes("salt"), 1, 32);
            Assert.Equal("120fb6cffcf8b32c43e7225256c4f837a86548c92ccc35480805987cb70be17b",
                BitConverter.ToString(dk).Replace("-", "").ToLowerInvariant());
            var dk2 = PasswordHasher.Pbkdf2Sha256(Encoding.ASCII.GetBytes("password"), Encoding.ASCII.GetBytes("salt"), 4096, 32);
            Assert.Equal("c5e478d59288c841aa530db6845c4c8d962893a001ce4e11a4963873aa98134a",
                BitConverter.ToString(dk2).Replace("-", "").ToLowerInvariant());
        }

        [Fact]
        public void Hash_uses_unique_salt_and_verifies()
        {
            PasswordHasher.Hash("1234", out var h1, out var s1, 1000);
            PasswordHasher.Hash("1234", out var h2, out var s2, 1000);
            Assert.NotEqual(s1, s2);
            Assert.NotEqual(h1, h2);
            Assert.True(PasswordHasher.Verify("1234", h1, s1, 1000));
            Assert.False(PasswordHasher.Verify("12345", h1, s1, 1000));
        }

        [Fact]
        public void Throttle_locks_after_max_attempts_and_unlocks_later()
        {
            var clock = new FakeClock();
            var t = new LoginThrottle(clock, 3, TimeSpan.FromMinutes(5));
            for (var i = 0; i < 3; i++) t.RegisterFailure("a");
            Assert.True(t.IsLocked("A", out _));
            clock.UtcNow = clock.UtcNow.AddMinutes(6);
            Assert.False(t.IsLocked("a", out _));
        }

        [Fact]
        public void Cashier_permissions_match_spec()
        {
            Assert.True(Permissions.Has(Role.Cashier, Permission.CreateSale));
            Assert.True(Permissions.Has(Role.Cashier, Permission.ViewCatalog));
            foreach (var p in new[] { Permission.ManageCatalog, Permission.ViewPurchasePrice, Permission.ManageUsers,
                Permission.Refund, Permission.ViewAnalytics, Permission.ManageBackups, Permission.ViewAllSales })
                Assert.False(Permissions.Has(Role.Cashier, p), p.ToString());
            foreach (Permission p in Enum.GetValues(typeof(Permission)))
                Assert.True(Permissions.Has(Role.Owner, p));
        }

        [Fact]
        public void Inactive_user_has_no_permissions()
            => Assert.False(Permissions.Has(new User { Role = Role.Owner, IsActive = false }, Permission.ViewCatalog));
    }
}
