using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;
using Notikikassa.Sync;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class SerializedSalesDataTests
    {
        private sealed class Clock : IClock
        {
            public DateTime UtcNow { get; set; } = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
        }

        private sealed class MemorySecrets : ISerializedAssignmentSecretStore
        {
            private IDictionary<string, string> _values = new Dictionary<string, string>(StringComparer.Ordinal);

            public IDictionary<string, string> Load() => new Dictionary<string, string>(_values, StringComparer.Ordinal);

            public void Save(IDictionary<string, string> capabilities)
                => _values = new Dictionary<string, string>(capabilities, StringComparer.Ordinal);
        }

        [Fact]
        public void Serialized_assignment_is_consumed_atomically_with_the_sale_and_signed_event()
        {
            using (var temp = new TempDb())
            {
                new MigrationRunner(temp.Db).Migrate();
                var clock = new Clock();
                var users = new UserRepository(temp.Db);
                var audit = new AuditLogRepository(temp.Db, clock);
                var owner = new AuthService(users, audit, clock, new LoginThrottle(clock), 100)
                    .CreateOwner("Owner", "owner", "1234");
                var categories = new CategoryRepository(temp.Db);
                var catalog = new CatalogService(categories, new CatalogRepository(temp.Db), audit, clock);
                var category = catalog.SaveCategory(owner, new Category { Name = "Видеокарты" });
                var item = catalog.Save(owner, new CatalogItem
                {
                    Name = "RTX 5090",
                    CategoryId = category.Id,
                    SalePrice = new Money(85000000),
                    PurchasePrice = new Money(65000000),
                    IsActive = true
                });

                // The local device is told only that this SKU is tracked by physical instance.
                using (var connection = temp.Db.Open())
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "UPDATE catalog_items SET tracking_mode='serialized' WHERE id=@id";
                    command.Parameters.AddWithValue("@id", item.Id);
                    command.ExecuteNonQuery();
                }

                var assignment = new SerializedAssignment
                {
                    AssignmentUid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                    Generation = 1,
                    InstanceUid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    InventoryCode = "INV-5090-001",
                    SerialNumber = "SN-5090-001",
                    CatalogItemUid = item.Uid,
                    Name = item.Name,
                    SalePrice = 85000000,
                    Capability = "opaque-capability-that-never-enters-sqlite"
                };
                var secrets = new MemorySecrets();
                var assignments = new SerializedAssignmentRepository(temp.Db, secrets);
                assignments.ApplyServerAssignments(new[] { assignment });

                var browser = new CatalogBrowser(temp.Db);
                var group = browser.Page(owner, "SN-5090", null, 0, true).Single();
                Assert.Equal(1, group.UnitCount);
                Assert.Equal(assignment.SalePrice, group.MinimumPrice);
                Assert.Null(group.Unit);
                Assert.Equal(assignment.InstanceUid, browser.Page(owner, "", null, 0, true, item.Id).Single().Unit.InstanceUid);
                Assert.Equal(assignment.InstanceUid, browser.Scan(owner, assignment.InventoryCode).Unit.InstanceUid);
                Assert.Equal(assignment.AssignmentUid, browser.Scan(owner, assignment.SerialNumber).Unit.AssignmentUid);
                Assert.Null(browser.Scan(owner, assignment.InventoryCode).Unit.Capability);
                Assert.Equal(assignment.Capability, assignments.GetActive(assignment.AssignmentUid).Capability);

                var shifts = new ShiftRepository(temp.Db);
                new ShiftService(shifts, audit, clock).Open(owner, Money.Zero);
                var shift = shifts.GetOpenForUser(owner.Id);
                var repository = new SaleRepository(temp.Db);
                var sale = BuildSale(owner, shift, item, assignment);
                repository.CreateCompleted(sale, new AuditRecord
                {
                    UserId = owner.Id,
                    Action = "sale_completed",
                    EntityType = "sale",
                    CreatedAt = clock.UtcNow
                });

                Assert.Equal("consumed", Scalar(temp.Db, "SELECT status FROM serialized_assignments WHERE assignment_uid=@u", "@u", assignment.AssignmentUid));
                Assert.Null(assignments.GetActive(assignment.AssignmentUid));
                Assert.Empty(browser.Page(owner, "", null, 0, true));
                Assert.Null(browser.Scan(owner, assignment.InventoryCode));
                Assert.Equal(assignment.InstanceUid, Scalar(temp.Db, "SELECT instance_uid FROM sale_items WHERE sale_id=@id", "@id", sale.Id));
                Assert.Equal(assignment.AssignmentUid, Scalar(temp.Db, "SELECT assignment_uid FROM sale_items WHERE sale_id=@id", "@id", sale.Id));
                Assert.Equal("opaque-capability-that-never-enters-sqlite",
                    secrets.Load()[assignment.AssignmentUid]); // DPAPI adapter is separate; SQLite stores only a one-way local status.

                var eventJson = (string)Scalar(temp.Db, "SELECT payload FROM sync_outbox WHERE event_type='sale.completed'");
                var line = JObject.Parse(eventJson)["items"].Single();
                Assert.Equal(assignment.InstanceUid, (string)line["instance_uid"]);
                Assert.Equal(assignment.SerialNumber, (string)line["serial_number"]);
                Assert.Equal(assignment.AssignmentUid, (string)line["assignment_uid"]);
                Assert.Equal(64, ((string)line["capability_proof"]).Length);
                Assert.Equal(JTokenType.Null, line["unit_cost"].Type);
                Assert.DoesNotContain(assignment.Capability, eventJson);
                Assert.Equal(1L, Scalar(temp.Db, "SELECT COUNT(*) FROM sales"));
                Assert.Equal(1L, Scalar(temp.Db, "SELECT COUNT(*) FROM sale_items"));

                // A duplicate attempt reaches the repository after the sale line is staged; the consumed assignment
                // cannot be reused and the new sale + its line + outbox event all roll back together.
                var duplicate = BuildSale(owner, shift, item, assignment);
                Assert.Throws<ValidationException>(() => repository.CreateCompleted(duplicate));
                Assert.Equal(1L, Scalar(temp.Db, "SELECT COUNT(*) FROM sales"));
                Assert.Equal(1L, Scalar(temp.Db, "SELECT COUNT(*) FROM sale_items"));
                Assert.Equal(1L, Scalar(temp.Db, "SELECT COUNT(*) FROM sync_outbox WHERE event_type='sale.completed'"));
            }
        }

        [Fact]
        public void CRM_change_feed_does_not_overwrite_local_purchase_cost()
        {
            using (var temp = new TempDb())
            {
                new MigrationRunner(temp.Db).Migrate();
                var clock = new Clock();
                var users = new UserRepository(temp.Db);
                var audit = new AuditLogRepository(temp.Db, clock);
                var owner = new AuthService(users, audit, clock, new LoginThrottle(clock), 100)
                    .CreateOwner("Owner", "owner", "1234");
                var catalog = new CatalogService(new CategoryRepository(temp.Db), new CatalogRepository(temp.Db), audit, clock);
                var category = catalog.SaveCategory(owner, new Category { Name = "Мыши" });
                var item = catalog.Save(owner, new CatalogItem
                {
                    Name = "Мышь",
                    CategoryId = category.Id,
                    SalePrice = Money.FromTenge(5000),
                    PurchasePrice = Money.FromTenge(3500)
                });

                var feed = new ChangeFeedStore(temp.Db);
                feed.ApplyPage(new List<ChangeItem>
                {
                    new ChangeItem
                    {
                        Type = "catalog_item", Uid = item.Uid, CategoryUid = category.Uid,
                        ItemType = "product", Name = "Мышь обновлённая", SalePrice = 550000,
                        PurchasePrice = null, TrackingMode = "quantity", IsActive = true
                    }
                }, 1);

                Assert.Equal(350000L, Scalar(temp.Db, "SELECT purchase_price_minor FROM catalog_items WHERE id=@id", "@id", item.Id));
                Assert.Equal(550000L, Scalar(temp.Db, "SELECT sale_price_minor FROM catalog_items WHERE id=@id", "@id", item.Id));
            }
        }

        [Fact]
        public void Serialized_assignment_capability_is_protected_by_machine_dpapi_at_rest()
        {
            using (var temp = new TempDb())
            {
                var file = Path.Combine(temp.Dir, "serialized-assignments.dpapi");
                const string uid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
                const string capability = "unique-capability-secret-value";
                var store = new DpapiSerializedAssignmentSecretStore(file);

                store.Save(new Dictionary<string, string> { [uid] = capability });

                Assert.True(File.Exists(file));
                Assert.DoesNotContain(capability, Encoding.UTF8.GetString(File.ReadAllBytes(file)));
                Assert.Equal(capability, store.Load()[uid]);
            }
        }

        private static Sale BuildSale(User owner, Shift shift, CatalogItem item, SerializedAssignment assignment)
        {
            var saleUid = Guid.NewGuid().ToString("N");
            var itemUid = Guid.NewGuid().ToString("N");
            const long unitPrice = 85000000;
            const long lineTotal = 85000000;
            var proof = SerializedSaleSignature.Create(
                assignment.Capability,
                "terminal-public-id",
                "0123456789abcdef0123456789abcdef",
                assignment.AssignmentUid,
                assignment.Generation,
                saleUid,
                itemUid,
                assignment.InstanceUid,
                assignment.CatalogItemUid,
                assignment.InventoryCode,
                assignment.SerialNumber,
                unitPrice,
                lineTotal);

            var sale = new Sale
            {
                Uid = saleUid,
                CashierId = owner.Id,
                ShiftId = shift.Id,
                Subtotal = new Money(lineTotal),
                Discount = Money.Zero,
                Total = new Money(lineTotal),
                PaymentMethod = PaymentMethod.Cash,
                CreatedAt = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc),
                CompletedAt = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc)
            };
            sale.Items.Add(new SaleItem
            {
                Uid = itemUid,
                CatalogItemId = item.Id,
                ItemNameSnapshot = item.Name,
                ItemTypeSnapshot = ItemType.Product,
                Quantity = 1,
                UnitPrice = new Money(unitPrice),
                UnitCost = null,
                LineTotal = new Money(lineTotal),
                InstanceUid = assignment.InstanceUid,
                InventoryCode = assignment.InventoryCode,
                SerialNumber = assignment.SerialNumber,
                AssignmentUid = assignment.AssignmentUid,
                AssignmentGeneration = assignment.Generation,
                CapabilityProof = proof
            });

            return sale;
        }

        private static object Scalar(Db db, string sql, params object[] parameters)
        {
            using (var connection = db.Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = sql;
                for (var i = 0; i < parameters.Length; i += 2)
                    command.Parameters.AddWithValue((string)parameters[i], parameters[i + 1] ?? DBNull.Value);
                return command.ExecuteScalar();
            }
        }
    }
}
