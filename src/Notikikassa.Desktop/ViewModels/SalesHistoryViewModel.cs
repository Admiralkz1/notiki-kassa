using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public static class PaymentText
    {
        public static string Of(PaymentMethod m) => PaymentMethods.Title(m);
    }

    public class PeriodOption
    {
        public string Title { get; set; }
        public Func<DateTime, DateRange> Make { get; set; } // null — произвольный период
        public override string ToString() => Title;
    }

    public class SaleRow
    {
        public SaleSummary S { get; set; }
        public string Number => S.SaleNumber;
        public string Date => S.CreatedAt.ToLocalTime().ToString("dd.MM.yyyy");
        public string Time => S.CreatedAt.ToLocalTime().ToString("HH:mm");
        public string Cashier => S.CashierName;
        public int Items => S.ItemCount;
        public int Units => S.UnitCount;
        public string Discount => S.HasDiscount ? $"{Discounts.FormatPercent(S.DiscountBasisPoints)} (−{S.Discount})" : "—";
        public string Total => S.Total.ToString();
        public string Payment => PaymentText.Of(S.PaymentMethod);
        public string Status => RefundStatusRules.Title(S.Status);
        /// <summary>Товары чека одной строкой, не длиннее 100 знаков.</summary>
        public string ItemsText => SaleItemsText.Limit(S.ItemsText);
    }

    public class RefundLineViewModel : ViewModelBase
    {
        public SaleLineDetails Line { get; }
        public RefundLineViewModel(SaleLineDetails line) { Line = line; }
        public string Name => Line.Item.ItemNameSnapshot;
        public string UnitText => Line.Item.UnitPrice.ToString();
        public string SoldText => Line.Item.LineDiscount.Minor > 0
            ? $"{Line.Item.Quantity} шт. = {Line.Item.LineSubtotal} − скидка {Line.Item.LineDiscount} = {Line.Item.LineTotal}"
            : $"{Line.Item.Quantity} шт. = {Line.Item.LineTotal}";
        public string RefundedText => Line.RefundedQuantity == 0 ? "" : $"возвращено {Line.RefundedQuantity} шт.";
        public string ReturnQty { get; set; } = "";
        /// <summary>Вернуть товар этой строки на склад (по умолчанию нет: возврат денег — не возврат товара).</summary>
        public bool Restock { get; set; }
        public bool IsProduct => Line.Item.ItemTypeSnapshot == ItemType.Product;
        public Visibility RestockVisibility => IsProduct ? Visibility.Visible : Visibility.Collapsed;
        public string PhysicalText => Line.Item.InstanceUid == null ? "" : (Line.PhysicalReturned ? "Физически принят" : "Физически не принят");
        public Visibility PhysicalVisibility => Line.CanReceivePhysical ? Visibility.Visible : Visibility.Collapsed;
    }

    public class SalesHistoryViewModel : ViewModelBase
    {
        private readonly AppServices _ctx; private readonly User _user;
        private PeriodOption _period; private DateTime? _from, _to;
        private User _cashierFilter; private Category _categoryFilter; private CatalogItem _itemFilter;
        private SaleRow _selected; private SaleDetails _details; private string _error, _info, _reason; private bool _busy;

        public bool IsOwner => Permissions.Has(_user, Permission.ViewAllSales);
        public Visibility OwnerVisibility => IsOwner ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RefundVisibility => Permissions.Has(_user, Permission.Refund) && _details != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DetailsVisibility => _details != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CustomVisibility => _period != null && _period.Make == null ? Visibility.Visible : Visibility.Collapsed;

        public PeriodOption[] Periods { get; } =
        {
            new PeriodOption { Title = "Сегодня", Make = DateRange.Today },
            new PeriodOption { Title = "Вчера", Make = DateRange.Yesterday },
            new PeriodOption { Title = "Текущая неделя", Make = DateRange.CurrentWeek },
            new PeriodOption { Title = "Текущий месяц", Make = DateRange.CurrentMonth },
            new PeriodOption { Title = "Произвольный период", Make = null }
        };
        public ObservableCollection<User> Cashiers { get; } = new ObservableCollection<User>();
        public ObservableCollection<Category> Categories { get; } = new ObservableCollection<Category>();
        public ObservableCollection<CatalogItem> Items { get; } = new ObservableCollection<CatalogItem>();
        public ObservableCollection<SaleRow> Rows { get; } = new ObservableCollection<SaleRow>();
        public ObservableCollection<RefundLineViewModel> Lines { get; } = new ObservableCollection<RefundLineViewModel>();

        public PeriodOption Period { get => _period; set { if (Set(ref _period, value)) { Raise("CustomVisibility"); if (value?.Make != null) Reload(); } } }
        public DateTime? From { get => _from; set { if (Set(ref _from, value)) Reload(); } }
        public DateTime? To { get => _to; set { if (Set(ref _to, value)) Reload(); } }
        private string _receiptQuery;
        public string ReceiptQuery { get => _receiptQuery; set { if (Set(ref _receiptQuery, value)) Reload(); } }
        public User CashierFilter { get => _cashierFilter; set { if (Set(ref _cashierFilter, value)) Reload(); } }
        public Category CategoryFilter { get => _categoryFilter; set { if (Set(ref _categoryFilter, value)) Reload(); } }
        public CatalogItem ItemFilter { get => _itemFilter; set { if (Set(ref _itemFilter, value)) Reload(); } }
        public string Error { get => _error; set => Set(ref _error, value); }
        public string Info { get => _info; set => Set(ref _info, value); }
        public string Reason { get => _reason; set => Set(ref _reason, value); }
        public string SummaryText => $"Продаж: {Rows.Count}, сумма: {new Money(Rows.Sum(r => r.S.Total.Minor))}";

        public SaleRow Selected { get => _selected; set { if (Set(ref _selected, value)) LoadDetails(); } }
        public ObservableCollection<Data.ReceiptPreview.Document> ReceiptTexts { get; } = new ObservableCollection<Data.ReceiptPreview.Document>();
        public string DetailsHeader => _details == null ? "" :
            $"{_details.Sale.SaleNumber} · {_details.Sale.CreatedAt.ToLocalTime():dd.MM.yyyy HH:mm} · кассир: {_details.CashierName} · {PaymentText.Of(_details.Sale.PaymentMethod)}";
        public string DetailsTotal => _details == null ? "" :
            (_details.Sale.DiscountBasisPoints > 0 ? $"Сумма: {_details.Sale.Subtotal}\nСкидка {Discounts.FormatPercent(_details.Sale.DiscountBasisPoints)}: −{_details.Sale.Discount}\n" : "") +
            $"Итого: {_details.Sale.Total}" + (_details.RefundedTotal.Minor > 0 ? $", возвращено: {_details.RefundedTotal} ({RefundStatusRules.Title(_details.Status)})" : "");
        public string RefundsText => _details == null ? "" : string.Join("\n", _details.Refunds.Select(r =>
            $"Возврат {r.CreatedAt.ToLocalTime():dd.MM.yyyy HH:mm}: {r.Amount} — {r.Reason}"));

        public RelayCommand ActivateReceipts { get; }
        public ParamCommand Original58 { get; }
        public ParamCommand Original80 { get; }
        public ParamCommand Pdf58 { get; }
        public ParamCommand Pdf80 { get; }
        public ParamCommand Print58 { get; }
        public ParamCommand Print80 { get; }
        public RelayCommand ResetCommand { get; }
        public RelayCommand RefundCommand { get; }
        public RelayCommand RefundAllCommand { get; }
        public ParamCommand PhysicalReturnCommand { get; }
        /// <summary>«Вернуть всё»: вернуть и товары на склад. Решает кассир; по умолчанию нет.</summary>
        public bool RestockAll { get; set; }

        public SalesHistoryViewModel(AppServices ctx, User user)
        {
            _ctx = ctx; _user = user;
            ActivateReceipts = new RelayCommand(() =>
            {
                if (MessageBox.Show("Подтвердите проверку истории выдачи. Все прежние документы навсегда останутся копиями. Разрешить оригиналы только для будущих операций?", "Новое поколение чеков", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                try { ctx.Receipts.ActivateFutureOriginals(user); Reload(); MessageBox.Show("Оригиналы разрешены для новых операций."); }
                catch (Exception) { MessageBox.Show("Не удалось включить оригиналы. Проверьте TPM, сверку кассы и передачу истории в CRM."); }
            }, () => IsOwner);
            Original58 = new ParamCommand(p => { ReceiptOutput.Run(ctx, user, (Data.ReceiptPreview.Document)p, 58, false, true); Reload(); });
            Original80 = new ParamCommand(p => { ReceiptOutput.Run(ctx, user, (Data.ReceiptPreview.Document)p, 80, false, true); Reload(); });
            Pdf58 = new ParamCommand(p => ReceiptOutput.Run(ctx, user, (Data.ReceiptPreview.Document)p, 58, true));
            Pdf80 = new ParamCommand(p => ReceiptOutput.Run(ctx, user, (Data.ReceiptPreview.Document)p, 80, true));
            Print58 = new ParamCommand(p => ReceiptOutput.Run(ctx, user, (Data.ReceiptPreview.Document)p, 58, false));
            Print80 = new ParamCommand(p => ReceiptOutput.Run(ctx, user, (Data.ReceiptPreview.Document)p, 80, false));
            ResetCommand = new RelayCommand(() =>
            {
                _receiptQuery = null; Raise("ReceiptQuery");
                _cashierFilter = null; _categoryFilter = null; _itemFilter = null;
                Raise("CashierFilter"); Raise("CategoryFilter"); Raise("ItemFilter"); Reload();
            });
            RefundCommand = new RelayCommand(() => DoRefund(false), () => !_busy);
            RefundAllCommand = new RelayCommand(() => DoRefund(true), () => !_busy);
            PhysicalReturnCommand = new ParamCommand(p => DoPhysicalReturn((RefundLineViewModel)p), p => !_busy);

            foreach (var c in _ctx.Catalog.ListCategories(_user, includeInactive: true)) Categories.Add(c);
            foreach (var i in _ctx.Catalog.Search(_user, "", null, includeInactive: true)) Items.Add(i);
            if (IsOwner) foreach (var u in _ctx.Users.List(_user)) Cashiers.Add(u);
            _period = Periods[0];
            Reload();
        }

        private void Reload()
        {
            try
            {
                var f = new SaleFilter { ReceiptQuery = _receiptQuery, CashierId = _cashierFilter?.Id, CategoryId = _categoryFilter?.Id, CatalogItemId = _itemFilter?.Id };
                if (_period?.Make != null) f.Range = _period.Make(DateTime.Now);
                else if (_from.HasValue && _to.HasValue) f.Range = DateRange.Custom(_from.Value, _to.Value);
                else { Error = "Выберите даты начала и конца периода."; return; }

                var keep = _selected?.S.Id;
                Rows.Clear();
                foreach (var s in _ctx.SaleQuery.Search(_user, f)) Rows.Add(new SaleRow { S = s });
                Error = null;
                Raise("SummaryText");
                if (keep.HasValue) { _selected = Rows.FirstOrDefault(r => r.S.Id == keep.Value); Raise("Selected"); }
                LoadDetails();
            }
            catch (ValidationException ex) { Error = ex.Message; }
        }

        private void LoadDetails()
        {
            _details = null; Lines.Clear(); ReceiptTexts.Clear();
            if (_selected != null)
            {
                try
                {
                    _details = _ctx.SaleQuery.GetDetails(_user, _selected.S.Id);
                    foreach (var l in _details.Lines) Lines.Add(new RefundLineViewModel(l));
                    try
                    {
                        foreach (var text in _ctx.Receipts.Documents(_user, _selected.S.Id)) ReceiptTexts.Add(text);
                    }
                    catch (Exception) { Error = "Не удалось открыть сохранённый чек. Продажа сохранена."; }
                }
                catch (ValidationException ex) { Error = ex.Message; }
            }
            foreach (var p in new[] { "DetailsVisibility", "RefundVisibility", "DetailsHeader", "DetailsTotal", "RefundsText" }) Raise(p);
        }

        private void DoRefund(bool all)
        {
            if (_busy || _details == null) return;
            try
            {
                var lines = new List<RefundLineRequest>();
                if (!all)
                {
                    foreach (var l in Lines)
                    {
                        if (string.IsNullOrWhiteSpace(l.ReturnQty)) continue;
                        if (!int.TryParse(l.ReturnQty, out var q) || q < 0) throw new ValidationException($"«{l.Name}»: количество возврата введено неверно.");
                        if (q > 0) lines.Add(new RefundLineRequest { SaleItemId = l.Line.Item.Id, Quantity = q, Restock = l.Restock && l.IsProduct });
                    }
                    if (lines.Count == 0) throw new ValidationException("Укажите количество к возврату хотя бы по одной позиции.");
                }
                if (string.IsNullOrWhiteSpace(Reason)) throw new ValidationException("Укажите причину возврата.");

                var what = all ? "Вернуть все оставшиеся позиции" : "Оформить возврат выбранных позиций";
                if (MessageBox.Show($"{what} по продаже {_details.Sale.SaleNumber}?\nПричина: {Reason.Trim()}", "Подтверждение возврата",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

                _busy = true;
                var saleId = _details.Sale.Id;
                var refund = all ? _ctx.Refunds.RefundFull(_user, saleId, Reason, RestockAll) : _ctx.Refunds.Refund(_user, saleId, lines, Reason);
                Info = $"Возврат на {refund.Amount} оформлен."; Error = null; Reason = "";
                Reload();
            }
            catch (ValidationException ex) { Error = ex.Message; Info = null; }
            finally { _busy = false; }
        }

        private void DoPhysicalReturn(RefundLineViewModel line)
        {
            if (_busy || line == null || !line.Line.CanReceivePhysical) return;
            var reason = string.IsNullOrWhiteSpace(Reason) ? "Физический возврат товара" : Reason.Trim();
            if (MessageBox.Show($"Подтвердить физическую приёмку «{line.Name}» по продаже {_details.Sale.SaleNumber}?\nДеньги уже возвращены отдельной операцией.",
                    "Физический возврат", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try
            {
                _busy = true;
                _ctx.Refunds.ReceivePhysical(_user, line.Line.Item.Id, reason);
                Info = "Физический возврат принят и поставлен в очередь CRM. Денежная операция не создавалась.";
                Error = null; Reason = "";
                Reload();
            }
            catch (ValidationException ex) { Error = ex.Message; Info = null; }
            finally { _busy = false; }
        }
    }
}
