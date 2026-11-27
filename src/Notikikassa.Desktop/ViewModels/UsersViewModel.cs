using System.Collections.ObjectModel;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class UserRow
    {
        public User User { get; set; }
        public string Display => $"{User.Name} · {User.Login} · {(User.Role == Role.Owner ? "владелец" : "кассир")}{(User.IsActive ? "" : " · отключён")}{(User.ManagedByCrm ? " · из CRM" : "")}{(User.NeedsPin ? " · требуется PIN" : "")}";
    }

    public class UsersViewModel : ViewModelBase, IPasswordReceiver
    {
        private readonly AppServices _ctx; private readonly User _actor; private string _error;
        public ObservableCollection<UserRow> Users { get; } = new ObservableCollection<UserRow>();
        public UserRow Selected { get; set; }
        public string Name { get; set; } public string Login { get; set; } public string Password { get; set; }
        public string Error { get => _error; set => Set(ref _error, value); }
        public RelayCommand AddCommand { get; }
        public RelayCommand ToggleCommand { get; }
        public RelayCommand SetPinCommand { get; }

        public UsersViewModel(AppServices ctx, User actor)
        {
            _ctx = ctx; _actor = actor;
            AddCommand = new RelayCommand(() => Run(() => { _ctx.Users.CreateCashier(_actor, Name, Login, Password); }));
            ToggleCommand = new RelayCommand(() => Run(() => { if (Selected != null) _ctx.Users.SetActive(_actor, Selected.User.Id, !Selected.User.IsActive); }));
            // Сотруднику из CRM (и любому другому) владелец задаёт логин и PIN на кассе: PIN в CRM не передаётся (Р6).
            SetPinCommand = new RelayCommand(() => Run(() =>
            {
                if (Selected == null) throw new ValidationException("Выберите сотрудника в списке.");
                _ctx.Users.SetPin(_actor, Selected.User.Id, string.IsNullOrWhiteSpace(Login) ? Selected.User.Login : Login, Password);
            }));
            Reload();
        }

        private void Run(System.Action a)
        {
            try { a(); Error = null; Reload(); } catch (ValidationException ex) { Error = ex.Message; }
        }

        private void Reload()
        {
            Users.Clear();
            foreach (var u in _ctx.Users.List(_actor)) Users.Add(new UserRow { User = u });
        }
    }
}
