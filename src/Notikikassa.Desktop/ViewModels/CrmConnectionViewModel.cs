using System;
using Notikikassa.Desktop.Services;
using System.Collections.ObjectModel;
using System.Windows;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;

namespace Notikikassa.Desktop.ViewModels
{
    /// <summary>Экран «Подключение к CRM» (только владелец): регистрация кассы по коду, состояние обмена, отклонённые события.</summary>
    public class CrmConnectionViewModel : ViewModelBase, IDisposable
    {
        public const string DefaultUrl = KassaRelease.Production;
        private readonly AppServices _ctx; private readonly User _user;
        private string _url, _code = "", _error, _message;

        public string Url { get => _url; set => Set(ref _url, value); }
        public string Code { get => _code; set => Set(ref _code, value); }
        public string Error { get => _error; set => Set(ref _error, value); }
        public string Message { get => _message; set => Set(ref _message, value); }
        public string StatusText { get; private set; } = "";
        public string TerminalText => $"Код кассы: {(_ctx.Meta.TerminalCode is var t && t.Length > 0 ? t : "не задан («Резервные копии» → «Касса и филиал»)")}. Идентификатор базы: {_ctx.Meta.DatabaseId}.";
        public ObservableCollection<string> Rejected { get; } = new ObservableCollection<string>();
        public Visibility RejectedVisibility => Rejected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        public RelayCommand EnrollCommand { get; }
        public RelayCommand SyncNowCommand { get; }

        public CrmConnectionViewModel(AppServices ctx, User user)
        {
            _ctx = ctx; _user = user;
            _url = _ctx.SyncState.BaseUrl ?? DefaultUrl;
            EnrollCommand = new RelayCommand(Enroll);
            SyncNowCommand = new RelayCommand(() => { _ctx.SyncAgent.RunNow(); Message = "Синхронизация запущена. Состояние обновится через несколько секунд."; });
            UpdateCommand = new RelayCommand(() => CheckRelease(true));
            Refresh();
            CheckRelease(false);
            _ctx.SyncChanged += OnSyncChanged;
        }

        public RelayCommand UpdateCommand { get; }
        private bool _checking;
        private string _releaseText;
        public string ReleaseText { get => _releaseText; set => Set(ref _releaseText, value); }
        public string InstalledVersion => "Версия кассы " + typeof(App).Assembly.GetName().Version.ToString(3);

        private bool ReadyToInstall() => !_disposed && !_ctx.CartHasItems &&
            KassaRelease.Allowed(_ctx.Sync.Status()) && _ctx.Shifts.GetOpenForTerminal() == null;

        private async void CheckRelease(bool install)
        {
            if (_checking || _disposed) return;
            _checking = true;
            try
            {
                var status = _ctx.Sync.Status();
                if (!status.Registered || status.BaseUrl != DefaultUrl || status.TerminalBlocked)
                {
                    ReleaseText = "Проверка обновлений доступна после подключения к рабочей CRM.";
                    return;
                }
                ReleaseText = "Проверяем версию…";
                var release = await ReleaseCheck.Check();
                if (_disposed) return;
                ReleaseText = release == null ? "Обновлений нет." : $"Доступна версия {release.Number}.";
                if (!install || release == null) return;
                const string wait = "Закройте смену, очистите корзину и завершите синхронизацию без ошибок.";
                if (!ReadyToInstall()) { ReleaseText = wait; return; }
                ReleaseText = "Загружаем установщик и проверяем контрольную сумму…";
                var path = await ReleaseCheck.Download(release);
                if (!ReadyToInstall()) { ReleaseText = wait; return; }
                if (MessageBox.Show($"Установить версию {release.Number}? Касса закроется. Подтвердите установку в Windows.",
                    "Обновление кассы", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                { ReleaseText = "Установка отложена."; return; }
                if (!ReadyToInstall()) { ReleaseText = wait; return; }
                using (var file = System.IO.File.OpenRead(path))
                {
                    release.Verify(file);
                    using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                        { UseShellExecute = true, Verb = "runas", WorkingDirectory = System.IO.Path.GetDirectoryName(path) });
                    if (process == null) throw new InvalidOperationException();
                }
                Application.Current.Shutdown();
            }
            catch (Exception) { ReleaseText = "Не удалось проверить или установить обновление. Повторите позже. Продажи доступны в прежнем режиме."; }
            finally { _checking = false; }
        }

        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _ctx.SyncChanged -= OnSyncChanged;
        }

        private void OnSyncChanged() => Application.Current?.Dispatcher.BeginInvoke(new Action(Refresh));

        private void Enroll()
        {
            Error = null; Message = null;
            try
            {
                var url = Url;
                var code = Code;
                var queued = OperationDialog.Run("Подключаем кассу и готовим историю…", () => _ctx.Sync.Enroll(_user, url, code));
                Code = "";
                Message = $"Касса подключена к CRM. В очередь отправки добавлена прежняя история: {queued} событий. Отправка идёт в фоне.";
                _ctx.SyncAgent.RunNow();
            }
            catch (ValidationException ex) { Error = ex.Message; }
            catch (AccessDeniedException ex) { Error = ex.Message; }
            catch (Exception) { Error = "Не удалось завершить подключение. Проверьте состояние обмена."; }
            Refresh();
        }

        public void Refresh()
        {
            if (_disposed) return;
            SyncStatus s;
            try { s = _ctx.Sync.Status(); } catch (Exception ex) { StatusText = "Состояние недоступно: " + ex.Message; Raise("StatusText"); return; }
            StatusText = SyncText.Describe(s, true);
            Rejected.Clear();
            foreach (var r in s.Rejected) Rejected.Add($"№{r.Seq} · {r.EventType} · {r.Error}");
            foreach (var p in new[] { "StatusText", "RejectedVisibility", "TerminalText" }) Raise(p);
        }
    }

    /// <summary>Тексты состояния обмена для индикатора и экрана подключения.</summary>
    public static class SyncText
    {
        public static string Describe(SyncStatus s, bool detailed)
        {
            if (!s.Registered) return detailed ? "Касса не подключена к CRM. Продажи работают автономно; события копятся в очереди и уйдут после подключения." : null;
            var last = s.LastSyncOkUtc.HasValue ? s.LastSyncOkUtc.Value.ToLocalTime().ToString("dd.MM HH:mm") : "ещё не было";
            var head = s.TerminalBlocked ? "CRM: касса отключена" : s.ReconcileRequired ? "CRM: требуется сверка" : !string.IsNullOrEmpty(s.LastError) ? "CRM: нет связи" : "CRM: подключено";
            var text = $"{head} · ожидают отправки: {s.Pending} · последняя синхронизация: {last}";
            if (s.Rejected.Count > 0) text += $" · отклонено: {s.Rejected.Count}";
            if (detailed)
            {
                text = $"Адрес CRM: {s.BaseUrl}. Касса в CRM: {s.DevicePublicId}.\n" + text;
                if (!string.IsNullOrEmpty(s.LastError)) text += "\nПоследняя ошибка: " + s.LastError;
                if (!string.IsNullOrEmpty(s.ReconcileProblem)) text += "\nСверка: " + s.ReconcileProblem;
            }
            return text;
        }
    }
}
