using System;
using System.Collections.Generic;
using System.Data.SQLite;
using Notikikassa.Core;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;

namespace Notikikassa.Data
{
    public class SaleQueryRepository : ISaleQueryRepository
    {
        private readonly Db _db;
        public SaleQueryRepository(Db db) { _db = db; }

        public IList<SaleSummary> Search(SaleFilter f)
        {
            var sql = @"SELECT s.id, s.sale_number, s.created_at, s.cashier_id, u.name,
                               (SELECT COUNT(*) FROM sale_items si WHERE si.sale_id = s.id),
                               (SELECT COALESCE(SUM(si.quantity),0) FROM sale_items si WHERE si.sale_id = s.id),
                               s.total_minor,
                               COALESCE((SELECT SUM(r.amount_minor) FROM refunds r WHERE r.original_sale_id = s.id), 0),
                               s.payment_method, s.subtotal_minor, s.discount_percent_bp, s.discount_minor,
                               COALESCE((SELECT group_concat(t, ', ') FROM (SELECT si.item_name_snapshot || ' ' || si.quantity || ' шт' AS t FROM sale_items si WHERE si.sale_id = s.id ORDER BY si.id)), '')
                        FROM sales s JOIN users u ON u.id = s.cashier_id WHERE 1=1";
            var kv = new List<object>();
            if (f.Range != null)
            {
                sql += " AND s.created_at >= @from AND s.created_at < @to";
                kv.Add("@from"); kv.Add(Db.Iso(f.Range.FromUtc)); kv.Add("@to"); kv.Add(Db.Iso(f.Range.ToUtc));
            }
            if (f.CashierId.HasValue) { sql += " AND s.cashier_id = @cashier"; kv.Add("@cashier"); kv.Add(f.CashierId.Value); }
            if (!string.IsNullOrWhiteSpace(f.ReceiptQuery))
            {
                sql += @" AND (instr(lower(s.sale_number),lower(@receipt))>0 OR s.uid=lower(@receipt)
                    OR EXISTS (SELECT 1 FROM receipt_documents d WHERE d.sale_id=s.id AND
                      (instr(lower(d.number),lower(@receipt))>0 OR d.receipt_uid=lower(@receipt)
                       OR instr(lower(json_extract(d.snapshot_json,'$.terminal_code')),lower(@receipt))>0
                       OR instr(lower(json_extract(d.snapshot_json,'$.branch_name')),lower(@receipt))>0
                       OR EXISTS (SELECT 1 FROM json_each(d.snapshot_json,'$.items') j WHERE
                         instr(lower(json_extract(j.value,'$.serial_number')),lower(@receipt))>0 OR
                         instr(lower(json_extract(j.value,'$.inventory_code')),lower(@receipt))>0))))";
                kv.Add("@receipt"); kv.Add(f.ReceiptQuery.Trim());
            }
            if (f.CatalogItemId.HasValue)
            {
                sql += " AND EXISTS (SELECT 1 FROM sale_items si WHERE si.sale_id = s.id AND si.catalog_item_id = @item)";
                kv.Add("@item"); kv.Add(f.CatalogItemId.Value);
            }
            if (f.CategoryId.HasValue)
            {
                sql += " AND EXISTS (SELECT 1 FROM sale_items si JOIN catalog_items ci ON ci.id = si.catalog_item_id WHERE si.sale_id = s.id AND ci.category_id = @cat)";
                kv.Add("@cat"); kv.Add(f.CategoryId.Value);
            }
            sql += " ORDER BY s.created_at DESC, s.id DESC";

