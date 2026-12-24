using System;
using System.Collections.Generic;

namespace Notikikassa.Core.Sync
{
    /// <summary>Событие из очереди sync_outbox, как оно уходит в CRM (payload — ровно сохранённая строка JSON).</summary>
    public interface IPrintTransport
    {
        string SendPrintHistory(SyncCredentials credentials, string events);
    }

    public interface IReceiptTransport
    {
        bool SupportsReceipts(SyncCredentials credentials);
        string ReceiptStatus(SyncCredentials credentials, string[] uids);
        bool AttachReceipt(SyncCredentials credentials, string eventUid, string entityUid, string hash, string receipt);
    }

    public class OutboxEvent
    {
        public long Seq { get; set; }
        public string EventUid { get; set; }
        public string EventType { get; set; }
        public int SchemaVersion { get; set; }
        public string EntityUid { get; set; }
        public string UserUid { get; set; }
        public DateTime OccurredAt { get; set; }
        public bool ExtendedReceipt { get; set; }
        public string Payload { get; set; }
        public string PayloadSha256 { get; set; }
        public int Attempts { get; set; }
    }

    /// <summary>Отклонённое CRM событие — показывается владельцу.</summary>
    public class RejectedEvent
    {
        public long Seq { get; set; }
        public string EventType { get; set; }
        public string Error { get; set; }
    }

    public enum EventResultStatus { Accepted, Duplicate, PendingDependency, Rejected, Conflict, SeqConflict, Unknown }

    public class EventResult
    {
        public string EventUid { get; set; }
        public EventResultStatus Status { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
    }

    public class SyncCredentials
    {
        public string BaseUrl { get; set; }
        public string Token { get; set; }
        public string DatabaseId { get; set; }
        public string TerminalCode { get; set; }
        public string AppVersion { get; set; }
        public int Schema { get; set; }
    }

    public class EnrollResult
    {
        public string DevicePublicId { get; set; }
        public string Token { get; set; }
        public DateTime ServerTimeUtc { get; set; }
        public long MaxSeq { get; set; }
    }

    public class HeartbeatRequest
    {
        /// <summary>До какого номера касса применила события CRM при сверке; null — не сообщать.</summary>
        public long? ReconciledMaxSeq { get; set; }
        public long LocalMaxSeq { get; set; }
        public int Pending { get; set; }
        public string LastError { get; set; }
    }

    public class HeartbeatResult
    {
        public List<long[]> ConfirmedLost { get; } = new List<long[]>();
        public DateTime ServerTimeUtc { get; set; }
        public long MaxSeq { get; set; }
        public long ContiguousSeq { get; set; }
        public bool ReconcileRequired { get; set; }
        public List<long[]> OpenGaps { get; } = new List<long[]>();
    }

    public class EventsResult
    {
        public DateTime ServerTimeUtc { get; set; }
        public long MaxSeq { get; set; }
        public long ContiguousSeq { get; set; }
        public List<EventResult> Results { get; } = new List<EventResult>();
    }

    /// <summary>Строка ленты изменений CRM (GET /changes): текущее состояние категории, позиции, сотрудника или алиаса.</summary>
    public class ChangeItem
    {
        /// <summary>category | catalog_item | staff | catalog_alias | inventory_snapshot.</summary>
        public string Type { get; set; }
        public string Uid { get; set; }
        public string Name { get; set; }
        public int SortOrder { get; set; }
        public bool IsActive { get; set; }
        public string CategoryUid { get; set; }
        /// <summary>product | service.</summary>
        public string ItemType { get; set; }
        public string Description { get; set; }
        public string SearchTerms { get; set; }
        public string Sku { get; set; }
        public string Barcode { get; set; }
        public long SalePrice { get; set; }
        public long? PurchasePrice { get; set; }
        /// <summary>quantity | serialized; serial items require an exclusive terminal assignment.</summary>
        public string TrackingMode { get; set; }
        // A null value with HasMainPhoto means the CRM gallery has been cleared.
        public bool HasMainPhoto { get; set; }
        public string MainPhotoHash { get; set; }
        /// <summary>owner | cashier.</summary>
        public string Role { get; set; }
        /// <summary>Сотрудник активен и допущен к этой кассе.</summary>
        public bool Allowed { get; set; }
        public string LocalUid { get; set; }
        public string ItemUid { get; set; }
        // inventory_snapshot: остаток своего филиала (без себестоимости).
        public string Unit { get; set; }
        public bool InventoryManaged { get; set; }
        /// <summary>Остаток известен: учёт в филиале запущен. Иначе кассa не выдаёт придуманный ноль.</summary>
        public bool StockKnown { get; set; }
        public int OnHand { get; set; }
        public int? LowStockThreshold { get; set; }
        /// <summary>События этой кассы по этот номер уже учтены в остатке.</summary>
        public long ThroughEventSeq { get; set; }
    }

