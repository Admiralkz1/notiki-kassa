using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using Microsoft.Win32;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Desktop.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class ItemRow : ThumbnailRow
    {
        public CatalogItem Item { get; set; }
        public string Name => Item.IsActive ? Item.Name : Item.Name + " (отключено)";
        public string PriceText => Item.SalePrice.ToString();
        public string Subtitle => (Item.Type == ItemType.Service ? "Услуга" : "Товар") + (string.IsNullOrEmpty(Item.Sku) ? "" : " · " + Item.Sku);
    }

    public class CatalogViewModel : ViewModelBase
    {
        private readonly AppServices _ctx; private readonly User _user;
        private string _search = ""; private Category _filter; private ItemRow _selected; private string _error;
        private readonly CatalogEditor _editor = new CatalogEditor(); private string _pendingImage;

        public CatalogPager Pager { get; }
        public ObservableCollection<ItemRow> Items { get; } = new ObservableCollection<ItemRow>();
        public ObservableCollection<Category> Categories { get; } = new ObservableCollection<Category>();
        public IList<ItemType> Types { get; } = new[] { ItemType.Product, ItemType.Service };
        public Visibility EditorVisibility => Permissions.Has(_user, Permission.ManageCatalog) && !_ctx.Catalog.IsManaged ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>Каталог управляется CRM (шаг 1.4): правка — только в CRM; здесь — пояснение вместо формы.</summary>
        public Visibility ManagedVisibility => Permissions.Has(_user, Permission.ManageCatalog) && _ctx.Catalog.IsManaged ? Visibility.Visible : Visibility.Collapsed;

        public string SearchText { get => _search; set { if (Set(ref _search, value)) Reload(); } }
        public Category FilterCategory { get => _filter; set { if (Set(ref _filter, value)) Reload(); } }
        public string Error { get => _error; set => Set(ref _error, value); }

        public ItemType EditType { get; set; } public Category EditCategory { get; set; }
        public string EditName { get; set; } public string EditSalePrice { get; set; } public string EditPurchasePrice { get; set; }
        public string EditSku { get; set; } public string EditBarcode { get; set; } public string EditDescription { get; set; }
        public bool EditActive { get; set; } = true;

        public ItemRow Selected { get => _selected; set { if (Set(ref _selected, value) && value != null) Load(value.Item); } }

        public string EditorTitle => _editor.Title;
        public string SaveText => _editor.SaveText;

        public RelayCommand NewCommand { get; }
        public RelayCommand NewCategoryCommand { get; }
        public RelayCommand PickImageCommand { get; }
        public RelayCommand SaveCommand { get; }

        public CatalogViewModel(AppServices ctx, User user)
        {
            _ctx = ctx; _user = user;
            NewCommand = new RelayCommand(StartNew);
            NewCategoryCommand = new RelayCommand(NewCategory);
            PickImageCommand = new RelayCommand(PickImage);
            SaveCommand = new RelayCommand(Save);
            Pager = new CatalogPager(Reload);
            ReloadCategories(); Reload();
        }

        private void ReloadCategories()
        {
            Categories.Clear();
            foreach (var c in _ctx.Catalog.ListCategories(_user)) Categories.Add(c);
        }

        private void Reload(int page = 0)
        {
            Items.Clear();
            var text = _search;
            var category = _filter?.Id;
            Pager.Load(page, () => _ctx.Browser.Page(_user, text, category, page, false), hits =>
            {
                foreach (var hit in hits)
                {
                    var row = new ItemRow { Item = hit.Item };
                    Items.Add(row);
                    row.LoadImage(_ctx.Images, hit.Item.ImagePath, Pager.ImageToken);
                }
            }, message => Error = message);
        }

        private void Load(CatalogItem i)
        {
            _editor.Begin(i); _pendingImage = null;
            EditType = i.Type; EditCategory = null;
            foreach (var c in Categories) if (c.Id == i.CategoryId) EditCategory = c;
            EditName = i.Name; EditSku = i.Sku; EditBarcode = i.Barcode; EditDescription = i.Description; EditActive = i.IsActive;
            EditSalePrice = i.Id == 0 ? "" : i.SalePrice.Minor % 100 == 0 ? (i.SalePrice.Minor / 100).ToString() : (i.SalePrice.Minor / 100.0m).ToString();
            EditPurchasePrice = i.PurchasePrice.HasValue ? (i.PurchasePrice.Value.Minor / 100.0m).ToString() : "";
            foreach (var p in new[] { "EditType", "EditCategory", "EditName", "EditSku", "EditBarcode", "EditDescription", "EditActive", "EditSalePrice", "EditPurchasePrice", "EditorTitle", "SaveText" }) Raise(p);
            Error = null;
        }

        private void StartNew()
        {
            Selected = null;
            Load(new CatalogItem());
        }

        private void NewCategory()
        {
            var name = Prompt.Ask("Название новой категории");
            if (string.IsNullOrWhiteSpace(name)) return;
            try { _ctx.Catalog.SaveCategory(_user, new Category { Name = name }); ReloadCategories(); Error = null; }
            catch (ValidationException ex) { Error = ex.Message; }
        }

        private void PickImage()
        {
            var dlg = new OpenFileDialog { Filter = "Изображения (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png" };
            if (dlg.ShowDialog() != true) return;
            try { _pendingImage = _ctx.Images.Import(dlg.FileName); Error = null; }
            catch (ValidationException ex) { Error = ex.Message; }
            catch (Exception ex) { Error = "Не удалось загрузить фото: " + ex.Message; }
        }

        private void Save()
        {
            try
            {
                if (!Money.TryParse(EditSalePrice, out var sale)) throw new ValidationException("Введите цену продажи числом.");
                Money? cost = null;
                if (!string.IsNullOrWhiteSpace(EditPurchasePrice))
                {
                    if (!Money.TryParse(EditPurchasePrice, out var c)) throw new ValidationException("Закупочная цена введена неверно.");
                    cost = c;
                }
                if (EditCategory == null) throw new ValidationException("Выберите категорию.");
                var fields = new CatalogItem
                {
                    Type = EditType, CategoryId = EditCategory.Id, Name = EditName, Description = EditDescription,
                    Sku = EditSku, Barcode = EditBarcode, SalePrice = sale, PurchasePrice = cost, IsActive = EditActive
                };
                _ctx.Catalog.Save(_user, _editor.Build(fields, _pendingImage));
                // Сначала полный сброс формы в режим «новая позиция», и только потом обновление списка:
                // сбой в Reload не должен оставить форму привязанной к только что сохранённой записи.
                StartNew();
                Reload();
            }
            catch (ValidationException ex) { Error = ex.Message; }
        }
    }
}
