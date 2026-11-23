using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class ServiceTests
    {
        private const int Iter = 100;
        private readonly FakeUsers _users = new FakeUsers();
        private readonly FakeAudit _audit = new FakeAudit();
        private readonly FakeClock _clock = new FakeClock();
        private readonly FakeCategories _cats = new FakeCategories();
        private readonly FakeItems _items = new FakeItems();

        private AuthService Auth() => new AuthService(_users, _audit, _clock, new LoginThrottle(_clock, 3), Iter);
        private UserService Users() => new UserService(_users, _audit, _clock, Iter);
        private CatalogService Catalog() => new CatalogService(_cats, _items, _audit, _clock);

        private (User owner, User cashier) Seed()
        {
            var owner = Auth().CreateOwner("Владелец", "owner", "1234");
            var cashier = Users().CreateCashier(owner, "Айдар", "aidar", "5678");
            return (owner, cashier);
        }

        [Fact]
        public void First_run_creates_single_owner()
        {
            var auth = Auth();
            Assert.True(auth.NeedsFirstRun());
            auth.CreateOwner("Владелец", "owner", "1234");
            Assert.False(auth.NeedsFirstRun());
            Assert.Throws<ValidationException>(() => auth.CreateOwner("Второй", "owner2", "1234"));
        }

        [Fact]
        public void Password_is_not_stored_in_plain_text()
        {
            var (o, _) = Seed();
            Assert.NotEqual("1234", o.PasswordHash);
            Assert.False(string.IsNullOrEmpty(o.PasswordSalt));
        }

        [Fact]
        public void Login_succeeds_and_fails_and_locks()
        {
            Seed();
            var auth = Auth();
            Assert.Equal("owner", auth.Login("owner", "1234").Login);
            for (var i = 0; i < 3; i++) Assert.Throws<ValidationException>(() => auth.Login("owner", "bad"));
            var ex = Assert.Throws<ValidationException>(() => auth.Login("owner", "1234"));
            Assert.Contains("Слишком много", ex.Message);
        }

        [Fact]
        public void Disabled_cashier_cannot_login()
        {
            var (o, c) = Seed();
            Users().SetActive(o, c.Id, false);
            Assert.Throws<ValidationException>(() => Auth().Login("aidar", "5678"));
        }

        [Fact]
        public void Cashier_cannot_manage_users_or_catalog()
        {
            var (_, c) = Seed();
            Assert.Throws<AccessDeniedException>(() => Users().CreateCashier(c, "X", "xxx", "1234"));
            Assert.Throws<AccessDeniedException>(() => Catalog().SaveCategory(c, new Category { Name = "Мыши" }));
            Assert.Throws<AccessDeniedException>(() => Catalog().Save(c, new CatalogItem()));
        }

        [Fact]
        public void Owner_cannot_be_disabled_and_duplicate_login_rejected()
        {
            var (o, _) = Seed();
            Assert.Throws<ValidationException>(() => Users().SetActive(o, o.Id, false));
            Assert.Throws<ValidationException>(() => Users().CreateCashier(o, "Dup", "AIDAR", "1234"));
        }

        [Fact]
        public void Catalog_validates_and_saves()
        {
            var (o, _) = Seed();
            var cat = Catalog().SaveCategory(o, new Category { Name = "Мыши" });
            Assert.Throws<ValidationException>(() => Catalog().SaveCategory(o, new Category { Name = "мыши" }));
            Assert.Throws<ValidationException>(() => Catalog().Save(o, new CatalogItem { Name = "", CategoryId = cat.Id, SalePrice = Money.FromTenge(1) }));
            Assert.Throws<ValidationException>(() => Catalog().Save(o, new CatalogItem { Name = "M185", CategoryId = cat.Id, SalePrice = Money.Zero }));
            Assert.Throws<ValidationException>(() => Catalog().Save(o, new CatalogItem { Name = "M185", CategoryId = 99, SalePrice = Money.FromTenge(1) }));
            var item = Catalog().Save(o, new CatalogItem { Name = "Мышь Logitech M185", CategoryId = cat.Id, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) });
            Assert.NotEqual(0, item.Id);
        }

        [Fact]
        public void Cashier_does_not_see_purchase_price_or_inactive_items()
        {
            var (o, c) = Seed();
            var cat = Catalog().SaveCategory(o, new Category { Name = "Мыши" });
            var a = Catalog().Save(o, new CatalogItem { Name = "Мышь A", CategoryId = cat.Id, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500) });
            var b = Catalog().Save(o, new CatalogItem { Name = "Мышь B", CategoryId = cat.Id, SalePrice = Money.FromTenge(6000) });
            Catalog().SetActive(o, b.Id, false);

            var forCashier = Catalog().Search(c, "Мышь", null, includeInactive: true);
            Assert.Single(forCashier);
            Assert.Null(forCashier[0].PurchasePrice);
            Assert.Equal(Money.FromTenge(3500), Catalog().Search(o, "Мышь A", null)[0].PurchasePrice);
            Assert.Equal(2, Catalog().Search(o, "Мышь", null, includeInactive: true).Count);
        }
    }
}
