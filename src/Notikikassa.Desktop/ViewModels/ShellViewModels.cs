using System;
using System.Linq;
using System.Windows;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class ShellViewModel : ViewModelBase
    {
        private readonly AppServices _ctx;
        private ViewModelBase _current;
        public ViewModelBase Current { get => _current; private set => Set(ref _current, value); }

        public ShellViewModel(AppServices ctx) { _ctx = ctx; ShowEntry(); }

        public void ShowEntry()
        {
            if (_ctx.Auth.NeedsFirstRun()) Current = new FirstRunViewModel(_ctx, ShowEntry);
            else Current = new LoginViewModel(_ctx, user => Current = new HomeViewModel(_ctx, user, ShowEntry));
        }
    }

    public class FirstRunViewModel : ViewModelBase, IPasswordReceiver
    {
        private readonly AppServices _ctx; private readonly Action _done;
        private string _error;
        public string Name { get; set; } public string Login { get; set; } public string Password { get; set; }
        public string Error { get => _error; set => Set(ref _error, value); }
        public RelayCommand SubmitCommand { get; }
        public FirstRunViewModel(AppServices ctx, Action done)
        {
            _ctx = ctx; _done = done;
            SubmitCommand = new RelayCommand(() =>
            {
                try { _ctx.Auth.CreateOwner(Name, Login, Password); _done(); }
                catch (ValidationException ex) { Error = ex.Message; }
            });
        }
    }

    public class LoginViewModel : ViewModelBase, IPasswordReceiver
    {
        private readonly AppServices _ctx; private string _error;
        public string Login { get; set; } public string Password { get; set; }
        public string Error { get => _error; set => Set(ref _error, value); }
        public RelayCommand SubmitCommand { get; }
        public LoginViewModel(AppServices ctx, Action<User> onLogin)
        {
            _ctx = ctx;
            SubmitCommand = new RelayCommand(() =>
            {
                try { onLogin(_ctx.Auth.Login(Login, Password)); }
                catch (ValidationException ex) { Error = ex.Message; }
            });
        }
    }

    public class HomeViewModel : ViewModelBase
    {
        private readonly AppServices _ctx; private ViewModelBase _current;
        public User User { get; }
        public string Greeting => $"{User.Name} ({(User.Role == Role.Owner ? "владелец" : "кассир")})";
        public Visibility UsersVisibility => Permissions.Has(User, Permission.ManageUsers) ? Visibility.Visible : Visibility.Collapsed;
        public ViewModelBase Current { get => _current; private set { if (Set(ref _current, value)) foreach (var p in MarkNames) Raise(p); } }
        private static readonly string[] MarkNames = { "SaleMark", "ShiftMark", "SalesMark", "AnalyticsMark", "CatalogMark", "UsersMark", "BackupMark" };
        private Visibility Mark<T>() => Current is T ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SaleMark => Mark<SaleViewModel>();
        public Visibility ShiftMark => Mark<ShiftViewModel>();
        public Visibility SalesMark => Mark<SalesHistoryViewModel>();
        public Visibility AnalyticsMark => Mark<AnalyticsViewModel>();
        public Visibility CatalogMark => Mark<CatalogViewModel>();
        public Visibility UsersMark => Mark<UsersViewModel>();
        public Visibility BackupMark => Mark<BackupViewModel>();
        public RelayCommand ShowSaleCommand { get; }
        public RelayCommand ShowShiftCommand { get; }
        public RelayCommand ShowSalesCommand { get; }
        public RelayCommand ShowAnalyticsCommand { get; }
        public RelayCommand ShowBackupCommand { get; }
        public Visibility BackupVisibility => Permissions.Has(User, Permission.ManageBackups) ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>Предупреждение о давних/неудачных копиях — только владельцу.</summary>
        public string BackupWarning => !Permissions.Has(User, Permission.ManageBackups) ? null
            : string.Join(" ", new[] { Notikikassa.Core.Backup.BackupStatus.Warning(_ctx.Settings.Load().LastBackupUtc, System.DateTime.UtcNow), _ctx.BackupState.LastError }.Where(x => !string.IsNullOrEmpty(x)));
        public Visibility BackupWarningVisibility => string.IsNullOrEmpty(BackupWarning) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility AnalyticsVisibility => Permissions.Has(User, Permission.ViewAnalytics) ? Visibility.Visible : Visibility.Collapsed;
        public RelayCommand ShowCatalogCommand { get; }
        public RelayCommand ShowUsersCommand { get; }
        public RelayCommand LogoutCommand { get; }

        public HomeViewModel(AppServices ctx, User user, Action logout)
        {
            _ctx = ctx; User = user;
            ShowSaleCommand = new RelayCommand(() => Current = new SaleViewModel(_ctx, User));
            ShowBackupCommand = new RelayCommand(() => Current = new BackupViewModel(_ctx, User), () => Permissions.Has(User, Permission.ManageBackups));
            _ctx.BackupState.Changed += () => { Raise("BackupWarning"); Raise("BackupWarningVisibility"); };
            ShowAnalyticsCommand = new RelayCommand(() => Current = new AnalyticsViewModel(_ctx, User), () => Permissions.Has(User, Permission.ViewAnalytics));
            ShowSalesCommand = new RelayCommand(() => Current = new SalesHistoryViewModel(_ctx, User));
            ShowShiftCommand = new RelayCommand(() => Current = new ShiftViewModel(_ctx, User));
            ShowCatalogCommand = new RelayCommand(() => Current = new CatalogViewModel(_ctx, User));
            ShowUsersCommand = new RelayCommand(() => Current = new UsersViewModel(_ctx, User), () => Permissions.Has(User, Permission.ManageUsers));
            LogoutCommand = new RelayCommand(logout);
            Current = new SaleViewModel(_ctx, User); // после входа открывается касса (п.12 ТЗ)
        }
    }
}
