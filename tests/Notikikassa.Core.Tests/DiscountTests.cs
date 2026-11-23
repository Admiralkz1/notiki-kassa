using System;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class DiscountMathTests
    {
        [Theory]
        [InlineData("", 0)] [InlineData("  ", 0)] [InlineData("0", 0)] [InlineData("10", 1000)] [InlineData("10%", 1000)] [InlineData("10 %", 1000)]
        [InlineData("7,5", 750)] [InlineData("7.5", 750)] [InlineData("7.25", 725)] [InlineData("0,01", 1)] [InlineData("99,99", 9999)] [InlineData("99", 9900)] [InlineData(".5", 50)]
        public void Parses_valid_percent(string text, int bp)
        {
            Assert.True(Discounts.TryParsePercent(text, out var r));
            Assert.Equal(bp, r);
        }

        [Theory]
        [InlineData("abc")] [InlineData("-5")] [InlineData("100")] [InlineData("100,00")] [InlineData("150")] [InlineData("1.234")] [InlineData("1.2.3")] [InlineData("5.")] [InlineData(".")] [InlineData("1e2")]
        public void Rejects_invalid_percent(string text) => Assert.False(Discounts.TryParsePercent(text, out _));

        [Theory]
        [InlineData(1000, "10 %")] [InlineData(750, "7,5 %")] [InlineData(725, "7,25 %")] [InlineData(0, "0 %")] [InlineData(9999, "99,99 %")]
        public void Formats_percent(int bp, string text) => Assert.Equal(text, Discounts.FormatPercent(bp));

        [Fact]
        public void Calculates_and_rounds_half_up()
        {
            Assert.Equal(Money.FromTenge(1500), Discounts.Calculate(Money.FromTenge(15000), 1000));   // 10 %
            Assert.Equal(new Money(5), Discounts.Calculate(new Money(50), 1000));                      // 5,0
            Assert.Equal(new Money(1), Discounts.Calculate(new Money(5), 1000));                       // 0,5 → 1 (вверх)
            Assert.Equal(new Money(0), Discounts.Calculate(new Money(4), 1000));                       // 0,4 → 0
            Assert.Equal(Money.Zero, Discounts.Calculate(Money.FromTenge(1000), 0));
            Assert.Throws<ValidationException>(() => Discounts.Calculate(Money.FromTenge(1), 10000));
            Assert.Throws<ValidationException>(() => Discounts.Calculate(Money.FromTenge(1), -1));
        }

        [Fact]
        public void Allocation_sums_exactly_and_is_proportional()
        {
            var lines = new long[] { 100000, 33333, 66667 };   // 1000 + 333,33 + 666,67
            var total = 12345L;
            var a = Discounts.Allocate(lines, total);
            Assert.Equal(total, a.Sum());
            Assert.All(a.Zip(lines, (d, l) => new { d, l }), x => Assert.InRange(x.d, 0, x.l));
            Assert.True(a[0] > a[1]);
            Assert.Equal(new long[] { 0 }, Discounts.Allocate(new long[] { 500 }, 0));
            Assert.Equal(new long[] { 500 }, Discounts.Allocate(new long[] { 500 }, 500));
        }

        [Fact]
        public void Refund_amounts_of_partial_returns_add_up_to_paid_line_total()
        {
            // 3 шт. на 1 000,00 ₸ после скидки: 333,33 + 333,33 + 333,34
            var line = Money.FromTenge(1000);
            var a1 = Discounts.RefundAmount(line, 3, 0, 1);
            var a2 = Discounts.RefundAmount(line, 3, 1, 1);
            var a3 = Discounts.RefundAmount(line, 3, 2, 1);
            Assert.Equal(line, a1 + a2 + a3);
            Assert.Equal(line, Discounts.RefundAmount(line, 3, 0, 3));
            Assert.Equal(line, Discounts.RefundAmount(line, 3, 1, 2) + a1);
            Assert.Equal(Money.Zero, Discounts.RefundAmount(line, 0, 0, 1));
        }
    }

    public class DiscountSaleTests
    {
        private readonly FakeUsers _users = new FakeUsers();
        private readonly FakeAudit _audit = new FakeAudit();
        private readonly FakeClock _clock = new FakeClock();
        private readonly FakeCategories _cats = new FakeCategories();
        private readonly FakeItems _items = new FakeItems();
        private readonly FakeSales _sales = new FakeSales();
        private readonly FakeShifts _shifts = new FakeShifts();
        private readonly FakeSaleStore _store;
        private readonly User _owner, _cashier;
        private readonly CatalogItem _mouse, _cable;

        public DiscountSaleTests()
        {
            _store = new FakeSaleStore(_sales, _users, _items);
            _shifts.Sales = _sales; _shifts.Store = _store;
            _owner = new AuthService(_users, _audit, _clock, new LoginThrottle(_clock), 100).CreateOwner("O", "owner", "1234");
            _cashier = new UserService(_users, _audit, _clock, 100).CreateCashier(_owner, "Айдар", "aidar", "5678");
            new CatalogService(_cats, _items, _audit, _clock).SaveCategory(_owner, new Category { Name = "К" });
            _mouse = new CatalogItem { Name = "Мышь", CategoryId = 1, SalePrice = Money.FromTenge(5000), PurchasePrice = Money.FromTenge(3500), IsActive = true }; _mouse.Id = _items.Insert(_mouse);
            _cable = new CatalogItem { Name = "Кабель", CategoryId = 1, SalePrice = Money.FromTenge(1000), IsActive = true }; _cable.Id = _items.Insert(_cable);
            new ShiftService(_shifts, _audit, _clock).Open(_cashier, Money.Zero); // одна касса — одна смена
        }

        private SaleService Sales() => new SaleService(_items, _sales, _shifts, _audit, _clock);
        private RefundService Refunds() => new RefundService(_store, _store, _shifts, _audit, _clock);
        private AnalyticsService Analytics(FakeAnalytics repo) => new AnalyticsService(repo, _users);

        private Cart CartOf(int mouseQty, int cableQty, int bp)
        {
            var c = new Cart();
            c.Add(_mouse); c.SetQuantity(_mouse.Id, mouseQty);
            if (cableQty > 0) { c.Add(_cable); c.SetQuantity(_cable.Id, cableQty); }
            c.SetDiscountBasisPoints(bp);
            return c;
        }

        [Fact]
        public void Cart_shows_subtotal_discount_and_total()
        {
            var c = CartOf(3, 0, 1000); // 15 000, −10 %
            Assert.Equal(Money.FromTenge(15000), c.Subtotal);
            Assert.Equal(Money.FromTenge(1500), c.Discount);
            Assert.Equal(Money.FromTenge(13500), c.Total);
            c.Clear();
            Assert.Equal(0, c.DiscountBasisPoints); // после продажи скидка не «залипает»
            Assert.Throws<ValidationException>(() => c.SetDiscountBasisPoints(10000));
            Assert.Throws<ValidationException>(() => c.SetDiscountBasisPoints(-1));
        }

        [Fact]
        public void Cashier_can_apply_percent_discount_and_it_is_recorded()
        {
            var sale = Sales().Complete(_cashier, CartOf(3, 0, 1000), PaymentMethod.Cash);
            Assert.Equal(Money.FromTenge(15000), sale.Subtotal);
            Assert.Equal(1000, sale.DiscountBasisPoints);
            Assert.Equal(Money.FromTenge(1500), sale.Discount);
            Assert.Equal(Money.FromTenge(13500), sale.Total);
            Assert.Equal(sale.Total, sale.Items.Aggregate(Money.Zero, (t, i) => t + i.LineTotal)); // сумма строк = итог
            Assert.Equal(sale.Discount, sale.Items.Aggregate(Money.Zero, (t, i) => t + i.LineDiscount));
        }

        [Fact]
        public void Owner_can_also_apply_discount()
        {
            // Чтобы продавать самому, владелец закрывает смену кассира и открывает свою (Р20).
            new ShiftService(_shifts, _audit, _clock).Close(_cashier, Money.Zero);
            new ShiftService(_shifts, _audit, _clock).Open(_owner, Money.Zero);
            var sale = Sales().Complete(_owner, CartOf(1, 0, 750), PaymentMethod.KaspiTransfer);   // 7,5 % от 5 000 = 375
            Assert.Equal(Money.FromTenge(375), sale.Discount);
            Assert.Equal(Money.FromTenge(4625), sale.Total);
        }

        [Fact]
        public void No_discount_keeps_old_behaviour()
        {
            var sale = Sales().Complete(_cashier, CartOf(2, 1, 0), PaymentMethod.Cash);
            Assert.Equal(0, sale.DiscountBasisPoints); Assert.Equal(Money.Zero, sale.Discount);
            Assert.Equal(sale.Subtotal, sale.Total);
            Assert.Equal(Money.FromTenge(11000), sale.Total);
        }

        [Fact]
        public void Discount_is_spread_over_lines_exactly()
        {
            var sale = Sales().Complete(_cashier, CartOf(1, 3, 3333), PaymentMethod.Cash); // 8 000 − 33,33 % = 2 666,40
            Assert.Equal(sale.Discount, sale.Items.Aggregate(Money.Zero, (t, i) => t + i.LineDiscount));
            Assert.Equal(sale.Subtotal - sale.Discount, sale.Total);
            Assert.All(sale.Items, i => Assert.True(i.LineTotal.Minor > 0 && i.LineTotal.Minor <= i.LineSubtotal.Minor));
        }

        [Fact]
        public void Discount_is_recomputed_from_catalog_prices_not_trusted_from_ui()
        {
            var cart = CartOf(1, 0, 1000);
            cart.Lines[0].UnitPrice = Money.FromTenge(1);       // подмена цены в UI
            var sale = Sales().Complete(_cashier, cart, PaymentMethod.Cash);
            Assert.Equal(Money.FromTenge(4500), sale.Total);
        }

        [Fact]
        public void Cash_drawer_counts_discounted_amount()
        {
            Sales().Complete(_cashier, CartOf(2, 0, 1000), PaymentMethod.Cash);   // 9 000
            var shift = _shifts.GetOpenForUser(_cashier.Id);
            Assert.Equal(Money.FromTenge(9000), new ShiftService(_shifts, _audit, _clock).Expected(shift));
        }

        [Fact]
        public void Refund_returns_what_was_actually_paid()
        {
            var sale = Sales().Complete(_cashier, CartOf(3, 0, 1000), PaymentMethod.KaspiTransfer);   // 13 500 за 3 шт. = 4 500 за штуку
            var item = sale.Items[0].Id;
            var r1 = Refunds().Refund(_owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = item, Quantity = 1 } }, "брак");
            Assert.Equal(Money.FromTenge(4500), r1.Amount);                                  // не 5 000
            var r2 = Refunds().RefundFull(_owner, sale.Id, "остаток");
            Assert.Equal(Money.FromTenge(9000), r2.Amount);
            Assert.Equal(sale.Total, r1.Amount + r2.Amount);                                  // всего возвращено ровно оплаченное
            Assert.Equal(RefundStatus.Full, new SaleQueryService(_store).GetDetails(_owner, sale.Id).Status);
        }

        [Fact]
        public void Refund_with_awkward_rounding_never_exceeds_paid_total()
        {
            var sale = Sales().Complete(_cashier, CartOf(3, 0, 3333), PaymentMethod.KaspiTransfer);   // 15 000 − 33,33 % = 10 000,50
            var id = sale.Items[0].Id; var sum = Money.Zero;
            for (var i = 0; i < 3; i++)
                sum = sum + Refunds().Refund(_owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = id, Quantity = 1 } }, "по штуке").Amount;
            Assert.Equal(sale.Total, sum);
        }

        [Fact]
        public void History_summary_shows_discount()
        {
            Sales().Complete(_cashier, CartOf(3, 0, 1000), PaymentMethod.Cash);
            Sales().Complete(_cashier, CartOf(1, 0, 0), PaymentMethod.Cash);
            var rows = new SaleQueryService(_store).Search(_owner, new SaleFilter());
            var discounted = rows.Single(r => r.HasDiscount);
            Assert.Equal(1000, discounted.DiscountBasisPoints);
            Assert.Equal(Money.FromTenge(1500), discounted.Discount);
            Assert.Equal(Money.FromTenge(15000), discounted.Subtotal);
            Assert.Equal(Money.FromTenge(13500), discounted.Total);
            Assert.False(rows.Single(r => !r.HasDiscount).HasDiscount);
        }

        [Fact]
        public void Analytics_revenue_is_net_of_discounts_and_discounts_are_reported()
        {
            var repo = new FakeAnalytics();
            // 3 мыши по 5 000, скидка 10 % → оплачено 13 500, скидка 1 500 (500 на штуку)
            repo.Sales.Add(new SaleLineFact { SaleId = 1, CreatedAt = _clock.UtcNow, CashierId = 2, Method = PaymentMethod.Cash, ItemId = 1, ItemName = "Мышь", CategoryId = 1, CategoryName = "К",
                Quantity = 3, LineTotal = Money.FromTenge(13500), UnitCost = Money.FromTenge(3500), Discount = Money.FromTenge(1500) });
            repo.Sales.Add(new SaleLineFact { SaleId = 2, CreatedAt = _clock.UtcNow, CashierId = 2, Method = PaymentMethod.Cash, ItemId = 2, ItemName = "Кабель", CategoryId = 1, CategoryName = "К",
                Quantity = 1, LineTotal = Money.FromTenge(1000), Discount = Money.Zero });
            var o = Analytics(repo).Overview(_owner, DateRange.Today(_clock.UtcNow.ToLocalTime()));
            Assert.Equal(Money.FromTenge(14500), o.Revenue);
            Assert.Equal(Money.FromTenge(1500), o.DiscountsTotal);
            Assert.Equal(1, o.DiscountedSalesCount);
            // прибыль считается от фактически полученного: 13 500 − 3×3 500 = 3 000
            Assert.Equal(Money.FromTenge(3000), o.Profit.Value);
        }

        [Fact]
        public void Out_of_range_discount_rejected_by_service_even_if_cart_bypassed()
        {
            var c = CartOf(1, 0, 0);
            Assert.Throws<ValidationException>(() => c.SetDiscountBasisPoints(10000));
            Assert.Equal(Money.FromTenge(5000), Sales().Complete(_cashier, c, PaymentMethod.Cash).Total);
        }
    }
}
