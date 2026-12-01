namespace Notikikassa.Core.Domain
{
    /// <summary>
    /// Остаток позиции для показа на кассе (backlog2 п.19.3). Берётся из снимка CRM минус то, что эта касса продала после него.
    /// Остаток на кассе не правится: это только показ и предупреждение. Продажа из-за остатка не блокируется.
    /// </summary>
    public class StockInfo
    {
        public bool Managed { get; set; }
        /// <summary>Учёт в филиале запущен: остаток можно показывать. Иначе — молчим, а не выдаём ноль.</summary>
        public bool Known { get; set; }
        public int OnHand { get; set; }
        public string Unit { get; set; } = "шт";
        public int? Threshold { get; set; }

        public bool Show => Managed && Known;
        public bool IsOut => Show && OnHand <= 0;
        public bool IsLow => Show && !IsOut && Threshold.HasValue && OnHand < Threshold.Value;

        /// <summary>Подпись рядом с товаром: «Остаток: 7 шт», «Мало: 2 шт», «Нет в наличии (-1 шт)».</summary>
        public string Text => !Show ? "" : IsOut ? $"Нет в наличии ({OnHand} {Unit})" : IsLow ? $"Мало: {OnHand} {Unit}" : $"Остаток: {OnHand} {Unit}";
    }
}