            var list = new List<SaleSummary>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, sql, kv.ToArray()))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    list.Add(new SaleSummary
                    {
                        Id = r.GetInt64(0), SaleNumber = r.GetString(1), CreatedAt = Db.ParseIso(r.GetValue(2)), CashierId = r.GetInt64(3),
                        CashierName = r.GetString(4), ItemCount = r.GetInt32(5), UnitCount = r.GetInt32(6), Total = new Money(r.GetInt64(7)),
                        RefundedTotal = new Money(r.GetInt64(8)), PaymentMethod = SaleRepository.ParseMethod(r.GetString(9)),
                        Subtotal = new Money(r.GetInt64(10)), DiscountBasisPoints = r.GetInt32(11), Discount = new Money(r.GetInt64(12)),
                        ItemsText = r.GetString(13)
                    });
            return list;
        }

        public SaleDetails GetDetails(long saleId)
        {
            using (var c = _db.Open())
            {
                SaleDetails d;
                using (var cmd = Sql.Cmd(c, @"SELECT s.id,s.sale_number,s.cashier_id,s.shift_id,s.subtotal_minor,s.total_minor,s.payment_method,s.created_at,s.completed_at,u.name,s.discount_percent_bp,s.discount_minor,s.uid
                                              FROM sales s JOIN users u ON u.id = s.cashier_id WHERE s.id=@id", "@id", saleId))
                using (var r = cmd.ExecuteReader())
                {
                    if (!r.Read()) return null;
                    d = new SaleDetails
                    {
                        CashierName = r.GetString(9),
                        Sale = new Sale
                        {
                            Id = r.GetInt64(0), SaleNumber = r.GetString(1), CashierId = r.GetInt64(2), ShiftId = r.GetInt64(3),
                            Subtotal = new Money(r.GetInt64(4)), Total = new Money(r.GetInt64(5)), PaymentMethod = SaleRepository.ParseMethod(r.GetString(6)),
                            CreatedAt = Db.ParseIso(r.GetValue(7)), CompletedAt = Db.ParseIso(r.GetValue(8)),
                            DiscountBasisPoints = r.GetInt32(10), Discount = new Money(r.GetInt64(11)), Uid = Db.Str(r.GetValue(12))
                        }
                    };
                }

                using (var cmd = Sql.Cmd(c, @"SELECT si.id,si.catalog_item_id,si.item_name_snapshot,si.item_type_snapshot,si.sku_snapshot,si.quantity,si.unit_price_minor,si.unit_cost_minor,si.line_total_minor,
                                                     COALESCE((SELECT SUM(ri.quantity) FROM refund_items ri WHERE ri.sale_item_id = si.id), 0), si.uid,
                                                     si.instance_uid,si.inventory_code,si.serial_number,
                                                     EXISTS(SELECT 1 FROM refund_items pri JOIN physical_returns pr ON pr.refund_item_id = pri.id WHERE pri.sale_item_id = si.id)
                                              FROM sale_items si WHERE si.sale_id=@id ORDER BY si.id", "@id", saleId))
                using (var r = cmd.ExecuteReader())
                    while (r.Read())
                        d.Lines.Add(new SaleLineDetails
                        {
                            Item = new SaleItem
                            {
                                Id = r.GetInt64(0), SaleId = saleId, CatalogItemId = r.GetInt64(1), ItemNameSnapshot = r.GetString(2),
                                ItemTypeSnapshot = r.GetString(3) == "service" ? ItemType.Service : ItemType.Product, SkuSnapshot = Db.Str(r.GetValue(4)),
                                Quantity = r.GetInt32(5), UnitPrice = new Money(r.GetInt64(6)), UnitCost = r.IsDBNull(7) ? (Money?)null : new Money(r.GetInt64(7)),
                                LineTotal = new Money(r.GetInt64(8)), Uid = Db.Str(r.GetValue(10)), InstanceUid = Db.Str(r.GetValue(11)),
                                InventoryCode = Db.Str(r.GetValue(12)), SerialNumber = Db.Str(r.GetValue(13))
                            },
                            RefundedQuantity = r.GetInt32(9), PhysicalReturned = r.GetInt32(14) == 1
                        });

                using (var cmd = Sql.Cmd(c, "SELECT id,user_id,shift_id,reason,amount_minor,payment_method,created_at,uid FROM refunds WHERE original_sale_id=@id ORDER BY created_at,id", "@id", saleId))
                using (var r = cmd.ExecuteReader())
                    while (r.Read())
                        d.Refunds.Add(new Refund
                        {
                            Id = r.GetInt64(0), OriginalSaleId = saleId, UserId = r.GetInt64(1), ShiftId = r.IsDBNull(2) ? (long?)null : r.GetInt64(2),
                            Reason = r.GetString(3), Amount = new Money(r.GetInt64(4)), PaymentMethod = SaleRepository.ParseMethod(r.GetString(5)),
                            CreatedAt = Db.ParseIso(r.GetValue(6)), Uid = Db.Str(r.GetValue(7))
                        });
                return d;
            }
        }
    }

    public class RefundRepository : IRefundRepository
    {
        private readonly Db _db;
        public RefundRepository(Db db) { _db = db; }

        public void Create(Refund refund, AuditRecord audit = null)
        {
            if (string.IsNullOrEmpty(refund.Uid)) refund.Uid = Identity.NewUid();
            using (var c = _db.Open())
            {
                // BEGIN IMMEDIATE: блокировка записи берётся сразу, поэтому два одновременных возврата
                // выполняются строго друг за другом и проверка лимита не устаревает между чтением и записью.
                using (var begin = Sql.Cmd(c, "BEGIN IMMEDIATE")) begin.ExecuteNonQuery();
                try
                {
                    KassaGuard.Check(c, KassaOperation.Refund, audit, refund.ShiftId);
                    // Смена возврата (если указана) должна быть открыта в момент записи.
                    if (refund.ShiftId.HasValue && Sql.Scalar(c, "SELECT COUNT(*) FROM kassa_shifts WHERE id=@s AND status='open'", "@s", refund.ShiftId.Value) != 1)
                        throw new ValidationException("Смена кассы закрыта. Откройте смену и повторите возврат.");

                    foreach (var i in refund.Items)
                    {
                        var sold = Sql.Scalar(c, "SELECT COALESCE((SELECT quantity FROM sale_items WHERE id=@i AND sale_id=@s), -1)", "@i", i.SaleItemId, "@s", refund.OriginalSaleId);
                        if (sold < 0) throw new ValidationException("Позиция не относится к этой продаже.");
                        var already = Sql.Scalar(c, "SELECT COALESCE(SUM(quantity),0) FROM refund_items WHERE sale_item_id=@i", "@i", i.SaleItemId);
                        if (already + i.Quantity > sold)
                            throw new ValidationException($"Нельзя вернуть больше проданного: осталось {sold - already} шт.");
                    }

                    using (var cmd = Sql.Cmd(c, "INSERT INTO refunds(uid,original_sale_id,user_id,shift_id,reason,amount_minor,payment_method,created_at) VALUES(@uid,@s,@u,@sh,@r,@a,@pm,@c)",
                        "@uid", refund.Uid, "@s", refund.OriginalSaleId, "@u", refund.UserId, "@sh", refund.ShiftId, "@r", refund.Reason, "@a", refund.Amount.Minor,
                        "@pm", SaleRepository.Method(refund.PaymentMethod), "@c", Db.Iso(refund.CreatedAt)))
                        cmd.ExecuteNonQuery();
                    refund.Id = Sql.LastId(c);

                    foreach (var i in refund.Items)
                    {
                        if (string.IsNullOrEmpty(i.Uid)) i.Uid = Identity.NewUid();
                        using (var cmd = Sql.Cmd(c, "INSERT INTO refund_items(uid,refund_id,sale_item_id,quantity,amount_minor,restock) VALUES(@uid,@r,@si,@q,@a,@rs)",
                            "@uid", i.Uid, "@r", refund.Id, "@si", i.SaleItemId, "@q", i.Quantity, "@a", i.Amount.Minor, "@rs", i.Restock ? 1 : 0))
                            cmd.ExecuteNonQuery();
                        i.RefundId = refund.Id;
                        if (i.Restock) AddPhysical(c, Sql.LastId(c), refund.UserId, refund.Reason, refund.CreatedAt);
                    }
                    AuditWriter.Write(c, audit, refund.Id); // в той же транзакции
                    SyncEventBuilder.Refund(c, refund.Id);
                    using (var commit = Sql.Cmd(c, "COMMIT")) commit.ExecuteNonQuery();
                }
                catch
                {
                    try { using (var rb = Sql.Cmd(c, "ROLLBACK")) rb.ExecuteNonQuery(); } catch { }
                    refund.Id = 0; refund.Uid = null;
                    foreach (var i in refund.Items) { i.Id = 0; i.Uid = null; }
                    throw;
                }
            }
        }

        public PhysicalReturn ReceivePhysical(long saleItemId, long userId, string reason, DateTime receivedAt, AuditRecord audit = null)
        {
            using (var c = _db.Open())
            {
                using (var begin = Sql.Cmd(c, "BEGIN IMMEDIATE")) begin.ExecuteNonQuery();
                try
                {
                    KassaGuard.Check(c, KassaOperation.Refund, audit);
                    PhysicalReturn existingResult = null;
                    using (var existing = Sql.Cmd(c, @"SELECT pr.id,pr.uid,pr.refund_item_id,pr.user_id,pr.reason,pr.received_at
                                                       FROM physical_returns pr JOIN refund_items ri ON ri.id=pr.refund_item_id
                                                       WHERE ri.sale_item_id=@si ORDER BY pr.id DESC LIMIT 1", "@si", saleItemId))
                    using (var reader = existing.ExecuteReader())
                    {
                        if (reader.Read()) existingResult = MapPhysical(reader);
                    }
                    if (existingResult != null)
                    {
                        using (var commit = Sql.Cmd(c, "COMMIT")) commit.ExecuteNonQuery();
                        return existingResult;
                    }

                    long refundItemId;
                    using (var find = Sql.Cmd(c, @"SELECT ri.id
                        FROM refund_items ri JOIN sale_items si ON si.id=ri.sale_item_id
                        LEFT JOIN physical_returns pr ON pr.refund_item_id=ri.id
                        WHERE ri.sale_item_id=@si AND si.instance_uid IS NOT NULL AND ri.quantity=1 AND pr.id IS NULL
                        ORDER BY ri.id DESC LIMIT 1", "@si", saleItemId))
                    {
                        var found = find.ExecuteScalar();
                        if (found == null || found is DBNull) throw new ValidationException("Сначала оформите возврат денег за этот серийный экземпляр.");
                        refundItemId = Convert.ToInt64(found);
                    }

                    var physicalUid = Identity.NewUid();
                    using (var insert = Sql.Cmd(c, @"INSERT INTO physical_returns(uid,refund_item_id,user_id,reason,received_at)
                                                     VALUES(@u,@ri,@by,@r,@at)", "@u", physicalUid, "@ri", refundItemId, "@by", userId, "@r", reason, "@at", Db.Iso(receivedAt)))
                        insert.ExecuteNonQuery();
                    var physicalId = Sql.LastId(c);
                    AuditWriter.Write(c, audit, physicalId);
                    SyncEventBuilder.PhysicalReturn(c, physicalId);
                    using (var commit = Sql.Cmd(c, "COMMIT")) commit.ExecuteNonQuery();
                    return new PhysicalReturn { Id = physicalId, Uid = physicalUid, RefundItemId = refundItemId, UserId = userId, Reason = reason, ReceivedAt = receivedAt };
                }
                catch
                {
                    try { using (var rb = Sql.Cmd(c, "ROLLBACK")) rb.ExecuteNonQuery(); } catch { }
                    throw;
                }
            }
        }

        private static void AddPhysical(SQLiteConnection c, long refundItemId, long userId, string reason, DateTime at)
        {
            var uid = Identity.NewUid();
            using (var cmd = Sql.Cmd(c, "INSERT INTO physical_returns(uid,refund_item_id,user_id,reason,received_at) VALUES(@u,@ri,@by,@r,@at)",
                "@u", uid, "@ri", refundItemId, "@by", userId, "@r", reason, "@at", Db.Iso(at))) cmd.ExecuteNonQuery();
        }

        private static PhysicalReturn MapPhysical(SQLiteDataReader reader) => new PhysicalReturn
        {
            Id = reader.GetInt64(0), Uid = reader.GetString(1), RefundItemId = reader.GetInt64(2), UserId = reader.GetInt64(3),
            Reason = reader.GetString(4), ReceivedAt = Db.ParseIso(reader.GetValue(5))
        };
    }
}
