using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Backup;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Data;
using Notikikassa.Desktop.Services;
using Notikikassa.Desktop.ViewModels;
using Notikikassa.Core.Sync;
using Notikikassa.Sync;

namespace Notikikassa.Desktop
{
    public partial class App : Application
    {
        private Mutex _mutex;
        private BackupScheduler _scheduler;
        private SyncAgent _syncAgent;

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
                var deviceKeys = new DpapiDeviceKeyStore(paths.DeviceKeyFile);
                var backup = new BackupService(paths, db, settingsStore, migrations, clock, typeof(App).Assembly.GetName().Version.ToString(), deviceKeys);

                // 0. Базы нет. Не создаём пустую базу молча, если есть признаки прежних данных (прерванное восстановление, копии):
                //    иначе программа предложила бы «создать владельца», и работа пошла бы в новой пустой базе.
                if (!File.Exists(paths.DbFile))
                {
                    var decision = HandleMissingDatabase(backup, paths);
                    if (decision == MissingDbDecision.Exit) { Shutdown(); return; }
                }

                // 1. Обнаружение повреждения базы до любых изменений (ТЗ п.13).
                if (File.Exists(paths.DbFile) && !DatabaseHealthy(migrations))
                {
                    if (OfferRestore(backup, paths)) { Shutdown(); return; }
                    throw new InvalidOperationException("База данных повреждена. Восстановите её из резервной копии.");
                }

                // 2. Копия перед обновлением (п.14): если есть данные и ожидаются миграции — сначала копия; не получилась — не мигрируем.
                if (File.Exists(paths.DbFile) && migrations.CurrentVersion() > 0 && migrations.PendingCount() > 0)
                {
                    try { OperationDialog.Run("Сохраняем копию перед обновлением…", () => backup.Create(BackupKind.PreUpdate)); }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException("Не удалось создать резервную копию перед обновлением базы, обновление остановлено. Данные не изменены. " + ex.Message);
                    }
                }
                var freshDatabase = !File.Exists(paths.DbFile);
                migrations.Migrate();
                if (!migrations.IntegrityOk())
                    throw new InvalidOperationException("После обновления проверка целостности базы не пройдена. Восстановите данные из резервной копии «Перед обновлением».");

