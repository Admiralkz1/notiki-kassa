using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class PaymentMethodTests
    {
        private readonly FakeUsers _users = new FakeUsers(); private readonly FakeAudit _audit = new FakeAudit(); private readonly FakeClock _clock = new FakeClock();
        private readonly FakeCategories _cats = new FakeCategories(); private readonly FakeItems _items = new FakeItems();
        private readonly FakeSales _sales = new FakeSales(); private readonly FakeShifts _shifts = new FakeShifts();
        private readonly User _cashier; private readonly CatalogItem _mouse;

        public PaymentMethodTests()
        {
            _shifts.Sales = _sales;
            var owner = new AuthService(_users, _audit, _clock, new LoginThrottle(_clock), 100).CreateOwner("O", "owner", "1234");
            _cashier = new UserService(_users, _audit, _clock, 100).CreateCashier(owner, "Айдар", "aidar", "5678");
            new CatalogService(_cats, _items, _audit, _clock).SaveCategory(owner, new Category { Name = "К" });
            _mouse = new CatalogItem { Name = "Мышь", CategoryId = 1, SalePrice = Money.FromTenge(5000), IsActive = true }; _mouse.Id = _items.Insert(_mouse);
            new ShiftService(_shifts, _audit, _clock).Open(_cashier, Money.Zero);
        }

        private Sale Sell(PaymentMethod m)
        {
            var c = new Cart(); c.Add(_mouse);
            return new SaleService(_items, _sales, _shifts, _audit, _clock).Complete(_cashier, c, m);
        }

        [Fact]
        public void Only_cash_kaspi_and_qr_can_be_selected()
        {
            Assert.Equal(new[] { PaymentMethod.Cash, PaymentMethod.KaspiTransfer, PaymentMethod.Qr }, PaymentMethods.Selectable);
            foreach (var m in PaymentMethods.Selectable) Assert.True(PaymentMethods.IsSelectable(m));
            foreach (var m in new[] { PaymentMethod.Card, PaymentMethod.Transfer, PaymentMethod.Other }) Assert.False(PaymentMethods.IsSelectable(m));
        }

        [Theory]
        [InlineData(PaymentMethod.Cash)] [InlineData(PaymentMethod.KaspiTransfer)] [InlineData(PaymentMethod.Qr)]
        public void New_sales_accept_the_three_methods(PaymentMethod m) => Assert.Equal(m, Sell(m).PaymentMethod);

        [Theory]
        [InlineData(PaymentMethod.Card)] [InlineData(PaymentMethod.Transfer)] [InlineData(PaymentMethod.Other)]
        public void Old_methods_are_rejected_for_new_sales_and_nothing_is_saved(PaymentMethod m)
        {
            var ex = Assert.Throws<ValidationException>(() => Sell(m));
            Assert.Contains("Kaspi", ex.Message);
            Assert.Empty(_sales.Items);
        }

        [Fact]
        public void Titles_are_in_russian_and_old_ones_are_marked()
        {
            Assert.Equal("Наличные", PaymentMethods.Title(PaymentMethod.Cash));
            Assert.Equal("Kaspi перевод", PaymentMethods.Title(PaymentMethod.KaspiTransfer));
            Assert.Equal("QR-код", PaymentMethods.Title(PaymentMethod.Qr));
            foreach (var m in new[] { PaymentMethod.Card, PaymentMethod.Transfer, PaymentMethod.Other }) Assert.Contains("старый", PaymentMethods.Title(m));
        }

        [Fact]
        public void Only_cash_goes_into_the_cash_drawer()
        {
            var shift = _shifts.GetOpenForUser(_cashier.Id);
            Sell(PaymentMethod.Cash); Sell(PaymentMethod.KaspiTransfer); Sell(PaymentMethod.Qr);
            Assert.Equal(Money.FromTenge(5000), new ShiftService(_shifts, _audit, _clock).Expected(shift));
        }
    }
}
