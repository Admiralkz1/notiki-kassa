using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Core.Services
{
    /// <summary>Аналитика продаж. Только владелец (Permission.ViewAnalytics). Выручка — по завершённым продажам, возвраты вычитаются в чистой выручке.</summary>
    public class AnalyticsService
    {
        private readonly IAnalyticsRepository _repo;
        private readonly IUserRepository _users;

        public AnalyticsService(IAnalyticsRepository repo, IUserRepository users) { _repo = repo; _users = users; }

        // ---------- период ----------
        /// <summary>Сегодня → часы; до ~3 месяцев → дни; дальше → месяцы.</summary>
        public static Granularity GranularityFor(DateRange r)
        {
            var span = r.ToUtc - r.FromUtc;
            if (span <= TimeSpan.FromHours(25)) return Granularity.Hour;
            if (span <= TimeSpan.FromDays(93)) return Granularity.Day;
            return Granularity.Month;
        }

        /// <summary>Предыдущий период такой же длины, примыкающий к началу текущего.</summary>
        public static DateRange Previous(DateRange r) => new DateRange(r.FromUtc - (r.ToUtc - r.FromUtc), r.FromUtc);

        // ---------- общая статистика ----------
        public OverviewStats Overview(User actor, DateRange range)
        {
            Permissions.Require(actor, Permission.ViewAnalytics);
            var sales = _repo.SaleLines(range); var refunds = _repo.RefundLines(range);
            return BuildOverview(sales, refunds);
        }

        internal static OverviewStats BuildOverview(IList<SaleLineFact> sales, IList<RefundLineFact> refunds)
        {
            var revenue = Sum(sales.Select(s => s.LineTotal));
            var refunded = Sum(refunds.Select(r => r.Amount));
            var count = sales.Select(s => s.SaleId).Distinct().Count();
            return new OverviewStats
            {
                Payments = PaymentMethods.Selectable.Concat(sales.Select(x => x.Method)).Concat(refunds.Select(x => x.Method))
                    .Distinct().Select(method => new PaymentTotals
                    {
                        Method = method,
                        Sales = Sum(sales.Where(x => x.Method == method).Select(x => x.LineTotal)),
                        Refunds = Sum(refunds.Where(x => x.Method == method).Select(x => x.Amount))
                    }).ToList(),
                Revenue = revenue, SalesCount = count, Units = sales.Sum(s => s.Quantity),
                RefundsCount = refunds.Select(r => r.RefundId).Distinct().Count(), RefundsAmount = refunded,
                RefundedUnits = refunds.Sum(r => r.Quantity), NetRevenue = revenue - refunded,
                AverageCheck = Average(revenue, count), Profit = BuildProfit(sales, refunds),
                DiscountsTotal = Sum(sales.Select(s => s.Discount)),
                DiscountedSalesCount = sales.Where(s => s.Discount.Minor > 0).Select(s => s.SaleId).Distinct().Count()
            };
        }

        /// <summary>Валовая прибыль по закупке, зафиксированной в строке продажи. Не бухгалтерская прибыль.</summary>
        internal static ProfitInfo BuildProfit(IEnumerable<SaleLineFact> sales, IEnumerable<RefundLineFact> refunds)
        {
            var salesList = sales.ToList();
            var withCost = salesList.Where(s => s.UnitCost.HasValue).ToList();
            if (withCost.Count == 0) return new ProfitInfo { Value = null };
            long profit = withCost.Sum(s => s.LineTotal.Minor - s.UnitCost.Value.Minor * s.Quantity);
            profit -= refunds.Where(r => r.UnitCost.HasValue).Sum(r => r.Amount.Minor - r.UnitCost.Value.Minor * r.Quantity);
            return new ProfitInfo { Value = new Money(profit), IsPartial = withCost.Count != salesList.Count };
        }

        // ---------- график ----------
        public IList<SeriesPoint> Series(User actor, DateRange range, Metric metric)
        {
            Permissions.Require(actor, Permission.ViewAnalytics);
            return BuildSeries(_repo.SaleLines(range), range, metric);
        }

        internal static IList<SeriesPoint> BuildSeries(IEnumerable<SaleLineFact> lines, DateRange range, Metric metric)
        {
            var gran = GranularityFor(range);
            var buckets = Buckets(range, gran);
            var values = new Dictionary<DateTime, long>();
            foreach (var b in buckets) values[b] = 0;
            var salesSeen = new HashSet<Tuple<DateTime, long>>();
            foreach (var l in lines)
            {
                var key = BucketStart(l.CreatedAt.ToLocalTime(), gran);
                if (!values.ContainsKey(key)) continue;
                switch (metric)
                {
                    case Metric.Revenue: values[key] += l.LineTotal.Minor; break;
                    case Metric.Units: values[key] += l.Quantity; break;
                    default: if (salesSeen.Add(Tuple.Create(key, l.SaleId))) values[key] += 1; break;
                }
            }
            return buckets.Select(b => new SeriesPoint { Start = b, Label = Label(b, gran), Value = values[b] }).ToList();
        }

        public static DateTime BucketStart(DateTime local, Granularity g)
        {
            switch (g)
            {
                case Granularity.Hour: return new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0);
                case Granularity.Day: return local.Date;
                default: return new DateTime(local.Year, local.Month, 1);
            }
        }

        public static IList<DateTime> Buckets(DateRange range, Granularity g)
        {
            var list = new List<DateTime>();
            var end = range.ToUtc.ToLocalTime();
            var cur = BucketStart(range.FromUtc.ToLocalTime(), g);
            while (cur < end)
            {
                list.Add(cur);
                cur = g == Granularity.Hour ? cur.AddHours(1) : g == Granularity.Day ? cur.AddDays(1) : cur.AddMonths(1);
            }
            return list;
        }

        public static string Label(DateTime start, Granularity g)
        {
            switch (g)
            {
                case Granularity.Hour: return start.ToString("HH:00", CultureInfo.InvariantCulture);
                case Granularity.Day: return start.ToString("dd.MM", CultureInfo.InvariantCulture);
                default: return start.ToString("MM.yyyy", CultureInfo.InvariantCulture);
            }
        }

        // ---------- товары ----------
        /// <summary>Рейтинг всех проданных товаров за период (по количеству, затем по выручке).</summary>
        public IList<ItemStats> RankItems(User actor, DateRange range)
        {
            Permissions.Require(actor, Permission.ViewAnalytics);
            var sales = _repo.SaleLines(range); var refunds = _repo.RefundLines(range);
            var prev = _repo.SaleLines(Previous(range));
            return BuildItemStats(sales, refunds, prev);
        }

        internal static IList<ItemStats> BuildItemStats(IList<SaleLineFact> sales, IList<RefundLineFact> refunds, IList<SaleLineFact> previous)
        {
            var ids = sales.Select(s => s.ItemId).Union(refunds.Select(r => r.ItemId)).Distinct();
            var list = new List<ItemStats>();
            foreach (var id in ids)
            {
                var s = sales.Where(x => x.ItemId == id).ToList();
                var r = refunds.Where(x => x.ItemId == id).ToList();
                var p = previous.Where(x => x.ItemId == id).ToList();
                var revenue = Sum(s.Select(x => x.LineTotal)); var refunded = Sum(r.Select(x => x.Amount));
                list.Add(new ItemStats
                {
                    ItemId = id, Name = (s.FirstOrDefault()?.ItemName) ?? r.First().ItemName,
                    Units = s.Sum(x => x.Quantity), Revenue = revenue, SalesCount = s.Select(x => x.SaleId).Distinct().Count(),
                    RefundedUnits = r.Sum(x => x.Quantity), RefundedAmount = refunded, NetRevenue = revenue - refunded,
                    Profit = BuildProfit(s, r), PreviousUnits = p.Sum(x => x.Quantity), PreviousRevenue = Sum(p.Select(x => x.LineTotal))
                });
            }
            var ranked = list.OrderByDescending(i => i.Units).ThenByDescending(i => i.Revenue.Minor).ThenBy(i => i.Name).ToList();
            for (var i = 0; i < ranked.Count; i++) ranked[i].Rank = i + 1;
            return ranked;
        }

        /// <summary>Статистика одного товара (нули, если за период не продавался — но позиция существует).</summary>
        public ItemStats Item(User actor, long itemId, string nameIfEmpty, DateRange range)
        {
            var found = RankItems(actor, range).FirstOrDefault(i => i.ItemId == itemId);
            if (found != null) return found;
            var prev = _repo.SaleLines(Previous(range)).Where(x => x.ItemId == itemId).ToList();
            return new ItemStats
            {
                ItemId = itemId, Name = nameIfEmpty, Profit = new ProfitInfo { Value = null },
                PreviousUnits = prev.Sum(x => x.Quantity), PreviousRevenue = Sum(prev.Select(x => x.LineTotal))
            };
        }

        public IList<SeriesPoint> ItemSeries(User actor, long itemId, DateRange range, Metric metric)
        {
            Permissions.Require(actor, Permission.ViewAnalytics);
            return BuildSeries(_repo.SaleLines(range).Where(l => l.ItemId == itemId), range, metric);
        }

        // ---------- категории ----------
        public IList<CategoryStats> Categories(User actor, DateRange range)
        {
            Permissions.Require(actor, Permission.ViewAnalytics);
            var sales = _repo.SaleLines(range);
            var total = Sum(sales.Select(s => s.LineTotal));
            return sales.GroupBy(s => s.CategoryId).Select(g =>
            {
                var rev = Sum(g.Select(x => x.LineTotal));
                return new CategoryStats
                {
                    CategoryId = g.Key, Name = g.First().CategoryName, Units = g.Sum(x => x.Quantity), Revenue = rev,
                    Share = total.Minor == 0 ? 0m : (decimal)rev.Minor / total.Minor
                };
            }).OrderByDescending(c => c.Revenue.Minor).ThenBy(c => c.Name).ToList();
        }

        // ---------- кассиры ----------
        public IList<CashierStats> Cashiers(User actor, DateRange range)
        {
            Permissions.Require(actor, Permission.ViewAnalytics);
            var sales = _repo.SaleLines(range); var refunds = _repo.RefundLines(range);
            var ids = sales.Select(s => s.CashierId).Union(refunds.Select(r => r.SaleCashierId)).Distinct();
            var result = new List<CashierStats>();
            foreach (var id in ids)
            {
                var s = sales.Where(x => x.CashierId == id).ToList();
                var r = refunds.Where(x => x.SaleCashierId == id).ToList();
                var revenue = Sum(s.Select(x => x.LineTotal)); var count = s.Select(x => x.SaleId).Distinct().Count();
                var c = new CashierStats
                {
                    CashierId = id, Name = _users.GetById(id)?.Name ?? "?", SalesCount = count, Revenue = revenue, AverageCheck = Average(revenue, count),
                    RefundsCount = r.Select(x => x.RefundId).Distinct().Count(), RefundsAmount = Sum(r.Select(x => x.Amount))
                };
                foreach (var g in s.GroupBy(x => x.Method).OrderBy(g => g.Key))
                    c.Payments.Add(new PaymentShare { Method = g.Key, SalesCount = g.Select(x => x.SaleId).Distinct().Count(), Amount = Sum(g.Select(x => x.LineTotal)) });
                result.Add(c);
            }
            return result.OrderByDescending(c => c.Revenue.Minor).ThenBy(c => c.Name).ToList();
        }

        // ---------- helpers ----------
        private static Money Sum(IEnumerable<Money> values) { long t = 0; foreach (var v in values) t += v.Minor; return new Money(t); }

        private static Money? Average(Money total, int count)
        {
            if (count == 0) return null;
            return new Money((total.Minor + count / 2) / count); // округление до минимальной единицы
        }
    }
}
