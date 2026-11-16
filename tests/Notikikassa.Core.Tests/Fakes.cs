using System;
using System.Collections.Generic;
using System.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;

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
        public FakeSales Sales;
        public Shift GetOpenForUser(long userId) => Items.FirstOrDefault(s => s.CashierId == userId && s.Status == ShiftStatus.Open);
        public long Insert(Shift s) { s.Id = Items.Count + 1; Items.Add(s); return s.Id; }
        public void Close(Shift s) { }
        public Money CashSalesTotal(long shiftId) =>
            Sales == null ? Money.Zero : new Money(Sales.Items.Where(x => x.ShiftId == shiftId && x.PaymentMethod == PaymentMethod.Cash).Sum(x => x.Total.Minor));
    }

    public class FakeSales : ISaleRepository
    {
        public List<Sale> Items = new List<Sale>();
        public void CreateCompleted(Sale s)
        {
            s.Id = Items.Count + 1;
            s.SaleNumber = SaleNumber.Format(s.CreatedAt, Items.Count + 1);
            Items.Add(s);
        }
    }
}
