using System;
using System.Collections.Generic;

namespace Notikikassa.Core.Domain
{
    /// <summary>
    /// Способы оплаты. Выбираются только Cash, KaspiTransfer и Qr. Card, Transfer и Other остались для чтения старых продаж и возвратов.
    /// </summary>
    public enum PaymentMethod { Cash, Card, Transfer, Other, KaspiTransfer, Qr }

    public static class PaymentMethods
    {
        public static readonly PaymentMethod[] Selectable = { PaymentMethod.Cash, PaymentMethod.KaspiTransfer, PaymentMethod.Qr };

        public static bool IsSelectable(PaymentMethod m) => Array.IndexOf(Selectable, m) >= 0;

        public static string Title(PaymentMethod m)
        {
            switch (m)
            {
                case PaymentMethod.Cash: return "Наличные";
                case PaymentMethod.KaspiTransfer: return "Kaspi перевод";
                case PaymentMethod.Qr: return "QR-код";
                case PaymentMethod.Card: return "Карта (старый способ)";
                case PaymentMethod.Transfer: return "Перевод (старый способ)";
                default: return "Другое (старый способ)";
            }
        }
    }
    public enum SaleStatus { Completed }
    public enum ShiftStatus { Open, Closed }

    public class SaleItem
    {
        public long Id { get; set; }
        /// <summary>Глобально уникальный идентификатор (для будущего объединения данных касс). Задаётся при создании записи.</summary>
        public string Uid { get; set; }
        public long SaleId { get; set; }
        public long CatalogItemId { get; set; }
        public string ItemNameSnapshot { get; set; }
        public ItemType ItemTypeSnapshot { get; set; }
        public string SkuSnapshot { get; set; }
        public int Quantity { get; set; }
        public Money UnitPrice { get; set; }
        public Money? UnitCost { get; set; }
        public string InstanceUid { get; set; }
        public string InventoryCode { get; set; }
        public string SerialNumber { get; set; }
        public string AssignmentUid { get; set; }
        public int? AssignmentGeneration { get; set; }
        public string CapabilityProof { get; set; }
        /// <summary>Цена × количество до скидки.</summary>
        public Money LineSubtotal => UnitPrice * Quantity;
        private Money? _lineTotal;
        /// <summary>Сумма строки к оплате (после скидки). Если не задана, равна LineSubtotal.</summary>
        public Money LineTotal { get => _lineTotal ?? LineSubtotal; set => _lineTotal = value; }
        public Money LineDiscount => LineSubtotal - LineTotal;
    }

    public class Sale
    {
        public long Id { get; set; }
        /// <summary>Глобально уникальный идентификатор (для будущего объединения данных касс). Задаётся при создании записи.</summary>
        public string Uid { get; set; }
        /// <summary>Присваивается репозиторием внутри транзакции: NC-YYYYMMDD-NNNN.</summary>
        public string SaleNumber { get; set; }
        public long CashierId { get; set; }
        public long ShiftId { get; set; }
        /// <summary>Сумма до скидки.</summary>
        public Money Subtotal { get; set; }
        /// <summary>Скидка в сотых долях процента (10 % = 1000); 0 — без скидки.</summary>
        public int DiscountBasisPoints { get; set; }
        public Money Discount { get; set; }
        /// <summary>Итог к оплате = Subtotal − Discount.</summary>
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
        /// <summary>Глобально уникальный идентификатор (для будущего объединения данных касс). Задаётся при создании записи.</summary>
        public string Uid { get; set; }
        public long CashierId { get; set; }
        public Money OpeningAmount { get; set; }
        public Money? ExpectedClosingAmount { get; set; }
        public Money? ActualClosingAmount { get; set; }
        public Money? Difference { get; set; }
        public DateTime OpenedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public ShiftStatus Status { get; set; }
        /// <summary>local | remote (открыта командой владельца из CRM).</summary>
        public string OpenedVia { get; set; } = "local";
        public string OpenedCommandUid { get; set; }
        /// <summary>counted_local | owner_counted | forced_unverified.</summary>
        public string CloseMode { get; set; }
        public long? ClosedByUserId { get; set; }
        public string CloseReason { get; set; }
        public string ClosedCommandUid { get; set; }
        /// <summary>Есть активный запрос закрытия: новые операции в смене запрещены (план 7.4).</summary>
        public bool CloseRequested { get; set; }
    }

    /// <summary>Инициатор удалённого действия — владелец в CRM; локальным пользователем кассы он не является (план 7.5).</summary>
    public sealed class RemoteInitiator
    {
        public string CrmUserPublicId { get; set; }
        public string Name { get; set; }
        public string CommandUid { get; set; }
    }

    /// <summary>Пересчёт наличных после закрытия без пересчёта.</summary>
    public class ShiftCount
    {
        public long Id { get; set; }
        public string Uid { get; set; }
        public long ShiftId { get; set; }
        public Money ActualAmount { get; set; }
        public Money Difference { get; set; }
        public long CountedByUserId { get; set; }
        public DateTime CountedAt { get; set; }
    }
}
