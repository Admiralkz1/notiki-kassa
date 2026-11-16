using System.Windows;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class ShiftViewModel : ViewModelBase
    {
        private readonly AppServices _ctx; private readonly User _user;
        private Shift _shift; private string _amount = ""; private string _error; private string _result;

        public string Amount { get => _amount; set => Set(ref _amount, value); }
        public string Error { get => _error; set => Set(ref _error, value); }
        public string Result { get => _result; set => Set(ref _result, value); }
        public bool IsOpen => _shift != null;
        public Visibility OpenVisibility => IsOpen ? Visibility.Collapsed : Visibility.Visible;
        public Visibility CloseVisibility => IsOpen ? Visibility.Visible : Visibility.Collapsed;
        public string StatusText => IsOpen
            ? $"Смена открыта с {_shift.OpenedAt.ToLocalTime():dd.MM.yyyy HH:mm}. Начальная сумма: {_shift.OpeningAmount}. Ожидаемые наличные: {_ctx.Shifts.Expected(_shift)}."
            : "Смена не открыта.";
        public string AmountLabel => IsOpen ? "Фактическая сумма наличных в кассе, ₸" : "Начальная сумма наличных, ₸";

        public RelayCommand OpenCommand { get; }
        public RelayCommand CloseCommand { get; }

        public ShiftViewModel(AppServices ctx, User user)
        {
            _ctx = ctx; _user = user;
            OpenCommand = new RelayCommand(() => Run(() =>
            {
                _shift = _ctx.Shifts.Open(_user, Parse(Amount)); Result = "Смена открыта.";
            }));
            CloseCommand = new RelayCommand(() => Run(() =>
            {
                var closed = _ctx.Shifts.Close(_user, Parse(Amount));
                _shift = null;
                var d = closed.Difference.Value;
                Result = $"Смена закрыта. Ожидалось: {closed.ExpectedClosingAmount}, фактически: {closed.ActualClosingAmount}. " +
                         (d.Minor == 0 ? "Расхождений нет." : (d.Minor > 0 ? "Излишек: " : "Недостача: ") + new Money(System.Math.Abs(d.Minor)) + ".");
            }));
            _shift = _ctx.Shifts.GetOpen(_user);
        }

        private static Money Parse(string text)
        {
            if (!Money.TryParse(text, out var m)) throw new ValidationException("Введите сумму числом.");
            return m;
        }

        private void Run(System.Action a)
        {
            try { Error = null; a(); Amount = ""; }
            catch (ValidationException ex) { Error = ex.Message; }
            foreach (var p in new[] { "IsOpen", "OpenVisibility", "CloseVisibility", "StatusText", "AmountLabel" }) Raise(p);
        }
    }
}