    public class ChangesPage
    {
        public bool CatalogPhotoSync { get; set; }
        public List<ChangeItem> Items { get; } = new List<ChangeItem>();
        public long NextCursor { get; set; }
        public bool HasMore { get; set; }
    }

    /// <summary>Команда владельца из CRM (GET /commands).</summary>
    public class RemoteCommand
    {
        public string Uid { get; set; }
        /// <summary>shift.open | shift.request_close | shift.cancel_close_request | shift.close | state.report | sync.report.</summary>
        public string Type { get; set; }
        public string TargetStaffUid { get; set; }
        public string TargetShiftUid { get; set; }
        public long? OpeningAmount { get; set; }
        /// <summary>owner_counted | forced_unverified (shift.close).</summary>
        public string Mode { get; set; }
        public long? ActualAmount { get; set; }
        public string Reason { get; set; }
        public DateTime IssuedAtUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public string InitiatorPublicId { get; set; }
        public string InitiatorName { get; set; }
    }

    public class CommandsPage
    {
        public DateTime ServerTimeUtc { get; set; }
        public List<RemoteCommand> Commands { get; } = new List<RemoteCommand>();
    }

    /// <summary>Что касса уже сделала с командой (таблица remote_commands): повторно полученная команда не выполняется второй раз.</summary>
    public class RemoteCommandRecord
    {
        public string Uid { get; set; }
        public string Type { get; set; }
        /// <summary>waiting (ждёт завершения текущего чека) | completed | rejected | failed | expired.</summary>
        public string Status { get; set; }
        public string ResultCode { get; set; }
        public string ResultJson { get; set; }
        public string EventUid { get; set; }
        public bool Reported { get; set; }
        public bool IsFinal => Status != "waiting";
    }

    public interface IRemoteCommandStore
    {
        RemoteCommandRecord Get(string uid);
        void Save(RemoteCommandRecord record);
        /// <summary>event_uid события очереди по типу и uid записи; null — нет.</summary>
        string EventUid(string eventType, string entityUid);
        /// <summary>Есть команда, ожидающая завершения текущего чека (для баннера кассира).</summary>
        bool AnyWaiting();
    }

    /// <summary>Принятое CRM событие для сверки (GET /reconcile/events).</summary>
    public class ReconcileEvent
    {
        public string EventUid { get; set; }
        public long Seq { get; set; }
        public string Type { get; set; }
        public int SchemaVersion { get; set; }
        public string EntityUid { get; set; }
        public string UserUid { get; set; }
        public DateTime OccurredAt { get; set; }
        /// <summary>Содержимое как JSON-строка (порядок ключей может отличаться от исходной строки кассы).</summary>
        public string PayloadJson { get; set; }
        /// <summary>Исходный SHA-256 строки кассы.</summary>
        public string PayloadSha256 { get; set; }
        public string Status { get; set; }
    }

    public class ReconcilePage
    {
        public List<ReconcileEvent> Events { get; } = new List<ReconcileEvent>();
        public List<long[]> Missing { get; } = new List<long[]>();
        public List<long[]> ConfirmedLost { get; } = new List<long[]>();
        public long MaxSeq { get; set; }
        public bool HasMore { get; set; }
        public long NextAfterSeq { get; set; }
    }

    /// <summary>Восстановление записей по событиям CRM (план 6.7, ReconcileApplier). Реализация — Notikikassa.Data.</summary>
    public interface IReconcileStore
    {
        /// <summary>
        /// Одна транзакция на страницу: записи восстанавливаются как уже совершённые факты (с исходными uid и суммами), в очередь
        /// кладутся подтверждённые события с теми же event_uid и seq. Событие, зависящее от записи из пропуска (gaps), пропускается
        /// и возвращается в списке; любое другое расхождение — исключение, ничего не меняется.
        /// </summary>
        IList<long> ApplyPage(IList<ReconcileEvent> events, IList<long[]> gaps);
        /// <summary>Завершение: счётчик seq продвигается до maxSeq, подтверждённые потери — в журнал, режим сверки снимается.</summary>
        void Complete(long maxSeq, IList<long[]> confirmedLost);
    }

    public enum SyncFailureKind
    {
        /// <summary>Нет сети, тайм-аут, обрыв, 5xx, 429 — касса работает автономно и повторит позже.</summary>
        Transient,
        /// <summary>CRM подтвердила отзыв или блокировку кассы (401 device_revoked / 403 device_blocked).</summary>
        Revoked,
        /// <summary>Токен неизвестен CRM (401 unauthenticated).</summary>
        Unauthenticated,
        /// <summary>Запросы идут из другой базы, чем при регистрации (409).</summary>
        DatabaseMismatch,
        /// <summary>CRM отказала в запросе по существу (422 и др.).</summary>
        Refused
    }

    public class SyncTransportException : Exception
    {
        public SyncTransportException(SyncFailureKind kind, string message, int? httpStatus = null, string code = null, Exception inner = null)
            : base(message, inner) { Kind = kind; HttpStatus = httpStatus; Code = code; }
        public SyncFailureKind Kind { get; }
        public int? HttpStatus { get; }
        public string Code { get; }
    }

