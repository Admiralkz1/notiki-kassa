using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class SerializedSaleTests
    {
        [Theory]
        [InlineData(" inv-123 ", true)]
        [InlineData("SN-001", true)]
        [InlineData("001", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void ScanRequiresWholeInstanceCodeOrSerial(string code, bool expected)
        {
            var unit = new SerializedAssignment { InventoryCode = "INV-123", SerialNumber = "SN-001" };
            Assert.Equal(expected, unit.MatchesScan(code));
        }

        private sealed class AssignmentStore : ISerializedAssignmentStore
        {
            public readonly Dictionary<string, SerializedAssignment> Rows = new Dictionary<string, SerializedAssignment>();
            public IList<SerializedAssignment> ListActive() => Rows.Values.ToList();
            public SerializedAssignment GetActive(string uid) => Rows.TryGetValue(uid ?? "", out var value) ? value : null;
            public void ApplyServerAssignments(IList<SerializedAssignment> assignments)
            {
                Rows.Clear();
                foreach (var item in assignments) Rows[item.AssignmentUid] = item;
            }
        }

        private sealed class State : ISyncStateStore
        {
            public string BaseUrl { get; set; } = "https://crm.example.test";
            public string DevicePublicId { get; set; } = "terminal-public-id";
            public bool TerminalBlocked { get; set; }
            public bool ReconcileRequired { get; set; }
            public DateTime? LastSyncOkUtc { get; set; }
            public string LastSyncError { get; set; }
            public long ServerTimeOffsetMs { get; set; }
            public DateTime? LastPruneUtc { get; set; }
            public bool ImportSent { get; set; }
            public bool StaffImportSent { get; set; }
            public string PendingCatalogJson { get; set; }
            public long ReconciledMaxSeq { get; set; }
            public string ReconcileProblem { get; set; }
            public string DatabaseId { get; } = "0123456789abcdef0123456789abcdef";
            public string TerminalCode { get; } = "A1";
        }

        private static SerializedAssignment Assignment(string itemUid) => new SerializedAssignment
        {
            AssignmentUid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            Generation = 4,
            InstanceUid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            InventoryCode = "INV-001",
            SerialNumber = "SN-001",
            CatalogItemUid = itemUid,
            Name = "RTX 5090",
            SalePrice = 820000,
            Capability = "opaque-capability-from-dpapi"
        };

        [Fact]
        public void Serial_item_can_only_be_added_as_one_assigned_physical_instance()
        {
            var item = new CatalogItem
            {
                Id = 9,
                Uid = "cccccccccccccccccccccccccccccccc",
                Name = "RTX 5090",
                SalePrice = new Money(800000),
                IsActive = true,
                TrackingMode = "serialized"
            };
            var assignment = Assignment(item.Uid);
            var cart = new Cart();

            Assert.Throws<ValidationException>(() => cart.Add(item));
            cart.AddSerialized(item, assignment);
            Assert.Single(cart.Lines);
            Assert.Equal(1, cart.Lines[0].Quantity);
            Assert.Equal(new Money(820000), cart.Lines[0].UnitPrice);
            Assert.Throws<ValidationException>(() => cart.SetQuantity(cart.Lines[0], 2));
            Assert.Throws<ValidationException>(() => cart.AddSerialized(item, assignment));
            Assert.Equal(1, cart.UnitCount);
        }

        [Fact]
        public void Sale_signature_binds_terminal_database_instance_generation_and_discounted_line()
        {
            const string key = "opaque-capability-from-dpapi";
            var signature = SerializedSaleSignature.Create(
                key, "terminal-public-id", "0123456789abcdef0123456789abcdef",
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 4,
                "dddddddddddddddddddddddddddddddd", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "cccccccccccccccccccccccccccccccc",
                "INV-001", "SN-001", 820000, 738000);

            var canonical = "sale-v3|terminal-public-id|0123456789abcdef0123456789abcdef|aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|4|dddddddddddddddddddddddddddddddd|eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee|bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb|cccccccccccccccccccccccccccccccc|INV-001|SN-001|820000||738000";
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key)))
                Assert.Equal(BitConverter.ToString(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical))).Replace("-", "").ToLowerInvariant(), signature);

            Assert.NotEqual(signature, SerializedSaleSignature.Create(
                key, "another-terminal", "0123456789abcdef0123456789abcdef",
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 4,
                "dddddddddddddddddddddddddddddddd", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "cccccccccccccccccccccccccccccccc",
                "INV-001", "SN-001", 820000, 738000));
            Assert.NotEqual(signature, SerializedSaleSignature.Create(
                key, "terminal-public-id", "0123456789abcdef0123456789abcdef",
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 5,
                "dddddddddddddddddddddddddddddddd", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "cccccccccccccccccccccccccccccccc",
                "INV-001", "SN-001", 820000, 738000));
            Assert.NotEqual(signature, SerializedSaleSignature.Create(
                key, "terminal-public-id", "0123456789abcdef0123456789abcdef",
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 4,
                "dddddddddddddddddddddddddddddddd", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "cccccccccccccccccccccccccccccccc",
                "INV-001", "SN-001", 820000, 737999));
        }

        [Fact]
        public void Sale_service_uses_assigned_instance_price_and_signs_line_after_discount()
        {
            var users = new FakeUsers();
            var audit = new FakeAudit();
            var clock = new FakeClock();
            var owner = new AuthService(users, audit, clock, new LoginThrottle(clock), 100).CreateOwner("Владелец", "owner", "1234");
            var items = new FakeItems();
            var item = new CatalogItem
            {
                Id = 1, Uid = "cccccccccccccccccccccccccccccccc", Type = ItemType.Product,
                Name = "RTX 5090", SalePrice = new Money(800000), IsActive = true, TrackingMode = "serialized"
            };
            items.Insert(item);
            var shifts = new FakeShifts();
            var sales = new FakeSales();
            shifts.Sales = sales;
            new ShiftService(shifts, audit, clock).Open(owner, Money.Zero);

            var assignmentStore = new AssignmentStore();
            var assignment = Assignment(item.Uid);
            assignmentStore.Rows.Add(assignment.AssignmentUid, assignment);
            var state = new State();
            var cart = new Cart();
            cart.AddSerialized(item, assignment);
            cart.SetDiscountBasisPoints(1000);

            var sale = new SaleService(items, sales, shifts, audit, clock, assignmentStore, state)
                .Complete(owner, cart, PaymentMethod.Cash);

            var line = Assert.Single(sale.Items);
            Assert.Equal(new Money(820000), line.UnitPrice);
            Assert.Equal(new Money(738000), line.LineTotal);
            Assert.Null(line.UnitCost);
            Assert.Equal(assignment.InstanceUid, line.InstanceUid);
            Assert.Equal(assignment.AssignmentUid, line.AssignmentUid);
            Assert.Equal(4, line.AssignmentGeneration);
            Assert.Equal(
                SerializedSaleSignature.Create(assignment.Capability, state.DevicePublicId, state.DatabaseId,
                    assignment.AssignmentUid, assignment.Generation, sale.Uid, line.Uid, assignment.InstanceUid,
                    assignment.CatalogItemUid, assignment.InventoryCode, assignment.SerialNumber,
                    line.UnitPrice.Minor, line.LineTotal.Minor),
                line.CapabilityProof);
        }
    }
}
