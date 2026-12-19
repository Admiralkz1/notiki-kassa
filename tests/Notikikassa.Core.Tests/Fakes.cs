using System;
using System.Collections.Generic;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;

namespace Notikikassa.Core.Tests
{
    public class FakeClock : IClock
    {
        public DateTime UtcNow { get; set; } = new DateTime(2026, 11, 16, 10, 0, 0, DateTimeKind.Utc);
    }

    public class FakeAudit : IAuditLog
    {
        public List<string> Actions = new List<string>();
        public void Write(long? userId, string action, string entityType, long? entityId) => Actions.Add(action);
    }

    public class FakeUsers : IUserRepository
    {
        public List<User> Items = new List<User>();
        public int CountUsers() => Items.Count;
        public bool OwnerExists() => Items.Any(u => u.Role == Role.Owner);
        public User GetById(long id) => Items.FirstOrDefault(u => u.Id == id);
        public User GetByLogin(string login) => Items.FirstOrDefault(u => string.Equals(u.Login, login, StringComparison.OrdinalIgnoreCase));
        public User GetByUid(string uid) => Items.FirstOrDefault(u => u.Uid == uid);
        public IList<User> List() => Items.ToList();
        public long Insert(User u) { u.Id = Items.Count + 1; Items.Add(u); return u.Id; }
        public void Update(User u) { }
    }

    public class FakeCategories : ICategoryRepository
    {
        public List<Category> Items = new List<Category>();
        public IList<Category> List(bool includeInactive) => Items.Where(c => includeInactive || c.IsActive).ToList();
        public Category GetById(long id) => Items.FirstOrDefault(c => c.Id == id);
        public bool NameExists(string name, long? exceptId) => Items.Any(c => c.Id != exceptId && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        public long Insert(Category c) { c.Id = Items.Count + 1; Items.Add(c); return c.Id; }
        public void Update(Category c) { }
    }

    public class FakeItems : ICatalogRepository
    {
        public List<CatalogItem> Items = new List<CatalogItem>();
        public IList<CatalogItem> Search(string text, long? categoryId, bool includeInactive) =>
            Items.Where(i => (includeInactive || i.IsActive) && (categoryId == null || i.CategoryId == categoryId)
                && (string.IsNullOrEmpty(text) || i.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderByDescending(i => i.IsActive).ToList();
        public CatalogItem GetById(long id) => Items.FirstOrDefault(i => i.Id == id);
        public long Insert(CatalogItem i) { i.Id = Items.Count + 1; Items.Add(i); return i.Id; }
        public void Update(CatalogItem i) { }
    }
}

namespace Notikikassa.Core.Tests
{
    public class FakeShifts : IShiftRepository
    {
        public List<Shift> Items = new List<Shift>();
        public List<CashMovement> MovementItems = new List<CashMovement>();
        public FakeSales Sales;
        public FakeSaleStore Store;
        public Shift GetOpenForUser(long userId) => Items.FirstOrDefault(s => s.CashierId == userId && s.Status == ShiftStatus.Open);
        public Shift GetById(long id) => Items.FirstOrDefault(s => s.Id == id);
        public IList<Shift> ListOpen() => Items.Where(s => s.Status == ShiftStatus.Open).OrderBy(s => s.OpenedAt).ToList();
        public List<AuditRecord> Audits = new List<AuditRecord>();
        public List<string> Events = new List<string>();
        public long Insert(Shift s, AuditRecord audit = null)
        {
            s.Id = Items.Count + 1; if (string.IsNullOrEmpty(s.Uid)) s.Uid = Identity.NewUid(); Items.Add(s);
            if (audit != null) Audits.Add(audit); Events.Add("shift.opened"); return s.Id;
        }
        public void Close(Shift s, AuditRecord audit = null) { if (audit != null) Audits.Add(audit); Events.Add("shift.closed:" + (s.CloseMode ?? "counted_local")); }
        public Shift GetByUid(string uid) => Items.FirstOrDefault(s => s.Uid == uid);
        public void RequestClose(long shiftId, string requestUid, string via, string commandUid, string initiatorJson, DateTime at, AuditRecord audit)
        {
            var s = GetById(shiftId);
            if (s == null || s.Status != ShiftStatus.Open || s.CloseRequested) return;
            s.CloseRequested = true; Audits.Add(audit); Events.Add("shift.close_requested:" + via);
        }
        public bool CancelCloseRequest(long shiftId, string commandUid, DateTime at, AuditRecord audit)
        {
            var s = GetById(shiftId);
            if (s == null || !s.CloseRequested || s.Status != ShiftStatus.Open) return false;
            s.CloseRequested = false; Audits.Add(audit); Events.Add("shift.close_request_cancelled"); return true;
        }
        public bool HasActiveCloseRequest(long shiftId) { var s = GetById(shiftId); return s != null && s.Status == ShiftStatus.Open && s.CloseRequested; }
        public List<ShiftCount> Counts = new List<ShiftCount>();
        public long RecordCount(ShiftCount n, AuditRecord audit) { n.Id = Counts.Count + 1; Counts.Add(n); Events.Add("shift.count_recorded"); return n.Id; }
        public IList<PaymentTotals> PaymentBreakdown(long shiftId) =>
            PaymentMethods.Selectable.Select(m => new PaymentTotals { Method = m,
                Sales = new Money(Sales?.Items.Where(x => x.ShiftId == shiftId && x.PaymentMethod == m).Sum(x => x.Total.Minor) ?? 0),
                Refunds = new Money(Store?.Refunds.Where(x => x.ShiftId == shiftId && x.PaymentMethod == m).Sum(x => x.Amount.Minor) ?? 0) }).ToList();
        public Money CashSalesTotal(long shiftId) =>
            Sales == null ? Money.Zero : new Money(Sales.Items.Where(x => x.ShiftId == shiftId && x.PaymentMethod == PaymentMethod.Cash).Sum(x => x.Total.Minor));
        public long AddMovement(CashMovement m, AuditRecord audit = null) { m.Id = MovementItems.Count + 1; MovementItems.Add(m); return m.Id; }
        public IList<CashMovement> Movements(long shiftId) => MovementItems.Where(m => m.ShiftId == shiftId).ToList();
        public Money MovementsTotal(long shiftId, CashMovementType type) => new Money(MovementItems.Where(m => m.ShiftId == shiftId && m.Type == type).Sum(m => m.Amount.Minor));
        public Money CashRefundsTotal(long shiftId) =>
            Store == null ? Money.Zero : new Money(Store.Refunds.Where(r => r.ShiftId == shiftId && r.PaymentMethod == PaymentMethod.Cash).Sum(r => r.Amount.Minor));
        public IList<Shift> ListAll() => Items.ToList();
    }

