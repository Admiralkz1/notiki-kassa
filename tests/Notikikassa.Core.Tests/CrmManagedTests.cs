using System;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    /// <summary>Сотрудники и каталог под управлением CRM (шаг 1.4).</summary>
    public class CrmManagedTests
    {
        private const int It = 1000;
        private readonly FakeUsers _users = new FakeUsers();
        private readonly FakeAudit _audit = new FakeAudit();
        private readonly FakeClock _clock = new FakeClock();

        private User Owner()
        {
            PasswordHasher.Hash("1111", out var h, out var s, It);
            var u = new User { Name = "Владелец", Login = "owner", PasswordHash = h, PasswordSalt = s, Role = Role.Owner, IsActive = true };
            _users.Insert(u);
            return u;
        }

        private User FromCrm(bool active = true)
        {
            var u = new User { Name = "Айдар", Login = "crm-0123abcd", PasswordHash = "", PasswordSalt = "", Role = Role.Cashier, IsActive = active, ManagedByCrm = true, NeedsPin = true, Uid = Identity.NewUid() };
            _users.Insert(u);
            return u;
        }

        [Fact]
        public void Empty_hash_never_matches_any_password()
        {
            Assert.False(PasswordHasher.Verify("", "", "", It));
            Assert.False(PasswordHasher.Verify("1234", "", "", It));
        }

        [Fact]
        public void Staff_from_crm_cannot_log_in_until_the_owner_sets_a_pin()
        {
            var owner = Owner();
            var crm = FromCrm();
            var auth = new AuthService(_users, _audit, _clock, new LoginThrottle(_clock), It);
            var ex = Assert.Throws<ValidationException>(() => auth.Login("crm-0123abcd", ""));
            Assert.Contains("PIN", ex.Message);

            var users = new UserService(_users, _audit, _clock, It);
            Assert.Throws<AccessDeniedException>(() => users.SetPin(new User { Id = 99, Role = Role.Cashier, IsActive = true }, crm.Id, "aidar", "4321"));
            Assert.Throws<ValidationException>(() => users.SetPin(owner, crm.Id, "owner", "4321")); // занятый логин
            users.SetPin(owner, crm.Id, "aidar", "4321");
            Assert.False(crm.NeedsPin);
            Assert.Equal("aidar", crm.Login);
            Assert.Equal(crm.Id, auth.Login("aidar", "4321").Id);
            Assert.Contains("pin_set", _audit.Actions);
        }

        [Fact]
        public void Access_of_crm_staff_is_enabled_only_in_crm_but_can_be_disabled_locally()
        {
            var owner = Owner();
            var users = new UserService(_users, _audit, _clock, It);
            var disabled = FromCrm(active: false);
            Assert.Throws<ValidationException>(() => users.SetActive(owner, disabled.Id, true));
            var active = FromCrm();
            users.SetActive(owner, active.Id, false);
            Assert.False(active.IsActive);
        }

        [Fact]
        public void Managed_catalog_cannot_be_edited_locally()
        {
            var owner = Owner();
            var categories = new FakeCategories();
            var items = new FakeItems();
            var managed = false;
            var catalog = new CatalogService(categories, items, _audit, _clock) { CatalogManaged = () => managed };
            var cat = catalog.SaveCategory(owner, new Category { Name = "Мыши", IsActive = true });
            var item = catalog.Save(owner, new CatalogItem { Name = "M185", CategoryId = cat.Id, SalePrice = new Money(500000), IsActive = true });

            managed = true;
            Assert.True(catalog.IsManaged);
            Assert.Throws<ValidationException>(() => catalog.SaveCategory(owner, new Category { Name = "Клавиатуры" }));
            Assert.Throws<ValidationException>(() => catalog.Save(owner, item));
            Assert.Throws<ValidationException>(() => catalog.SetActive(owner, item.Id, false));
            // Продажа и поиск по каталогу работают как раньше.
            Assert.Single(catalog.Search(owner, "M185", null));
        }
    }
}
