using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Notikikassa.Core;
using Notikikassa.Core.Backup;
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
        private BackupScheduler _scheduler;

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
                var clock = new SystemClock();
                var settingsStore = new SettingsStore(paths.SettingsFile);
                var backup = new BackupService(paths, db, settingsStore, migrations, clock, typeof(App).Assembly.GetName().Version.ToString());

                // 1. Обнаружение повреждения базы до любых изменений (ТЗ п.13).
                if (File.Exists(paths.DbFile) && !DatabaseHealthy(migrations))
                {
                    if (OfferRestore(backup, paths)) { Shutdown(); return; }
                    throw new InvalidOperationException("База данных повреждена. Восстановите её из резервной копии.");
                }

                // 2. Копия перед обновлением (п.14): если есть данные и ожидаются миграции — сначала копия; не получилась — не мигрируем.
                if (File.Exists(paths.DbFile) && migrations.CurrentVersion() > 0 && migrations.PendingCount() > 0)
                {
                    try { backup.Create(BackupKind.PreUpdate); }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException("Не удалось создать резервную копию перед обновлением базы, обновление остановлено. Данные не изменены. " + ex.Message);
                    }
                }
                migrations.Migrate();
                if (!migrations.IntegrityOk())
                    throw new InvalidOperationException("После обновления проверка целостности базы не пройдена. Восстановите данные из резервной копии «Перед обновлением».");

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
                    Images = new ImageStore(paths.ProductImages) { MaxBytes = settingsStore.Load().MaxImageBytes },
                    Backup = backup, Settings = settingsStore, BackupState = new BackupState(), Paths = paths, Meta = new AppMetaRepository(db)
                };
                _scheduler = new BackupScheduler(ctx, clock);
                var shell = new ShellViewModel(ctx);
                MainWindow = new MainWindow { DataContext = shell };
                MainWindow.Show();
                _scheduler.Start(); // автоматическая копия раз в сутки: сразу при запуске и далее каждый час проверяем, не пора ли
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

        private static bool DatabaseHealthy(MigrationRunner migrations)
        {
            try { return migrations.IntegrityOk(); } catch (Exception) { return false; }
        }

        /// <summary>База повреждена: предлагаем выбрать копию. True — данные восстановлены, программу надо перезапустить.</summary>
        private static bool OfferRestore(BackupService backup, AppPaths paths)
        {
            if (MessageBox.Show("База данных повреждена.\n\nВосстановить её из резервной копии? (Повреждённый файл будет сохранён отдельно, ничего не удаляется.)",
                    "Notiki kassa", MessageBoxButton.YesNo, MessageBoxImage.Error) != MessageBoxResult.Yes) return false;
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Выберите резервную копию", Filter = "Резервные копии (*.zip)|*.zip", InitialDirectory = paths.Backups };
            if (dlg.ShowDialog() != true) return false;
            try
            {
                backup.Restore(dlg.FileName);
                MessageBox.Show("Данные восстановлены. Запустите программу снова.", "Notiki kassa", MessageBoxButton.OK, MessageBoxImage.Information);
                return true;
            }
            catch (ValidationException ex) { MessageBox.Show(ex.Message, "Notiki kassa", MessageBoxButton.OK, MessageBoxImage.Warning); return false; }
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
        public BackupService Backup; public SettingsStore Settings; public BackupState BackupState; public AppPaths Paths; public AppMetaRepository Meta;
    }
}
