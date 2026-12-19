using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class PaymentOption
    {
        public PaymentMethod Method { get; set; }
        public string Title { get; set; }
    }

    public class ItemCardViewModel
    {
        public CatalogItem Item { get; set; }
        public SerializedAssignment Assignment { get; set; }
        public System.Windows.Media.ImageSource Thumb { get; set; }
        public string Name => Item.Name;
        public Visibility CodeVisibility => Assignment == null ? Visibility.Collapsed : Visibility.Visible;
        public string InstanceCode => Assignment == null ? "" : (string.IsNullOrWhiteSpace(Assignment.SerialNumber) ? Assignment.InventoryCode : Assignment.SerialNumber + " · " + Assignment.InventoryCode);
        public string PriceText => Assignment == null ? Item.SalePrice.ToString() : new Money(Assignment.SalePrice).ToString();
        public RelayCommand AddCommand { get; set; }
        /// <summary>Остаток по данным CRM (только показ); null — склад по этой позиции не ведётся или данных ещё нет.</summary>
        public StockInfo Stock { get; set; }
        public string StockText => Stock?.Text ?? "";
        public Visibility StockVisibility => Stock != null && Stock.Show ? Visibility.Visible : Visibility.Collapsed;
        public System.Windows.Media.Brush StockBrush => Stock != null && Stock.IsOut ? System.Windows.Media.Brushes.Firebrick
            : Stock != null && Stock.IsLow ? System.Windows.Media.Brushes.DarkOrange : System.Windows.Media.Brushes.Gray;
    }

    public class CartLineViewModel : ViewModelBase
    {
        private readonly CartLine _line; private readonly SaleViewModel _owner;
        public CartLineViewModel(CartLine line, SaleViewModel owner)
        {
            _line = line; _owner = owner;
            PlusCommand = new RelayCommand(() => _owner.ChangeQuantity(_line, _line.Quantity + 1), () => _line.Assignment == null);
            MinusCommand = new RelayCommand(() => _owner.ChangeQuantity(_line, _line.Quantity - 1), () => _line.Assignment == null && _line.Quantity > 1);
            RemoveCommand = new RelayCommand(() => _owner.RemoveLine(_line));
        }
        public string Name => _line.Assignment == null ? _line.Name : _line.Name + " — " + (_line.Assignment.SerialNumber ?? _line.Assignment.InventoryCode);
        public string UnitText => _line.UnitPrice.ToString();
        public string TotalText => _line.LineTotal.ToString();
        public string Quantity
        {
            get => _line.Quantity.ToString();
            set { if (int.TryParse(value, out var q)) _owner.ChangeQuantity(_line, q); else _owner.Refresh(); }
        }
        public RelayCommand PlusCommand { get; }
        public RelayCommand MinusCommand { get; }
        public RelayCommand RemoveCommand { get; }
    }

    public class SaleViewModel : ViewModelBase
    {
        private readonly AppServices _ctx; private readonly User _user;
        private readonly Cart _cart = new Cart();
        private string _search = ""; private Category _filter; private string _error; private bool _busy; private bool _hasShift;
        private string _discountText = ""; private string _discountError; private string _stockWarning;
        private PaymentOption _payment; private string _lastSale;

        public ObservableCollection<ItemCardViewModel> Cards { get; } = new ObservableCollection<ItemCardViewModel>();
        public ObservableCollection<Category> Categories { get; } = new ObservableCollection<Category>();
        public ObservableCollection<CartLineViewModel> Lines { get; } = new ObservableCollection<CartLineViewModel>();
        /// <summary>Только три способа: наличные, Kaspi перевод, QR-код (остальные убраны). По умолчанию — наличные.</summary>
        public PaymentOption[] Payments { get; } =
        {
            new PaymentOption { Method = PaymentMethod.Cash, Title = PaymentMethods.Title(PaymentMethod.Cash) },
            new PaymentOption { Method = PaymentMethod.KaspiTransfer, Title = PaymentMethods.Title(PaymentMethod.KaspiTransfer) },
            new PaymentOption { Method = PaymentMethod.Qr, Title = PaymentMethods.Title(PaymentMethod.Qr) }
        };

        public bool PayCash { get => _payment.Method == PaymentMethod.Cash; set { if (value) SelectPayment(PaymentMethod.Cash); } }
        public bool PayKaspi { get => _payment.Method == PaymentMethod.KaspiTransfer; set { if (value) SelectPayment(PaymentMethod.KaspiTransfer); } }
        public bool PayQr { get => _payment.Method == PaymentMethod.Qr; set { if (value) SelectPayment(PaymentMethod.Qr); } }

        private void SelectPayment(PaymentMethod m)
        {
            Payment = Payments.First(p => p.Method == m);
            foreach (var n in new[] { "PayCash", "PayKaspi", "PayQr" }) Raise(n);
        }

        private readonly System.Windows.Threading.DispatcherTimer _typing = new System.Windows.Threading.DispatcherTimer
        {
            Interval = System.TimeSpan.FromMilliseconds(220)
        };
        public RelayCommand ScanCommand { get; }
        public string SearchText
        {
            get => _search;
            set
            {
                if (!Set(ref _search, value)) return;
                _typing.Stop();
                Cards.Clear();
                _typing.Start();
            }
        }
        public Category FilterCategory { get => _filter; set { if (Set(ref _filter, value)) ReloadCards(); } }
        public PaymentOption Payment { get => _payment; set => Set(ref _payment, value); }
        public string Error { get => _error; set => Set(ref _error, value); }
        /// <summary>Предупреждение об остатке (не запрет): продажа из-за остатка не блокируется, офлайн остаток может быть устаревшим.</summary>
        public string StockWarning { get => _stockWarning; private set { if (Set(ref _stockWarning, value)) Raise("StockWarningVisibility"); } }
        public Visibility StockWarningVisibility => string.IsNullOrEmpty(_stockWarning) ? Visibility.Collapsed : Visibility.Visible;
        public string LastSale { get => _lastSale; set => Set(ref _lastSale, value); }
        public bool HasShift { get => _hasShift; private set { if (Set(ref _hasShift, value)) { Raise("NoShiftVisibility"); } } }
        public Visibility NoShiftVisibility => HasShift ? Visibility.Collapsed : Visibility.Visible;
        public string TotalText => _cart.Total.ToString();
        public string SubtotalText => _cart.Subtotal.ToString();
        public bool HasDiscount => _cart.DiscountBasisPoints > 0;
        public string DiscountLabel => HasDiscount ? "Скидка " + Discounts.FormatPercent(_cart.DiscountBasisPoints) : "Скидка";
        public string DiscountAmountText => HasDiscount ? "−" + _cart.Discount : "—";
        public string DiscountError { get => _discountError; private set => Set(ref _discountError, value); }

        /// <summary>Скидка на всю продажу в процентах (например 10 или 7,5). Её может указать и кассир, и владелец.</summary>
        public string DiscountText
        {
            get => _discountText;
            set
            {
                if (!Set(ref _discountText, value)) return;
                if (Discounts.TryParsePercent(value, out var bp)) { _cart.SetDiscountBasisPoints(bp); DiscountError = null; }
                else { _cart.SetDiscountBasisPoints(0); DiscountError = "Скидка — число от 0 до 99,99 %."; }
                NotifyTotals();
            }
        }

        private void NotifyTotals()
        {
            foreach (var p in new[] { "TotalText", "SubtotalText", "SummaryText", "HasDiscount", "DiscountLabel", "DiscountAmountText", "CartEmptyVisibility" }) Raise(p);
        }
        public string SummaryText => $"Позиций: {_cart.LineCount}, единиц: {_cart.UnitCount}";

        private long _lastSaleId;
        public RelayCommand OpenLastReceipt { get; }
        public RelayCommand CompleteCommand { get; }
        /// <summary>Быстрые кнопки скидки (5/10/15/20 % и «Нет»): параметр — процент или пустая строка.</summary>
        public ParamCommand SetDiscountCommand { get; }
        public Visibility CartEmptyVisibility => _cart.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        public RelayCommand ClearFilterCommand { get; }

        public SaleViewModel(AppServices ctx, User user)
        {
            ctx.CartProbe = () => !_cart.IsEmpty;
            _ctx = ctx; _user = user; _payment = Payments[0];
            // Кнопка недоступна при пустой корзине, без смены и пока идёт сохранение — защита от двойного оформления.
            OpenLastReceipt = new RelayCommand(() =>
            {
                try { ReceiptOutput.ShowSale(ctx, user, _lastSaleId); }
                catch (System.Exception) { MessageBox.Show("Продажа сохранена. Откройте чек из истории продаж."); }
            }, () => !_busy && _lastSaleId > 0);
            CompleteCommand = new RelayCommand(Complete, () => !_busy && HasShift && !_cart.IsEmpty && DiscountError == null);
            SetDiscountCommand = new ParamCommand(p => DiscountText = (string)p ?? "");
            _typing.Tick += (sender, args) => ReloadCards();
            ScanCommand = new RelayCommand(Scan);
            ClearFilterCommand = new RelayCommand(() => { FilterCategory = null; SearchText = ""; });
            foreach (var c in _ctx.Catalog.ListCategories(_user)) Categories.Add(c);
            HasShift = _ctx.Shifts.GetOpen(_user) != null;
            ReloadCards();
        }

        private void Scan()
        {
            if (_busy || string.IsNullOrWhiteSpace(SearchText)) return;
            // Resolve against the entire terminal, even if a category hid another match.
            if (FilterCategory != null) FilterCategory = null;
            else ReloadCards();
            var code = SearchText.Trim();
            var matches = Cards.Where(c => c.Assignment?.MatchesScan(code) == true).Take(2).ToList();
            if (matches.Count != 1 || Cards.Any(c =>
                string.Equals(c.Item.Barcode, code, System.StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Item.Sku, code, System.StringComparison.OrdinalIgnoreCase)))
            {
                Error = matches.Count == 0
                    ? "Нет точного совпадения по QR или серийному номеру. Проверьте назначение кассе или выберите товар вручную."
                    : "Код неоднозначен. Выберите экземпляр по инвентарному коду.";
                return;
            }
            AddSerialized(matches[0].Item, matches[0].Assignment);
            if (Error == null) SearchText = "";
        }

        private void ReloadCards()
        {
            _typing.Stop();
            Cards.Clear();
            var found = _ctx.Catalog.Search(_user, "", _filter?.Id, includeInactive: false).ToList();
            var assignments = _ctx.SerializedAssignments?.ListActive() ?? new System.Collections.Generic.List<SerializedAssignment>();
            var query = (_search ?? "").Trim();

            var byItem = assignments.ToLookup(a => a.CatalogItemUid);
            bool CatalogMatch(CatalogItem i) => query.Length == 0 || Contains(i.Name, query)
                || Contains(i.Sku, query) || Contains(i.Barcode, query);
            var stock = SafeStock(found.Where(i => i.TrackingMode != "serialized" && CatalogMatch(i)).Select(i => i.Id));
            foreach (var item in found)
            {
                var catalogMatch = CatalogMatch(item);

                if (item.TrackingMode == "serialized")
                {
                    foreach (var assignment in byItem[item.Uid])
                    {
                        var instanceMatch = catalogMatch || query.Length == 0
                            || Contains(assignment.SerialNumber, query) || Contains(assignment.InventoryCode, query);
                        if (!instanceMatch) continue;
                        Cards.Add(new ItemCardViewModel
                        {
                            Item = item,
                            Assignment = assignment,
                            Thumb = _ctx.Images.LoadThumb(item.ImagePath),
                            AddCommand = new RelayCommand(() => AddSerialized(item, assignment))
                        });
                    }
                    continue;
                }

                if (!catalogMatch) continue;
                stock.TryGetValue(item.Id, out var info);
                Cards.Add(new ItemCardViewModel
                {
                    Item = item,
                    Thumb = _ctx.Images.LoadThumb(item.ImagePath),
                    Stock = info,
                    AddCommand = new RelayCommand(() => Add(item))
                });
            }
        }

        private static bool Contains(string value, string query)
        {
            return !string.IsNullOrEmpty(value) && value.IndexOf(query, System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void AddSerialized(CatalogItem item, SerializedAssignment assignment)
        {
            try
            {
                var current = _ctx.SerializedAssignments?.GetActive(assignment.AssignmentUid);
                if (current == null) throw new ValidationException("Этот экземпляр уже использован или назначение отозвано. Синхронизируйте кассу.");
                _cart.AddSerialized(item, current);
                Error = null;
            }
            catch (ValidationException ex) { Error = ex.Message; }
            Refresh();
        }

        // Остаток нужен только для показа: ошибка чтения остатка никогда не мешает продавать.
        private System.Collections.Generic.IDictionary<long, StockInfo> SafeStock(System.Collections.Generic.IEnumerable<long> ids)
        {
            try { return _ctx.Stock?.Get(ids) ?? new System.Collections.Generic.Dictionary<long, StockInfo>(); }
            catch { return new System.Collections.Generic.Dictionary<long, StockInfo>(); }
        }

        private void Add(CatalogItem item)
        {
            try { _cart.Add(item); Error = null; } catch (ValidationException ex) { Error = ex.Message; }
            Refresh();
        }

        public void ChangeQuantity(CartLine line, int qty)
        {
            try { _cart.SetQuantity(line, qty); Error = null; } catch (ValidationException ex) { Error = ex.Message; }
            Refresh();
        }

        public void RemoveLine(CartLine line) { _cart.Remove(line); Refresh(); }

        public void Refresh()
        {
            Lines.Clear();
            foreach (var l in _cart.Lines) Lines.Add(new CartLineViewModel(l, this));
            var stock = SafeStock(_cart.Lines.Where(l => l.Assignment == null).Select(l => l.CatalogItemId));
            StockWarning = string.Join("\n", _cart.Lines.Where(l => l.Assignment == null && stock.TryGetValue(l.CatalogItemId, out var s) && s.Show && l.Quantity > s.OnHand)
                .Select(l => $"«{l.Name}»: по данным кассы осталось {stock[l.CatalogItemId].OnHand} {stock[l.CatalogItemId].Unit}. Продажа возможна."));
            NotifyTotals();
        }

        private void Complete()
        {
            if (_busy) return;
            var confirm = MessageBox.Show(
                $"{SummaryText}\n" + (HasDiscount ? $"Сумма: {_cart.Subtotal}\n{DiscountLabel}: −{_cart.Discount}\n" : "") +
                $"Итого: {_cart.Total}\nОплата: {Payment.Title}\n\nЗавершить продажу?",
                "Подтверждение продажи", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            _busy = true;
            try
            {
                var sale = _ctx.Sales.Complete(_user, _cart, Payment.Method);
                _lastSaleId = sale.Id;
                // Корзина очищается только после успешного сохранения.
                _cart.Clear();               // сбрасывает и скидку
                _discountText = ""; Raise("DiscountText"); DiscountError = null;
                Refresh();
                LastSale = $"Продажа {sale.SaleNumber} на {sale.Total} оформлена" + (sale.DiscountBasisPoints > 0 ? $" (скидка {Discounts.FormatPercent(sale.DiscountBasisPoints)}: −{sale.Discount})." : ".");
                Error = null;
            }
            catch (ValidationException ex)
            {
                Error = ex.Message;
                HasShift = _ctx.Shifts.GetOpen(_user) != null;
            }
            catch (System.Exception ex)
            {
                // Продажа и аудит пишутся одной транзакцией: при любой ошибке продажа НЕ сохранена, корзина остаётся,
                // и повторное нажатие создаст ровно одну продажу.
                Error = "Продажа не сохранена (" + ex.Message + "). Корзина не изменена — повторите оформление.";
                try { HasShift = _ctx.Shifts.GetOpen(_user) != null; } catch (System.Exception) { }
            }
            finally { _busy = false; }
        }
    }
}
