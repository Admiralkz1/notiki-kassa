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
            if (!PaymentMethods.IsSelectable(method)) throw new ValidationException("Выберите способ оплаты: наличные, Kaspi перевод или QR-код.");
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
            var subtotal = Money.Zero;
            foreach (var i in sale.Items) subtotal = subtotal + i.LineSubtotal;

            // Скидка считается здесь, из цен каталога, а не берётся из интерфейса; применять её может и кассир, и владелец.
            var bp = cart.DiscountBasisPoints;
            if (bp < 0 || bp > Discounts.MaxBasisPoints) throw new ValidationException("Скидка должна быть от 0 до 99,99 %.");
            var discount = Discounts.Calculate(subtotal, bp);
            var perLine = Discounts.Allocate(sale.Items.Select(i => i.LineSubtotal.Minor).ToArray(), discount.Minor);
            for (var k = 0; k < sale.Items.Count; k++) sale.Items[k].LineTotal = new Money(sale.Items[k].LineSubtotal.Minor - perLine[k]);

            sale.Subtotal = subtotal; sale.DiscountBasisPoints = bp; sale.Discount = discount; sale.Total = subtotal - discount;
            if (sale.Total.Minor <= 0) throw new ValidationException("Итог продажи после скидки должен быть больше нуля.");

            // Продажа и аудит — одна транзакция: при сбое записи аудита продажи тоже нет, повторное нажатие не создаст дубль.
            _sales.CreateCompleted(sale, new AuditRecord { UserId = actor.Id, Action = "sale_completed", EntityType = "sale", CreatedAt = now });
            return sale;
        }
    }
}
