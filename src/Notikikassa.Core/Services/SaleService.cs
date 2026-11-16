using System.Linq;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Core.Services
{
    public class SaleService
    {
        private readonly ICatalogRepository _items;
        private readonly ISaleRepository _sales;
        private readonly IShiftRepository _shifts;
        private readonly IAuditLog _audit;
        private readonly IClock _clock;

        public SaleService(ICatalogRepository items, ISaleRepository sales, IShiftRepository shifts, IAuditLog audit, IClock clock)
        {
            _items = items; _sales = sales; _shifts = shifts; _audit = audit; _clock = clock;
        }

        public Sale Complete(User actor, Cart cart, PaymentMethod method)
        {
            Permissions.Require(actor, Permission.CreateSale);
            if (cart == null || cart.IsEmpty) throw new ValidationException("Корзина пуста.");
            var shift = _shifts.GetOpenForUser(actor.Id) ?? throw new ValidationException("Откройте смену, чтобы оформлять продажи.");

            var now = _clock.UtcNow;
            var sale = new Sale { CashierId = actor.Id, ShiftId = shift.Id, PaymentMethod = method, CreatedAt = now, CompletedAt = now };
            foreach (var line in cart.Lines)
            {
                if (line.Quantity <= 0 || line.Quantity > Cart.MaxQuantity) throw new ValidationException("Некорректное количество.");
                // Берём позицию напрямую из репозитория: цена и закупка — актуальные, не из UI и не «обезличенные» для кассира.
                var item = _items.GetById(line.CatalogItemId) ?? throw new ValidationException($"Позиция «{line.Name}» не найдена.");
                if (!item.IsActive) throw new ValidationException($"Позиция «{item.Name}» отключена. Удалите её из корзины.");
                sale.Items.Add(new SaleItem
                {
                    CatalogItemId = item.Id, ItemNameSnapshot = item.Name, ItemTypeSnapshot = item.Type, SkuSnapshot = item.Sku,
                    Quantity = line.Quantity, UnitPrice = item.SalePrice, UnitCost = item.PurchasePrice
                });
            }
            var total = Money.Zero;
            foreach (var i in sale.Items) total = total + i.LineTotal;
            sale.Subtotal = total; sale.Total = total;

            _sales.CreateCompleted(sale);
            _audit.Write(actor.Id, "sale_completed", "sale", sale.Id);
            return sale;
        }
    }
}
