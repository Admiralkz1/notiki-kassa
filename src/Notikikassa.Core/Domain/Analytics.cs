using System;
using System.Collections.Generic;

namespace Notikikassa.Core.Domain
{
    /// <summary>Строка проданной позиции для отчётов (цена и закупка — на момент продажи).</summary>
    public class SaleLineFact
    {
        public long SaleId { get; set; }
        public DateTime CreatedAt { get; set; }
        public long CashierId { get; set; }
        public PaymentMethod Method { get; set; }
        public long ItemId { get; set; }
        public string ItemName { get; set; }
        public long CategoryId { get; set; }
        public string CategoryName { get; set; }
        public int Quantity { get; set; }
        public Money LineTotal { get; set; }
        public Money? UnitCost { get; set; }
        /// <summary>Скидка, приходящаяся на эту строку (цена × количество − сумма к оплате).</summary>
        public Money Discount { get; set; }
    }

    /// <summary>Возвращённая позиция. Время — момент возврата; кассир — тот, кто провёл исходную продажу.</summary>
    public class RefundLineFact
    {
        public long RefundId { get; set; }
        public long SaleId { get; set; }
        public DateTime CreatedAt { get; set; }
        public long SaleCashierId { get; set; }
        public PaymentMethod Method { get; set; }
        public long ItemId { get; set; }
        public string ItemName { get; set; }
        public long CategoryId { get; set; }
        public string CategoryName { get; set; }
        public int Quantity { get; set; }
        public Money Amount { get; set; }
        public Money? UnitCost { get; set; }
    }

    public enum Metric { Revenue, Units, SalesCount }
    public enum Granularity { Hour, Day, Month }

    /// <summary>Прибыль: Value == null — «Не рассчитана» (нет закупочных цен), IsPartial — часть позиций без закупки.</summary>
    public class ProfitInfo
    {
        public Money? Value { get; set; }
        public bool IsPartial { get; set; }
        public string Text => Value.HasValue ? Value.Value.ToString() + (IsPartial ? " (частично)" : "") : "Не рассчитана";
    }

    public class PaymentTotals
    {
        public PaymentMethod Method { get; set; }
        public string Title => PaymentMethods.Title(Method);
        public Money Sales { get; set; }
        public Money Refunds { get; set; }
        public Money Net => Sales - Refunds;
    }

    public class OverviewStats
    {
        public IList<PaymentTotals> Payments { get; set; }
        public Money Revenue { get; set; }
        public int SalesCount { get; set; }
        public int Units { get; set; }
        public int RefundsCount { get; set; }
        public Money RefundsAmount { get; set; }
        public int RefundedUnits { get; set; }
        public Money NetRevenue { get; set; }
        /// <summary>Сумма предоставленных скидок (выручка уже за вычетом скидок).</summary>
        public Money DiscountsTotal { get; set; }
        /// <summary>Сколько продаж было со скидкой.</summary>
        public int DiscountedSalesCount { get; set; }
        /// <summary>Средний чек = выручка / число продаж; null, если продаж нет.</summary>
        public Money? AverageCheck { get; set; }
        public ProfitInfo Profit { get; set; }
    }

    public class SeriesPoint
    {
        public DateTime Start { get; set; }
        public string Label { get; set; }
        public long Value { get; set; }
    }

    public class ItemStats
    {
        public long ItemId { get; set; }
        public string Name { get; set; }
        public int Units { get; set; }
        public Money Revenue { get; set; }
        public int SalesCount { get; set; }
        public int RefundedUnits { get; set; }
        public Money RefundedAmount { get; set; }
        public Money NetRevenue { get; set; }
        public ProfitInfo Profit { get; set; }
        public int PreviousUnits { get; set; }
        public Money PreviousRevenue { get; set; }
        public int Rank { get; set; }
    }

    public class CategoryStats
    {
        public long CategoryId { get; set; }
        public string Name { get; set; }
        public int Units { get; set; }
        public Money Revenue { get; set; }
        /// <summary>Доля в общей выручке, 0..1.</summary>
        public decimal Share { get; set; }
    }

    public class PaymentShare
    {
        public PaymentMethod Method { get; set; }
        public int SalesCount { get; set; }
        public Money Amount { get; set; }
    }

    public class CashierStats
    {
        public long CashierId { get; set; }
        public string Name { get; set; }
        public int SalesCount { get; set; }
        public Money Revenue { get; set; }
        public Money? AverageCheck { get; set; }
        public int RefundsCount { get; set; }
        public Money RefundsAmount { get; set; }
        public List<PaymentShare> Payments { get; } = new List<PaymentShare>();
    }
}
