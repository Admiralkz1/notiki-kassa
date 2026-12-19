using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class MetricOption
    {
        public Metric Metric { get; set; }
        public string Title { get; set; }
        public override string ToString() => Title;
    }

    public class ItemPick : ViewModelBase
    {
        private bool _checked; private readonly Action _changed;
        public ItemPick(CatalogItem item, Action changed) { Item = item; _changed = changed; }
        public CatalogItem Item { get; }
        public string Name => Item.Name;
        public bool IsChecked { get => _checked; set { if (Set(ref _checked, value)) _changed(); } }
    }

    public class ItemStatsRow
    {
        public ItemStatsRow(ItemStats s) { S = s; }
        public ItemStats S { get; }
        public int Rank => S.Rank;
        public string Name => S.Name;
        public int Units => S.Units;
        public string Revenue => S.Revenue.ToString();
        public int SalesCount => S.SalesCount;
        public int Refunded => S.RefundedUnits;
        public string Net => S.NetRevenue.ToString();
        public string Profit => S.Profit.Text;
    }

    public class CategoryRow
    {
        public CategoryRow(CategoryStats s) { S = s; }
        public CategoryStats S { get; }
        public string Name => S.Name;
        public int Units => S.Units;
        public string Revenue => S.Revenue.ToString();
        public string Share => (S.Share * 100m).ToString("0.#") + " %";
    }

    public class CashierRow
    {
        public CashierRow(CashierStats s) { S = s; }
        public CashierStats S { get; }
        public string Name => S.Name;
        public int SalesCount => S.SalesCount;
        public string Revenue => S.Revenue.ToString();
        public string Average => S.AverageCheck.HasValue ? S.AverageCheck.Value.ToString() : "—";
        public int Refunds => S.RefundsCount;
        public string RefundsAmount => S.RefundsAmount.ToString();
        public string Payments => string.Join("; ", S.Payments.Select(p => $"{PaymentText.Of(p.Method)}: {p.SalesCount} шт., {p.Amount}"));
    }

    public class AnalyticsViewModel : ViewModelBase
    {
        private static readonly OxyColor[] Palette =
        {
            OxyColor.FromRgb(0x2E, 0x6F, 0xB7), OxyColor.FromRgb(0xE0, 0x7B, 0x1F), OxyColor.FromRgb(0x3A, 0x9A, 0x5B),
            OxyColor.FromRgb(0x8E, 0x5B, 0xB5), OxyColor.FromRgb(0xC2, 0x3B, 0x4E), OxyColor.FromRgb(0x6B, 0x6B, 0x6B)
        };

        private readonly AppServices _ctx; private readonly User _user;
        private PeriodOption _period; private MetricOption _metric; private DateTime? _from, _to;
        private CatalogItem _item; private bool _loading;
        private string _error;
        private PlotModel _overviewPlot, _itemPlot, _comparePlot, _categoryPlot;

        public PeriodOption[] Periods { get; } =
        {
            new PeriodOption { Title = "Сегодня", Make = DateRange.Today },
            new PeriodOption { Title = "Вчера", Make = DateRange.Yesterday },
            new PeriodOption { Title = "Последние 7 дней", Make = n => DateRange.LastDays(n, 7) },
            new PeriodOption { Title = "Последние 30 дней", Make = n => DateRange.LastDays(n, 30) },
            new PeriodOption { Title = "Текущий месяц", Make = DateRange.CurrentMonth },
            new PeriodOption { Title = "Предыдущий месяц", Make = DateRange.PreviousMonth },
            new PeriodOption { Title = "Произвольные даты", Make = null }
        };
        public MetricOption[] Metrics { get; } =
        {
            new MetricOption { Metric = Metric.Revenue, Title = "Выручка" },
            new MetricOption { Metric = Metric.Units, Title = "Количество единиц" },
            new MetricOption { Metric = Metric.SalesCount, Title = "Количество продаж" }
        };

        public ObservableCollection<CatalogItem> Items { get; } = new ObservableCollection<CatalogItem>();
        public ObservableCollection<ItemPick> Picks { get; } = new ObservableCollection<ItemPick>();
        public ObservableCollection<ItemStatsRow> Ranking { get; } = new ObservableCollection<ItemStatsRow>();
        public ObservableCollection<CategoryRow> CategoryRows { get; } = new ObservableCollection<CategoryRow>();
        public ObservableCollection<CashierRow> CashierRows { get; } = new ObservableCollection<CashierRow>();

        public PeriodOption Period { get => _period; set { if (Set(ref _period, value)) { Raise("CustomVisibility"); if (value?.Make != null) Reload(); } } }
        public MetricOption SelectedMetric { get => _metric; set { if (Set(ref _metric, value)) Reload(); } }
        public DateTime? From { get => _from; set { if (Set(ref _from, value)) Reload(); } }
        public DateTime? To { get => _to; set { if (Set(ref _to, value)) Reload(); } }
        public Visibility CustomVisibility => _period != null && _period.Make == null ? Visibility.Visible : Visibility.Collapsed;
        public CatalogItem SelectedItem { get => _item; set { if (Set(ref _item, value)) Reload(); } }
        public string Error { get => _error; set => Set(ref _error, value); }

        // Обзор
        public string RevenueText { get; private set; } = "";
        public IList<PaymentTotals> Payments { get; private set; }
        public string SalesCountText { get; private set; } = "";
        public string UnitsText { get; private set; } = "";
        public string RefundsText { get; private set; } = "";
        public string NetText { get; private set; } = "";
        public string AverageText { get; private set; } = "";
        public string ProfitText { get; private set; } = "";
        public string DiscountsText { get; private set; } = "";
        public PlotModel OverviewPlot { get => _overviewPlot; private set => Set(ref _overviewPlot, value); }

        // Товар
        public System.Windows.Media.ImageSource ItemPhoto { get; private set; }
        public string ItemStatsText { get; private set; } = "Выберите товар.";
        public PlotModel ItemPlot { get => _itemPlot; private set => Set(ref _itemPlot, value); }

        // Сравнение / категории
        public PlotModel ComparePlot { get => _comparePlot; private set => Set(ref _comparePlot, value); }
        public PlotModel CategoryPlot { get => _categoryPlot; private set => Set(ref _categoryPlot, value); }

        public RelayCommand RefreshCommand { get; }

        public AnalyticsViewModel(AppServices ctx, User user)
        {
            _ctx = ctx; _user = user;
            RefreshCommand = new RelayCommand(Reload);
            _loading = true;
            foreach (var i in _ctx.Catalog.Search(_user, "", null, includeInactive: true)) { Items.Add(i); Picks.Add(new ItemPick(i, Reload)); }
            _period = Periods[0]; _metric = Metrics[0];
            _loading = false;
            Reload();
        }

        private DateRange CurrentRange()
        {
            if (_period.Make != null) return _period.Make(DateTime.Now);
            if (_from.HasValue && _to.HasValue) return DateRange.Custom(_from.Value, _to.Value);
            throw new ValidationException("Выберите даты начала и конца периода.");
        }

        private void Reload()
        {
            if (_loading) return;
            try
            {
                var range = CurrentRange();
                var a = _ctx.Analytics; var metric = _metric.Metric;
                Error = null;

                var o = a.Overview(_user, range);
                Payments = o.Payments;
                Raise(nameof(Payments));
                RevenueText = o.Revenue.ToString(); SalesCountText = o.SalesCount.ToString(); UnitsText = o.Units.ToString();
                RefundsText = $"{o.RefundsCount} ({o.RefundsAmount})"; NetText = o.NetRevenue.ToString();
                AverageText = o.AverageCheck.HasValue ? o.AverageCheck.Value.ToString() : "—";
                ProfitText = o.Profit.Text;
                DiscountsText = o.DiscountedSalesCount == 0 ? "—" : $"{o.DiscountsTotal} ({o.DiscountedSalesCount} прод.)";
                OverviewPlot = ColumnPlot("Динамика: " + _metric.Title, new[] { Tuple.Create("Все товары и услуги", a.Series(_user, range, metric)) }, metric);

                ReloadItem(range, metric);
                ReloadCompare(range, metric);

                var cats = a.Categories(_user, range);
                CategoryRows.Clear(); foreach (var c in cats) CategoryRows.Add(new CategoryRow(c));
                CategoryPlot = PiePlot(cats);

                var cs = a.Cashiers(_user, range);
                CashierRows.Clear(); foreach (var c in cs) CashierRows.Add(new CashierRow(c));

                foreach (var p in new[] { "RevenueText", "SalesCountText", "UnitsText", "RefundsText", "NetText", "AverageText", "ProfitText", "DiscountsText" }) Raise(p);
            }
            catch (ValidationException ex) { Error = ex.Message; }
        }

        private void ReloadItem(DateRange range, Metric metric)
        {
            ItemPhoto = _item == null ? null : _ctx.Images.LoadThumb(_item.ImagePath);
            Raise("ItemPhoto");
            if (_item == null) { ItemStatsText = "Выберите товар."; ItemPlot = null; Raise("ItemStatsText"); return; }
            var s = _ctx.Analytics.Item(_user, _item.Id, _item.Name, range);
            var dUnits = s.Units - s.PreviousUnits; var dRev = s.Revenue - s.PreviousRevenue;
            ItemStatsText =
                $"{_item.Name}\nПродано единиц: {s.Units}\nВыручка: {s.Revenue}\nКоличество продаж: {s.SalesCount}\n" +
                $"Возвраты: {s.RefundedUnits} шт. на {s.RefundedAmount}\nЧистая выручка: {s.NetRevenue}\nВаловая прибыль: {s.Profit.Text}\n" +
                $"К предыдущему периоду: {Signed(dUnits)} шт., {(dRev.Minor >= 0 ? "+" : "")}{dRev}" + Percent(s.Units, s.PreviousUnits);
            Raise("ItemStatsText");
            ItemPlot = ColumnPlot("Динамика товара: " + _metric.Title, new[] { Tuple.Create(_item.Name, _ctx.Analytics.ItemSeries(_user, _item.Id, range, metric)) }, metric);
        }

        private void ReloadCompare(DateRange range, Metric metric)
        {
            var ranking = _ctx.Analytics.RankItems(_user, range);
            Ranking.Clear(); foreach (var r in ranking) Ranking.Add(new ItemStatsRow(r));

            var chosen = Picks.Where(p => p.IsChecked).Select(p => p.Item).ToList();
            if (chosen.Count == 0) // ничего не выбрано — показываем пятёрку лидеров
                chosen = ranking.Take(5).Select(r => Items.FirstOrDefault(i => i.Id == r.ItemId)).Where(i => i != null).ToList();
            var series = chosen.Select(i => Tuple.Create(i.Name, _ctx.Analytics.ItemSeries(_user, i.Id, range, metric))).ToList();
            ComparePlot = series.Count == 0 ? null : ColumnPlot("Сравнение товаров: " + _metric.Title, series, metric);
        }

        private static string Signed(int v) => v > 0 ? "+" + v : v.ToString();
        private static string Percent(int now, int before) => before == 0 ? "" : $" ({(now - before) * 100m / before:+0.#;-0.#;0} %)";

        // ---------- графики ----------
        private static double Scale(long value, Metric m) => m == Metric.Revenue ? value / 100.0 : value;

        /// <summary>
        /// Один ряд — вертикальные столбцы; несколько рядов — линии с маркерами (так удобнее сравнивать динамику).
        /// В OxyPlot 2.1 нет вертикального ColumnSeries, поэтому ось X числовая, а подписи берутся из списка.
        /// </summary>
        private static PlotModel ColumnPlot(string title, IList<Tuple<string, IList<SeriesPoint>>> all, Metric metric)
        {
            var model = new PlotModel { Title = title, TitleFontSize = 14 };
            var labels = all.Count > 0 ? all[0].Item2.Select(p => p.Label).ToList() : new List<string>();
            var n = Math.Max(labels.Count, 1);
            model.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Bottom, Minimum = -0.5, Maximum = n - 0.5,
                MajorStep = Math.Max(1, Math.Ceiling(n / 12.0)), IsZoomEnabled = false, IsPanEnabled = false,
                Angle = n > 14 ? 60 : 0,
                LabelFormatter = v =>
                {
                    var idx = (int)Math.Round(v);
                    return Math.Abs(v - idx) < 1e-6 && idx >= 0 && idx < labels.Count ? labels[idx] : "";
                }
            });
            model.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Left, Minimum = 0, MinimumPadding = 0, MaximumPadding = 0.1, IsZoomEnabled = false, IsPanEnabled = false,
                Title = metric == Metric.Revenue ? "₸" : metric == Metric.Units ? "шт." : "продаж",
                MajorGridlineStyle = LineStyle.Solid, MajorGridlineColor = OxyColor.FromRgb(0xE3, 0xE3, 0xE3)
            });

            var k = 0;
            foreach (var s in all)
            {
                var color = Palette[k % Palette.Length]; k++;
                if (all.Count == 1)
                {
                    var bars = new LinearBarSeries
                    {
                        Title = s.Item1, FillColor = color, StrokeColor = OxyColors.White, StrokeThickness = 1,
                        BarWidth = Math.Min(150, 600.0 / n) // ширина ограничена расстоянием между соседними столбцами
                    };
                    for (var i = 0; i < s.Item2.Count; i++) bars.Points.Add(new DataPoint(i, Scale(s.Item2[i].Value, metric)));
                    model.Series.Add(bars);
                }
                else
                {
                    var line = new LineSeries { Title = s.Item1, Color = color, StrokeThickness = 2, MarkerType = MarkerType.Circle, MarkerSize = 3, MarkerFill = color };
                    for (var i = 0; i < s.Item2.Count; i++) line.Points.Add(new DataPoint(i, Scale(s.Item2[i].Value, metric)));
                    model.Series.Add(line);
                }
            }
            if (all.Count > 1) model.Legends.Add(new Legend { LegendPosition = LegendPosition.TopRight });
            return model;
        }

        private static PlotModel PiePlot(IList<CategoryStats> cats)
        {
            if (cats.Count == 0) return null;
            var model = new PlotModel { Title = "Доля категорий в выручке", TitleFontSize = 14 };
            var pie = new PieSeries { StrokeThickness = 1, Stroke = OxyColors.White, InsideLabelPosition = 0.7, AngleSpan = 360, StartAngle = 0, InsideLabelFormat = "{1}: {2:0}%" };
            var i = 0;
            foreach (var c in cats) pie.Slices.Add(new PieSlice(c.Name, (double)c.Revenue.Minor / 100.0) { Fill = Palette[i++ % Palette.Length] });
            model.Series.Add(pie);
            return model;
        }
    }
}
