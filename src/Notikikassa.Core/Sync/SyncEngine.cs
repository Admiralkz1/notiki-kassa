using System;
using System.Collections.Generic;
using System.Linq;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;

namespace Notikikassa.Core.Sync
{
    /// <summary>Паузы между повторами отправки: 5 с, 10 с, 20 с … не больше 10 минут, с разбросом ±20 %.</summary>
    public static class RetryPolicy
    {
        public static readonly TimeSpan First = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan Max = TimeSpan.FromMinutes(10);

        /// <param name="attempts">Сколько попыток уже не удалось (≥ 1).</param>
        /// <param name="jitter01">Случайное число 0…1 (для тестов — фиксированное).</param>
        public static TimeSpan Delay(int attempts, double jitter01)
        {
            var exp = Math.Min(Math.Max(attempts, 1) - 1, 20);
            var baseMs = Math.Min(First.TotalMilliseconds * Math.Pow(2, exp), Max.TotalMilliseconds);
            var factor = 0.8 + 0.4 * Math.Min(Math.Max(jitter01, 0), 1);
            return TimeSpan.FromMilliseconds(Math.Min(baseMs * factor, Max.TotalMilliseconds));
        }
    }

    public enum SyncRunOutcome { NotRegistered, Ok, Offline, Revoked, Error }

    public class SyncRunResult
    {
        public SyncRunOutcome Outcome { get; set; }
        public int Sent { get; set; }
        public int Acked { get; set; }
        public int Rejected { get; set; }
        public int ChangesApplied { get; set; }
        public int CommandsDone { get; set; }
        public bool Reconciled { get; set; }
        public string Error { get; set; }
        internal bool CatalogPhotoSync { get; set; }
    }

    /// <summary>Сводка для индикатора и экрана «Подключение к CRM».</summary>
    public class SyncStatus
    {
        public bool Registered { get; set; }
        public string BaseUrl { get; set; }
        public string DevicePublicId { get; set; }
        public bool TerminalBlocked { get; set; }
        public bool ReconcileRequired { get; set; }
        /// <summary>Что мешает завершить сверку (пропуски, конфликт).</summary>
        public string ReconcileProblem { get; set; }
        /// <summary>Команда владельца ждёт, пока кассир завершит или очистит текущий чек.</summary>
        public bool CloseWaitingForCart { get; set; }
        public DateTime? LastSyncOkUtc { get; set; }
        public string LastError { get; set; }
        public int Pending { get; set; }
        public IList<RejectedEvent> Rejected { get; set; } = new List<RejectedEvent>();
    }

    /// <summary>
    /// Обмен с CRM (план интеграции 6.6, шаг 1.3). Касса работает автономно: ошибки сети, тайм-ауты и 5xx
    /// ничего не запрещают, события остаются в очереди и уходят позже. Блокировка кассы — только по подтверждённому
    /// ответу CRM об отзыве (Р11, Р18). События удаляются из очереди только после подтверждения CRM;
    /// отклонённые не повторяются автоматически и видны владельцу. Пока требуется сверка после восстановления
    /// копии (Р19), новые события не отправляются: их номера столкнулись бы с уже принятыми.
    /// </summary>
    public class SyncEngine
    {
        public const int BatchSize = 100;
        public const int MaxBatchesPerRun = 20;
        public const int ChangesPageSize = 500;
        public const int MaxChangePagesPerRun = 20;
        public const int ReconcilePageSize = 200;
        public const int MaxReconcilePagesPerRun = 50;
        public static readonly TimeSpan AckedRetention = TimeSpan.FromDays(90);

        private readonly IOutboxStore _outbox; private readonly ISyncStateStore _state; private readonly IDeviceKeyStore _keys;
        private readonly ISyncTransport _transport; private readonly IClock _clock; private readonly IAuditLog _audit;
        private readonly IHistoryBackfill _backfill; private readonly string _appVersion; private readonly int _schema;
        private readonly Func<double> _random;
        private readonly IChangeFeedStore _changes; private readonly IImportSource _imports;
        private readonly ISerializedAssignmentStore _serializedAssignments;
        private readonly ICatalogPhotoExchange _photos;
        public Action InvalidateReceipts { get; set; }
        public Func<SyncCredentials,string> SyncReceipts { get; set; }
        private readonly RemoteCommandProcessor _commands; private readonly IReconcileStore _reconcile;
        private readonly object _gate = new object();

