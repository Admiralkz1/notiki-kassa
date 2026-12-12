using System;

namespace Notikikassa.Core.Domain
{
    /// <summary>Only customer-visible fields. No live references to the sale or catalogue.</summary>
    public sealed class ReceiptLine
    {
        public string Name { get; }
        public string Sku { get; }
        public string InventoryCode { get; }
        public string SerialNumber { get; }
        public int Quantity { get; }
        public long UnitPrice { get; }
        public long Discount { get; }
        public long Total { get; }

        public ReceiptLine(SaleItem line)
        {
            if (line == null) throw new ArgumentNullException(nameof(line));
            Name = line.ItemNameSnapshot;
            Sku = line.SkuSnapshot;
            InventoryCode = line.InventoryCode;
            SerialNumber = line.SerialNumber;
            Quantity = line.Quantity;
            UnitPrice = line.UnitPrice.Minor;
            Total = line.LineTotal.Minor;
            Discount = line.LineDiscount.Minor;
            if (Quantity <= 0 || UnitPrice < 0 || Discount < 0 || Total < 0)
                throw new ArgumentException("Некорректные суммы строки чека.", nameof(line));
        }
    }
}
