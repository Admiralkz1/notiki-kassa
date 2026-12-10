using System.Linq;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Sync;

namespace Notikikassa.Core.Services
{
    public class SaleService
    {
        private readonly ICatalogRepository _items;
        private readonly ISaleRepository _sales;
        private readonly IShiftRepository _shifts;
        private readonly IAuditLog _audit;
        private readonly IClock _clock;
        private readonly ISerializedAssignmentStore _assignments;
        private readonly ISyncStateStore _syncState;

        public SaleService(
            ICatalogRepository items,
            ISaleRepository sales,
            IShiftRepository shifts,
            IAuditLog audit,
            IClock clock,
            ISerializedAssignmentStore assignments = null,
            ISyncStateStore syncState = null)
        {
            _items = items;
            _sales = sales;
            _shifts = shifts;
            _audit = audit;
            _clock = clock;
            _assignments = assignments;
            _syncState = syncState;
        }

        public Sale Complete(User actor, Cart cart, PaymentMethod method)
        {
            Permissions.Require(actor, Permission.CreateSale);
            if (!PaymentMethods.IsSelectable(method)) throw new ValidationException("Выберите способ оплаты: наличные, Kaspi перевод или QR-код.");
            if (cart == null || cart.IsEmpty) throw new ValidationException("Корзина пуста.");
            var shift = _shifts.GetOpenForUser(actor.Id) ?? throw new ValidationException("Откройте смену, чтобы оформлять продажи.");

            var now = _clock.UtcNow;
            var sale = new Sale
            {
                Uid = Identity.NewUid(),
                CashierId = actor.Id,
                ShiftId = shift.Id,
                PaymentMethod = method,
                CreatedAt = now,
                CompletedAt = now
            };

            foreach (var line in cart.Lines)
            {
                if (line.Quantity <= 0 || line.Quantity > Cart.MaxQuantity) throw new ValidationException("Некорректное количество.");
                var item = _items.GetById(line.CatalogItemId) ?? throw new ValidationException($"Позиция «{line.Name}» не найдена.");
                if (!item.IsActive) throw new ValidationException($"Позиция «{item.Name}» отключена. Удалите её из корзины.");

                if (item.TrackingMode == "serialized")
                {
                    if (_assignments == null || line.Assignment == null || line.Quantity != 1)
                        throw new ValidationException("Серийный экземпляр не назначен этой кассе. Продажа без эксклюзивного права запрещена.");
                    var assigned = _assignments.GetActive(line.Assignment.AssignmentUid);
                    if (assigned == null || assigned.Generation != line.Assignment.Generation
                        || assigned.InstanceUid != line.Assignment.InstanceUid || assigned.CatalogItemUid != item.Uid
                        || assigned.SalePrice <= 0)
                        throw new ValidationException("Назначение серийного экземпляра отозвано или уже использовано. Обновите список назначений.");
                    sale.Items.Add(new SaleItem
                    {
                        Uid = Identity.NewUid(),
                        CatalogItemId = item.Id,
                        ItemNameSnapshot = item.Name,
                        ItemTypeSnapshot = item.Type,
                        SkuSnapshot = item.Sku,
                        Quantity = 1,
                        UnitPrice = new Money(assigned.SalePrice),
                        UnitCost = null,
                        InstanceUid = assigned.InstanceUid,
                        InventoryCode = assigned.InventoryCode,
                        SerialNumber = assigned.SerialNumber,
                        AssignmentUid = assigned.AssignmentUid,
                        AssignmentGeneration = assigned.Generation
                    });
                    // The capability is never copied into SQLite or into the cart. A fresh value is loaded again below.
                    line.Assignment = assigned;
                }
                else
                {
                    if (line.Assignment != null)
                        throw new ValidationException("Серийное назначение не может применяться к количественному товару.");
                    sale.Items.Add(new SaleItem
                    {
                        Uid = Identity.NewUid(),
                        CatalogItemId = item.Id,
                        ItemNameSnapshot = item.Name,
                        ItemTypeSnapshot = item.Type,
                        SkuSnapshot = item.Sku,
                        Quantity = line.Quantity,
                        UnitPrice = item.SalePrice,
                        UnitCost = item.PurchasePrice
                    });
                }
            }

            var subtotal = Money.Zero;
            foreach (var item in sale.Items) subtotal = subtotal + item.LineSubtotal;

            var bp = cart.DiscountBasisPoints;
            if (bp < 0 || bp > Discounts.MaxBasisPoints) throw new ValidationException("Скидка должна быть от 0 до 99,99 %.");
            var discount = Discounts.Calculate(subtotal, bp);
            var perLine = Discounts.Allocate(sale.Items.Select(i => i.LineSubtotal.Minor).ToArray(), discount.Minor);
            for (var k = 0; k < sale.Items.Count; k++)
                sale.Items[k].LineTotal = new Money(sale.Items[k].LineSubtotal.Minor - perLine[k]);

            sale.Subtotal = subtotal;
            sale.DiscountBasisPoints = bp;
            sale.Discount = discount;
            sale.Total = subtotal - discount;
            if (sale.Total.Minor <= 0) throw new ValidationException("Итог продажи после скидки должен быть больше нуля.");

            foreach (var item in sale.Items.Where(i => i.AssignmentUid != null))
            {
                if (_syncState == null || string.IsNullOrWhiteSpace(_syncState.DevicePublicId) || string.IsNullOrWhiteSpace(_syncState.DatabaseId))
                    throw new ValidationException("Касса ещё не зарегистрирована в CRM; офлайн-продажа серийного экземпляра невозможна.");
                var assignment = _assignments.GetActive(item.AssignmentUid);
                if (assignment == null || assignment.Generation != item.AssignmentGeneration)
                    throw new ValidationException("Назначение серийного экземпляра изменилось. Обновите список назначений.");
                item.CapabilityProof = SerializedSaleSignature.Create(
                    assignment.Capability,
                    _syncState.DevicePublicId,
                    _syncState.DatabaseId,
                    assignment.AssignmentUid,
                    assignment.Generation,
                    sale.Uid,
                    item.Uid,
                    assignment.InstanceUid,
                    assignment.CatalogItemUid,
                    assignment.InventoryCode,
                    assignment.SerialNumber,
                    item.UnitPrice.Minor,
                    item.LineTotal.Minor);
            }

            // The local repository consumes each assignment in the same SQLite transaction as the receipt and outbox event.
            _sales.CreateCompleted(sale, new AuditRecord
            {
                UserId = actor.Id,
                Action = "sale_completed",
                EntityType = "sale",
                CreatedAt = now
            });
            return sale;
        }
    }
}