        public SyncEngine(IOutboxStore outbox, ISyncStateStore state, IDeviceKeyStore keys, ISyncTransport transport, IClock clock,
            IAuditLog audit, IHistoryBackfill backfill, string appVersion, int schema, Func<double> random = null,
            IChangeFeedStore changes = null, IImportSource imports = null, RemoteCommandProcessor commands = null, IReconcileStore reconcile = null,
            ISerializedAssignmentStore serializedAssignments = null, ICatalogPhotoExchange photos = null)
        {
            _photos = photos;
            _changes = changes; _imports = imports; _commands = commands; _reconcile = reconcile; _serializedAssignments = serializedAssignments;
            _outbox = outbox; _state = state; _keys = keys; _transport = transport; _clock = clock; _audit = audit;
            _backfill = backfill; _appVersion = appVersion; _schema = schema;
            var rnd = new Random();
            _random = random ?? (() => { lock (rnd) return rnd.NextDouble(); });
        }

        public static string NormalizeBaseUrl(string url)
        {
            var u = (url ?? "").Trim().TrimEnd('/');
            if (!Uri.TryCreate(u, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(parsed.Host))
                throw new ValidationException("Адрес CRM должен начинаться с https:// (например https://crm-dev.notiki.kz).");
            return parsed.GetLeftPart(UriPartial.Authority);
        }

        /// <summary>
        /// Регистрация кассы по одноразовому коду из CRM (только владелец). Токен сохраняется вне базы; затем в очередь
        /// добавляется вся прежняя история (Р7) — повторная регистрация ничего не дублирует.
        /// </summary>
        public int Enroll(User owner, string baseUrl, string code)
        {
            Permissions.Require(owner, Permission.ManageCrmConnection);
            var url = NormalizeBaseUrl(baseUrl);
            code = (code ?? "").Trim();
            if (code.Length == 0) throw new ValidationException("Введите код регистрации из CRM.");
            if (string.IsNullOrEmpty(_state.TerminalCode))
                throw new ValidationException("Сначала задайте код кассы («Резервные копии» → «Касса и филиал») — тот же, что в CRM.");

            lock (_gate)
            {
                EnrollResult r;
                try { r = _transport.Enroll(url, code, _state.DatabaseId, _state.TerminalCode, _appVersion, _schema); }
                catch (SyncTransportException ex) { throw new ValidationException("CRM не зарегистрировала кассу: " + ex.Message); }
                if (string.IsNullOrEmpty(r.Token)) throw new ValidationException("CRM не выдала токен кассы.");

                if (_keys is IBoundDeviceKeyStore bound)
                    bound.SaveBound(r.Token, r.DevicePublicId, _state.DatabaseId, url, _state.TerminalCode);
                else
                    _keys.Save(r.Token);
                _state.BaseUrl = url;
                _state.DevicePublicId = r.DevicePublicId;
                _state.TerminalBlocked = false;      // новая регистрация снимает блокировку по отзыву (Р11)
                _state.ServerTimeOffsetMs = (long)(r.ServerTimeUtc - _clock.UtcNow).TotalMilliseconds;
                _state.LastSyncError = null;
                _audit.Write(owner.Id, "crm_enrolled", "terminal", null);
                return _backfill.Run();
            }
        }

        public SyncStatus Status()
        {
            var token = SafeLoadToken();
            return new SyncStatus
            {
                Registered = !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(_state.BaseUrl),
                BaseUrl = _state.BaseUrl, DevicePublicId = _state.DevicePublicId, TerminalBlocked = _state.TerminalBlocked,
                ReconcileRequired = _state.ReconcileRequired, LastSyncOkUtc = _state.LastSyncOkUtc, LastError = _state.LastSyncError,
                ReconcileProblem = _state.ReconcileRequired ? _state.ReconcileProblem : null, CloseWaitingForCart = _commands != null && _commands.WaitingForCart,
                Pending = _outbox.PendingCount(), Rejected = _outbox.Rejected(50)
            };
        }

        /// <summary>Один цикл обмена: heartbeat, затем пакеты событий. Вызывается фоновым агентом каждые 30 с и кнопкой «Синхронизировать сейчас».</summary>
        public SyncRunResult RunOnce()
        {
            lock (_gate)
            {
                var token = SafeLoadToken();
                if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(_state.BaseUrl)) return new SyncRunResult { Outcome = SyncRunOutcome.NotRegistered };
                var cred = new SyncCredentials
                {
                    BaseUrl = _state.BaseUrl, Token = token, DatabaseId = _state.DatabaseId, TerminalCode = _state.TerminalCode,
                    AppVersion = _appVersion, Schema = _schema
                };
                var result = new SyncRunResult { Outcome = SyncRunOutcome.Ok };
                try
                {
                    var localMax = _outbox.LocalMaxSeq();
                    var reconciled = _state.ReconciledMaxSeq;
                    var hb = _transport.Heartbeat(cred, new HeartbeatRequest
                    {
                        LocalMaxSeq = localMax, Pending = _outbox.PendingCount(), LastError = _state.LastSyncError,
                        ReconciledMaxSeq = reconciled > 0 ? reconciled : (long?)null
                    });
                    _state.ServerTimeOffsetMs = (long)(hb.ServerTimeUtc - _clock.UtcNow).TotalMilliseconds;
                    ApplyReconcile(hb.ReconcileRequired, hb.MaxSeq, localMax);
                    if (!_state.ReconcileRequired) SendBatches(cred, result);
                    // Порядок цикла (план 6.6): heartbeat → события → (однократный импорт) → лента изменений → команды.
                    // Лента применяется и в режиме сверки: каталог и сотрудники нужны для восстановления записей (6.7).
                    SendImportsOnce(cred, result);
                    PullChanges(cred, result);
                    PullSerializedAssignments(cred, result);
                    if (_state.ReconcileRequired && _reconcile != null) Reconcile(cred, result);
                    if (_commands != null) RunCommands(cred, result);
                    if (result.CatalogPhotoSync && _photos != null)
                    {
                        var photoError = _photos.Sync(cred);
                        if (photoError != null && result.Error == null) result.Error = photoError;
                    }
                    if (!_state.ReconcileRequired && SyncReceipts != null)
                    {
                        var warning = SyncReceipts(cred);
                        if (result.Error == null) result.Error = warning;
                    }
                    _state.LastSyncOkUtc = _clock.UtcNow;
                    _state.LastSyncError = result.Error;
                }
                catch (SyncTransportException ex) { HandleFailure(ex, result); }
                PruneIfDue();
                return result;
            }
        }

