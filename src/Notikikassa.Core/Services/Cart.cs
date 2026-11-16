using System.Collections.Generic;
using System.Linq;
using Notikikassa.Core.Domain;

namespace Notikikassa.Core.Services
{
    public class CartLine
    {
        public long CatalogItemId { get; set; }
        public string Name { get; set; }
        public Money UnitPrice { get; set; }
        public int Quantity { get; set; }
        public Money LineTotal => UnitPrice * Quantity;
    }

    /// <summary>Корзина текущей продажи. Цены здесь только для показа; при оформлении сервис берёт их из каталога заново.</summary>
    public class Cart
    {
        public const int MaxQuantity = 9999;
        private readonly List<CartLine> _lines = new List<CartLine>();
        public IReadOnlyList<CartLine> Lines => _lines;
        public int LineCount => _lines.Count;
        public int UnitCount => _lines.Sum(l => l.Quantity);
        public bool IsEmpty => _lines.Count == 0;

        /// <summary>Сумма до скидки.</summary>
        public Money Subtotal
        {
            get { var t = Money.Zero; foreach (var l in _lines) t = t + l.LineTotal; return t; }
        }

        /// <summary>Скидка на всю продажу в сотых долях процента (0 — нет).</summary>
        public int DiscountBasisPoints { get; private set; }
        public Money Discount => Domain.Discounts.Calculate(Subtotal, DiscountBasisPoints);
        /// <summary>Итог к оплате после скидки.</summary>
        public Money Total => Subtotal - Discount;

        public void SetDiscountBasisPoints(int basisPoints)
        {
            if (basisPoints < 0 || basisPoints > Domain.Discounts.MaxBasisPoints) throw new ValidationException("Скидка должна быть от 0 до 99,99 %.");
            DiscountBasisPoints = basisPoints;
        }

        public void Add(CatalogItem item)
        {
            if (item == null || !item.IsActive) throw new ValidationException("Неактивную позицию нельзя добавить в продажу.");
            var line = _lines.FirstOrDefault(l => l.CatalogItemId == item.Id);
            if (line == null)
                _lines.Add(new CartLine { CatalogItemId = item.Id, Name = item.Name, UnitPrice = item.SalePrice, Quantity = 1 });
            else
                SetQuantity(item.Id, line.Quantity + 1);
        }

        public void SetQuantity(long catalogItemId, int quantity)
        {
            var line = _lines.FirstOrDefault(l => l.CatalogItemId == catalogItemId);
            if (line == null) return;
            if (quantity <= 0) throw new ValidationException("Количество должно быть больше нуля.");
            if (quantity > MaxQuantity) throw new ValidationException("Слишком большое количество.");
            line.Quantity = quantity;
        }

        public void Remove(long catalogItemId) => _lines.RemoveAll(l => l.CatalogItemId == catalogItemId);
        public void Clear() { _lines.Clear(); DiscountBasisPoints = 0; }
    }
}
