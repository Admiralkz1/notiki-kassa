using System;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class DateRangeTests
    {
        [Fact]
        public void Today_covers_exactly_one_local_day()
        {
            var r = DateRange.Today(new DateTime(2026, 11, 18, 15, 30, 0));
            Assert.Equal(TimeSpan.FromHours(24), r.ToUtc - r.FromUtc);
        }

        [Fact]
        public void Week_starts_on_monday()
        {
            // 18.11.2026 — среда → неделя с 16.11 (понедельник), 3 дня.
            var r = DateRange.CurrentWeek(new DateTime(2026, 11, 18));
            Assert.Equal(DateRange.Custom(new DateTime(2026, 11, 16), new DateTime(2026, 11, 18)).FromUtc, r.FromUtc);
            // воскресенье: неделя начинается за 6 дней
            var sun = DateRange.CurrentWeek(new DateTime(2026, 11, 22));
            Assert.Equal(DateRange.Custom(new DateTime(2026, 11, 16), new DateTime(2026, 11, 22)).FromUtc, sun.FromUtc);
        }

        [Fact]
        public void Custom_rejects_reversed_dates() =>
            Assert.Throws<ValidationException>(() => DateRange.Custom(new DateTime(2026, 11, 20), new DateTime(2026, 11, 19)));

        [Fact]
        public void Previous_month_handles_january()
        {
            var r = DateRange.PreviousMonth(new DateTime(2027, 1, 15));
            Assert.Equal(DateRange.Custom(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31)).FromUtc, r.FromUtc);
            Assert.Equal(DateRange.Custom(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31)).ToUtc, r.ToUtc);
        }
    }

    public class RefundShiftTests
    {
        private readonly FakeUsers _users = new FakeUsers();
        private readonly FakeAudit _audit = new FakeAudit();
        private readonly FakeClock _clock = new FakeClock();
        private readonly FakeCategories _cats = new FakeCategories();
        private readonly FakeItems _items = new FakeItems();
        private readonly FakeSales _sales = new FakeSales();
        private readonly FakeShifts _shifts = new FakeShifts();
        private readonly FakeSaleStore _store;
        private readonly User _owner, _cashier, _cashier2;
        private readonly CatalogItem _mouse;

        public RefundShiftTests()
        {
            _store = new FakeSaleStore(_sales, _users, _items);
            _shifts.Sales = _sales; _shifts.Store = _store;
            _owner = new AuthService(_users, _audit, _clock, new LoginThrottle(_clock), 100).CreateOwner("O", "owner", "1234");
            var us = new UserService(_users, _audit, _clock, 100);
            _cashier = us.CreateCashier(_owner, "Айдар", "aidar", "5678");
            _cashier2 = us.CreateCashier(_owner, "Мадина", "madina", "5678");
            new CatalogService(_cats, _items, _audit, _clock).SaveCategory(_owner, new Category { Name = "Мыши" });
            _mouse = new CatalogItem { Name = "Мышь", CategoryId = 1, SalePrice = Money.FromTenge(5000), IsActive = true };
            _mouse.Id = _items.Insert(_mouse);
        }

        private SaleService Sales() => new SaleService(_items, _sales, _shifts, _audit, _clock);
        private ShiftService Shifts() => new ShiftService(_shifts, _audit, _clock);
        private RefundService Refunds() => new RefundService(_store, _store, _shifts, _audit, _clock);
        private SaleQueryService Query() => new SaleQueryService(_store);

        private Sale Sell(User u, int qty, PaymentMethod m)
        {
            var c = new Cart(); c.Add(_mouse); c.SetQuantity(_mouse.Id, qty);
            return Sales().Complete(u, c, m);
        }

        // ---- возвраты ----
        [Fact]
        public void Cashier_cannot_refund()
        {
            Shifts().Open(_cashier, Money.Zero);
            var sale = Sell(_cashier, 1, PaymentMethod.Cash);
            Assert.Throws<AccessDeniedException>(() => Refunds().RefundFull(_cashier, sale.Id, "брак"));
        }

        [Fact]
        public void Reason_is_required()
        {
            Shifts().Open(_cashier, Money.Zero); // одна касса — одна смена: владелец возвращает в смене кассира
            var sale = Sell(_cashier, 1, PaymentMethod.Cash);
            Assert.Throws<ValidationException>(() => Refunds().RefundFull(_owner, sale.Id, "  "));
        }

        [Fact]
        public void Partial_then_more_within_limit_then_over_limit_rejected()
        {
            Shifts().Open(_cashier, Money.Zero); // одна касса — одна смена: владелец возвращает в смене кассира
            var sale = Sell(_cashier, 3, PaymentMethod.KaspiTransfer);
            var itemId = sale.Items[0].Id;
            Refunds().Refund(_owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = itemId, Quantity = 1 } }, "брак");
            Assert.Equal(RefundStatus.Partial, Query().GetDetails(_owner, sale.Id).Status);
            Assert.Throws<ValidationException>(() =>
                Refunds().Refund(_owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = itemId, Quantity = 3 } }, "ещё"));
            Refunds().Refund(_owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = itemId, Quantity = 2 } }, "ещё");
            var d = Query().GetDetails(_owner, sale.Id);
            Assert.Equal(RefundStatus.Full, d.Status);
            Assert.Equal(Money.FromTenge(15000), d.RefundedTotal);
            Assert.Throws<ValidationException>(() => Refunds().RefundFull(_owner, sale.Id, "ещё раз"));
        }

        [Fact]
        public void Duplicate_lines_are_summed_before_limit_check()
        {
            Shifts().Open(_cashier, Money.Zero); // одна касса — одна смена: владелец возвращает в смене кассира
            var sale = Sell(_cashier, 2, PaymentMethod.KaspiTransfer);
            var id = sale.Items[0].Id;
            Assert.Throws<ValidationException>(() => Refunds().Refund(_owner, sale.Id,
                new[] { new RefundLineRequest { SaleItemId = id, Quantity = 2 }, new RefundLineRequest { SaleItemId = id, Quantity = 1 } }, "x"));
            Assert.Empty(_store.Refunds);
        }

        [Fact]
        public void Refund_amount_uses_price_at_sale_time_and_validates_quantity()
        {
            Shifts().Open(_cashier, Money.Zero);
            var sale = Sell(_cashier, 2, PaymentMethod.KaspiTransfer);
            _mouse.SalePrice = Money.FromTenge(9999); // цену потом поменяли
            var r = Refunds().Refund(_owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1 } }, "брак");
            Assert.Equal(Money.FromTenge(5000), r.Amount);
            Assert.Equal(PaymentMethod.KaspiTransfer, r.PaymentMethod);
            Assert.Throws<ValidationException>(() =>
                Refunds().Refund(_owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 0 } }, "x"));
            Assert.Throws<ValidationException>(() => Refunds().Refund(_owner, sale.Id, new RefundLineRequest[0], "x"));
            Assert.Throws<ValidationException>(() =>
                Refunds().Refund(_owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = 9999, Quantity = 1 } }, "x"));
        }

        [Fact]
        public void Cash_refund_requires_an_open_shift_on_the_terminal_but_card_refund_does_not()
        {
            var shift = Shifts().Open(_cashier, Money.Zero);
            var cash = Sell(_cashier, 1, PaymentMethod.Cash);
            var card = Sell(_cashier, 1, PaymentMethod.KaspiTransfer);
            Shifts().Close(_cashier, Money.FromTenge(5000));
            Assert.Throws<ValidationException>(() => Refunds().RefundFull(_owner, cash.Id, "брак")); // смены на кассе нет
            var r = Refunds().RefundFull(_owner, card.Id, "брак");
            Assert.Null(r.ShiftId);
        }

        [Fact]
        public void Owner_cannot_open_own_shift_while_cashiers_shift_is_open()
        {
            Shifts().Open(_cashier, Money.Zero);
            Assert.Throws<ValidationException>(() => Shifts().Open(_owner, Money.Zero));
            Assert.Throws<ValidationException>(() => Shifts().Open(_cashier2, Money.Zero));
        }

        // ---- наличные в смене ----
        [Fact]
        public void Expected_cash_formula_includes_movements_and_cash_refunds()
        {
            var shiftC = Shifts().Open(_cashier, Money.FromTenge(10000));
            var cash = Sell(_cashier, 3, PaymentMethod.Cash);   // +15 000 в смене кассира
            Sell(_cashier, 2, PaymentMethod.KaspiTransfer);              // не наличные
            Shifts().CashIn(_cashier, Money.FromTenge(2000), "размен");
            Shifts().CashOut(_cashier, Money.FromTenge(500), "инкассация");
            Assert.Equal(Money.FromTenge(26500), Shifts().Expected(shiftC));

            // Возврат наличными владелец проводит в ТЕКУЩЕЙ смене кассы (кассира): деньги уходят из того же ящика (Р20).
            var r = Refunds().Refund(_owner, cash.Id, new[] { new RefundLineRequest { SaleItemId = cash.Items[0].Id, Quantity = 1 } }, "брак");
            Assert.Equal(shiftC.Id, r.ShiftId);
            Assert.Equal(_owner.Id, r.UserId); // исполнитель — владелец
            Assert.Equal(Money.FromTenge(21500), Shifts().Expected(shiftC));

            // Изъятие владельца тоже идёт в смену кассы, исполнитель — владелец.
            var m = Shifts().CashOut(_owner, Money.FromTenge(1500), "инкассация владельцем");
            Assert.Equal(shiftC.Id, m.ShiftId);
            Assert.Equal(_owner.Id, m.UserId);
            Assert.Equal(Money.FromTenge(20000), Shifts().Expected(shiftC));
        }

        [Fact]
        public void Cash_out_more_than_available_is_rejected()
        {
            Shifts().Open(_cashier, Money.FromTenge(1000));
            Assert.Throws<ValidationException>(() => Shifts().CashOut(_cashier, Money.FromTenge(1001), "x"));
            Shifts().CashOut(_cashier, Money.FromTenge(1000), "x"); // ровно всё — можно
        }

        [Fact]
        public void Movement_needs_reason_positive_amount_and_open_shift()
        {
            Assert.Throws<ValidationException>(() => Shifts().CashIn(_cashier, Money.FromTenge(1), "x")); // нет смены
            Shifts().Open(_cashier, Money.Zero);
            Assert.Throws<ValidationException>(() => Shifts().CashIn(_cashier, Money.Zero, "x"));
            Assert.Throws<ValidationException>(() => Shifts().CashIn(_cashier, Money.FromTenge(1), " "));
            var m = Shifts().CashIn(_cashier, Money.FromTenge(1), "размен");
            Assert.Equal(_cashier.Id, m.UserId);
        }

        [Fact]
        public void Cashier_sees_movements_only_of_own_open_shift_owner_sees_all()
        {
            var sc = Shifts().Open(_cashier, Money.Zero);
            Shifts().Close(_cashier, Money.Zero);
            var so = Shifts().Open(_owner, Money.Zero);
            Assert.Throws<AccessDeniedException>(() => Shifts().Movements(_cashier, so.Id));
            Assert.Throws<AccessDeniedException>(() => Shifts().Movements(_cashier, sc.Id)); // своя, но уже закрытая
            Assert.Empty(Shifts().Movements(_owner, sc.Id));
            Assert.Throws<AccessDeniedException>(() => Shifts().ListAll(_cashier));
            Assert.Equal(2, Shifts().ListAll(_owner).Count);
        }

        // ---- история и права ----
        [Fact]
        public void Cashier_sees_only_own_sales_and_cannot_open_foreign_details()
        {
            Shifts().Open(_cashier, Money.Zero);
            var mine = Sell(_cashier, 1, PaymentMethod.Cash);
            Shifts().Close(_cashier, Money.FromTenge(5000)); // кассиры работают последовательно
            Shifts().Open(_cashier2, Money.Zero);
            var foreign = Sell(_cashier2, 1, PaymentMethod.Cash);

            var list = Query().Search(_cashier, new SaleFilter { CashierId = _cashier2.Id }); // попытка подставить чужого
            Assert.Single(list);
            Assert.Equal(mine.Id, list[0].Id);
            Assert.Throws<ValidationException>(() => Query().GetDetails(_cashier, foreign.Id));
            Assert.Equal(2, Query().Search(_owner, new SaleFilter()).Count);
            Assert.Single(Query().Search(_owner, new SaleFilter { CashierId = _cashier2.Id }));
        }

        [Fact]
        public void Filters_by_period_item_and_category()
        {
            Shifts().Open(_cashier, Money.Zero);
            Sell(_cashier, 1, PaymentMethod.Cash);
            var now = _clock.UtcNow.ToLocalTime();
            Assert.Single(Query().Search(_owner, new SaleFilter { Range = DateRange.Today(now) }));
            Assert.Empty(Query().Search(_owner, new SaleFilter { Range = DateRange.Yesterday(now) }));
            Assert.Single(Query().Search(_owner, new SaleFilter { CatalogItemId = _mouse.Id }));
            Assert.Empty(Query().Search(_owner, new SaleFilter { CatalogItemId = 999 }));
            Assert.Single(Query().Search(_owner, new SaleFilter { CategoryId = 1 }));
            Assert.Empty(Query().Search(_owner, new SaleFilter { CategoryId = 2 }));
        }

        [Fact]
        public void Summary_counts_sold_units_not_just_lines()
        {
            Shifts().Open(_cashier, Money.Zero);
            Sell(_cashier, 3, PaymentMethod.Cash);
            var s = Query().Search(_owner, new SaleFilter())[0];
            Assert.Equal(1, s.ItemCount);
            Assert.Equal(3, s.UnitCount);
        }

        [Fact]
        public void Summary_status_is_derived_from_refunds()
        {
            Shifts().Open(_cashier, Money.Zero);
            var sale = Sell(_cashier, 2, PaymentMethod.KaspiTransfer);
            Assert.Equal(RefundStatus.None, Query().Search(_owner, new SaleFilter())[0].Status);
            Refunds().Refund(_owner, sale.Id, new[] { new RefundLineRequest { SaleItemId = sale.Items[0].Id, Quantity = 1 } }, "x");
            Assert.Equal(RefundStatus.Partial, Query().Search(_owner, new SaleFilter())[0].Status);
            Assert.Equal("Частично возвращена", RefundStatusRules.Title(RefundStatus.Partial));
        }
    }
}