        private void ApplyReconcile(bool crmSaysReconcile, long crmMaxSeq, long localMax)
        {
            var needed = crmSaysReconcile || crmMaxSeq > localMax;
            if (needed && !_state.ReconcileRequired)
            {
                _state.ReconcileRequired = true;
                _audit.Write(null, "reconcile_required", "terminal", null);
            }
            else if (!needed && _state.ReconcileRequired)
            {
                // Сверять нечего: CRM не получала событий новее, чем есть в этой базе (план 6.7). Иначе — только полная сверка (шаг 1.4).
                _state.ReconcileRequired = false;
                _audit.Write(null, "reconcile_not_needed", "terminal", null);
            }
        }

        private void SendBatches(SyncCredentials cred, SyncRunResult result)
        {
            for (var b = 0; b < MaxBatchesPerRun; b++)
            {
                var due = _outbox.TakeDue(_clock.UtcNow, BatchSize);
                if (due.Count == 0) return;
                due = due.TakeWhile(e => e.ExtendedReceipt == due[0].ExtendedReceipt).ToList();
                EventsResult response;
                if (due[0].ExtendedReceipt) InvalidateReceipts?.Invoke();
                try { response = _transport.SendEvents(cred, due); }
                catch (SyncTransportException ex) when (ex.Kind == SyncFailureKind.Transient || ex.Kind == SyncFailureKind.Refused)
                {
                    foreach (var e in due) Retry(e, ex.Message);
                    if (ex.Kind == SyncFailureKind.Transient) throw;
                    result.Error = ex.Message;
                    return;
                }

                result.Sent += due.Count;
                var byUid = response.Results.Where(r => r.EventUid != null).GroupBy(r => r.EventUid).ToDictionary(g => g.Key, g => g.Last());
                var stop = false;
                foreach (var e in due)
                {
                    if (!byUid.TryGetValue(e.EventUid, out var r)) { if (e.ExtendedReceipt) stop = true; Retry(e, "CRM не ответила по этому событию."); continue; }
                    switch (r.Status)
                    {
                        case EventResultStatus.Accepted:
                        case EventResultStatus.Duplicate:
                        case EventResultStatus.PendingDependency:
                            _outbox.MarkAcked(e.EventUid, _clock.UtcNow); result.Acked++; break;
                        case EventResultStatus.Rejected:
                        case EventResultStatus.Conflict:
                            _outbox.MarkRejected(e.EventUid, Describe(r)); result.Rejected++; break;
                        case EventResultStatus.SeqConflict:
                            // Номер уже занят в CRM: база восстановлена из копии. Отправку останавливаем до сверки (Р19).
                            Retry(e, Describe(r));
                            if (!_state.ReconcileRequired) { _state.ReconcileRequired = true; _audit.Write(null, "reconcile_required", "terminal", null); }
                            stop = true; break;
                        default:
                            Retry(e, Describe(r)); break;
                    }
                }
                if (stop || due.Count < BatchSize) return;
            }
        }

