using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class CartTests
    {
        private static CatalogItem Mouse(bool active = true) => new CatalogItem { Id = 1, Name = "Мышь Logitech M185", SalePrice = Money.FromTenge(5000), IsActive = active };

        [Fact]
        public void Adding_three_times_gives_one_line_with_total_15000()
        {
            var cart = new Cart();
            for (var i = 0; i < 3; i++) cart.Add(Mouse());
            Assert.Equal(1, cart.LineCount);
            Assert.Equal(3, cart.Lines[0].Quantity);
            Assert.Equal(Money.FromTenge(15000), cart.Total);
        }

        [Fact] public void Inactive_item_cannot_be_added() => Assert.Throws<ValidationException>(() => new Cart().Add(Mouse(false)));

        [Fact]
        public void Quantity_must_be_positive_and_bounded()
        {
            var cart = new Cart(); cart.Add(Mouse());
            Assert.Throws<ValidationException>(() => cart.SetQuantity(1, 0));
            Assert.Throws<ValidationException>(() => cart.SetQuantity(1, -2));
            Assert.Throws<ValidationException>(() => cart.SetQuantity(1, Cart.MaxQuantity + 1));
            cart.SetQuantity(1, 7);
            Assert.Equal(7, cart.UnitCount);
        }

        [Fact]
        public void Remove_clears_line()
        {
            var cart = new Cart(); cart.Add(Mouse()); cart.Remove(1);
            Assert.True(cart.IsEmpty);
            Assert.Equal(Money.Zero, cart.Total);
        }

        [Fact] public void Sale_number_format() => Assert.Equal("NC-20261117-0001", SaleNumber.Format(new System.DateTime(2026, 11, 17), 1));
    }

    public class SaleShiftServiceTests
    {
        private readonly FakeUsers _users = new FakeUsers();
        private readonly FakeAudit _audit = new FakeAudit();
        private readonly FakeClock _clock = new FakeClock();
        private readonly FakeCategories _cats = new FakeCategories();
        private readonly FakeItems _items = new FakeItems();
        private readonly FakeSales _sales = new FakeSales();
        private readonly FakeShifts _shifts = new FakeShifts();
        private User _owner, _cashier;

        public SaleShiftServiceTests()
        {
            _shifts.Sales = _sales;
            _owner = new AuthService(_users, _audit, _clock, new LoginThrottle(_clock), 100).CreateOwner("O", "owner", "1234");
            _cashier = new UserService(_users, _audit, _clock, 100).CreateCashier(_owner, "Айдар", "aidar", "5678");
            new CatalogService(_cats, _items, _audit, _clock).SaveCategory(_owner, new Category { Name = "Мыши" });
        }

        private SaleService Sales() => new SaleService(_items, _sales, _shifts, _audit, _clock);
        private ShiftService Shifts() => new ShiftService(_shifts, _audit, _clock);
        private CatalogItem Item(string name, long price, long? cost = null, bool active = true)
        {
            var i = new CatalogItem { Name = name, CategoryId = 1, SalePrice = Money.FromTenge(price), PurchasePrice = cost.HasValue ? Money.FromTenge(cost.Value) : (Money?)null, IsActive = active, Sku = "S" };
            i.Id = _items.Insert(i); return i;
        }
        private static Cart CartOf(CatalogItem i, int qty) { var c = new Cart(); c.Add(i); c.SetQuantity(i.Id, qty); return c; }

        [Fact]
        public void Sale_requires_open_shift()
        {
            var item = Item("Мышь", 5000);
            var ex = Assert.Throws<ValidationException>(() => Sales().Complete(_cashier, CartOf(item, 1), PaymentMethod.Cash));
            Assert.Contains("смену", ex.Message);
        }

        [Fact]
        public void Empty_cart_is_rejected()
        {
            Shifts().Open(_cashier, Money.Zero);
            Assert.Throws<ValidationException>(() => Sales().Complete(_cashier, new Cart(), PaymentMethod.Cash));
        }

        [Fact]
        public void Complete_snapshots_price_cost_cashier_and_payment()
        {
            var item = Item("Мышь", 5000, 3500);
            var shift = Shifts().Open(_cashier, Money.FromTenge(10000));
            var cart = CartOf(item, 3);
            var sale = Sales().Complete(_cashier, cart, PaymentMethod.KaspiTransfer);

            Assert.Equal(Money.FromTenge(15000), sale.Total);
            Assert.Equal(sale.Total, sale.Subtotal);
            Assert.Equal(_cashier.Id, sale.CashierId);
            Assert.Equal(shift.Id, sale.ShiftId);
            Assert.Equal(PaymentMethod.KaspiTransfer, sale.PaymentMethod);
            Assert.Equal("NC-20261116-0001", sale.SaleNumber);
            var line = sale.Items.Single();
            Assert.Equal(Money.FromTenge(3500), line.UnitCost);

            // Позже цену меняют — завершённая продажа не меняется.
            item.SalePrice = Money.FromTenge(9999); item.Name = "Другое";
            Assert.Equal(Money.FromTenge(5000), _sales.Items[0].Items[0].UnitPrice);
            Assert.Equal("Мышь", _sales.Items[0].Items[0].ItemNameSnapshot);
        }

        [Fact]
        public void Price_is_taken_from_catalog_not_from_cart()
        {
            var item = Item("Мышь", 5000);
            Shifts().Open(_cashier, Money.Zero);
            var cart = CartOf(item, 1);
            cart.Lines[0].UnitPrice = Money.FromTenge(1); // подмена цены в UI
            Assert.Equal(Money.FromTenge(5000), Sales().Complete(_cashier, cart, PaymentMethod.Cash).Total);
        }

        [Fact]
        public void Item_disabled_after_adding_is_rejected()
        {
            var item = Item("Мышь", 5000);
            Shifts().Open(_cashier, Money.Zero);
            var cart = CartOf(item, 1);
            item.IsActive = false;
            Assert.Throws<ValidationException>(() => Sales().Complete(_cashier, cart, PaymentMethod.Cash));
            Assert.Empty(_sales.Items);
        }

        [Fact]
        public void Second_open_shift_is_rejected_and_close_computes_difference()
        {
            var item = Item("Мышь", 5000);
            Shifts().Open(_cashier, Money.FromTenge(10000));
            Assert.Throws<ValidationException>(() => Shifts().Open(_cashier, Money.Zero));
            Sales().Complete(_cashier, CartOf(item, 3), PaymentMethod.Cash);       // +15 000 нал.
            Sales().Complete(_cashier, CartOf(item, 2), PaymentMethod.KaspiTransfer);       // карта — не наличные
            var closed = Shifts().Close(_cashier, Money.FromTenge(24000));
            Assert.Equal(Money.FromTenge(25000), closed.ExpectedClosingAmount);
            Assert.Equal(Money.FromTenge(-1000), closed.Difference);
            Assert.Equal(ShiftStatus.Closed, closed.Status);
        }

        [Fact]
        public void Closed_shift_cannot_be_closed_again_and_blocks_sales()
        {
            var item = Item("Мышь", 5000);
            Shifts().Open(_cashier, Money.Zero);
            Shifts().Close(_cashier, Money.Zero);
            _shifts.Items[0].Status = ShiftStatus.Closed;
            Assert.Throws<ValidationException>(() => Shifts().Close(_cashier, Money.Zero));
            Assert.Throws<ValidationException>(() => Sales().Complete(_cashier, CartOf(item, 1), PaymentMethod.Cash));
        }

        [Fact]
        public void Owner_can_also_sell_with_own_shift()
        {
            var item = Item("Мышь", 5000);
            Shifts().Open(_owner, Money.Zero);
            Assert.Equal(Money.FromTenge(5000), Sales().Complete(_owner, CartOf(item, 1), PaymentMethod.Qr).Total);
        }
    }
}
