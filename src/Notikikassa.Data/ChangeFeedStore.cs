using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;
using Notikikassa.Core.Sync;

namespace Notikikassa.Data
{
    /// <summary>
    /// Применяет ленту изменений CRM (план 6.6) к каталогу и сотрудникам: страница целиком и курсор — одной транзакцией.
    /// Записи сопоставляются только по uid (никогда по имени или логину, кроме категорий — см. ниже); прошлые продажи не
    /// меняются (снимки цен в строках). Содержимое фото загружается отдельно от ленты. PIN не приходит и не меняется (Р6).
    /// </summary>
    public class ChangeFeedStore : IChangeFeedStore
    {
        private readonly Db _db;
        public ChangeFeedStore(Db db) { _db = db; }

        public long Cursor
        {
            get
            {
                using (var c = _db.Open())
                    return long.TryParse(Sql.Text(c, "SELECT value FROM app_meta WHERE key='change_cursor'"), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
            }
        }

        public void ApplyPage(IList<ChangeItem> items, long nextCursor)
        {
            var now = Db.Iso(DateTime.UtcNow);
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction())
            {
                try
                {
                    // Сначала категории, потом позиции (им нужна категория), алиасы и сотрудники.
                    var ordered = items.Where(i => i.Type == "category")
                        .Concat(items.Where(i => i.Type == "catalog_item"))
                        .Concat(items.Where(i => i.Type == "catalog_alias"))
                        .Concat(items.Where(i => i.Type == "inventory_snapshot"))
                        .Concat(items.Where(i => i.Type == "staff"));
                    var counts = new Dictionary<string, int>();
                    foreach (var item in ordered)
                    {
                        switch (item.Type)
                        {
                            case "category": Category(c, item, now); break;
                            case "catalog_item": Item(c, item, now); break;
                            case "catalog_alias": Alias(c, item, now); break;
                            case "inventory_snapshot": Snapshot(c, item, now); break;
                            case "staff": Staff(c, item, now); break;
                            default: continue; // неизвестный тип из более новой CRM пропускается, а не ломает обмен
                        }
                        counts[item.Type] = (counts.TryGetValue(item.Type, out var n) ? n : 0) + 1;
                    }
                    if (counts.ContainsKey("category") || counts.ContainsKey("catalog_item"))
                        SetMeta(c, "catalog_managed", "1");
                    SetMeta(c, "change_cursor", nextCursor.ToString(CultureInfo.InvariantCulture));
                    if (counts.Count > 0)
                        using (var cmd = Sql.Cmd(c, "INSERT INTO audit_log(user_id,action,entity_type,entity_id,created_at,details) VALUES(NULL,'crm_changes_applied','terminal',NULL,@t,@d)",
                            "@t", now, "@d", JObject.FromObject(counts).ToString(Newtonsoft.Json.Formatting.None)))
                            cmd.ExecuteNonQuery();
                    tx.Commit();
                }
                catch { tx.Rollback(); throw; }
            }
        }

        private static void Category(SQLiteConnection c, ChangeItem x, string now)
        {
            RequireUid(x.Uid);
            var name = (x.Name ?? "").Trim();
            if (name.Length == 0) throw new ValidationException("Категория из CRM без названия.");
            var id = Id(c, "categories", x.Uid);
            // Название в SQLite уникально. Совпадение с локальной категорией без uid из CRM — та же категория (CRM при импорте
            // сопоставляет категории по названию): она получает uid из CRM. Совпадение с другой категорией CRM (например,
            // названия поменяли местами) — временно уточняется, следующее изменение ленты его исправит.
            // Сравнение без учёта регистра — в C#: NOCASE в SQLite не сворачивает кириллицу («мыши» ≠ «Мыши»), а CRM (MySQL) сворачивает.
            long? otherId = null; var otherManaged = false;
            using (var cmd = Sql.Cmd(c, "SELECT id, name, managed_by_crm FROM categories WHERE uid<>@u", "@u", x.Uid))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    if (string.Equals(r.GetString(1).Trim(), name, StringComparison.OrdinalIgnoreCase))
                    {
                        otherId = r.GetInt64(0); otherManaged = r.GetInt64(2) == 1;
                        break;
                    }
            if (otherId != null)
            {
                if (!otherManaged && id == null)
                {
                    Exec(c, "UPDATE categories SET uid=@u WHERE id=@id", "@u", x.Uid, "@id", otherId.Value);
                    id = otherId;
                }
                else
                    Exec(c, "UPDATE categories SET name = name || ' (' || substr(uid,1,6) || ')' WHERE id=@id", "@id", otherId.Value);
            }
            if (id == null)
                Exec(c, "INSERT INTO categories(uid,name,sort_order,is_active,created_at,managed_by_crm) VALUES(@u,@n,@s,@a,@t,1)",
                    "@u", x.Uid, "@n", name, "@s", x.SortOrder, "@a", x.IsActive ? 1 : 0, "@t", now);
            else
                Exec(c, "UPDATE categories SET name=@n,sort_order=@s,is_active=@a,managed_by_crm=1 WHERE id=@id",
                    "@n", name, "@s", x.SortOrder, "@a", x.IsActive ? 1 : 0, "@id", id.Value);
        }

