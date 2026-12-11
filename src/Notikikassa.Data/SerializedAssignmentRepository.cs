using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Linq;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Sync;

namespace Notikikassa.Data
{
    /// <summary>
    /// Public assignment metadata and its one-way local status live in SQLite.
    /// The bearer capability is kept separately by the DPAPI secret store.
    /// </summary>
    public sealed class SerializedAssignmentRepository : ISerializedAssignmentStore
    {
        private readonly Db _db;
        private readonly ISerializedAssignmentSecretStore _secrets;

        public SerializedAssignmentRepository(Db db, ISerializedAssignmentSecretStore secrets)
        {
            _db = db;
            _secrets = secrets;
        }

        public IList<SerializedAssignment> ListActive()
        {
            var capabilities = _secrets.Load();
            var result = new List<SerializedAssignment>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"SELECT assignment_uid,generation,instance_uid,inventory_code,serial_number,
                    catalog_item_uid,name,sku,sale_price_minor
                    FROM serialized_assignments WHERE status='active' ORDER BY name,serial_number,inventory_code"))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    var uid = r.GetString(0);
                    if (!capabilities.TryGetValue(uid, out var capability) || string.IsNullOrWhiteSpace(capability)) continue;
                    result.Add(Map(r, capability));
                }
            }
            return result;
        }

        public SerializedAssignment GetActive(string assignmentUid)
        {
            if (string.IsNullOrWhiteSpace(assignmentUid)) return null;
            var capabilities = _secrets.Load();
            if (!capabilities.TryGetValue(assignmentUid, out var capability) || string.IsNullOrWhiteSpace(capability)) return null;
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"SELECT assignment_uid,generation,instance_uid,inventory_code,serial_number,
                    catalog_item_uid,name,sku,sale_price_minor
                    FROM serialized_assignments WHERE assignment_uid=@u AND status='active'", "@u", assignmentUid))
            using (var r = cmd.ExecuteReader()) return r.Read() ? Map(r, capability) : null;
        }

        public void ApplyServerAssignments(IList<SerializedAssignment> assignments)
        {
            if (assignments == null) throw new ArgumentNullException(nameof(assignments));
            var capabilities = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    using (var cmd = Sql.Cmd(c, "UPDATE serialized_assignments SET status='revoked', updated_at=@t WHERE status='active'",
                        "@t", Db.Iso(DateTime.UtcNow))) cmd.ExecuteNonQuery();

                    foreach (var a in assignments)
                    {
                        Validate(a);
                        using (var cmd = Sql.Cmd(c, @"INSERT INTO serialized_assignments(
                                assignment_uid,generation,instance_uid,inventory_code,serial_number,catalog_item_uid,name,sku,sale_price_minor,status,received_at,updated_at)
                            VALUES(@u,@g,@instance,@code,@serial,@item,@name,@sku,@price,'active',@now,@now)
                            ON CONFLICT(assignment_uid) DO UPDATE SET
                                generation=excluded.generation, instance_uid=excluded.instance_uid, inventory_code=excluded.inventory_code,
                                serial_number=excluded.serial_number, catalog_item_uid=excluded.catalog_item_uid, name=excluded.name,
                                sku=excluded.sku, sale_price_minor=excluded.sale_price_minor,
                                status=CASE WHEN serialized_assignments.status='consumed' THEN 'consumed' ELSE 'active' END,
                                updated_at=excluded.updated_at",
                            "@u", a.AssignmentUid, "@g", a.Generation, "@instance", a.InstanceUid, "@code", a.InventoryCode,
                            "@serial", a.SerialNumber, "@item", a.CatalogItemUid, "@name", a.Name, "@sku", a.Sku,
                            "@price", a.SalePrice, "@now", Db.Iso(DateTime.UtcNow)))
                            cmd.ExecuteNonQuery();

                        var status = Sql.Text(c, "SELECT status FROM serialized_assignments WHERE assignment_uid=@u", "@u", a.AssignmentUid);
                        if (status == "active")
                            capabilities[a.AssignmentUid] = a.Capability;
                    }

                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }

            // An unavailable or missing capability fails closed; stale local secrets are discarded.
            _secrets.Save(capabilities);
        }

        private static SerializedAssignment Map(SQLiteDataReader r, string capability) => new SerializedAssignment
        {
            AssignmentUid = r.GetString(0),
            Generation = r.GetInt32(1),
            InstanceUid = r.GetString(2),
            InventoryCode = r.GetString(3),
            SerialNumber = r.IsDBNull(4) ? null : r.GetString(4),
            CatalogItemUid = r.GetString(5),
            Name = r.GetString(6),
            Sku = r.IsDBNull(7) ? null : r.GetString(7),
            SalePrice = r.GetInt64(8),
            Capability = capability
        };

        private static void Validate(SerializedAssignment a)
        {
            if (a == null || string.IsNullOrWhiteSpace(a.AssignmentUid) || a.AssignmentUid.Length != 32
                || a.AssignmentUid.Any(ch => !Uri.IsHexDigit(ch) || char.IsUpper(ch))
                || a.Generation <= 0 || string.IsNullOrWhiteSpace(a.InstanceUid) || a.InstanceUid.Length != 32
                || string.IsNullOrWhiteSpace(a.CatalogItemUid) || a.CatalogItemUid.Length != 32
                || string.IsNullOrWhiteSpace(a.InventoryCode) || string.IsNullOrWhiteSpace(a.Name)
                || a.SalePrice <= 0 || string.IsNullOrWhiteSpace(a.Capability))
                throw new InvalidOperationException("CRM вернула некорректное назначение серийного экземпляра.");
        }
    }
}