    /// <summary>HTTPS-обмен с CRM (реализация — Notikikassa.Sync). Ошибки — только SyncTransportException.</summary>
    public interface ISyncTransport
    {
        EnrollResult Enroll(string baseUrl, string code, string databaseId, string terminalCode, string appVersion, int schema);
        HeartbeatResult Heartbeat(SyncCredentials credentials, HeartbeatRequest request);
        EventsResult SendEvents(SyncCredentials credentials, IList<OutboxEvent> events);
        /// <summary>Первичный импорт: тело — готовый JSON (с database_id).</summary>
        void SendCatalogImport(SyncCredentials credentials, string bodyJson);
        void SendStaffImport(SyncCredentials credentials, string bodyJson);
        ChangesPage GetChanges(SyncCredentials credentials, long cursor, int limit);
        CommandsPage GetCommands(SyncCredentials credentials);
        /// <summary>Статус команды; 409 command_expired — SyncTransportException(Refused, code = command_expired).</summary>
        void ReportCommand(SyncCredentials credentials, string uid, string status, string resultCode, string resultJson, string eventUid);
        ReconcilePage GetReconcileEvents(SyncCredentials credentials, long afterSeq, int limit);
    }

    /// <summary>Применение ленты изменений (реализация — Notikikassa.Data): страница и курсор — одной транзакцией.</summary>
    public interface ICatalogPhotoExchange
    {
        string Sync(SyncCredentials credentials);
    }

    public interface ICatalogPhotoTransport
    {
        string UploadPhoto(SyncCredentials credentials, string uid, string sha256, byte[] contents);
        byte[] DownloadPhoto(SyncCredentials credentials, string uid, string sha256);
    }

    public interface IChangeFeedStore
    {
        long Cursor { get; }
        /// <summary>Применяет страницу целиком и сохраняет курсор в той же транзакции; при ошибке не меняется ничего.</summary>
        void ApplyPage(IList<ChangeItem> items, long nextCursor);
    }

    /// <summary>Данные первичного импорта каталога и сотрудников (без фото, без хешей паролей и PIN).</summary>
    public interface IImportSource
    {
        string CatalogImportJson(string databaseId);
        string StaffImportJson(string databaseId);
    }

    /// <summary>Очередь sync_outbox (реализация — Notikikassa.Data).</summary>
    public interface IOutboxStore
    {
        /// <summary>Ожидающие события, срок повтора которых наступил, по порядку seq.</summary>
        IList<OutboxEvent> TakeDue(DateTime nowUtc, int limit);
        void MarkAcked(string eventUid, DateTime atUtc);
        void MarkRejected(string eventUid, string error);
        void MarkRetry(string eventUid, int attempts, DateTime nextAttemptUtc, string error);
        /// <summary>Последний выданный номер события (счётчик, а не MAX(seq): старые события удаляются).</summary>
        long LocalMaxSeq();
        int PendingCount();
        IList<RejectedEvent> Rejected(int limit);
        /// <summary>Удаляет только подтверждённые события старше срока; ожидающие и отклонённые не трогает.</summary>
        int PruneAcked(DateTime olderThanUtc);
    }

    /// <summary>Состояние подключения к CRM в app_meta (едет вместе с базой).</summary>
    public interface ISyncStateStore
    {
        string BaseUrl { get; set; }
        string DevicePublicId { get; set; }
        bool TerminalBlocked { get; set; }
        bool ReconcileRequired { get; set; }
        DateTime? LastSyncOkUtc { get; set; }
        string LastSyncError { get; set; }
        long ServerTimeOffsetMs { get; set; }
        DateTime? LastPruneUtc { get; set; }
        /// <summary>Первичный импорт каталога и сотрудников уже принят CRM.</summary>
        bool ImportSent { get; set; }
        bool StaffImportSent { get; set; }
        string PendingCatalogJson { get; set; }
        long ReconciledMaxSeq { get; set; }
        /// <summary>Что мешает завершить сверку (для экрана «CRM»); null — ничего.</summary>
        string ReconcileProblem { get; set; }
        string DatabaseId { get; }
        string TerminalCode { get; }
    }

    /// <summary>Хранилище токена кассы вне SQLite (DPAPI): не попадает в резервные копии.</summary>
    public interface IBoundDeviceKeyStore : IDeviceKeyStore
    {
        void SaveBound(string token, string device, string database, string url, string terminal);
        // null only for a readable legacy token with no binding.
        bool? Matches(string device, string database, string url, string terminal);
    }

    public interface IDeviceKeyStore
    {
        string Load();
        void Save(string token);
        void Delete();
    }

    /// <summary>Выгрузка истории (события для операций, совершённых до регистрации). Повторный запуск ничего не дублирует.</summary>
    public interface IHistoryBackfill
    {
        int Run();
    }
}
