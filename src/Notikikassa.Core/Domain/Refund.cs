using System;
using System.Collections.Generic;

namespace Notikikassa.Core.Domain
{
    public class RefundItem
    {
        public long Id { get; set; }
        /// <summary>Глобально уникальный идентификатор (для будущего объединения данных касс). Задаётся при создании записи.</summary>
        public string Uid { get; set; }
        public long RefundId { get; set; }
        public long SaleItemId { get; set; }
        public int Quantity { get; set; }
        public Money Amount { get; set; }
        /// <summary>Вернуть товар этой строки на склад. По умолчанию нет: возврат денег — это не возврат товара.</summary>
        public bool Restock { get; set; }
    }

    public sealed class PhysicalReturn
    {
        public long Id { get; set; }
        public string Uid { get; set; }
        public long RefundItemId { get; set; }
        public long UserId { get; set; }
        public string Reason { get; set; }
        public DateTime ReceivedAt { get; set; }
    }

    public class Refund
    {
        public long Id { get; set; }
        /// <summary>Глобально уникальный идентификатор (для будущего объединения данных касс). Задаётся при создании записи.</summary>
        public string Uid { get; set; }
        public long OriginalSaleId { get; set; }
        /// <summary>Сотрудник, оформивший возврат.</summary>
        public long UserId { get; set; }
        /// <summary>Смена оформившего (если открыта); для наличных обязательна.</summary>
        public long? ShiftId { get; set; }
        public string Reason { get; set; }
        public Money Amount { get; set; }
        public PaymentMethod PaymentMethod { get; set; }
        public DateTime CreatedAt { get; set; }
        public List<RefundItem> Items { get; } = new List<RefundItem>();
    }

    public enum CashMovementType { CashIn, CashOut }

    public class CashMovement
    {
        public long Id { get; set; }
        /// <summary>Глобально уникальный идентификатор (для будущего объединения данных касс). Задаётся при создании записи.</summary>
        public string Uid { get; set; }
        public long ShiftId { get; set; }
        public long UserId { get; set; }
        public CashMovementType Type { get; set; }
        public Money Amount { get; set; }
        public string Reason { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}
