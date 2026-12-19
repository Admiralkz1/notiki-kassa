using System;
using System.Collections.Generic;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class FakeAnalytics : IAnalyticsRepository
    {
        public List<SaleLineFact> Sales = new List<SaleLineFact>();
        public List<RefundLineFact> Refunds = new List<RefundLineFact>();
        public IList<SaleLineFact> SaleLines(DateRange r) => Sales.Where(s => s.CreatedAt >= r.FromUtc && s.CreatedAt < r.ToUtc).ToList();
        public IList<RefundLineFact> RefundLines(DateRange r) => Refunds.Where(s => s.CreatedAt >= r.FromUtc && s.CreatedAt < r.ToUtc).ToList();
    }

    public class AnalyticsTests
    {
        private readonly FakeAnalytics _repo = new FakeAnalytics();
        private readonly FakeUsers _users = new FakeUsers();
        private readonly User _owner = new User { Id = 1, Role = Role.Owner, IsActive = true, Name = "Владелец" };
        private readonly User _cashier = new User { Id = 2, Role = Role.Cashier, IsActive = true, Name = "Айдар" };
        private static readonly DateTime Day = new DateTime(2026, 11, 18); // локальная дата

        public AnalyticsTests() { _users.Items.Add(_owner); _users.Items.Add(_cashier); _users.Items.Add(new User { Id = 3, Role = Role.Cashier, IsActive = true, Name = "Мадина" }); }
        private AnalyticsService Svc() => new AnalyticsService(_repo, _users);
        private DateRange Today => DateRange.Today(Day);
        private static DateTime At(int day, int hour) => new DateTime(2026, 11, day, hour, 30, 0, DateTimeKind.Local).ToUniversalTime();

        private SaleLineFact Line(long sale, DateTime when, long item, string name, long cat, string catName, int qty, long price, long? cost = null, long cashier = 2, PaymentMethod m = PaymentMethod.Cash)
            => new SaleLineFact { SaleId = sale, CreatedAt = when, CashierId = cashier, Method = m, ItemId = item, ItemName = name, CategoryId = cat, CategoryName = catName,
                Quantity = qty, LineTotal = Money.FromTenge(price * qty), UnitCost = cost.HasValue ? Money.FromTenge(cost.Value) : (Money?)null };

        private RefundLineFact Refund(long id, long sale, DateTime when, long item, string name, long cat, int qty, long price, long? cost = null, long cashier = 2)
            => new RefundLineFact { RefundId = id, SaleId = sale, CreatedAt = when, SaleCashierId = cashier, Method = PaymentMethod.Cash, ItemId = item, ItemName = name, CategoryId = cat,
                CategoryName = "К", Quantity = qty, Amount = Money.FromTenge(price * qty), UnitCost = cost.HasValue ? Money.FromTenge(cost.Value) : (Money?)null };

        [Fact]
        public void Payments_use_discounted_lines_and_actual_refund_method_in_period()
        {
            _repo.Sales.Add(Line(1, At(18, 9), 1, "A", 1, "X", 1, 200, m: PaymentMethod.Qr));
            _repo.Sales.Add(Line(1, At(18, 9), 2, "B", 1, "X", 1, 300, m: PaymentMethod.Qr));
            var refund = Refund(2, 1, At(18, 10), 1, "A", 1, 1, 200);
            refund.Method = PaymentMethod.KaspiTransfer;
            _repo.Refunds.Add(refund);
            var overview = Svc().Overview(_owner, Today);
            Assert.Equal(Money.FromTenge(500), overview.Payments.Single(x => x.Method == PaymentMethod.Qr).Net);
            Assert.Equal(-Money.FromTenge(200).Minor, overview.Payments.Single(x => x.Method == PaymentMethod.KaspiTransfer).Net.Minor);
            Assert.Equal(overview.NetRevenue.Minor, overview.Payments.Sum(x => x.Net.Minor));
        }

        [Fact]
        public void Cashier_has_no_access_to_analytics()
        {
            Assert.Throws<AccessDeniedException>(() => Svc().Overview(_cashier, Today));
            Assert.Throws<AccessDeniedException>(() => Svc().Series(_cashier, Today, Metric.Revenue));
            Assert.Throws<AccessDeniedException>(() => Svc().RankItems(_cashier, Today));
            Assert.Throws<AccessDeniedException>(() => Svc().Categories(_cashier, Today));
            Assert.Throws<AccessDeniedException>(() => Svc().Cashiers(_cashier, Today));
        }

        [Fact]
        public void Overview_counts_net_revenue_and_average_check()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 3, 5000));
            _repo.Sales.Add(Line(1, At(18, 10), 2, "Кабель", 2, "Кабели", 1, 1000));    // одна продажа, 2 строки: 16 000
            _repo.Sales.Add(Line(2, At(18, 12), 1, "Мышь", 1, "Мыши", 1, 5000));       // 5 000
            _repo.Refunds.Add(Refund(1, 1, At(18, 13), 1, "Мышь", 1, 1, 5000));       // −5 000
            var o = Svc().Overview(_owner, Today);
            Assert.Equal(Money.FromTenge(21000), o.Revenue);
            Assert.Equal(2, o.SalesCount);
            Assert.Equal(5, o.Units);
            Assert.Equal(1, o.RefundsCount);
            Assert.Equal(1, o.RefundedUnits);
            Assert.Equal(Money.FromTenge(5000), o.RefundsAmount);
            Assert.Equal(Money.FromTenge(16000), o.NetRevenue);
            Assert.Equal(Money.FromTenge(10500), o.AverageCheck);
        }

        [Fact]
        public void Empty_period_has_zeros_and_no_average()
        {
            var o = Svc().Overview(_owner, Today);
            Assert.Equal(Money.Zero, o.Revenue); Assert.Equal(0, o.SalesCount); Assert.Null(o.AverageCheck);
            Assert.Null(o.Profit.Value);
        }

        [Fact]
        public void Out_of_period_data_is_excluded()
        {
            _repo.Sales.Add(Line(1, At(17, 23), 1, "Мышь", 1, "Мыши", 1, 5000)); // вчера
            _repo.Sales.Add(Line(2, At(19, 0), 1, "Мышь", 1, "Мыши", 1, 5000));  // завтра
            Assert.Equal(0, Svc().Overview(_owner, Today).SalesCount);
        }

        // ---- прибыль ----
        [Fact]
        public void Profit_is_not_calculated_when_no_costs_and_not_zero()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 2, 5000));
            var p = Svc().Overview(_owner, Today).Profit;
            Assert.Null(p.Value);
            Assert.Equal("Не рассчитана", p.Text);
        }

        [Fact]
        public void Profit_uses_snapshot_cost_subtracts_refunds_and_flags_partial()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 3, 5000, cost: 3500));    // 3 × 1500 = 4500
            _repo.Refunds.Add(Refund(1, 1, At(18, 12), 1, "Мышь", 1, 1, 5000, cost: 3500));     // −1500
            var full = Svc().Overview(_owner, Today).Profit;
            Assert.Equal(Money.FromTenge(3000), full.Value);
            Assert.False(full.IsPartial);

            _repo.Sales.Add(Line(2, At(18, 11), 2, "Кабель", 2, "Кабели", 1, 1000)); // без закупки
            var partial = Svc().Overview(_owner, Today).Profit;
            Assert.Equal(Money.FromTenge(3000), partial.Value);
            Assert.True(partial.IsPartial);
            Assert.Contains("частично", partial.Text);
        }

        // ---- группировка графика ----
        [Fact]
        public void Granularity_follows_period_length()
        {
            Assert.Equal(Granularity.Hour, AnalyticsService.GranularityFor(Today));
            Assert.Equal(Granularity.Day, AnalyticsService.GranularityFor(DateRange.CurrentWeek(Day)));
            Assert.Equal(Granularity.Day, AnalyticsService.GranularityFor(DateRange.LastDays(Day, 30)));
            Assert.Equal(Granularity.Month, AnalyticsService.GranularityFor(DateRange.Custom(new DateTime(2026, 1, 1), new DateTime(2026, 11, 18))));
        }

        [Fact]
        public void Today_series_has_24_hour_buckets_with_zeros()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 3, 5000));
            _repo.Sales.Add(Line(2, At(18, 10), 1, "Мышь", 1, "Мыши", 1, 5000));
            _repo.Sales.Add(Line(3, At(18, 15), 1, "Мышь", 1, "Мыши", 2, 5000));
            var rev = Svc().Series(_owner, Today, Metric.Revenue);
            Assert.Equal(24, rev.Count);
            Assert.Equal("10:00", rev[10].Label);
            Assert.Equal(Money.FromTenge(20000).Minor, rev[10].Value);
            Assert.Equal(0, rev[11].Value);
            Assert.Equal(Money.FromTenge(10000).Minor, rev[15].Value);
            Assert.Equal(4, Svc().Series(_owner, Today, Metric.Units)[10].Value);
            Assert.Equal(2, Svc().Series(_owner, Today, Metric.SalesCount)[10].Value);
        }

        [Fact]
        public void Sales_count_does_not_double_count_multi_line_sales()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 1, 5000));
            _repo.Sales.Add(Line(1, At(18, 10), 2, "Кабель", 2, "Кабели", 1, 1000));
            Assert.Equal(1, Svc().Series(_owner, Today, Metric.SalesCount)[10].Value);
        }

        [Fact]
        public void Week_series_is_daily_and_month_range_series_is_monthly()
        {
            _repo.Sales.Add(Line(1, At(16, 10), 1, "Мышь", 1, "Мыши", 1, 5000));
            _repo.Sales.Add(Line(2, At(18, 10), 1, "Мышь", 1, "Мыши", 2, 5000));
            var week = Svc().Series(_owner, DateRange.CurrentWeek(Day), Metric.Units);
            Assert.Equal(3, week.Count);                 // пн, вт, ср
            Assert.Equal("16.11", week[0].Label);
            Assert.Equal(1, week[0].Value); Assert.Equal(0, week[1].Value); Assert.Equal(2, week[2].Value);

            var year = DateRange.Custom(new DateTime(2026, 1, 1), new DateTime(2026, 11, 30));
            var months = Svc().Series(_owner, year, Metric.Units);
            Assert.Equal(11, months.Count);
            Assert.Equal("11.2026", months[10].Label);
            Assert.Equal(3, months[10].Value);
        }

        // ---- товары ----
        [Fact]
        public void Items_are_ranked_by_units_then_revenue_with_previous_period_change()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 3, 5000));
            _repo.Sales.Add(Line(2, At(18, 11), 2, "Кабель", 2, "Кабели", 5, 1000));
            _repo.Sales.Add(Line(3, At(18, 12), 3, "Клава", 3, "Клавиатуры", 3, 8000));  // столько же шт., что и мышь, но выручка больше
            _repo.Sales.Add(Line(4, At(17, 12), 1, "Мышь", 1, "Мыши", 2, 5000));        // вчера = предыдущий период
            _repo.Refunds.Add(Refund(1, 1, At(18, 13), 1, "Мышь", 1, 1, 5000));
            var ranked = Svc().RankItems(_owner, Today);
            Assert.Equal(new[] { "Кабель", "Клава", "Мышь" }, ranked.Select(r => r.Name).ToArray());
            Assert.Equal(new[] { 1, 2, 3 }, ranked.Select(r => r.Rank).ToArray());
            var mouse = ranked.Single(r => r.ItemId == 1);
            Assert.Equal(3, mouse.Units); Assert.Equal(1, mouse.SalesCount);
            Assert.Equal(1, mouse.RefundedUnits);
            Assert.Equal(Money.FromTenge(10000), mouse.NetRevenue);
            Assert.Equal(2, mouse.PreviousUnits);
            Assert.Equal(Money.FromTenge(10000), mouse.PreviousRevenue);
        }

        [Fact]
        public void Single_item_with_no_sales_returns_zeros_but_keeps_previous_period()
        {
            _repo.Sales.Add(Line(4, At(17, 12), 1, "Мышь", 1, "Мыши", 2, 5000));
            var s = Svc().Item(_owner, 1, "Мышь", Today);
            Assert.Equal(0, s.Units); Assert.Equal(2, s.PreviousUnits);
            Assert.Null(s.Profit.Value);
            Assert.Equal("Мышь", s.Name);
        }

        [Fact]
        public void Item_series_filters_by_item()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 3, 5000));
            _repo.Sales.Add(Line(2, At(18, 10), 2, "Кабель", 2, "Кабели", 5, 1000));
            Assert.Equal(3, Svc().ItemSeries(_owner, 1, Today, Metric.Units)[10].Value);
        }

        // ---- категории ----
        [Fact]
        public void Category_shares_sum_to_one()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 3, 5000));      // 15 000
            _repo.Sales.Add(Line(2, At(18, 11), 2, "Кабель", 2, "Кабели", 5, 1000));  // 5 000
            var cats = Svc().Categories(_owner, Today);
            Assert.Equal("Мыши", cats[0].Name);
            Assert.Equal(0.75m, cats[0].Share); Assert.Equal(0.25m, cats[1].Share);
            Assert.Equal(1m, cats.Sum(c => c.Share));
            Assert.Equal(5, cats[1].Units);
            Assert.Empty(new AnalyticsService(new FakeAnalytics(), _users).Categories(_owner, Today));
        }

        // ---- кассиры ----
        [Fact]
        public void Cashier_stats_include_average_check_refunds_and_payment_split()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 1, 5000, cashier: 2, m: PaymentMethod.Cash));
            _repo.Sales.Add(Line(2, At(18, 11), 1, "Мышь", 1, "Мыши", 3, 5000, cashier: 2, m: PaymentMethod.KaspiTransfer));  // 15 000
            _repo.Sales.Add(Line(3, At(18, 12), 2, "Кабель", 2, "Кабели", 1, 1000, cashier: 3, m: PaymentMethod.Cash));
            _repo.Refunds.Add(Refund(1, 1, At(18, 14), 1, "Мышь", 1, 1, 5000, cashier: 2)); // возврат продажи Айдара, оформил владелец
            var list = Svc().Cashiers(_owner, Today);
            Assert.Equal(new[] { "Айдар", "Мадина" }, list.Select(c => c.Name).ToArray());
            var a = list[0];
            Assert.Equal(2, a.SalesCount);
            Assert.Equal(Money.FromTenge(20000), a.Revenue);
            Assert.Equal(Money.FromTenge(10000), a.AverageCheck);
            Assert.Equal(1, a.RefundsCount); Assert.Equal(Money.FromTenge(5000), a.RefundsAmount);
            Assert.Equal(2, a.Payments.Count);
            Assert.Equal(Money.FromTenge(15000), a.Payments.Single(p => p.Method == PaymentMethod.KaspiTransfer).Amount);
            Assert.Equal(0, list[1].RefundsCount);
        }

        [Fact]
        public void Average_check_rounds_to_minimal_unit()
        {
            _repo.Sales.Add(Line(1, At(18, 10), 1, "Мышь", 1, "Мыши", 1, 100));
            _repo.Sales.Add(Line(2, At(18, 10), 1, "Мышь", 1, "Мыши", 1, 100));
            _repo.Sales.Add(Line(3, At(18, 10), 1, "Мышь", 1, "Мыши", 1, 101));
            Assert.Equal(new Money(10033), Svc().Overview(_owner, Today).AverageCheck); // 30 100 тенге / 3 = 100,33
        }
    }
}
