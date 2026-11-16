using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class ShiftViewModel : ViewModelBase
    {
        private readonly AppServices _ctx; private readonly User _user;
        private Shift _shift; private string _amount = ""; private string _error; private string _result;
        private string _moveAmount = ""; private string _moveReason = "";

        public string Amount { get => _amount; set => Set(ref _amount, value); }
        public string MoveAmount { get => _moveAmount; set => Set(ref _moveAmount, value); }
        public string MoveReason { get => _moveReason; set => Set(ref _moveReason, value); }
        public string Error { get => _error; set => Set(ref _error, value); }
        public string Result { get => _result; set => Set(ref _result, value); }
        public bool IsOpen => _shift != null;
        public Visibility OpenVisibility => IsOpen ? Visibility.Collapsed : Visibility.Visible;
        public Visibility CloseVisibility => IsOpen ? Visibility.Visible : Visibility.Collapsed;
        public Visibility OwnerVisibility => Permissions.Has(_user, Permission.ViewAllSales) ? Visibility.Visible : Visibility.Collapsed;
        public string StatusText => IsOpen
            ? $"Смена открыта с {_shift.OpenedAt.ToLocalTime():dd.MM.yyyy HH:mm}. Начальная сумма: {_shift.OpeningAmount}. Ожидаемые наличные: {_ctx.Shifts.Expected(_shift)}."
            : "Смена не открыта.";
        public string AmountLabel => IsOpen ? "Фактическая сумма наличных в кассе, ₸" : "Начальная сумма наличных, ₸";

        public ObservableCollection<string> Movements { get; } = new ObservableCollection<string>();
        public ObservableCollection<string> AllShifts { get; } = new ObservableCollection<string>();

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
                var closed = _ctx.Shifts.Close(_user, Parse(Amount));
                _shift = null; Amount = "";
                var d = closed.Difference.Value;
                Result = $"Смена закрыта. Ожидалось: {closed.ExpectedClosingAmount}, фактически: {closed.ActualClosingAmount}. " +
                         (d.Minor == 0 ? "Расхождений нет." : (d.Minor > 0 ? "Излишек: " : "Недостача: ") + new Money(Math.Abs(d.Minor)) + ".");
            }));
            CashInCommand = new RelayCommand(() => Move(true));
            CashOutCommand = new RelayCommand(() => Move(false));
            _shift = _ctx.Shifts.GetOpen(_user);
            RefreshLists();
        }

        private void Move(bool cashIn) => Run(() =>
        {
            var amount = Parse(MoveAmount);
            if (cashIn) _ctx.Shifts.CashIn(_user, amount, MoveReason); else _ctx.Shifts.CashOut(_user, amount, MoveReason);
            Result = cashIn ? "Внесение записано." : "Изъятие записано.";
            MoveAmount = ""; MoveReason = "";
        });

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
            foreach (var p in new[] { "IsOpen", "OpenVisibility", "CloseVisibility", "StatusText", "AmountLabel" }) Raise(p);
        }

        private void RefreshLists()
        {
            Movements.Clear();
            if (_shift != null)
                foreach (var m in _ctx.Shifts.Movements(_user, _shift.Id))
                    Movements.Add($"{m.CreatedAt.ToLocalTime():dd.MM HH:mm} · {(m.Type == CashMovementType.CashIn ? "Внесение" : "Изъятие")} {m.Amount} · {m.Reason}");

            AllShifts.Clear();
            if (Permissions.Has(_user, Permission.ViewAllSales))
            {
                var names = _ctx.Users.List(_user).ToDictionary(u => u.Id, u => u.Name);
                foreach (var s in _ctx.Shifts.ListAll(_user).Take(50))
                {
                    var who = names.TryGetValue(s.CashierId, out var n) ? n : "?";
                    var line = $"{who}: {s.OpenedAt.ToLocalTime():dd.MM.yyyy HH:mm} — " + (s.ClosedAt.HasValue ? s.ClosedAt.Value.ToLocalTime().ToString("HH:mm") : "открыта");
                    if (s.Status == ShiftStatus.Closed)
                        line += $" · ожидалось {s.ExpectedClosingAmount}, факт {s.ActualClosingAmount}, разница {s.Difference}";
                    AllShifts.Add(line);
                }
            }
        }
    }
}
