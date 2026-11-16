using System;
using Notikikassa.Core.Domain;

namespace Notikikassa.Core.Services
{
    /// <summary>
    /// Состояние формы каталога: создаём новую позицию или правим существующую.
    /// Build всегда возвращает НОВЫЙ объект и не меняет состояние редактора, поэтому
    /// режим правки включается только явным Begin(существующая) и выключается Reset().
    /// </summary>
    public class CatalogEditor
    {
        private long _id;
        private DateTime _createdAt;
        private string _imagePath;
        private string _title;

        public bool IsNew => _id == 0;
        public long Id => _id;
        public string Title => IsNew ? "Новая позиция" : "Редактирование: " + _title;
        public string SaveText => IsNew ? "Добавить" : "Сохранить изменения";

        public void Begin(CatalogItem existing)
        {
            if (existing == null || existing.Id == 0) { Reset(); return; }
            _id = existing.Id; _createdAt = existing.CreatedAt; _imagePath = existing.ImagePath; _title = existing.Name;
        }

        public void Reset() { _id = 0; _createdAt = default(DateTime); _imagePath = null; _title = null; }

        /// <summary>Собирает позицию из введённых полей; ImagePath берётся новый или прежний.</summary>
        public CatalogItem Build(CatalogItem fields, string newImagePath)
        {
            return new CatalogItem
            {
                Id = _id, CreatedAt = _createdAt,
                Type = fields.Type, CategoryId = fields.CategoryId, Name = fields.Name, Description = fields.Description,
                Sku = fields.Sku, Barcode = fields.Barcode, SalePrice = fields.SalePrice, PurchasePrice = fields.PurchasePrice,
                IsActive = fields.IsActive, ImagePath = newImagePath ?? _imagePath
            };
        }
    }
}
