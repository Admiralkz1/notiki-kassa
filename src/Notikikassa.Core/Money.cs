using System;
using System.Globalization;

namespace Notikikassa.Core
{
    /// <summary>Сумма в тенге, хранится целым числом минимальных единиц (тиын). Без double.</summary>
    public readonly struct Money : IEquatable<Money>, IComparable<Money>
    {
        public const long MinorPerMajor = 100;
        public long Minor { get; }

        public Money(long minor) { Minor = minor; }

        public static Money Zero => new Money(0);
        public static Money FromTenge(long tenge) => new Money(checked(tenge * MinorPerMajor));

        /// <summary>Разбор пользовательского ввода: "5000", "5 000", "5000,50".</summary>
        public static bool TryParse(string text, out Money value)
        {
            value = Zero;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var s = text.Replace(" ", "").Replace(" ", "").Replace("₸", "").Replace(',', '.');
            var parts = s.Split('.');
            if (parts.Length > 2) return false;
            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)) return false;
            long frac = 0;
            if (parts.Length == 2)
            {
                var f = parts[1];
                if (f.Length == 0 || f.Length > 2) return false;
                if (!long.TryParse(f, NumberStyles.None, CultureInfo.InvariantCulture, out frac)) return false;
                if (f.Length == 1) frac *= 10;
            }
            try { value = new Money(checked(major * MinorPerMajor + frac)); }
            catch (OverflowException) { return false; }
            return true;
        }

        public static Money operator +(Money a, Money b) => new Money(checked(a.Minor + b.Minor));
        public static Money operator -(Money a, Money b) => new Money(checked(a.Minor - b.Minor));
        public static Money operator *(Money a, int qty) => new Money(checked(a.Minor * qty));

        public override string ToString()
        {
            var abs = Math.Abs(Minor);
            var major = abs / MinorPerMajor;
            var frac = abs % MinorPerMajor;
            var grouped = major.ToString("N0", CultureInfo.InvariantCulture).Replace(",", " ");
            var sign = Minor < 0 ? "-" : "";
            return frac == 0
                ? sign + grouped + " ₸"
                : sign + grouped + "," + frac.ToString("00", CultureInfo.InvariantCulture) + " ₸";
        }

        public bool Equals(Money other) => Minor == other.Minor;
        public override bool Equals(object obj) => obj is Money m && Equals(m);
        public override int GetHashCode() => Minor.GetHashCode();
        public int CompareTo(Money other) => Minor.CompareTo(other.Minor);
        public static bool operator ==(Money a, Money b) => a.Equals(b);
        public static bool operator !=(Money a, Money b) => !a.Equals(b);
    }
}