                var users = new UserRepository(db);
                var meta = new AppMetaRepository(db);
                new ReceiptDevice(meta).OnStartup(freshDatabase);
                var syncState = new SyncStateStore(meta);
                var serializedAssignments = new SerializedAssignmentRepository(
                    db, new DpapiSerializedAssignmentSecretStore(paths.SerializedAssignmentSecretsFile));
                var audit = new AuditLogRepository(db, clock);
                var catalogRepo = new CatalogRepository(db);
                var shiftRepo = new ShiftRepository(db);
                var queryRepo = new SaleQueryRepository(db);
                var ctx = new AppServices
                {
                    Analytics = new AnalyticsService(new AnalyticsRepository(db), users),
                    SaleQuery = new SaleQueryService(queryRepo),
                    Receipts = new ReceiptPreview(db),
                    Refunds = new RefundService(new RefundRepository(db), queryRepo, shiftRepo, audit, clock),
                    Sales = new SaleService(catalogRepo, new SaleRepository(db), shiftRepo, audit, clock, serializedAssignments, syncState),
                    Shifts = new ShiftService(shiftRepo, audit, clock),
                    Auth = new AuthService(users, audit, clock, new LoginThrottle(clock)),
                    Users = new UserService(users, audit, clock, shifts: shiftRepo),
                    Browser = new CatalogBrowser(db),
                    Catalog = new CatalogService(new CategoryRepository(db), catalogRepo, audit, clock),
                    Images = new ImageStore(paths.ProductImages) { MaxBytes = settingsStore.Load().MaxImageBytes },
                    Backup = backup, Settings = settingsStore, BackupState = new BackupState(), Paths = paths, Meta = meta,
                    SerializedAssignments = serializedAssignments,
                    Stock = new StockQuery(db)
                };
                // Повторный ввод пароля владельца для закрытия смены и изъятия на кассе, отозванной в CRM (Р18).
                ctx.Shifts.Reauth = ctx.Auth;
                // Обмен с CRM (шаг 1.3): без регистрации ничего не отправляет; продажи от сети не зависят.
                ctx.Receipts.RecoverInterruptedOutput();
                ctx.SyncState = syncState;
                var syncTransport = new HttpSyncTransport();
                var appVersion = typeof(App).Assembly.GetName().Version.ToString();
                ctx.Sync = new SyncEngine(new OutboxRepository(db), ctx.SyncState, deviceKeys, syncTransport,
                    clock, audit, new HistoryBackfill(db), appVersion, migrations.LatestVersion,
                    changes: new ChangeFeedStore(db), imports: new ImportSource(db),
                    // Команды владельца выполняются только через ShiftService с его проверками (шаг 1.4b).
                    commands: new RemoteCommandProcessor(syncTransport, new RemoteCommandStore(db), ctx.Shifts, users, clock, ctx.SyncState,
                        new OutboxRepository(db), () => ctx.CartHasItems, appVersion),
                    reconcile: new ReconcileApplier(db), serializedAssignments: serializedAssignments,
                    photos: new CatalogPhotoExchange(db, paths.ProductImages, syncTransport));
                ctx.Sync.InvalidateReceipts = ReceiptExchange.Invalidate;
                var receiptExchange = new ReceiptExchange(db, syncTransport);
                var printDelivery = new PrintDelivery(db, syncTransport);
                ctx.Sync.SyncReceipts = credentials =>
                {
                    var receiptWarning = receiptExchange.Sync(credentials);
                    var printWarning = printDelivery.Sync(credentials);
                    return receiptWarning ?? printWarning;
                };
                // Каталог под управлением CRM (шаг 1.4): после первой ленты с каталогом локальная правка запрещена в сервисе.
                ctx.Catalog.CatalogManaged = () => syncState.CatalogManaged;
                _syncAgent = new SyncAgent(ctx.Sync);
                _syncAgent.Completed += _ => ctx.RaiseSyncChanged();
                ctx.SyncAgent = _syncAgent;
                _scheduler = new BackupScheduler(ctx, clock);
                var shell = new ShellViewModel(ctx);
                MainWindow = new MainWindow { DataContext = shell };
                MainWindow.Show();
                _syncAgent.Start();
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
            try { _syncAgent?.Dispose(); } catch { }
            try { _mutex?.ReleaseMutex(); } catch { }
            base.OnExit(e);
        }

        private enum MissingDbDecision { Continue, Exit }

        private static MissingDbDecision HandleMissingDatabase(BackupService backup, AppPaths paths)
        {
            const string title = "Notiki kassa";
            if (backup.HasValidStagedDatabase())
            {
                if (MessageBox.Show("Рабочая база данных не найдена, но есть база, подготовленная прерванным восстановлением из копии (файл проверен).\n\n" +
                        "Завершить восстановление и использовать её?", title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                {
                    backup.CompleteInterruptedRestore();
                    return MissingDbDecision.Continue;
                }
            }
            var hasBackups = false;
            try { hasBackups = backup.List().Count > 0; } catch (Exception) { }
            if (!hasBackups) return MissingDbDecision.Continue; // первый запуск: создаём новую базу

            var answer = MessageBox.Show("Рабочая база данных не найдена, но на компьютере есть резервные копии.\n\n" +
                    "«Да» — восстановить данные из копии.\n«Нет» — создать новую ПУСТУЮ базу (прежние данные останутся только в копиях).\n«Отмена» — выйти.",
                    title, MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            if (answer == MessageBoxResult.Yes)
            {
                OfferRestoreFile(backup, paths);
                return MissingDbDecision.Exit; // после восстановления — перезапуск; при отмене выбора — тоже выход, база не создаётся
            }
            if (answer == MessageBoxResult.No &&
                MessageBox.Show("Точно создать новую пустую базу?", title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                return MissingDbDecision.Continue;
            return MissingDbDecision.Exit;
        }

        private static void OfferRestoreFile(BackupService backup, AppPaths paths)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Выберите резервную копию", Filter = "Резервные копии (*.zip)|*.zip", InitialDirectory = paths.Backups };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var path = dlg.FileName;
                var r = OperationDialog.Run("Восстанавливаем данные…", () => backup.Restore(path));
                MessageBox.Show((r.IsPartial ? "Данные восстановлены частично:\n" + string.Join("\n", r.Warnings) : "Данные восстановлены.") + "\n\nЗапустите программу снова.",
                    "Notiki kassa", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { MessageBox.Show("Восстановление не выполнено: " + ex.Message, "Notiki kassa", MessageBoxButton.OK, MessageBoxImage.Warning); }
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
                var path = dlg.FileName;
                var r = OperationDialog.Run("Восстанавливаем данные…", () => backup.Restore(path));
                MessageBox.Show((r.IsPartial ? "Данные восстановлены частично:\n" + string.Join("\n", r.Warnings) : "Данные восстановлены.") + "\n\nЗапустите программу снова.",
                    "Notiki kassa", MessageBoxButton.OK, MessageBoxImage.Information);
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
        public AuthService Auth; public UserService Users; public CatalogService Catalog; public CatalogBrowser Browser; public ImageStore Images;
        public ReceiptPreview Receipts;
        public SaleService Sales; public ShiftService Shifts; public SaleQueryService SaleQuery; public RefundService Refunds; public AnalyticsService Analytics;
        public BackupService Backup; public SettingsStore Settings; public BackupState BackupState; public AppPaths Paths; public AppMetaRepository Meta;
        public SyncEngine Sync; public SyncAgent SyncAgent; public ISyncStateStore SyncState;
        /// <summary>Остаток по данным CRM для показа рядом с товаром (только показ).</summary>
        public IStockQuery Stock;
        public ISerializedAssignmentStore SerializedAssignments;
        /// <summary>Есть ли товары в текущем чеке (экран продажи задаёт проверку): запрос закрытия ждёт его завершения (план 7.4).</summary>
        public Func<bool> CartProbe;
        public bool CartHasItems { get { var p = CartProbe; try { return p != null && p(); } catch { return false; } } }
        /// <summary>Состояние обмена с CRM изменилось (вызывается из фонового потока).</summary>
        public event Action SyncChanged;
        public void RaiseSyncChanged() => SyncChanged?.Invoke();
    }
}
