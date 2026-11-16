using System;
using System.Globalization;

namespace Notikikassa.Core.Domain
{
    /// <summary>Скидка в процентах. Проценты хранятся целым числом сотых долей (basis points): 7,5 % = 750. Деньги — только в minor units.</summary>
    public static class Discounts
    {
        public const int MaxBasisPoints = 9999; // 99,99 %: скидка 100 % — это не продажа, а выдача

        /// <summary>Разбор ввода: "10", "7,5", "7.25", "10%". Пустая строка = нет скидки (0). Допускается до двух знаков после запятой.</summary>
        public static bool TryParsePercent(string text, out int basisPoints)
        {
            basisPoints = 0;
            if (string.IsNullOrWhiteSpace(text)) return true;
            var s = text.Trim().Replace("%", "").Replace(" ", "").Replace(',', '.');
            var parts = s.Split('.');
            if (parts.Length > 2 || parts[0].Length == 0 && parts.Length == 1) return false;
            if (!int.TryParse(parts[0].Length == 0 ? "0" : parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var whole)) return false;
            var frac = 0;
            if (parts.Length == 2)
            {
                var f = parts[1];
                if (f.Length == 0 || f.Length > 2) return false;
                if (!int.TryParse(f, NumberStyles.None, CultureInfo.InvariantCulture, out frac)) return false;
                if (f.Length == 1) frac *= 10;
            }
            if (whole > 100) return false;
            var bp = whole * 100 + frac;
            if (bp > MaxBasisPoints) return false;
            basisPoints = bp;
            return true;
        }

        public static string FormatPercent(int basisPoints)
        {
            if (basisPoints == 0) return "0 %";
            var v = basisPoints / 100m;
            return v.ToString(basisPoints % 100 == 0 ? "0" : basisPoints % 10 == 0 ? "0.0" : "0.00", CultureInfo.InvariantCulture).Replace('.', ',') + " %";
        }

        /// <summary>Скидка = округление (сумма × процент) до минимальной единицы, половина — вверх.</summary>
        public static Money Calculate(Money subtotal, int basisPoints)
        {
            if (basisPoints < 0 || basisPoints > MaxBasisPoints) throw new Services.ValidationException("Скидка должна быть от 0 до 99,99 %.");
            var d = Math.Floor((decimal)subtotal.Minor * basisPoints / 10000m + 0.5m);
            return new Money((long)d);
        }

        /// <summary>
        /// Распределяет скидку по строкам пропорционально их сумме до скидки; остаток округления уходит в последнюю строку,
        /// так что сумма скидок по строкам равна общей скидке ровно. Возвращает скидку по каждой строке.
        /// </summary>
        public static long[] Allocate(long[] lineSubtotals, long totalDiscount)
        {
            var result = new long[lineSubtotals.Length];
            long sum = 0; foreach (var l in lineSubtotals) sum += l;
            if (sum <= 0 || totalDiscount <= 0) return result;
            long given = 0;
            for (var i = 0; i < lineSubtotals.Length - 1; i++)
            {
                result[i] = (long)Math.Floor((decimal)totalDiscount * lineSubtotals[i] / sum);
                given += result[i];
            }
            result[lineSubtotals.Length - 1] = totalDiscount - given;
            return result;
        }

        /// <summary>
        /// Сумма возврата для строки продажи: доля от фактически оплаченной суммы строки (после скидки).
        /// Считается накопительно, поэтому сумма всех частичных возвратов строки равна ровно её оплаченной сумме.
        /// </summary>
        public static Money RefundAmount(Money lineTotal, int soldQuantity, int alreadyRefundedQuantity, int refundQuantity)
        {
            if (soldQuantity <= 0) return Money.Zero;
            long Cum(int q) => (long)Math.Floor((decimal)lineTotal.Minor * q / soldQuantity + 0.5m);
            var after = Math.Min(alreadyRefundedQuantity + refundQuantity, soldQuantity);
            // Последняя единица забирает остаток округления.
            var afterAmount = after == soldQuantity ? lineTotal.Minor : Cum(after);
            var beforeAmount = alreadyRefundedQuantity >= soldQuantity ? lineTotal.Minor : Cum(alreadyRefundedQuantity);
            return new Money(afterAmount - beforeAmount);
        }
    }
}
