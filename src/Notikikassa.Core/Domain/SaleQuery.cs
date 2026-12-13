using System;
using System.Collections.Generic;

namespace Notikikassa.Core.Domain
{
    public enum RefundStatus { None, Partial, Full }

    public static class RefundStatusRules
    {
        public static RefundStatus Of(Money saleTotal, Money refunded)
        {
            if (refunded.Minor <= 0) return RefundStatus.None;
            return refunded.Minor >= saleTotal.Minor ? RefundStatus.Full : RefundStatus.Partial;
        }

        public static string Title(RefundStatus s)
        {
            switch (s)
            {
                case RefundStatus.Partial: return "Частично возвращена";
                case RefundStatus.Full: return "Возвращена";
                default: return "Завершена";
            }
        }
    }

    /// <summary>Диапазон дат в UTC: [FromUtc, ToUtc). Границы суток — по локальному времени кассы.</summary>
    public class DateRange
    {
        public DateTime FromUtc { get; }
        public DateTime ToUtc { get; }
        public DateRange(DateTime fromUtc, DateTime toUtc) { FromUtc = fromUtc; ToUtc = toUtc; }

        private static DateTime ToUtc_(DateTime localDate) => DateTime.SpecifyKind(localDate.Date, DateTimeKind.Local).ToUniversalTime();

        /// <summary>С локальной даты from по локальную дату to включительно.</summary>
        public static DateRange Custom(DateTime fromLocal, DateTime toLocalInclusive)
        {
            if (toLocalInclusive.Date < fromLocal.Date) throw new Services.ValidationException("Конец периода раньше начала.");
            return new DateRange(ToUtc_(fromLocal), ToUtc_(toLocalInclusive.Date.AddDays(1)));
        }

        public static DateRange Today(DateTime nowLocal) => Custom(nowLocal, nowLocal);
        public static DateRange Yesterday(DateTime nowLocal) => Custom(nowLocal.AddDays(-1), nowLocal.AddDays(-1));
        public static DateRange LastDays(DateTime nowLocal, int days) => Custom(nowLocal.AddDays(-(days - 1)), nowLocal);

        /// <summary>Текущая неделя: с понедельника по сегодня.</summary>
        public static DateRange CurrentWeek(DateTime nowLocal)
        {
            var offset = ((int)nowLocal.DayOfWeek + 6) % 7;
            return Custom(nowLocal.Date.AddDays(-offset), nowLocal);
        }

        public static DateRange CurrentMonth(DateTime nowLocal) => Custom(new DateTime(nowLocal.Year, nowLocal.Month, 1), nowLocal);

        public static DateRange PreviousMonth(DateTime nowLocal)
        {
            var first = new DateTime(nowLocal.Year, nowLocal.Month, 1).AddMonths(-1);
            return Custom(first, first.AddMonths(1).AddDays(-1));
        }
    }

    public class SaleFilter
    {
        public string ReceiptQuery { get; set; }
        public DateRange Range { get; set; }
        public long? CashierId { get; set; }
        public long? CatalogItemId { get; set; }
        public long? CategoryId { get; set; }

        public SaleFilter Clone() => (SaleFilter)MemberwiseClone();
    }

    /// <summary>Подпись «товары» в списке продаж: не длиннее MaxLength знаков, обрезка заканчивается многоточием.</summary>
    public static class SaleItemsText
    {
        public const int MaxLength = 100;

        public static string Limit(string text, int max = MaxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
            return text.Substring(0, max - 1).TrimEnd(' ', ',') + "…";
        }
    }

    public class SaleSummary
    {
        public long Id { get; set; }
        public string SaleNumber { get; set; }
        public DateTime CreatedAt { get; set; }
        public long CashierId { get; set; }
        public string CashierName { get; set; }
        public int ItemCount { get; set; }
        /// <summary>Сколько единиц продано (сумма количеств по строкам).</summary>
        public int UnitCount { get; set; }
        public Money Subtotal { get; set; }
        public int DiscountBasisPoints { get; set; }
        public Money Discount { get; set; }
        public Money Total { get; set; }
        public Money RefundedTotal { get; set; }
        public PaymentMethod PaymentMethod { get; set; }
        /// <summary>Что продано, одной строкой: «Наушники 2 шт, Мышь 1 шт» (названия на момент продажи, в порядке строк чека).</summary>
        public string ItemsText { get; set; } = "";
        public bool HasDiscount => DiscountBasisPoints > 0;
        public RefundStatus Status => RefundStatusRules.Of(Total, RefundedTotal);
    }

    public class SaleLineDetails
    {
        public SaleItem Item { get; set; }
        public int RefundedQuantity { get; set; }
        public bool PhysicalReturned { get; set; }
        public int RemainingQuantity => Item.Quantity - RefundedQuantity;
        public bool CanReceivePhysical => Item.InstanceUid != null && RefundedQuantity > 0 && !PhysicalReturned;
    }

    public class SaleDetails
    {
        public Sale Sale { get; set; }
        public string CashierName { get; set; }
        public List<SaleLineDetails> Lines { get; } = new List<SaleLineDetails>();
        public List<Refund> Refunds { get; } = new List<Refund>();
        public Money RefundedTotal
        {
            get { var t = Money.Zero; foreach (var r in Refunds) t = t + r.Amount; return t; }
        }
        public RefundStatus Status => RefundStatusRules.Of(Sale.Total, RefundedTotal);
    }
}
