using System;
using System.Collections.Generic;
using System.Data.SQLite;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;

namespace Notikikassa.Data
{
    internal static class Sql
    {
        public static SQLiteCommand Cmd(SQLiteConnection c, string sql, params object[] kv)
        {
            var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            for (var i = 0; i < kv.Length; i += 2) cmd.Parameters.AddWithValue((string)kv[i], kv[i + 1] ?? DBNull.Value);
            return cmd;
        }
        public static long Scalar(SQLiteConnection c, string sql, params object[] kv)
        {
            using (var cmd = Cmd(c, sql, kv)) return Convert.ToInt64(cmd.ExecuteScalar());
        }
        public static long LastId(SQLiteConnection c) => Scalar(c, "SELECT last_insert_rowid()");
        /// <summary>Текстовое значение первой ячейки; нет строки или NULL — пустая строка.</summary>
        public static string Text(SQLiteConnection c, string sql, params object[] kv)
        {
            using (var cmd = Cmd(c, sql, kv)) { var v = cmd.ExecuteScalar(); return v == null || v is DBNull ? "" : (string)v; }
        }
    }

    public class UserRepository : IUserRepository
    {
        private readonly Db _db;
        public UserRepository(Db db) { _db = db; }
        private const string Cols = "id,name,login,password_hash,password_salt,role,is_active,created_at,updated_at,uid,managed_by_crm,needs_pin";

        public int CountUsers() { using (var c = _db.Open()) return (int)Sql.Scalar(c, "SELECT COUNT(*) FROM users"); }
        public bool OwnerExists() { using (var c = _db.Open()) return Sql.Scalar(c, "SELECT COUNT(*) FROM users WHERE role='owner'") > 0; }
        public User GetById(long id) => One("WHERE id=@id", "@id", id);
        public User GetByLogin(string login) => One("WHERE login=@l", "@l", login ?? "");
        public User GetByUid(string uid) => One("WHERE uid=@u", "@u", uid ?? "");

        public IList<User> List()
        {
            var list = new List<User>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT " + Cols + " FROM users ORDER BY role, name"))
            using (var r = cmd.ExecuteReader()) while (r.Read()) list.Add(Map(r));
            return list;
        }

        public long Insert(User u)
        {
            if (string.IsNullOrEmpty(u.Uid)) u.Uid = Identity.NewUid();
            using (var c = _db.Open())
            {
                using (var cmd = Sql.Cmd(c, "INSERT INTO users(uid,name,login,password_hash,password_salt,role,is_active,created_at,updated_at) VALUES(@uid,@n,@l,@h,@s,@r,@a,@c,@u)",
                    "@uid", u.Uid, "@n", u.Name, "@l", u.Login, "@h", u.PasswordHash, "@s", u.PasswordSalt, "@r", u.Role == Role.Owner ? "owner" : "cashier",
                    "@a", u.IsActive ? 1 : 0, "@c", Db.Iso(u.CreatedAt), "@u", Db.Iso(u.UpdatedAt)))
                    cmd.ExecuteNonQuery();
                return Sql.LastId(c);
            }
        }

