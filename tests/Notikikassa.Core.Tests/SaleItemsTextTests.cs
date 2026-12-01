using Notikikassa.Core.Domain;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class SaleItemsTextTests
    {
        [Fact]
        public void Short_text_is_kept_as_is()
        {
            Assert.Equal("Наушники 2 шт, Мышь 1 шт", SaleItemsText.Limit("Наушники 2 шт, Мышь 1 шт"));
            Assert.Equal("", SaleItemsText.Limit(null));
        }

        [Fact]
        public void Text_of_exactly_100_chars_is_not_cut()
        {
            var text = new string('а', 100);
            Assert.Equal(text, SaleItemsText.Limit(text));
        }

        [Fact]
        public void Longer_text_is_cut_to_100_chars_with_an_ellipsis_and_no_dangling_separator()
        {
            var text = string.Join(", ", System.Linq.Enumerable.Repeat("Наушники беспроводные 2 шт", 10));
            var cut = SaleItemsText.Limit(text);
            Assert.True(cut.Length <= 100);
            Assert.EndsWith("…", cut);
            Assert.DoesNotContain(", …", cut);

            var edge = new string('а', 98) + ", бббб";
            var cutEdge = SaleItemsText.Limit(edge);
            Assert.True(cutEdge.Length <= 100);
            Assert.EndsWith("…", cutEdge);
            Assert.DoesNotContain(",…", cutEdge);
        }
    }
}
