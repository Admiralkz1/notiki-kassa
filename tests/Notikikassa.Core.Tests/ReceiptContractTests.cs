using System;
using System.Text.Json;
using Notikikassa.Core.Domain;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class ReceiptContractTests
    {
        private const string Operation = "00112233445566778899aabbccddeeff";

        [Fact]
        public void Identity_matches_CRM_and_does_not_depend_on_delivery()
        {
            Assert.Equal("ks-" + Operation, ReceiptIdentity.Sale(Operation).Uid);
            Assert.Equal("KS-00112233-44556677-8899AABB-CCDDEEFF", ReceiptIdentity.Sale(Operation).Number);
            Assert.Equal("kr-" + Operation, ReceiptIdentity.Refund(Operation).Uid);
            Assert.Equal("KR-00112233-44556677-8899AABB-CCDDEEFF", ReceiptIdentity.Refund(Operation).Number);
            Assert.Throws<ArgumentException>(() => ReceiptIdentity.Sale(Operation + "\n"));
        }

        [Fact]
        public void Printed_line_freezes_allocated_tiyn_and_excludes_internal_data()
        {
            var item = new SaleItem
            {
                ItemNameSnapshot = "Кабель", SkuSnapshot = "C1", Quantity = 3,
                UnitPrice = new Money(333), LineTotal = new Money(899), UnitCost = new Money(123),
                CapabilityProof = "private", InstanceUid = Operation
            };
            var line = new ReceiptLine(item);
            item.ItemNameSnapshot = "Новое название";
            item.LineTotal = Money.Zero;
            Assert.Equal("Кабель", line.Name);
            Assert.Equal(899, line.Total);
            Assert.Equal(100, line.Discount);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(line));
            Assert.Equal(8, System.Linq.Enumerable.Count(json.RootElement.EnumerateObject()));
            foreach (var field in json.RootElement.EnumerateObject())
                Assert.Contains(field.Name, new[] { "Name", "Sku", "Quantity", "InventoryCode", "SerialNumber", "UnitPrice", "Discount", "Total" });
        }
    }
}
