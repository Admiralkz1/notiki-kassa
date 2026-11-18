using System;
using System.Linq;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class IdentityTests
    {
        [Fact]
        public void New_uids_are_unique_32_hex_lowercase()
        {
            var ids = Enumerable.Range(0, 1000).Select(_ => Identity.NewUid()).ToList();
            Assert.Equal(1000, ids.Distinct().Count());
            Assert.All(ids, id => Assert.Matches("^[0-9a-f]{32}$", id));
        }

        [Theory]
        [InlineData("a1", "A1")] [InlineData("  b2  ", "B2")] [InlineData("ABC123", "ABC123")] [InlineData("", "")] [InlineData("   ", "")] [InlineData(null, "")] [InlineData("9", "9")]
        public void Terminal_code_is_normalized(string input, string expected) => Assert.Equal(expected, TerminalCode.Validate(input));

        [Theory]
        [InlineData("ABCDEFG")]      // длиннее 6
        [InlineData("A-1")] [InlineData("A 1")] [InlineData("A_1")] [InlineData("а1")] [InlineData("Я")] [InlineData("A1!")] [InlineData("№1")]
        public void Bad_terminal_codes_are_rejected(string input) => Assert.Throws<ValidationException>(() => TerminalCode.Validate(input));

        [Fact]
        public void Branch_name_is_trimmed_and_limited()
        {
            Assert.Equal("Алматы, Абая 10", TerminalCode.ValidateBranchName("  Алматы, Абая 10 "));
            Assert.Equal("", TerminalCode.ValidateBranchName(null));
            Assert.Throws<ValidationException>(() => TerminalCode.ValidateBranchName(new string('x', 61)));
        }

        [Fact]
        public void Sale_number_without_terminal_code_keeps_the_old_format()
        {
            var d = new DateTime(2026, 11, 17);
            Assert.Equal("NC-20261117-0001", SaleNumber.Format(d, 1));
            Assert.Equal("NC-20261117-0001", SaleNumber.Format(d, 1, null));
            Assert.Equal("NC-20261117-0001", SaleNumber.Format(d, 1, ""));
            Assert.Equal("NC-20261117-", SaleNumber.Prefix(d));
        }

        [Fact]
        public void Sale_number_with_terminal_code_is_distinct_per_branch()
        {
            var d = new DateTime(2026, 11, 17);
            Assert.Equal("NC-A1-20261117-0001", SaleNumber.Format(d, 1, "A1"));
            Assert.Equal("NC-A1-20261117-", SaleNumber.Prefix(d, "A1"));
            Assert.NotEqual(SaleNumber.Format(d, 1, "A1"), SaleNumber.Format(d, 1, "B2")); // один и тот же день и номер в разных филиалах не совпадают
            Assert.NotEqual(SaleNumber.Format(d, 1, "A1"), SaleNumber.Format(d, 1));
        }

        [Fact]
        public void A_code_prefix_never_matches_the_codeless_prefix_used_by_sequence_search()
        {
            // SQL ищет номера по LIKE '<префикс>%': префиксы разных форматов не должны быть вложены друг в друга.
            var d = new DateTime(2026, 11, 17);
            Assert.False(SaleNumber.Format(d, 1, "A1").StartsWith(SaleNumber.Prefix(d)));
            Assert.False(SaleNumber.Format(d, 1).StartsWith(SaleNumber.Prefix(d, "A1")));
        }
    }
}
