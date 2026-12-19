using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Desktop.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class ShiftViewModel : ViewModelBase
    {
        private readonly AppServices _ctx; private readonly User _user;
        private Shift _shift; private Shift _cashShift; private string _cashShiftNote; private string _amount = ""; private string _error; private string _result;
        private string _moveAmount = ""; private string _moveReason = "";

        public string Amount { get => _amount; set => Set(ref _amount, value); }
        public string MoveAmount { get => _moveAmount; set => Set(ref _moveAmount, value); }
        public string MoveReason { get => _moveReason; set => Set(ref _moveReason, value); }
        public string Error { get => _error; set => Set(ref _error, value); }
        public string Result { get => _result; set => Set(ref _result, value); }
        public bool IsOpen => _shift != null;
        // Пока на кассе открыта чужая смена, открыть свою нельзя (одна касса — одна смена): кнопку не показываем.
        public Visibility OpenVisibility => IsOpen || _cashShift != null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility AmountVisibility => IsOpen || _cashShift == null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CloseVisibility => IsOpen ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>Внесение/изъятие доступно, если есть смена для наличных операций: своя или (у владельца) текущая смена кассы.</summary>
        public Visibility MovementVisibility => _cashShift != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility OwnerVisibility => Permissions.Has(_user, Permission.ViewAllSales) ? Visibility.Visible : Visibility.Collapsed;
        // Слепой пересчёт (решение владельца): кассир не видит ожидаемую сумму до закрытия, владелец видит.
        public string StatusText => IsOpen
            ? $"Смена открыта с {_shift.OpenedAt.ToLocalTime():dd.MM.yyyy HH:mm}. Начальная сумма: {_shift.OpeningAmount}."
              + (ShiftService.CanSeeExpectedBeforeClose(_user) ? $" Ожидаемые наличные: {_ctx.Shifts.Expected(_shift)}." : " Перед закрытием пересчитайте наличные в кассе и введите сумму.")
            : (_cashShiftNote ?? "Смена не открыта.");
        public System.Collections.Generic.IList<PaymentTotals> Payments { get; private set; }
        public string AmountLabel => IsOpen ? "Фактическая сумма наличных в кассе, ₸" : "Начальная сумма наличных, ₸";

        public ObservableCollection<string> Movements { get; } = new ObservableCollection<string>();
        public ObservableCollection<ShiftHistoryRow> AllShifts { get; } = new ObservableCollection<ShiftHistoryRow>();

        /// <summary>Открытые смены других сотрудников — владелец может закрыть их по фактическому пересчёту.</summary>
        public ObservableCollection<OpenShiftItem> OtherOpenShifts { get; } = new ObservableCollection<OpenShiftItem>();
        private OpenShiftItem _selectedOther; private string _otherAmount = "";
        public OpenShiftItem SelectedOtherShift { get => _selectedOther; set => Set(ref _selectedOther, value); }
        public string OtherAmount { get => _otherAmount; set => Set(ref _otherAmount, value); }
        public Visibility OtherShiftsVisibility => OtherOpenShifts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        public RelayCommand CloseOtherCommand { get; }

        public RelayCommand OpenCommand { get; }
        public RelayCommand CloseCommand { get; }
        public RelayCommand CashInCommand { get; }
        public RelayCommand CashOutCommand { get; }

        public ShiftViewModel(AppServices ctx, User user)
        {
            _ctx = ctx; _user = user;
            OpenCommand = new RelayCommand(() => Run(() =>
            {
                _shift = _ctx.Shifts.Open(_user, Parse(Amount)); Result = "Смена открыта."; Amount = "";
            }));
            CloseCommand = new RelayCommand(() => Run(() =>
            {
                var actual = Parse(Amount);
                // Закрытие необратимо: подтверждаем введённую сумму (ожидаемая кассиру не показывается).
                if (MessageBox.Show($"Закрыть смену?\n\nФактическая сумма наличных в кассе: {actual}\n\nПосле закрытия изменить сумму нельзя.",
                        "Закрытие смены", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                if (!AskReauth(out var pwd)) return;
                var closed = _ctx.Shifts.Close(_user, actual, pwd);
                _shift = null; Amount = "";
                Result = ClosedText(closed);
            }));
            CloseOtherCommand = new RelayCommand(() => Run(() =>
            {
                if (SelectedOtherShift == null) throw new ValidationException("Выберите смену сотрудника.");
                var actual = Parse(OtherAmount);
                if (MessageBox.Show($"Закрыть смену сотрудника «{SelectedOtherShift.Name}»?\n\nФактическая сумма наличных: {actual}\n\nВ журнал будет записано, что смену закрыли вы.",
                        "Закрытие смены сотрудника", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                if (!AskReauth(out var pwd)) return;
                var closed = _ctx.Shifts.CloseShiftOf(_user, SelectedOtherShift.ShiftId, actual, pwd);
                OtherAmount = ""; SelectedOtherShift = null;
                Result = "Смена сотрудника закрыта. " + ClosedText(closed);
            }));
            CashInCommand = new RelayCommand(() => Move(true));
            CashOutCommand = new RelayCommand(() => Move(false));
            _shift = _ctx.Shifts.GetOpen(_user);
            RefreshLists();
        }

        private void Move(bool cashIn) => Run(() =>
        {
            var amount = Parse(MoveAmount);
            if (cashIn) _ctx.Shifts.CashIn(_user, amount, MoveReason);
            else { if (!AskReauth(out var pwd)) return; _ctx.Shifts.CashOut(_user, amount, MoveReason, pwd); }
            Result = cashIn ? "Внесение записано." : "Изъятие записано.";
            MoveAmount = ""; MoveReason = "";
        });

        /// <summary>
        /// На кассе, отозванной в CRM, закрыть смену и изъять наличные может только владелец после повторного ввода пароля (Р18).
        /// Возвращает false, если владелец отменил ввод. На обычной кассе пароль не спрашивается (pwd = null).
        /// </summary>
        private bool AskReauth(out string pwd)
        {
            pwd = null;
            if (_ctx.SyncState == null || !_ctx.SyncState.TerminalBlocked) return true;
            if (!Permissions.Has(_user, Permission.ManageShifts))
                throw new ValidationException("Касса отключена в CRM. Закрыть смену и изъять наличные может только владелец после повторного ввода пароля.");
            pwd = Prompt.AskPassword("Касса отключена в CRM", "Касса отключена в CRM. Введите пароль владельца, чтобы закрыть смену или изъять наличные.");
            return pwd != null;
        }

        private static string ClosedText(Shift closed)
        {
            var d = closed.Difference.Value;
            return $"Ожидалось: {closed.ExpectedClosingAmount}, фактически: {closed.ActualClosingAmount}. " +
                   (d.Minor == 0 ? "Расхождений нет." : (d.Minor > 0 ? "Излишек: " : "Недостача: ") + new Money(Math.Abs(d.Minor)) + ".");
        }

        private static Money Parse(string text)
        {
            if (!Money.TryParse(text, out var m)) throw new ValidationException("Введите сумму числом.");
            return m;
        }

        private void Run(Action a)
        {
            try { Error = null; a(); }
            catch (ValidationException ex) { Error = ex.Message; }
            catch (AccessDeniedException ex) { Error = ex.Message; }
            RefreshLists();
            foreach (var p in new[] { "IsOpen", "OpenVisibility", "CloseVisibility", "StatusText", "AmountLabel", "OtherShiftsVisibility", "MovementVisibility", "AmountVisibility" }) Raise(p);
        }

        private void RefreshLists()
        {
            // Смена для наличных операций: своя или, у владельца без своей смены, текущая смена кассы (Р20).
            _cashShiftNote = null;
            try { _cashShift = _ctx.Shifts.CurrentForCashOperations(_user); }
            catch (ValidationException ex) { _cashShift = null; _cashShiftNote = ex.Message; }
            if (_shift == null && _cashShift != null)
            {
                var holder = _ctx.Users.List(_user).FirstOrDefault(u => u.Id == _cashShift.CashierId)?.Name ?? "?";
                _cashShiftNote = $"Своей смены нет. На кассе открыта смена сотрудника «{holder}» с {_cashShift.OpenedAt.ToLocalTime():dd.MM.yyyy HH:mm}, ожидаемые наличные: {_ctx.Shifts.Expected(_cashShift)}. " +
                                 "Возвраты, внесения и изъятия записываются в эту смену от вашего имени. Чтобы продавать самому, закройте её и откройте свою.";
            }

            Payments = _cashShift == null ? null : _ctx.Shifts.Payments(_user, _cashShift.Id);
            Raise(nameof(Payments));
            Movements.Clear();
            if (_cashShift != null)
                foreach (var m in _ctx.Shifts.Movements(_user, _cashShift.Id))
                    Movements.Add($"{m.CreatedAt.ToLocalTime():dd.MM HH:mm} · {(m.Type == CashMovementType.CashIn ? "Внесение" : "Изъятие")} {m.Amount} · {m.Reason}");

            AllShifts.Clear();
            OtherOpenShifts.Clear();
            if (Permissions.Has(_user, Permission.ViewAllSales))
            {
                var names = _ctx.Users.List(_user).ToDictionary(u => u.Id, u => u.Name);
                if (Permissions.Has(_user, Permission.ManageShifts))
                    foreach (var s in _ctx.Shifts.ListAll(_user).Where(x => x.Status == ShiftStatus.Open && x.CashierId != _user.Id))
                    {
                        var who = names.TryGetValue(s.CashierId, out var n) ? n : "?";
                        OtherOpenShifts.Add(new OpenShiftItem { ShiftId = s.Id, Name = who,
                            Text = $"{who}: открыта {s.OpenedAt.ToLocalTime():dd.MM.yyyy HH:mm}, ожидается {_ctx.Shifts.Expected(s)}" });
                    }
                foreach (var s in _ctx.Shifts.ListAll(_user).Take(50))
                {
                    var who = names.TryGetValue(s.CashierId, out var n) ? n : "?";
                    var line = $"{who}: {s.OpenedAt.ToLocalTime():dd.MM.yyyy HH:mm} — " + (s.ClosedAt.HasValue ? s.ClosedAt.Value.ToLocalTime().ToString("HH:mm") : "открыта");
                    if (s.Status == ShiftStatus.Closed)
                        line += $" · ожидалось {s.ExpectedClosingAmount}, факт {s.ActualClosingAmount}, разница {s.Difference}";
                    AllShifts.Add(new ShiftHistoryRow(line, () => _ctx.Shifts.Payments(_user, s.Id)));
                }
            }
        }
    }

    public class ShiftHistoryRow : ViewModelBase
    {
        private readonly Func<System.Collections.Generic.IList<PaymentTotals>> _load;
        private bool _expanded;
        public ShiftHistoryRow(string title, Func<System.Collections.Generic.IList<PaymentTotals>> load)
        {
            Title = title;
            _load = load;
        }
        public string Title { get; }
        public System.Collections.Generic.IList<PaymentTotals> Payments { get; private set; }
        public bool Expanded
        {
            get => _expanded;
            set
            {
                if (Set(ref _expanded, value) && value)
                {
                    Payments = _load();
                    Raise(nameof(Payments));
                }
            }
        }
    }

    public class OpenShiftItem
    {
        public long ShiftId { get; set; }
        public string Name { get; set; }
        public string Text { get; set; }
        public override string ToString() => Text;
    }
}
