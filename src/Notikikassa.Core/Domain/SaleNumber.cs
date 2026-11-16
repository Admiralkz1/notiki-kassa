using System;
using System.Globalization;

namespace Notikikassa.Core.Domain
{
    public static class SaleNumber
    {
        public static string Prefix(DateTime localDate) => "NC-" + localDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-";
        public static string Format(DateTime localDate, int sequence) => Prefix(localDate) + sequence.ToString("0000", CultureInfo.InvariantCulture);
    }
}
