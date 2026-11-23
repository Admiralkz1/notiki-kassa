using System.Collections.ObjectModel;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class UserRow
    {
        public User User { get; set; }
        public string Display => $"{User.Name} · {User.Login} · {(User.Role == Role.Owner ? "владелец" : "кассир")}{(User.IsActive ? "" : " · отключён")}";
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

        public UsersViewModel(AppServices ctx, User actor)
        {
            _ctx = ctx; _actor = actor;
            AddCommand = new RelayCommand(() => Run(() => { _ctx.Users.CreateCashier(_actor, Name, Login, Password); }));
            ToggleCommand = new RelayCommand(() => Run(() => { if (Selected != null) _ctx.Users.SetActive(_actor, Selected.User.Id, !Selected.User.IsActive); }));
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
