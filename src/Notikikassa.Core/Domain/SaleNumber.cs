using System;
using System.Globalization;

namespace Notikikassa.Core.Domain
{
    /// <summary>
    /// Внутренний номер продажи. Без кода кассы: NC-20261117-0001. С кодом (например A1): NC-A1-20261117-0001.
    /// Номер нефискальный и нужен только для учёта.
    /// </summary>
    public static class SaleNumber
    {
        public static string Prefix(DateTime localDate, string terminalCode = null) =>
            "NC-" + (string.IsNullOrEmpty(terminalCode) ? "" : terminalCode + "-") + localDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-";

        public static string Format(DateTime localDate, int sequence, string terminalCode = null) =>
            Prefix(localDate, terminalCode) + sequence.ToString("0000", CultureInfo.InvariantCulture);
    }
}
