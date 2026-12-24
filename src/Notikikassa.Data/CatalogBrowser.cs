using System;
using System.Collections.Generic;
using System.Data.SQLite;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Data
{
    // SQLite LIKE folds ASCII only. Keep the cashier's Cyrillic substring semantics.
    [SQLiteFunction(Name = "catalog_contains", Arguments = 2, FuncType = FunctionType.Scalar)]
    public sealed class CatalogContains : SQLiteFunction
    {
        public override object Invoke(object[] args) =>
            args[0] is string value && value.IndexOf((string)args[1], StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0;
    }

    public sealed class CatalogHit
    {
        public CatalogItem Item;
        public SerializedAssignment Unit;
        public int UnitCount;
        public long MinimumPrice;
    }

    public sealed class CatalogBrowser
    {
        private readonly Db _db;
        public const int PageSize = 40;
        static CatalogBrowser() { SQLiteFunction.RegisterFunction(typeof(CatalogContains)); }
        public CatalogBrowser(Db db) { _db = db; }

        private static string Columns(User actor)
        {
            Permissions.Require(actor, Permission.ViewCatalog);
            var cost = Permissions.Has(actor, Permission.ViewPurchasePrice) ? "i.purchase_price_minor" : "NULL";
            return "i.id,i.type,i.category_id,i.name,i.description,i.sku,i.barcode,i.sale_price_minor," + cost +
                   ",i.image_path,i.is_active,i.created_at,i.updated_at,i.uid,i.tracking_mode";
        }

        private const string UnitColumns = ",a.assignment_uid,a.instance_uid,a.serial_number,a.inventory_code,a.sale_price_minor,a.generation";
        private const string ItemMatch = "(catalog_contains(i.name,@q) OR catalog_contains(i.search_terms,@q) OR catalog_contains(i.sku,@q) OR catalog_contains(i.barcode,@q))";
        private const string UnitMatch = "(catalog_contains(a.serial_number,@q) OR catalog_contains(a.inventory_code,@q))";

        // One lookahead row, no count query or unbounded materialization.
        public List<CatalogHit> Page(User actor, string text, long? category, int page, bool sale, long? variant = null)
        {
            if (page < 0) throw new ArgumentOutOfRangeException(nameof(page));
            var query = (text ?? "").Trim();
            var detail = sale && variant.HasValue;
            var sql = "SELECT " + Columns(actor);
            const string units = " FROM serialized_assignments a WHERE a.catalog_item_uid=i.uid AND a.status='active'";
            if (detail) sql += UnitColumns;
            else if (sale)
                sql += ",CASE WHEN i.tracking_mode='serialized' THEN (SELECT count(*)" + units + ") ELSE 0 END," +
                       "CASE WHEN i.tracking_mode='serialized' THEN (SELECT min(a.sale_price_minor)" + units + ") ELSE 0 END";
            sql += " FROM catalog_items i ";
            if (detail)
                sql += "JOIN serialized_assignments a ON a.catalog_item_uid=i.uid AND a.status='active' ";
            sql += "WHERE 1=1";
            if (sale || !Permissions.Has(actor, Permission.ManageCatalog)) sql += " AND i.is_active=1";
            if (detail) sql += " AND i.tracking_mode='serialized' AND i.id=@variant";
            else if (sale) sql += " AND (i.tracking_mode!='serialized' OR EXISTS (SELECT 1" + units + "))";
            if (category.HasValue) sql += " AND i.category_id=@cat";
            if (query.Length > 0)
            {
                sql += " AND (" + ItemMatch;
                if (detail) sql += " OR " + UnitMatch;
                else if (sale) sql += " OR (i.tracking_mode='serialized' AND EXISTS (SELECT 1" + units + " AND " + UnitMatch + "))";
                sql += ")";
            }
            sql += " ORDER BY i.is_active DESC,i.name,i.id" + (detail ? ",a.serial_number,a.inventory_code,a.assignment_uid" : "") + " LIMIT @limit OFFSET @offset";
            var result = new List<CatalogHit>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, sql, "@limit", PageSize + 1, "@offset", (long)page * PageSize))
            {
                if (detail) cmd.Parameters.AddWithValue("@variant", variant.Value);
                if (category.HasValue) cmd.Parameters.AddWithValue("@cat", category.Value);
                if (query.Length > 0) cmd.Parameters.AddWithValue("@q", query);
                using (var r = cmd.ExecuteReader())
                    while (r.Read())
                    {
                        var hit = Read(r, detail);
                        if (sale && !detail && hit.Item.TrackingMode == "serialized")
                        {
                            hit.UnitCount = r.GetInt32(15);
                            hit.MinimumPrice = r.GetInt64(16);
                        }
                        result.Add(hit);
                    }
            }
            return result;
        }

        // A code is resolved across all categories. Two hits are enough to refuse automatic selection.
        public CatalogHit Scan(User actor, string input)
        {
            var columns = Columns(actor);
            var code = (input ?? "").Trim();
            if (code.Length == 0) return null;
            var ascii = true;
            foreach (var ch in code) if (ch > 127) ascii = false;
            string Equal(string field) => "(length(" + field + ")=length(@code) AND catalog_contains(" + field + ",@code))";
            var sql = ascii ? IndexedScan(columns) : "SELECT " + columns + UnitColumns +
                " FROM serialized_assignments a JOIN catalog_items i ON i.uid=a.catalog_item_uid" +
                " WHERE i.is_active=1 AND i.tracking_mode='serialized' AND a.status='active' AND (" +
                Equal("a.inventory_code") + " OR " + Equal("a.serial_number") + ")" +
                " UNION ALL SELECT " + columns + ",NULL,NULL,NULL,NULL,NULL,NULL FROM catalog_items i" +
                " WHERE i.is_active=1 AND (" + Equal("i.barcode") + " OR " + Equal("i.sku") + ") LIMIT 2";
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, sql, "@code", code))
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read()) return null;
                var hit = Read(reader, true);
                if (reader.Read()) return null;
                // A generic barcode for a serialized variant cannot identify the physical unit.
                if (hit.Unit == null && (hit.Item.TrackingMode == "serialized"
                    || !string.Equals(hit.Item.Barcode, code, StringComparison.OrdinalIgnoreCase))) return null;
                return hit;
            }
        }

        // A single OR may use only the active-status index and visit the entire catalog.
        // Probe each index separately. The second arm of each pair excludes a repeat
        // of the very same row, but a collision with another item must remain visible.
        internal static string IndexedScan(string columns)
        {
            string Unit(string index, string field) => "SELECT " + columns + UnitColumns +
                " FROM serialized_assignments a INDEXED BY " + index +
                " CROSS JOIN catalog_items i ON i.uid=a.catalog_item_uid" +
                " WHERE a.status='active' AND i.is_active=1 AND i.tracking_mode='serialized' AND a." +
                field + " COLLATE NOCASE=@code";
            string Product(string field) => "SELECT " + columns +
                ",NULL,NULL,NULL,NULL,NULL,NULL FROM catalog_items i INDEXED BY ix_catalog_scan_" + field +
                " WHERE i.is_active=1 AND i." + field + " COLLATE NOCASE=@code";
            return Unit("ix_active_inventory_code", "inventory_code") +
                " UNION ALL " + Unit("ix_active_serial_number", "serial_number") +
                " AND a.inventory_code COLLATE NOCASE IS NOT @code" +
                " UNION ALL " + Product("barcode") +
                " UNION ALL " + Product("sku") + " AND i.barcode COLLATE NOCASE IS NOT @code LIMIT 2";
        }

        // Only public metadata. The capability is loaded again by GetActive at selection time.
        private static CatalogHit Read(SQLiteDataReader r, bool sale)
        {
            var item = CatalogRepository.Map(r);
            var hit = new CatalogHit { Item = item };
            if (sale && !r.IsDBNull(15))
                hit.Unit = new SerializedAssignment
                {
                    AssignmentUid = r.GetString(15), InstanceUid = r.GetString(16), SerialNumber = Db.Str(r.GetValue(17)),
                    InventoryCode = r.GetString(18), SalePrice = r.GetInt64(19), Generation = r.GetInt32(20),
                    CatalogItemUid = item.Uid, Name = item.Name, Sku = item.Sku
                };
            return hit;
        }
    }
}
