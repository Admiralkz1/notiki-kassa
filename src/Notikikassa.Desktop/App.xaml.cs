using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Notikikassa.Core;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Data;
using Notikikassa.Desktop.Services;
using Notikikassa.Desktop.ViewModels;

namespace Notikikassa.Desktop
{
    public partial class App : Application
    {
        private Mutex _mutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            _mutex = new Mutex(true, @"Global\Notikikassa.SingleInstance", out var isNew);
            if (!isNew)
            {
                MessageBox.Show("Notiki kassa уже запущена.", "Notiki kassa", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            DispatcherUnhandledException += (s, ex) =>
            {
                MessageBox.Show("Произошла ошибка: " + ex.Exception.Message, "Notiki kassa", MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };

            try
            {
                var paths = new AppPaths(); paths.EnsureCreated();
                var db = new Db(paths.DbFile);
                var migrations = new MigrationRunner(db);
                migrations.Migrate();
                if (!migrations.IntegrityOk())
                    throw new InvalidOperationException("База данных повреждена. Восстановите её из резервной копии.");

                var clock = new SystemClock();
                var users = new UserRepository(db);
                var audit = new AuditLogRepository(db, clock);
                var catalogRepo = new CatalogRepository(db);
                var shiftRepo = new ShiftRepository(db);
                var queryRepo = new SaleQueryRepository(db);
                var ctx = new AppServices
                {
                    Analytics = new AnalyticsService(new AnalyticsRepository(db), users),
                    SaleQuery = new SaleQueryService(queryRepo),
                    Refunds = new RefundService(new RefundRepository(db), queryRepo, shiftRepo, audit, clock),
                    Sales = new SaleService(catalogRepo, new SaleRepository(db), shiftRepo, audit, clock),
                    Shifts = new ShiftService(shiftRepo, audit, clock),
                    Auth = new AuthService(users, audit, clock, new LoginThrottle(clock)),
                    Users = new UserService(users, audit, clock),
                    Catalog = new CatalogService(new CategoryRepository(db), catalogRepo, audit, clock),
                    Images = new ImageStore(paths.ProductImages)
                };
                var shell = new ShellViewModel(ctx);
                MainWindow = new MainWindow { DataContext = shell };
                MainWindow.Show();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось запустить программу: " + ex.Message, "Notiki kassa", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
            base.OnExit(e);
        }

        // Пароль нельзя привязывать через Binding: передаём его в ViewModel вручную.
        private void OnPasswordChanged(object sender, RoutedEventArgs e)
        {
            var pb = (PasswordBox)sender;
            if (pb.DataContext is IPasswordReceiver r) r.Password = pb.Password;
        }
    }

    public class AppServices
    {
        public AuthService Auth; public UserService Users; public CatalogService Catalog; public ImageStore Images;
        public SaleService Sales; public ShiftService Shifts; public SaleQueryService SaleQuery; public RefundService Refunds; public AnalyticsService Analytics;
    }
}