        /// <summary>
        /// Первичный импорт каталога и сотрудников (план 8.2) — один раз после регистрации. CRM кладёт каталог в черновик,
        /// рабочий каталог меняется только после одобрения владельцем. Отказ CRM не мешает остальному обмену; повтор — в следующем цикле.
        /// </summary>
        private void SendImportsOnce(SyncCredentials cred, SyncRunResult result)
        {
            if (_imports == null || _state.ImportSent) return;
            try
            {
                if (!_state.StaffImportSent)
                {
                    _transport.SendStaffImport(cred, _imports.StaffImportJson(cred.DatabaseId));
                    _state.StaffImportSent = true;
                }
                // Keep the original history boundary even if sales continue while the reply is lost.
                var body = _state.PendingCatalogJson;
                if (string.IsNullOrEmpty(body))
                {
                    body = _imports.CatalogImportJson(cred.DatabaseId);
                    _state.PendingCatalogJson = body;
                }
                _transport.SendCatalogImport(cred, body);
                _state.ImportSent = true;
                _state.PendingCatalogJson = null;
                _audit.Write(null, "crm_import_sent", "terminal", null);
            }
            catch (SyncTransportException ex) when (ex.Kind == SyncFailureKind.Refused)
            {
                if (ex.HttpStatus == 413 || ex.HttpStatus == 422) _state.PendingCatalogJson = null;
                result.Error = "Импорт каталога в CRM: " + ex.Message;
            }
        }

        /// <summary>
        /// Лента изменений CRM (план 6.6): каждая страница применяется одной транзакцией вместе с курсором; потерянный
        /// ответ просто повторяет страницу. Ошибка применения не сдвигает курсор и видна владельцу.
        /// </summary>
        private void PullChanges(SyncCredentials cred, SyncRunResult result)
        {
            if (_changes == null) return;
            for (var p = 0; p < MaxChangePagesPerRun; p++)
            {
                ChangesPage page;
                try { page = _transport.GetChanges(cred, _changes.Cursor, ChangesPageSize); }
                catch (SyncTransportException ex) when (ex.Kind == SyncFailureKind.Refused) { result.Error = "Лента изменений CRM: " + ex.Message; return; }
                result.CatalogPhotoSync = page.CatalogPhotoSync;
                if (page.Items.Count == 0 && page.NextCursor <= _changes.Cursor) return;
                try { _changes.ApplyPage(page.Items, page.NextCursor); }
                catch (Exception ex) when (!(ex is SyncTransportException))
                {
                    result.Error = "Изменения из CRM не применены: " + ex.Message;
                    return;
                }
                result.ChangesApplied += page.Items.Count;
                if (!page.HasMore) return;
            }
        }

        /// <summary>Получает эксклюзивные назначения своей кассы. Секрет сохраняется отдельным DPAPI-хранилищем.</summary>
        private void PullSerializedAssignments(SyncCredentials cred, SyncRunResult result)
        {
            if (_serializedAssignments == null) return;
            var transport = _transport as ISerializedAssignmentTransport;
            if (transport == null) return;
            try
            {
                _serializedAssignments.ApplyServerAssignments(transport.GetSerializedAssignments(cred));
            }
            catch (SyncTransportException ex) when (ex.Kind == SyncFailureKind.Refused)
            {
                result.Error = "Список серийных назначений CRM: " + ex.Message;
            }
        }

