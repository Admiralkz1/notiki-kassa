using System;
using System.Threading;
using System.Threading.Tasks;
using Notikikassa.Core.Sync;

namespace Notikikassa.Sync
{
    /// <summary>
    /// Фоновый обмен с CRM: каждые 30 секунд и по кнопке «Синхронизировать сейчас». Работает в пуле потоков,
    /// ни продажи, ни интерфейс его не ждут. Без регистрации ничего не делает.
    /// </summary>
    public class SyncAgent : IDisposable
    {
        public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
        private readonly SyncEngine _engine;
        private readonly Timer _timer;
        private int _running;

        /// <summary>После каждого цикла (в фоновом потоке). Подписчик сам переносит обновление в UI-поток.</summary>
        public event Action<SyncRunResult> Completed;

        public SyncAgent(SyncEngine engine)
        {
            _engine = engine;
            _timer = new Timer(_ => RunNow(), null, Timeout.Infinite, Timeout.Infinite);
        }

        public void Start() => _timer.Change(TimeSpan.FromSeconds(3), Interval);

        public void RunNow()
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
            Task.Run(() =>
            {
                SyncRunResult result;
                try { result = _engine.RunOnce(); }
                catch (Exception ex) { result = new SyncRunResult { Outcome = SyncRunOutcome.Error, Error = ex.Message }; }
                finally { Interlocked.Exchange(ref _running, 0); }
                try { Completed?.Invoke(result); } catch (Exception) { }
            });
        }

        public void Dispose() => _timer.Dispose();
    }
}
