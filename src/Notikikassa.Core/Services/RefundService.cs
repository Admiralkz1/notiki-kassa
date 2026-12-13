using System.Collections.Generic;
using System.Linq;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Core.Services
{
    public class RefundLineRequest
    {
        public long SaleItemId { get; set; }
        public int Quantity { get; set; }
        /// <summary>Вернуть товар на склад (решение кассира).</summary>
        public bool Restock { get; set; }
    }

    public class RefundService
    {
        private readonly IRefundRepository _refunds;
        private readonly ISaleQueryRepository _sales;
        private readonly IShiftRepository _shifts;
        private readonly IAuditLog _audit;
        private readonly IClock _clock;

        public RefundService(IRefundRepository refunds, ISaleQueryRepository sales, IShiftRepository shifts, IAuditLog audit, IClock clock)
        {
            _refunds = refunds; _sales = sales; _shifts = shifts; _audit = audit; _clock = clock;
        }

        public Refund Refund(User actor, long saleId, IEnumerable<RefundLineRequest> lines, string reason)
        {
            Permissions.Require(actor, Permission.Refund);
            reason = (reason ?? "").Trim();
            if (reason.Length == 0) throw new ValidationException("Укажите причину возврата.");
            var details = _sales.GetDetails(saleId) ?? throw new ValidationException("Продажа не найдена.");

            // Объединяем дубликаты строк, чтобы лимит проверялся по сумме.
            var wanted = (lines ?? Enumerable.Empty<RefundLineRequest>())
                .GroupBy(l => l.SaleItemId).Select(g => new RefundLineRequest { SaleItemId = g.Key, Quantity = g.Sum(x => x.Quantity), Restock = g.Any(x => x.Restock) }).ToList();
            if (wanted.Count == 0) throw new ValidationException("Выберите позиции для возврата.");

            var refund = new Refund
            {
                OriginalSaleId = saleId, UserId = actor.Id, Reason = reason, PaymentMethod = details.Sale.PaymentMethod, CreatedAt = _clock.UtcNow
            };
            var total = Money.Zero;
            foreach (var w in wanted)
            {
                var line = details.Lines.FirstOrDefault(l => l.Item.Id == w.SaleItemId) ?? throw new ValidationException("Позиция не относится к этой продаже.");
                if (w.Quantity <= 0) throw new ValidationException("Количество возврата должно быть больше нуля.");
                if (w.Quantity > line.RemainingQuantity)
                    throw new ValidationException($"«{line.Item.ItemNameSnapshot}»: можно вернуть не больше {line.RemainingQuantity} шт.");
                // Сумма — доля от фактически оплаченной суммы строки (цена на момент продажи с учётом скидки).
                var amount = Discounts.RefundAmount(line.Item.LineTotal, line.Item.Quantity, line.RefundedQuantity, w.Quantity);
                if (amount.Minor <= 0) throw new ValidationException($"«{line.Item.ItemNameSnapshot}»: сумма возврата получается нулевой.");
                refund.Items.Add(new RefundItem { SaleItemId = w.SaleItemId, Quantity = w.Quantity, Amount = amount, Restock = w.Restock });
                total = total + amount;
            }
            refund.Amount = total;

            // Возврат пишется в текущую смену кассы (свою или, у владельца, смену кассира — Р20); исполнитель — actor.
            var shift = new ShiftService(_shifts, _audit, _clock).CurrentForCashOperations(actor);
            if (details.Sale.PaymentMethod == PaymentMethod.Cash && shift == null)
                throw new ValidationException("Для возврата наличными нужна открытая смена кассы.");
            refund.ShiftId = shift?.Id;

            _refunds.Create(refund, new AuditRecord { UserId = actor.Id, Action = "refund_created", EntityType = "refund", CreatedAt = refund.CreatedAt });
            return refund;
        }

        /// <summary>Возвращает всё, что ещё не возвращено по продаже.</summary>
        public Refund RefundFull(User actor, long saleId, string reason, bool restock = false)
        {
            Permissions.Require(actor, Permission.Refund);
            var details = _sales.GetDetails(saleId) ?? throw new ValidationException("Продажа не найдена.");
            var lines = details.Lines.Where(l => l.RemainingQuantity > 0)
                .Select(l => new RefundLineRequest { SaleItemId = l.Item.Id, Quantity = l.RemainingQuantity, Restock = restock }).ToList();
            if (lines.Count == 0) throw new ValidationException("Продажа уже полностью возвращена.");
            return Refund(actor, saleId, lines, reason);
        }

        public PhysicalReturn ReceivePhysical(User actor, long saleItemId, string reason)
        {
            Permissions.Require(actor, Permission.Refund);
            reason = (reason ?? "").Trim();
            if (reason.Length == 0) throw new ValidationException("Укажите основание физической приёмки.");

            return _refunds.ReceivePhysical(saleItemId, actor.Id, reason, _clock.UtcNow,
                new AuditRecord { UserId = actor.Id, Action = "refund_physical_received", EntityType = "physical_return", CreatedAt = _clock.UtcNow });
        }
    }
}
