using Notikikassa.Core;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class MoneyTests
    {
        [Fact] public void Formats_whole_tenge() => Assert.Equal("5 000 ₸", Money.FromTenge(5000).ToString());
        [Fact] public void Formats_fraction() => Assert.Equal("1 250,50 ₸", new Money(125050).ToString());
        [Fact] public void Line_total_is_price_times_qty() => Assert.Equal(Money.FromTenge(15000), Money.FromTenge(5000) * 3);

        [Theory]
        [InlineData("5000", 500000)]
        [InlineData("5 000", 500000)]
        [InlineData("5000,5", 500050)]
        [InlineData("5000.50", 500050)]
        public void Parses_valid(string text, long minor)
        {
            Assert.True(Money.TryParse(text, out var m));
            Assert.Equal(minor, m.Minor);
        }

        [Theory]
        [InlineData("")] [InlineData("abc")] [InlineData("-5")] [InlineData("1.234")] [InlineData("1.2.3")]
        public void Rejects_invalid(string text) => Assert.False(Money.TryParse(text, out _));
    }
}
