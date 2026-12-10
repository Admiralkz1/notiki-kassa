using System;

namespace Notikikassa.Core.Domain
{
    public enum ItemType { Product, Service }

    public class CatalogItem
    {
        public long Id { get; set; }
        /// <summary>Глобально уникальный идентификатор (для будущего объединения данных касс). Задаётся при создании записи.</summary>
        public string Uid { get; set; }
        public ItemType Type { get; set; }
        public long CategoryId { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Sku { get; set; }
        public string Barcode { get; set; }
        public Money SalePrice { get; set; }
        /// <summary>Закупочная цена; null — не задана. Кассиру не показывается.</summary>
        public Money? PurchasePrice { get; set; }
        public string ImagePath { get; set; }
        public bool IsActive { get; set; } = true;
        public string TrackingMode { get; set; } = "quantity";
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