        public void Update(User u)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "UPDATE users SET name=@n,login=@l,password_hash=@h,password_salt=@s,is_active=@a,needs_pin=@np,updated_at=@u WHERE id=@id",
                "@n", u.Name, "@l", u.Login, "@h", u.PasswordHash, "@s", u.PasswordSalt, "@a", u.IsActive ? 1 : 0, "@np", u.NeedsPin ? 1 : 0, "@u", Db.Iso(u.UpdatedAt), "@id", u.Id))
                cmd.ExecuteNonQuery();
        }

        private User One(string where, params object[] kv)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT " + Cols + " FROM users " + where, kv))
            using (var r = cmd.ExecuteReader()) return r.Read() ? Map(r) : null;
        }

        private static User Map(SQLiteDataReader r) => new User
        {
            Id = r.GetInt64(0), Name = r.GetString(1), Login = r.GetString(2), PasswordHash = r.GetString(3), PasswordSalt = r.GetString(4),
            Role = r.GetString(5) == "owner" ? Role.Owner : Role.Cashier, IsActive = r.GetInt32(6) == 1,
            CreatedAt = Db.ParseIso(r.GetValue(7)), UpdatedAt = Db.ParseIso(r.GetValue(8)), Uid = Db.Str(r.GetValue(9)),
            ManagedByCrm = r.GetInt64(10) == 1, NeedsPin = r.GetInt64(11) == 1
        };
    }

    public class AuditLogRepository : IAuditLog
    {
        private readonly Db _db;
        private readonly IClock _clock;
        public AuditLogRepository(Db db, IClock clock) { _db = db; _clock = clock; }

        /// <summary>Отдельная запись (вход, каталог, сотрудники). Финансовые операции пишут аудит через AuditWriter в своей транзакции.</summary>
        public void Write(long? userId, string action, string entityType, long? entityId)
        {
            using (var c = _db.Open())
                AuditWriter.Write(c, new AuditRecord { UserId = userId, Action = action, EntityType = entityType, EntityId = entityId, CreatedAt = _clock.UtcNow });
        }
    }

    /// <summary>Запись аудита в переданном соединении — внутри транзакции финансовой операции.</summary>
    internal static class AuditWriter
    {
        public static void Write(SQLiteConnection c, AuditRecord r, long? defaultEntityId = null)
        {
            if (r == null) return;
            var at = r.CreatedAt == default(DateTime) ? DateTime.UtcNow : r.CreatedAt;
            using (var cmd = Sql.Cmd(c, "INSERT INTO audit_log(user_id,action,entity_type,entity_id,created_at,details) VALUES(@u,@a,@t,@e,@c,@d)",
                "@u", r.UserId, "@a", r.Action, "@t", r.EntityType, "@e", r.EntityId ?? defaultEntityId, "@c", Db.Iso(at), "@d", r.Details))
                cmd.ExecuteNonQuery();
        }
    }

    public class CategoryRepository : ICategoryRepository
    {
        private readonly Db _db;
        public CategoryRepository(Db db) { _db = db; }

        public IList<Category> List(bool includeInactive)
        {
            var list = new List<Category>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT id,name,sort_order,is_active,created_at,uid FROM categories " + (includeInactive ? "" : "WHERE is_active=1 ") + "ORDER BY sort_order, name"))
            using (var r = cmd.ExecuteReader()) while (r.Read()) list.Add(Map(r));
            return list;
        }

        public Category GetById(long id)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT id,name,sort_order,is_active,created_at,uid FROM categories WHERE id=@id", "@id", id))
            using (var r = cmd.ExecuteReader()) return r.Read() ? Map(r) : null;
        }

        public bool NameExists(string name, long? exceptId)
        {
            using (var c = _db.Open())
                return Sql.Scalar(c, "SELECT COUNT(*) FROM categories WHERE name=@n AND id<>@id", "@n", name, "@id", exceptId ?? 0) > 0;
        }

        public long Insert(Category x)
        {
            if (string.IsNullOrEmpty(x.Uid)) x.Uid = Identity.NewUid();
            using (var c = _db.Open())
            {
                using (var cmd = Sql.Cmd(c, "INSERT INTO categories(uid,name,sort_order,is_active,created_at) VALUES(@uid,@n,@s,@a,@c)",
                    "@uid", x.Uid, "@n", x.Name, "@s", x.SortOrder, "@a", x.IsActive ? 1 : 0, "@c", Db.Iso(x.CreatedAt))) cmd.ExecuteNonQuery();
                return Sql.LastId(c);
            }
        }

        public void Update(Category x)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "UPDATE categories SET name=@n,sort_order=@s,is_active=@a WHERE id=@id",
                "@n", x.Name, "@s", x.SortOrder, "@a", x.IsActive ? 1 : 0, "@id", x.Id)) cmd.ExecuteNonQuery();
        }

        private static Category Map(SQLiteDataReader r) => new Category
        { Id = r.GetInt64(0), Name = r.GetString(1), SortOrder = r.GetInt32(2), IsActive = r.GetInt32(3) == 1, CreatedAt = Db.ParseIso(r.GetValue(4)), Uid = Db.Str(r.GetValue(5)) };
    }

    public class CatalogRepository : ICatalogRepository
    {
        private readonly Db _db;
        public CatalogRepository(Db db) { _db = db; }
        private const string Cols = "id,type,category_id,name,description,sku,barcode,sale_price_minor,purchase_price_minor,image_path,is_active,created_at,updated_at,uid,tracking_mode";

        public IList<CatalogItem> Search(string text, long? categoryId, bool includeInactive)
        {
            var sql = "SELECT " + Cols + " FROM catalog_items WHERE 1=1";
            var kv = new List<object>();
            if (!includeInactive) sql += " AND is_active=1";
            if (categoryId.HasValue) { sql += " AND category_id=@cat"; kv.Add("@cat"); kv.Add(categoryId.Value); }
            if (!string.IsNullOrWhiteSpace(text))
            {
                // Поиск по названию, артикулу и штрихкоду; LIKE-символы экранируются.
                sql += " AND (name LIKE @q ESCAPE '\\' OR search_terms LIKE @q ESCAPE '\\' OR sku LIKE @q ESCAPE '\\' OR barcode LIKE @q ESCAPE '\\')";
                kv.Add("@q"); kv.Add("%" + text.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
            }
            sql += " ORDER BY is_active DESC, name";
            var list = new List<CatalogItem>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, sql, kv.ToArray()))
            using (var r = cmd.ExecuteReader()) while (r.Read()) list.Add(Map(r));
            return list;
        }

        public CatalogItem GetById(long id)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "SELECT " + Cols + " FROM catalog_items WHERE id=@id", "@id", id))
            using (var r = cmd.ExecuteReader()) return r.Read() ? Map(r) : null;
        }

        public long Insert(CatalogItem i)
        {
            if (string.IsNullOrEmpty(i.Uid)) i.Uid = Identity.NewUid();
            using (var c = _db.Open())
            {
                using (var cmd = Sql.Cmd(c, "INSERT INTO catalog_items(uid,type,category_id,name,description,sku,barcode,sale_price_minor,purchase_price_minor,image_path,is_active,created_at,updated_at) VALUES(@uid,@t,@cat,@n,@d,@sku,@bc,@sp,@pp,@img,@a,@c,@u)",
                    Concat(P(i), "@uid", i.Uid))) cmd.ExecuteNonQuery();
                return Sql.LastId(c);
            }
        }

        public void Update(CatalogItem i)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "UPDATE catalog_items SET type=@t,category_id=@cat,name=@n,description=@d,sku=@sku,barcode=@bc,sale_price_minor=@sp,purchase_price_minor=@pp,image_path=@img,is_active=@a,updated_at=@u WHERE id=@id",
                Concat(P(i), "@id", i.Id))) cmd.ExecuteNonQuery();
        }

        private static object[] P(CatalogItem i) => new object[]
        {
            "@t", i.Type == ItemType.Product ? "product" : "service", "@cat", i.CategoryId, "@n", i.Name, "@d", i.Description,
            "@sku", i.Sku, "@bc", i.Barcode, "@sp", i.SalePrice.Minor, "@pp", i.PurchasePrice.HasValue ? (object)i.PurchasePrice.Value.Minor : null,
            "@img", i.ImagePath, "@a", i.IsActive ? 1 : 0, "@c", Db.Iso(i.CreatedAt), "@u", Db.Iso(i.UpdatedAt)
        };

        private static object[] Concat(object[] a, params object[] b)
        {
            var r = new object[a.Length + b.Length];
            a.CopyTo(r, 0); b.CopyTo(r, a.Length);
            return r;
        }

        internal static CatalogItem Map(SQLiteDataReader r) => new CatalogItem
        {
            Id = r.GetInt64(0), Type = r.GetString(1) == "service" ? ItemType.Service : ItemType.Product, CategoryId = r.GetInt64(2),
            Name = r.GetString(3), Description = Db.Str(r.GetValue(4)), Sku = Db.Str(r.GetValue(5)), Barcode = Db.Str(r.GetValue(6)),
            SalePrice = new Money(r.GetInt64(7)), PurchasePrice = r.IsDBNull(8) ? (Money?)null : new Money(r.GetInt64(8)),
            ImagePath = Db.Str(r.GetValue(9)), IsActive = r.GetInt32(10) == 1,
            CreatedAt = Db.ParseIso(r.GetValue(11)), UpdatedAt = Db.ParseIso(r.GetValue(12)), Uid = Db.Str(r.GetValue(13)), TrackingMode = Db.Str(r.GetValue(14)) ?? "quantity"
        };
    }
}
