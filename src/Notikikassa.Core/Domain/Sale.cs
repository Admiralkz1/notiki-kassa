using System;
using System.Collections.Generic;

namespace Notikikassa.Core.Domain
{
    public enum PaymentMethod { Cash, Card, Transfer, Other }
    public enum SaleStatus { Completed }
    public enum ShiftStatus { Open, Closed }

    public class SaleItem
    {
        public long Id { get; set; }
        public long SaleId { get; set; }
        public long CatalogItemId { get; set; }
        public string ItemNameSnapshot { get; set; }
        public ItemType ItemTypeSnapshot { get; set; }
        public string SkuSnapshot { get; set; }
        public int Quantity { get; set; }
        public Money UnitPrice { get; set; }
        public Money? UnitCost { get; set; }
        public Money LineTotal => UnitPrice * Quantity;
    }

    public class Sale
    {
        public long Id { get; set; }
        /// <summary>Присваивается репозиторием внутри транзакции: NC-YYYYMMDD-NNNN.</summary>
        public string SaleNumber { get; set; }
        public long CashierId { get; set; }
        public long ShiftId { get; set; }
        public Money Subtotal { get; set; }
        public Money Total { get; set; }
        public PaymentMethod PaymentMethod { get; set; }
        public SaleStatus Status { get; set; } = SaleStatus.Completed;
        public DateTime CreatedAt { get; set; }
        public DateTime CompletedAt { get; set; }
        public List<SaleItem> Items { get; } = new List<SaleItem>();
    }

    public class Shift
    {
        public long Id { get; set; }
        public long CashierId { get; set; }
        public Money OpeningAmount { get; set; }
        public Money? ExpectedClosingAmount { get; set; }
        public Money? ActualClosingAmount { get; set; }
        public Money? Difference { get; set; }
        public DateTime OpenedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public ShiftStatus Status { get; set; }
    }
}