        private static void Item(SQLiteConnection c, ChangeItem x, string now)
        {
            RequireUid(x.Uid);
            var categoryId = Id(c, "categories", x.CategoryUid) ?? throw new ValidationException("Позиция из CRM ссылается на неизвестную категорию.");
            var name = (x.Name ?? "").Trim();
            if (name.Length == 0) throw new ValidationException("Позиция из CRM без названия.");
            if (x.SalePrice <= 0) throw new ValidationException("Цена позиции из CRM должна быть больше нуля.");
            // CRM never sends purchase cost to a POS terminal; defensively ignore any legacy value.
            var type = x.ItemType == "service" ? "service" : x.ItemType == "product" ? "product" : throw new ValidationException("Неизвестный тип позиции из CRM.");
            var p = new object[]
            {
                "@t", type, "@cat", categoryId, "@n", name, "@d", Nz(x.Description), "@terms", Nz(x.SearchTerms), "@sku", Nz(x.Sku), "@bc", Nz(x.Barcode),
                "@sp", x.SalePrice, "@pp", null, "@track", x.TrackingMode == "serialized" ? "serialized" : "quantity", "@a", x.IsActive ? 1 : 0, "@now", now, "@u", x.Uid
            };
            if (Id(c, "catalog_items", x.Uid) == null)
                Exec(c, @"INSERT INTO catalog_items(uid,type,category_id,name,description,search_terms,sku,barcode,sale_price_minor,purchase_price_minor,tracking_mode,is_active,created_at,updated_at,managed_by_crm)
                          VALUES(@u,@t,@cat,@n,@d,@terms,@sku,@bc,@sp,@pp,@track,@a,@now,@now,1)", p);
            else
                Exec(c, @"UPDATE catalog_items SET type=@t,category_id=@cat,name=@n,description=@d,search_terms=@terms,sku=@sku,barcode=@bc,sale_price_minor=@sp,
                          tracking_mode=@track,is_active=@a,updated_at=@now,managed_by_crm=1 WHERE uid=@u", p);
            if (x.HasMainPhoto)
            {
                var hash = x.MainPhotoHash ?? "";
                if (hash.Length != 0 && (hash.Length != 64 || hash.Any(ch => !Uri.IsHexDigit(ch)) || hash != hash.ToLowerInvariant()))
                    throw new ValidationException("Некорректная контрольная сумма фото в ленте CRM.");
                Exec(c, "UPDATE catalog_items SET crm_photo_hash=@hash WHERE uid=@u", "@hash", hash, "@u", x.Uid);
            }
        }

        /// <summary>
        /// Остаток из CRM хранится как есть и никогда не правится на кассе. Снимок старше уже принятого (меньший through_seq)
        /// не затирает новый: лента идёт по порядку, но повтор страницы не должен откатывать остаток.
        /// </summary>
        private static void Snapshot(SQLiteConnection c, ChangeItem x, string now)
        {
            RequireUid(x.ItemUid);
            if (x.OnHand < -1000000 || x.OnHand > 1000000) throw new ValidationException("Остаток из CRM вне допустимых пределов.");
            Exec(c, @"INSERT INTO stock_snapshots(item_uid,unit,managed,known,on_hand,threshold,through_seq,received_at) VALUES(@u,@un,@m,@k,@o,@t,@s,@now)
                      ON CONFLICT(item_uid) DO UPDATE SET unit=excluded.unit, managed=excluded.managed, known=excluded.known, on_hand=excluded.on_hand,
                        threshold=excluded.threshold, through_seq=excluded.through_seq, received_at=excluded.received_at
                      WHERE excluded.through_seq >= stock_snapshots.through_seq",
                "@u", x.ItemUid, "@un", string.IsNullOrWhiteSpace(x.Unit) ? "шт" : x.Unit, "@m", x.InventoryManaged ? 1 : 0, "@k", x.StockKnown ? 1 : 0,
                "@o", x.OnHand, "@t", x.LowStockThreshold.HasValue ? (object)x.LowStockThreshold.Value : null, "@s", x.ThroughEventSeq, "@now", now);
        }

        private static void Alias(SQLiteConnection c, ChangeItem x, string now)
        {
            RequireUid(x.LocalUid); RequireUid(x.ItemUid);
            Exec(c, "INSERT INTO catalog_item_aliases(local_uid,item_uid,received_at) VALUES(@l,@i,@t) ON CONFLICT(local_uid) DO UPDATE SET item_uid=excluded.item_uid",
                "@l", x.LocalUid, "@i", x.ItemUid, "@t", now);
            if (x.LocalUid != x.ItemUid)
                Exec(c, "UPDATE catalog_items SET is_active=0, managed_by_crm=1, updated_at=@t WHERE uid=@l", "@t", now, "@l", x.LocalUid);
        }

        private static void Staff(SQLiteConnection c, ChangeItem x, string now)
        {
            RequireUid(x.Uid);
            var role = x.Role == "owner" ? "owner" : x.Role == "cashier" ? "cashier" : throw new ValidationException("Неизвестная роль сотрудника из CRM.");
            var name = (x.Name ?? "").Trim();
            if (name.Length == 0) throw new ValidationException("Сотрудник из CRM без имени.");
            long? id = null; string currentRole = null; var currentActive = false;
            using (var cmd = Sql.Cmd(c, "SELECT id, role, is_active FROM users WHERE uid=@u", "@u", x.Uid))
            using (var r = cmd.ExecuteReader())
                if (r.Read()) { id = r.GetInt64(0); currentRole = r.GetString(1); currentActive = r.GetInt64(2) == 1; }

            if (id == null)
            {
                // Новый сотрудник из CRM: войти не может, пока локальный владелец не задаст логин и PIN.
                var login = "crm-" + x.Uid.Substring(0, 8);
                if (Sql.Scalar(c, "SELECT COUNT(*) FROM users WHERE login=@l", "@l", login) > 0) login = "crm-" + x.Uid;
                Exec(c, @"INSERT INTO users(uid,name,login,password_hash,password_salt,role,is_active,created_at,updated_at,managed_by_crm,needs_pin)
                          VALUES(@u,@n,@l,'','',@r,@a,@t,@t,1,1)", "@u", x.Uid, "@n", name, "@l", login, "@r", role, "@a", x.Allowed ? 1 : 0, "@t", now);
                return;
            }
            // Кассу нельзя оставить без активного владельца: отключение или понижение последнего владельца не применяется,
            // остальное (имя) применяется; это видно в журнале.
            var lastOwner = currentRole == "owner" && currentActive
                && Sql.Scalar(c, "SELECT COUNT(*) FROM users WHERE role='owner' AND is_active=1 AND id<>@id", "@id", id.Value) == 0;
            var active = x.Allowed;
            if (lastOwner && (!active || role != "owner"))
            {
                active = true; role = "owner";
                using (var cmd = Sql.Cmd(c, "INSERT INTO audit_log(user_id,action,entity_type,entity_id,created_at,details) VALUES(NULL,'crm_last_owner_kept','user',@id,@t,@d)",
                    "@id", id.Value, "@t", now, "@d", "{\"reason\":\"last_active_owner\"}")) cmd.ExecuteNonQuery();
            }
            Exec(c, "UPDATE users SET name=@n, role=@r, is_active=@a, managed_by_crm=1, updated_at=@t WHERE id=@id",
                "@n", name, "@r", role, "@a", active ? 1 : 0, "@t", now, "@id", id.Value);
        }

        private static long? Id(SQLiteConnection c, string table, string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            using (var cmd = Sql.Cmd(c, "SELECT id FROM " + table + " WHERE uid=@u", "@u", uid))
            {
                var v = cmd.ExecuteScalar();
                return v == null || v is DBNull ? (long?)null : Convert.ToInt64(v);
            }
        }

        private static void RequireUid(string uid)
        {
            if (uid == null || uid.Length != 32 || uid.Any(ch => !((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))))
                throw new ValidationException("Некорректный uid в ленте изменений CRM.");
        }

        private static string Nz(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

        private static void SetMeta(SQLiteConnection c, string key, string value) =>
            Exec(c, "INSERT INTO app_meta(key,value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", "@k", key, "@v", value);

        private static void Exec(SQLiteConnection c, string sql, params object[] kv)
        {
            using (var cmd = Sql.Cmd(c, sql, kv)) cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Данные первичного импорта (план 8.2): категории и позиции с uid, сотрудники без хешей паролей и PIN, без фото.</summary>
    public class ImportSource : IImportSource
    {
        private readonly Db _db;
        public ImportSource(Db db) { _db = db; }

        // Hash source facts, not outbox rows. A missing historical event must be detectable.
        private static JObject Digest(SQLiteConnection c, string query)
        {
            long count = 0;
            using (var sha = SHA256.Create())
            using (var cmd = Sql.Cmd(c, query))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    var bytes = Encoding.UTF8.GetBytes(r.GetString(0) + ":" + r.GetInt64(1).ToString(CultureInfo.InvariantCulture) + "\n");
                    sha.TransformBlock(bytes, 0, bytes.Length, bytes, 0);
                    count++;
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return new JObject { ["count"] = count, ["sha256"] = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant() };
            }
        }

        public string CatalogImportJson(string databaseId)
        {
            var categories = new JArray(); var items = new JArray();
            JObject history;
            using (var c = _db.Open())
            using (var tx = c.BeginTransaction(System.Data.IsolationLevel.ReadCommitted))
            {
                history = new JObject
                {
                    ["version"] = 1,
                    ["through_seq"] = Sql.Scalar(c, "SELECT CAST(value AS INTEGER) FROM app_meta WHERE key='outbox_last_seq'"),
                    ["sales"] = Digest(c, "SELECT uid,total_minor FROM sales ORDER BY uid COLLATE BINARY"),
                    ["refunds"] = Digest(c, "SELECT uid,amount_minor FROM refunds ORDER BY uid COLLATE BINARY")
                };
                using (var cmd = Sql.Cmd(c, "SELECT uid,name,sort_order,is_active FROM categories ORDER BY id"))
                using (var r = cmd.ExecuteReader())
                    while (r.Read())
                        categories.Add(new JObject { ["uid"] = r.GetString(0), ["name"] = r.GetString(1), ["sort_order"] = r.GetInt64(2), ["is_active"] = r.GetInt64(3) == 1 });
                using (var cmd = Sql.Cmd(c, @"SELECT i.uid, cat.uid, i.type, i.name, i.description, i.sku, i.barcode, i.sale_price_minor, i.purchase_price_minor, i.is_active
                                             FROM catalog_items i JOIN categories cat ON cat.id = i.category_id ORDER BY i.id"))
                using (var r = cmd.ExecuteReader())
                    while (r.Read())
                        items.Add(new JObject
                        {
                            ["uid"] = r.GetString(0), ["category_uid"] = r.GetString(1), ["type"] = r.GetString(2), ["name"] = r.GetString(3),
                            ["description"] = Tok(r, 4), ["sku"] = Tok(r, 5), ["barcode"] = Tok(r, 6), ["sale_price"] = r.GetInt64(7),
                            ["purchase_price"] = JValue.CreateNull(), ["is_active"] = r.GetInt64(9) == 1
                        });
                tx.Commit();
            }
            return new JObject { ["database_id"] = databaseId, ["import_uid"] = databaseId, ["history"] = history, ["categories"] = categories, ["items"] = items }.ToString(Newtonsoft.Json.Formatting.None);
        }

        public string StaffImportJson(string databaseId)
        {
            var staff = new JArray();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT uid,name,role,is_active FROM users ORDER BY id"))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    staff.Add(new JObject { ["uid"] = r.GetString(0), ["name"] = r.GetString(1), ["role"] = r.GetString(2), ["is_active"] = r.GetInt64(3) == 1 });
            return new JObject { ["database_id"] = databaseId, ["staff"] = staff }.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static JToken Tok(SQLiteDataReader r, int i) => r.IsDBNull(i) ? JValue.CreateNull() : (JToken)r.GetString(i);
    }
}
