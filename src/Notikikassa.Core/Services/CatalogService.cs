using System;
using System.Collections.Generic;
using System.Linq;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Core.Services
{
    public class CatalogService
    {
        private readonly ICategoryRepository _categories;
        private readonly ICatalogRepository _items;
        private readonly IAuditLog _audit;
        private readonly IClock _clock;

        public CatalogService(ICategoryRepository categories, ICatalogRepository items, IAuditLog audit, IClock clock)
        {
            _categories = categories; _items = items; _audit = audit; _clock = clock;
        }

        /// <summary>
        /// Каталог управляется CRM (план 8.2, п. 5): после одобрения импорта каталог меняется только в CRM и приходит лентой
        /// изменений; локальная правка запрещена и здесь, а не только в интерфейсе.
        /// </summary>
        public Func<bool> CatalogManaged { get; set; }

        public bool IsManaged => CatalogManaged != null && CatalogManaged();

        private void RequireLocalEditing()
        {
            if (IsManaged) throw new ValidationException("Каталог управляется в CRM: изменения вносятся там и приходят на кассу автоматически.");
        }

        public IList<Category> ListCategories(User actor, bool includeInactive = false)
        {
            Permissions.Require(actor, Permission.ViewCatalog);
            return _categories.List(includeInactive && Permissions.Has(actor, Permission.ManageCatalog));
        }

        public Category SaveCategory(User actor, Category c)
        {
            Permissions.Require(actor, Permission.ManageCatalog);
            RequireLocalEditing();
            c.Name = (c.Name ?? "").Trim();
            if (c.Name.Length == 0) throw new ValidationException("Укажите название категории.");
            if (_categories.NameExists(c.Name, c.Id == 0 ? (long?)null : c.Id)) throw new ValidationException("Категория с таким названием уже есть.");
            if (c.Id == 0) { c.CreatedAt = _clock.UtcNow; c.Id = _categories.Insert(c); _audit.Write(actor.Id, "category_created", "category", c.Id); }
            else { _categories.Update(c); _audit.Write(actor.Id, "category_updated", "category", c.Id); }
            return c;
        }

        /// <summary>Поиск для экрана кассы и каталога. Кассиру закупочная цена обнуляется в копии.</summary>
        public IList<CatalogItem> Search(User actor, string text, long? categoryId, bool includeInactive = false)
        {
            Permissions.Require(actor, Permission.ViewCatalog);
            var canSeeCost = Permissions.Has(actor, Permission.ViewPurchasePrice);
            var inactive = includeInactive && Permissions.Has(actor, Permission.ManageCatalog);
            var list = _items.Search(text, categoryId, inactive);
            return canSeeCost ? list : list.Select(Redact).ToList();
        }

        public CatalogItem Save(User actor, CatalogItem item)
        {
            Permissions.Require(actor, Permission.ManageCatalog);
            RequireLocalEditing();
            Validate(item);
            // Kassa is not a purchase-cost repository. The owner sets and views cost in CRM.
            item.PurchasePrice = null;
            var cat = _categories.GetById(item.CategoryId);
            if (cat == null) throw new ValidationException("Выберите категорию.");
            var now = _clock.UtcNow;
            item.UpdatedAt = now;
            if (item.Id == 0) { item.CreatedAt = now; item.Id = _items.Insert(item); _audit.Write(actor.Id, "item_created", "catalog_item", item.Id); }
            else { _items.Update(item); _audit.Write(actor.Id, "item_updated", "catalog_item", item.Id); }
            return item;
        }

        /// <summary>Физически не удаляем: только is_active.</summary>
        public void SetActive(User actor, long itemId, bool active)
        {
            Permissions.Require(actor, Permission.ManageCatalog);
            RequireLocalEditing();
            var item = _items.GetById(itemId) ?? throw new ValidationException("Позиция не найдена.");
            item.IsActive = active; item.UpdatedAt = _clock.UtcNow;
            _items.Update(item);
            _audit.Write(actor.Id, active ? "item_enabled" : "item_disabled", "catalog_item", item.Id);
        }

        public static void Validate(CatalogItem i)
        {
            i.Name = (i.Name ?? "").Trim();
            i.Sku = string.IsNullOrWhiteSpace(i.Sku) ? null : i.Sku.Trim();
            i.Barcode = string.IsNullOrWhiteSpace(i.Barcode) ? null : i.Barcode.Trim();
            if (i.Name.Length == 0) throw new ValidationException("Укажите название.");
            if (i.SalePrice.Minor <= 0) throw new ValidationException("Цена продажи должна быть больше нуля.");
            if (i.PurchasePrice.HasValue && i.PurchasePrice.Value.Minor < 0) throw new ValidationException("Закупочная цена не может быть отрицательной.");
        }

        private static CatalogItem Redact(CatalogItem i) => new CatalogItem
        {
            Id = i.Id, Uid = i.Uid, Type = i.Type, CategoryId = i.CategoryId, Name = i.Name, Description = i.Description,
            Sku = i.Sku, Barcode = i.Barcode, SalePrice = i.SalePrice, PurchasePrice = null, TrackingMode = i.TrackingMode,
            ImagePath = i.ImagePath, IsActive = i.IsActive, CreatedAt = i.CreatedAt, UpdatedAt = i.UpdatedAt
        };
    }
}
