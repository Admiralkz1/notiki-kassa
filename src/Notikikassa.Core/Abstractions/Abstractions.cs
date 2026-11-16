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
        IList<User> List();
        long Insert(User user);
        void Update(User user);
    }

    public interface IAuditLog
    {
        void Write(long? userId, string action, string entityType, long? entityId);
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
        /// <summary>Атомарно: присваивает номер, сохраняет продажу и строки. При ошибке ничего не остаётся.</summary>
        void CreateCompleted(Sale sale);
    }

    public interface IShiftRepository
    {
        Shift GetOpenForUser(long userId);
        long Insert(Shift shift);
        void Close(Shift shift);
        /// <summary>Сумма наличных продаж смены.</summary>
        Money CashSalesTotal(long shiftId);
        long AddMovement(CashMovement m);
        System.Collections.Generic.IList<CashMovement> Movements(long shiftId);
        Money MovementsTotal(long shiftId, CashMovementType type);
        /// <summary>Сумма возвратов наличными, оформленных в смене.</summary>
        Money CashRefundsTotal(long shiftId);
        System.Collections.Generic.IList<Shift> ListAll();
    }

    public interface ISaleQueryRepository
    {
        System.Collections.Generic.IList<SaleSummary> Search(SaleFilter filter);
        SaleDetails GetDetails(long saleId);
    }

    public interface IRefundRepository
    {
        /// <summary>Атомарно; внутри транзакции повторно проверяет лимит возврата по строкам, иначе ValidationException и откат.</summary>
        void Create(Refund refund);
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
