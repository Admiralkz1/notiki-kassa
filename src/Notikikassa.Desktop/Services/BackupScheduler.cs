using System;
using System.Windows.Threading;
using Notikikassa.Core;
using Notikikassa.Core.Backup;

namespace Notikikassa.Desktop.Services
{
    /// <summary>Состояние последней попытки автоматической копии (для предупреждения владельцу).</summary>
    public class BackupState
    {
        public string LastError { get; private set; }
        public event Action Changed;
        public void SetError(string error) { LastError = error; Changed?.Invoke(); }
        public void Notify() { Changed?.Invoke(); }
    }

    /// <summary>Раз в сутки (проверка каждый час, пока программа открыта): автоматическая копия, если последняя полностью успешная старше 24 часов.</summary>
    public class BackupScheduler
    {
        private readonly AppServices _ctx; private readonly IClock _clock;
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        private DateTime _lastAttemptUtc = DateTime.MinValue;
        private int _running; // 1 — копия уже делается

        public BackupScheduler(AppServices ctx, IClock clock)
        {
            _ctx = ctx; _clock = clock;
            _timer.Tick += (s, e) => RunIfDue();
        }

        public void Start() { RunIfDue(); _timer.Start(); }

        public void RunIfDue()
        {
            var now = _clock.UtcNow;
            DateTime? last;
            try { last = _ctx.Settings.Load().LastBackupUtc; }
            catch (Exception ex)
            {
                _ctx.BackupState.SetError("Не удалось прочитать настройки резервирования: " + ex.Message);
                return;
            }
            var due = !last.HasValue || now - last.Value >= TimeSpan.FromHours(24);
            if (!due || now - _lastAttemptUtc < TimeSpan.FromHours(1)) return; // не долбим диск при недоступной папке
            if (System.Threading.Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
            _lastAttemptUtc = now;
            var dispatcher = Dispatcher.CurrentDispatcher;
            // Снимок базы, архив с фото и копия на флешку — в фоне, чтобы касса не «замирала» посреди продажи.
            // SQLite (WAL) позволяет читать снимок параллельно с записью продаж.
            System.Threading.Tasks.Task.Run(() =>
            {
                string error;
                try
                {
                    var r = _ctx.Backup.Create(BackupKind.Auto);
                    error = r.FullSuccess ? null : "Копия сохранена только на этом компьютере: " + r.ExternalError;
                }
                catch (Exception ex) { error = "Автоматическая резервная копия не создана: " + ex.Message; }
                dispatcher.BeginInvoke(new Action(() => { _ctx.BackupState.SetError(error); System.Threading.Interlocked.Exchange(ref _running, 0); }));
            });
        }
    }
}