    public class FakeSales : ISaleRepository
    {
        public List<Sale> Items = new List<Sale>();
        private long _itemId;
        public void CreateCompleted(Sale s, AuditRecord audit = null)
        {
            s.Id = Items.Count + 1;
            s.SaleNumber = SaleNumber.Format(s.CreatedAt, Items.Count + 1);
            foreach (var i in s.Items) { i.Id = ++_itemId; i.SaleId = s.Id; }
            Items.Add(s);
        }
    }

    /// <summary>In-memory реализация запросов истории и возвратов поверх FakeSales.</summary>
    public class FakeSaleStore : ISaleQueryRepository, IRefundRepository
    {
        public List<Refund> Refunds = new List<Refund>();
        public List<PhysicalReturn> PhysicalReturns = new List<PhysicalReturn>();
        private readonly FakeSales _sales; private readonly FakeUsers _users; private readonly FakeItems _catalog;
        public FakeSaleStore(FakeSales sales, FakeUsers users, FakeItems catalog) { _sales = sales; _users = users; _catalog = catalog; }

        private Money RefundedOf(long saleId) => new Money(Refunds.Where(r => r.OriginalSaleId == saleId).Sum(r => r.Amount.Minor));

        public IList<SaleSummary> Search(SaleFilter f)
        {
            return _sales.Items.Where(s =>
                    (f.Range == null || (s.CreatedAt >= f.Range.FromUtc && s.CreatedAt < f.Range.ToUtc))
                    && (f.CashierId == null || s.CashierId == f.CashierId)
                    && (f.CatalogItemId == null || s.Items.Any(i => i.CatalogItemId == f.CatalogItemId))
                    && (f.CategoryId == null || s.Items.Any(i => _catalog.GetById(i.CatalogItemId)?.CategoryId == f.CategoryId)))
                .Select(s => new SaleSummary
                {
                    Id = s.Id, SaleNumber = s.SaleNumber, CreatedAt = s.CreatedAt, CashierId = s.CashierId,
                    CashierName = _users.GetById(s.CashierId)?.Name, ItemCount = s.Items.Count, UnitCount = s.Items.Sum(i => i.Quantity), Subtotal = s.Subtotal, DiscountBasisPoints = s.DiscountBasisPoints, Discount = s.Discount, Total = s.Total,
                    RefundedTotal = RefundedOf(s.Id), PaymentMethod = s.PaymentMethod
                }).ToList();
        }

        public SaleDetails GetDetails(long saleId)
        {
            var s = _sales.Items.FirstOrDefault(x => x.Id == saleId);
            if (s == null) return null;
            var d = new SaleDetails { Sale = s, CashierName = _users.GetById(s.CashierId)?.Name };
            foreach (var i in s.Items)
                d.Lines.Add(new SaleLineDetails
                {
                    Item = i,
                    RefundedQuantity = Refunds.Where(r => r.OriginalSaleId == saleId).SelectMany(r => r.Items).Where(ri => ri.SaleItemId == i.Id).Sum(ri => ri.Quantity),
                    PhysicalReturned = Refunds.Where(r => r.OriginalSaleId == saleId).SelectMany(r => r.Items).Any(ri => ri.SaleItemId == i.Id && PhysicalReturns.Any(pr => pr.RefundItemId == ri.Id))
                });
            d.Refunds.AddRange(Refunds.Where(r => r.OriginalSaleId == saleId));
            return d;
        }

        public void Create(Refund r, AuditRecord audit = null) { r.Id = Refunds.Count + 1; Refunds.Add(r); }

        public PhysicalReturn ReceivePhysical(long saleItemId, long userId, string reason, DateTime receivedAt, AuditRecord audit = null)
        {
            var refundItem = Refunds.SelectMany(r => r.Items).FirstOrDefault(ri => ri.SaleItemId == saleItemId && ri.Quantity > 0);
            if (refundItem == null) throw new ValidationException("Строка возврата не найдена.");
            var existing = PhysicalReturns.FirstOrDefault(pr => pr.RefundItemId == refundItem.Id);
            if (existing != null) return existing;
            var result = new PhysicalReturn { Id = PhysicalReturns.Count + 1, Uid = Guid.NewGuid().ToString("N"), RefundItemId = refundItem.Id, UserId = userId, Reason = reason, ReceivedAt = receivedAt };
            PhysicalReturns.Add(result);
            return result;
        }
    }
}