        /// <summary>
        /// Сверка после восстановления копии (план 6.7). Касса забирает принятые CRM события после своего номера и
        /// восстанавливает по ним записи. Режим снимается только если все события применены и в диапазоне нет номеров,
        /// которых нет и в CRM, — либо каждый такой пропуск владелец подтвердил в CRM как потерю (6.8). Простое продвижение
        /// счётчика без этой проверки запрещено.
        /// </summary>
        private void Reconcile(SyncCredentials cred, SyncRunResult result)
        {
            var after = _outbox.LocalMaxSeq();
            var missing = new List<long[]>(); var lost = new List<long[]>(); var skipped = new List<long>();
            long maxSeq = after; var complete = false;
            try
            {
                for (var p = 0; p < MaxReconcilePagesPerRun; p++)
                {
                    var page = _transport.GetReconcileEvents(cred, after, ReconcilePageSize);
                    maxSeq = Math.Max(maxSeq, page.MaxSeq);
                    missing.AddRange(page.Missing);
                    foreach (var r in page.ConfirmedLost) if (!lost.Any(x => x[0] == r[0] && x[1] == r[1])) lost.Add(r);
                    skipped.AddRange(_reconcile.ApplyPage(page.Events, missing.Concat(lost).ToList()));
                    after = Math.Max(after, page.NextAfterSeq);
                    if (!page.HasMore) { complete = true; break; }
                }
            }
            catch (SyncTransportException ex) when (ex.Kind == SyncFailureKind.Refused)
            {
                Problem(result, "Сверка с CRM: " + ex.Message);
                return;
            }
            catch (Exception ex) when (!(ex is SyncTransportException))
            {
                Problem(result, "Сверка с CRM остановлена: " + ex.Message);
                return;
            }
            if (!complete) return; // продолжится в следующем цикле

            var unresolved = missing.Where(m => !lost.Any(l => l[0] <= m[0] && l[1] >= m[1])).ToList();
            if (unresolved.Count > 0)
            {
                Problem(result, "Сверка не завершена: CRM не получала события № " + string.Join(", ", unresolved.Select(r => r[0] == r[1] ? r[0].ToString() : r[0] + "–" + r[1]))
                    + ". Если они потеряны, владелец подтверждает это в CRM; после этого сверка завершится сама.");
                return;
            }
            _reconcile.Complete(maxSeq, lost);
            _state.ReconcileRequired = false;
            _state.ReconciledMaxSeq = maxSeq;
            _state.ReconcileProblem = skipped.Count == 0 ? null
                : "Не восстановлены события № " + string.Join(", ", skipped) + ": они зависят от событий, потеря которых подтверждена.";
            _audit.Write(null, "reconcile_completed", "terminal", null);
            result.Reconciled = true;
        }

        private void Problem(SyncRunResult result, string message)
        {
            _state.ReconcileProblem = message;
            result.Error = message;
        }

        private void RunCommands(SyncCredentials cred, SyncRunResult result)
        {
            try { result.CommandsDone = _commands.Run(cred); }
            catch (SyncTransportException ex) when (ex.Kind == SyncFailureKind.Refused) { result.Error = "Команды CRM: " + ex.Message; }
        }

        private void HandleFailure(SyncTransportException ex, SyncRunResult result)
        {
            result.Error = ex.Message;
            switch (ex.Kind)
            {
                case SyncFailureKind.Revoked:
                    result.Outcome = SyncRunOutcome.Revoked;
                    if (!_state.TerminalBlocked)
                    {
                        // Только подтверждённый ответ CRM запрещает продажи и возвраты; данные и очередь сохраняются (Р11, Р18).
                        _state.TerminalBlocked = true;
                        _audit.Write(null, "terminal_revoked_received", "terminal", null);
                    }
                    break;
                case SyncFailureKind.Transient:
                    result.Outcome = SyncRunOutcome.Offline;
                    break;
                default:
                    result.Outcome = SyncRunOutcome.Error;
                    break;
            }
            _state.LastSyncError = ex.Message;
        }

        private void Retry(OutboxEvent e, string error)
        {
            var attempts = e.Attempts + 1;
            _outbox.MarkRetry(e.EventUid, attempts, _clock.UtcNow + RetryPolicy.Delay(attempts, _random()), error);
        }

        private void PruneIfDue()
        {
            var last = _state.LastPruneUtc;
            if (last.HasValue && _clock.UtcNow - last.Value < TimeSpan.FromDays(1)) return;
            _outbox.PruneAcked(_clock.UtcNow - AckedRetention);
            _state.LastPruneUtc = _clock.UtcNow;
        }

        private string SafeLoadToken()
        {
            try
            {
                if (_keys is IBoundDeviceKeyStore bound &&
                    bound.Matches(_state.DevicePublicId, _state.DatabaseId, _state.BaseUrl, _state.TerminalCode) == false)
                    return null;
                return _keys.Load();
            }
            catch (Exception) { return null; }
        }

        private static string Describe(EventResult r) =>
            string.IsNullOrEmpty(r.Code) ? (r.Message ?? r.Status.ToString()) : r.Code + (string.IsNullOrEmpty(r.Message) ? "" : ": " + r.Message);
    }
}
