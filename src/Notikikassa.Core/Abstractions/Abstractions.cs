using System;
using System.Collections.Generic;
using Notikikassa.Core.Domain;

namespace Notikikassa.Core
{
    public interface IClock { DateTime UtcNow { get; } }
    public class SystemClock : IClock { public DateTime UtcNow => DateTime.UtcNow; }
}

namespace Notikikassa.Core.Abstractions
{
    using Notikikassa.Core.Domain;

    public interface IUserRepository
    {
        int CountUsers();
        bool OwnerExists();
        User GetById(long id);
        User GetByLogin(string login);
        User GetByUid(string uid);
        IList<User> List();
        long Insert(User user);
        void Update(User user);
    }

    public interface IAuditLog
    {
        void Write(long? userId, string action, string entityType, long? entityId);
    }

    /// <summary>
    /// Запись аудита, которую репозиторий пишет В ТОЙ ЖЕ транзакции, что и финансовую операцию:
    /// либо сохраняются обе, либо ни одной. EntityId, если не задан, репозиторий заполняет id созданной записи.
    /// </summary>
    public class AuditRecord
    {
        public long? UserId { get; set; }
        public string Action { get; set; }
        public string EntityType { get; set; }
        public long? EntityId { get; set; }
        public DateTime CreatedAt { get; set; }
        /// <summary>Пользователь повторно ввёл пароль перед операцией (нужно владельцу на отозванной кассе, Р18).</summary>
        public bool Reauthenticated { get; set; }
        /// <summary>Подробности (JSON): инициатор из CRM, целевой сотрудник, причина.</summary>
        public string Details { get; set; }
    }

    public interface ICategoryRepository
    {
        IList<Category> List(bool includeInactive);
        Category GetById(long id);
        bool NameExists(string name, long? exceptId);
        long Insert(Category c);
        void Update(Category c);
    }

    public interface ICatalogRepository
    {
        /// <summary>Поиск по названию/артикулу/штрихкоду; активные первыми.</summary>
        IList<CatalogItem> Search(string text, long? categoryId, bool includeInactive);
        CatalogItem GetById(long id);
        long Insert(CatalogItem item);
        void Update(CatalogItem item);
    }
}

namespace Notikikassa.Core.Abstractions
{
    using Notikikassa.Core.Domain;

    public interface ISaleRepository
    {
        /// <summary>Атомарно: присваивает номер, сохраняет продажу, строки и запись аудита. При ошибке ничего не остаётся.</summary>
        void CreateCompleted(Sale sale, AuditRecord audit = null);
    }

    public interface IShiftRepository
    {
        Shift GetOpenForUser(long userId);
        Shift GetById(long shiftId);
        /// <summary>Открытые смены кассы (по правилу «одна касса — одна смена» не больше одной; несколько — только наследие прежней версии).</summary>
        System.Collections.Generic.IList<Shift> ListOpen();
        /// <summary>Атомарно: проверяет, что у кассира нет открытой смены, сохраняет смену и аудит.</summary>
        long Insert(Shift shift, AuditRecord audit = null);
        /// <summary>
        /// Атомарно: внутри транзакции заново считает ожидаемую сумму и сверяет её с shift.ExpectedClosingAmount
        /// (если за это время прошла операция — ValidationException), закрывает смену и пишет аудит.
        /// </summary>
        void Close(Shift shift, AuditRecord audit = null);
        /// <summary>Сумма наличных продаж смены.</summary>
        IList<PaymentTotals> PaymentBreakdown(long shiftId);
        Money CashSalesTotal(long shiftId);
        /// <summary>Атомарно: смена должна быть открыта; для изъятия внутри транзакции проверяется остаток; пишет аудит.</summary>
        long AddMovement(CashMovement m, AuditRecord audit = null);
        System.Collections.Generic.IList<CashMovement> Movements(long shiftId);
        Money MovementsTotal(long shiftId, CashMovementType type);
        /// <summary>Сумма возвратов наличными, оформленных в смене.</summary>
        Money CashRefundsTotal(long shiftId);
        System.Collections.Generic.IList<Shift> ListAll();
        Shift GetByUid(string uid);
        /// <summary>Атомарно (BEGIN IMMEDIATE): смена открыта, активного запроса нет; запрос, аудит и событие shift.close_requested.</summary>
        void RequestClose(long shiftId, string requestUid, string via, string commandUid, string initiatorJson, DateTime at, AuditRecord audit);
        /// <summary>Атомарно: снимает активный запрос; аудит и событие. false — активного запроса не было.</summary>
        bool CancelCloseRequest(long shiftId, string commandUid, DateTime at, AuditRecord audit);
        bool HasActiveCloseRequest(long shiftId);
        /// <summary>Атомарно: смена закрыта без пересчёта; пишет пересчёт, аудит и событие shift.count_recorded.</summary>
        long RecordCount(ShiftCount count, AuditRecord audit);
    }

    public interface ISaleQueryRepository
    {
        System.Collections.Generic.IList<SaleSummary> Search(SaleFilter filter);
        SaleDetails GetDetails(long saleId);
    }

    public interface IStockQuery
    {
        /// <summary>Остаток по позициям каталога (id → остаток); позиции без снимка CRM в результат не попадают.</summary>
        System.Collections.Generic.IDictionary<long, StockInfo> Get(System.Collections.Generic.IEnumerable<long> catalogItemIds);
    }

    public interface IRefundRepository
    {
        /// <summary>Атомарно; внутри транзакции повторно проверяет лимит возврата по строкам (иначе ValidationException и откат) и пишет аудит.</summary>
        void Create(Refund refund, AuditRecord audit = null);
        /// <summary>Атомарно фиксирует физическую приёмку ранее оплаченного серийного возврата.</summary>
        PhysicalReturn ReceivePhysical(long saleItemId, long userId, string reason, DateTime receivedAt, AuditRecord audit = null);
    }
}

namespace Notikikassa.Core.Abstractions
{
    using Notikikassa.Core.Domain;

    public interface IAnalyticsRepository
    {
        System.Collections.Generic.IList<SaleLineFact> SaleLines(DateRange range);
        System.Collections.Generic.IList<RefundLineFact> RefundLines(DateRange range);
    }
}
