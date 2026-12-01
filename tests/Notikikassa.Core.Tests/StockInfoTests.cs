using Notikikassa.Core.Domain;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class StockInfoTests
    {
        [Fact]
        public void Stock_is_shown_only_when_the_branch_inventory_is_known_and_the_good_is_stocked()
        {
            Assert.Equal("", new StockInfo { Managed = false, Known = true, OnHand = 5 }.Text);
            Assert.Equal("", new StockInfo { Managed = true, Known = false, OnHand = 0 }.Text); // не выдаём придуманный ноль
            Assert.Equal("Остаток: 7 шт", new StockInfo { Managed = true, Known = true, OnHand = 7 }.Text);
        }

        [Fact]
        public void Low_and_zero_stock_warn_but_never_block()
        {
            var low = new StockInfo { Managed = true, Known = true, OnHand = 2, Threshold = 3 };
            Assert.True(low.IsLow); Assert.False(low.IsOut); Assert.Equal("Мало: 2 шт", low.Text);

            var atThreshold = new StockInfo { Managed = true, Known = true, OnHand = 3, Threshold = 3 };
            Assert.False(atThreshold.IsLow); // «ниже порога», не «равно»

            var zero = new StockInfo { Managed = true, Known = true, OnHand = 0 };
            Assert.True(zero.IsOut); Assert.Equal("Нет в наличии (0 шт)", zero.Text);
            var minus = new StockInfo { Managed = true, Known = true, OnHand = -1 };
            Assert.True(minus.IsOut); Assert.Equal("Нет в наличии (-1 шт)", minus.Text);
        }
    }
}
