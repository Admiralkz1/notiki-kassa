using System;
using System.Data.SQLite;
using Newtonsoft.Json.Linq;

namespace Notikikassa.Data
{
    /// <summary>
    /// Строит события формата v1 по записям базы (в переданном соединении — внутри транзакции операции) и ставит их
    /// в sync_outbox. Один и тот же код используется для текущих операций и для выгрузки истории, поэтому формат
    /// не расходится. Эталон формата — docs/SYNC_EVENTS.md и docs/pos-api/fixtures/events-batch-v1.json в CRM.
    /// </summary>
    internal static class SyncEventBuilder
    {
        public static void ShiftOpened(SQLiteConnection c, long shiftId, long? actorUserId)
        {
            using (var cmd = Sql.Cmd(c, "SELECT s.uid, u.uid, s.opening_amount_minor, s.opened_at, s.opened_via, s.opened_command_uid FROM kassa_shifts s JOIN users u ON u.id = s.cashier_id WHERE s.id=@id", "@id", shiftId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("Смена не найдена для события.");
                var shiftUid = r.GetString(0); var cashierUid = r.GetString(1); var openedAt = r.GetString(3);
                var payload = new JObject
                {
                    ["shift_uid"] = shiftUid,
                    ["cashier_uid"] = cashierUid,
                    ["opening_amount"] = r.GetInt64(2),
                    ["opened_at"] = openedAt,
                    ["opened_via"] = Db.Str(r.GetValue(4)) == "remote" ? "remote" : "local"
                };
                // Поле добавляется только у удалённого открытия: содержимое прежних событий не меняется.
                if (!r.IsDBNull(5)) payload["command_uid"] = r.GetString(5);
                // Удалённое открытие: пользователь события — целевой кассир (инициатор из CRM локальным пользователем не является).
                OutboxWriter.Enqueue(c, SyncEventTypes.ShiftOpened, shiftUid, OutboxWriter.Uid(c, "users", actorUserId) ?? cashierUid, Db.ParseIso(openedAt), payload);
            }
        }

        /// <param name="closedByUserId">Кто закрыл; null — неизвестно (выгрузка истории).</param>
        public static void ShiftClosed(SQLiteConnection c, long shiftId, long? closedByUserId)
        {
            using (var cmd = Sql.Cmd(c, @"SELECT s.uid, u.uid, s.expected_closing_amount_minor, s.actual_closing_amount_minor, s.difference_minor, s.closed_at,
                                                s.close_mode, s.closed_by_user_id, s.close_reason, s.closed_command_uid
                                         FROM kassa_shifts s JOIN users u ON u.id = s.cashier_id WHERE s.id=@id AND s.status='closed'", "@id", shiftId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("Закрытая смена не найдена для события.");
                var shiftUid = r.GetString(0); var closedAt = r.GetString(5);
                var closedBy = OutboxWriter.Uid(c, "users", closedByUserId ?? (r.IsDBNull(7) ? (long?)null : r.GetInt64(7)));
                var payload = new JObject
                {
                    ["shift_uid"] = shiftUid,
                    ["cashier_uid"] = r.GetString(1),
                    ["expected_amount"] = r.GetInt64(2),
                    // Закрытие без пересчёта: фактическая сумма неизвестна (Р16).
                    ["actual_amount"] = r.IsDBNull(3) ? JValue.CreateNull() : (JToken)r.GetInt64(3),
                    ["difference"] = r.IsDBNull(4) ? JValue.CreateNull() : (JToken)r.GetInt64(4),
                    ["close_mode"] = Db.Str(r.GetValue(6)) ?? "counted_local",
                    ["closed_by_uid"] = closedBy,
                    ["closed_at"] = closedAt
                };
                // Только если заданы: содержимое прежних событий не меняется.
                if (!r.IsDBNull(8)) payload["reason"] = r.GetString(8);
                if (!r.IsDBNull(9)) payload["command_uid"] = r.GetString(9);
                OutboxWriter.Enqueue(c, SyncEventTypes.ShiftClosed, shiftUid, closedBy, Db.ParseIso(closedAt), payload);
            }
        }

        public static void CloseRequested(SQLiteConnection c, long requestId)
        {
            using (var cmd = Sql.Cmd(c, "SELECT q.uid, s.uid, q.requested_at, q.requested_via, q.command_uid FROM shift_close_requests q JOIN kassa_shifts s ON s.id = q.shift_id WHERE q.id=@id", "@id", requestId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("Запрос закрытия не найден для события.");
                var uid = r.GetString(0); var at = r.GetString(2);
                OutboxWriter.Enqueue(c, SyncEventTypes.ShiftCloseRequested, uid, null, Db.ParseIso(at), new JObject
                {
                    ["request_uid"] = uid, ["shift_uid"] = r.GetString(1), ["requested_at"] = at, ["requested_via"] = r.GetString(3),
                    ["command_uid"] = r.IsDBNull(4) ? JValue.CreateNull() : (JToken)r.GetString(4)
                });
            }
        }

        public static void CloseRequestCancelled(SQLiteConnection c, long requestId, string commandUid)
        {
            using (var cmd = Sql.Cmd(c, "SELECT q.uid, s.uid, q.cancelled_at FROM shift_close_requests q JOIN kassa_shifts s ON s.id = q.shift_id WHERE q.id=@id AND q.cancelled_at IS NOT NULL", "@id", requestId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("Отменённый запрос закрытия не найден для события.");
                var uid = r.GetString(0); var at = r.GetString(2);
                OutboxWriter.Enqueue(c, SyncEventTypes.ShiftCloseRequestCancelled, uid, null, Db.ParseIso(at), new JObject
                {
                    ["request_uid"] = uid, ["shift_uid"] = r.GetString(1), ["cancelled_at"] = at,
                    ["command_uid"] = commandUid == null ? JValue.CreateNull() : (JToken)commandUid
                });
            }
        }

        public static void CountRecorded(SQLiteConnection c, long countId)
        {
            using (var cmd = Sql.Cmd(c, @"SELECT n.uid, s.uid, n.actual_amount_minor, n.difference_minor, u.uid, n.counted_at
                                         FROM shift_counts n JOIN kassa_shifts s ON s.id = n.shift_id JOIN users u ON u.id = n.counted_by_user_id WHERE n.id=@id", "@id", countId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("Пересчёт не найден для события.");
                var uid = r.GetString(0); var by = r.GetString(4); var at = r.GetString(5);
                OutboxWriter.Enqueue(c, SyncEventTypes.ShiftCountRecorded, uid, by, Db.ParseIso(at), new JObject
                {
                    ["count_uid"] = uid, ["shift_uid"] = r.GetString(1), ["actual_amount"] = r.GetInt64(2), ["difference"] = r.GetInt64(3),
                    ["counted_by_uid"] = by, ["counted_at"] = at
                });
            }
        }

        public static void CashMovement(SQLiteConnection c, long movementId)
        {
            using (var cmd = Sql.Cmd(c, @"SELECT m.uid, s.uid, u.uid, m.type, m.amount_minor, m.reason, m.created_at
                                         FROM kassa_movements m JOIN kassa_shifts s ON s.id = m.shift_id JOIN users u ON u.id = m.user_id WHERE m.id=@id", "@id", movementId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("Движение денег не найдено для события.");
                var uid = r.GetString(0); var userUid = r.GetString(2);
                OutboxWriter.Enqueue(c, SyncEventTypes.CashMovementRecorded, uid, userUid, Db.ParseIso(r.GetString(6)), new JObject
                {
                    ["movement_uid"] = uid,
                    ["shift_uid"] = r.GetString(1),
                    ["user_uid"] = userUid,
                    ["direction"] = r.GetString(3) == "kassa_in" ? "in" : "out",
                    ["amount"] = r.GetInt64(4),
                    ["reason"] = r.GetString(5)
                });
            }
        }

        public static void Sale(SQLiteConnection c, long saleId, bool historical = false, bool snapshotOnly = false)
        {
            JObject payload; string saleUid, cashierUid, completedAt;
            using (var cmd = Sql.Cmd(c, @"SELECT s.uid, s.sale_number, sh.uid, u.uid, s.subtotal_minor, s.discount_percent_bp, s.discount_minor, s.total_minor, s.payment_method, s.completed_at
                                         FROM sales s JOIN kassa_shifts sh ON sh.id = s.shift_id JOIN users u ON u.id = s.cashier_id WHERE s.id=@id", "@id", saleId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("Продажа не найдена для события.");
                saleUid = r.GetString(0); cashierUid = r.GetString(3); completedAt = r.GetString(9);
                payload = new JObject
                {
                    ["sale_uid"] = saleUid,
                    ["sale_number"] = r.GetString(1),
                    ["shift_uid"] = r.GetString(2),
                    ["cashier_uid"] = cashierUid,
                    ["subtotal"] = r.GetInt64(4),
                    ["discount_bp"] = r.GetInt64(5),
                    ["discount"] = r.GetInt64(6),
                    ["total"] = r.GetInt64(7),
                    ["payment_method"] = r.GetString(8),
                    ["completed_at"] = completedAt
                };
            }
            var items = new JArray();
            using (var cmd = Sql.Cmd(c, @"SELECT si.uid, ci.uid, si.item_name_snapshot, si.item_type_snapshot, si.sku_snapshot, si.quantity,
                    si.unit_price_minor, si.unit_cost_minor, si.line_total_minor, si.instance_uid, si.inventory_code, si.serial_number,
                    si.assignment_uid, si.assignment_generation, si.capability_proof
                    FROM sale_items si JOIN catalog_items ci ON ci.id = si.catalog_item_id WHERE si.sale_id=@id ORDER BY si.id", "@id", saleId))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    var line = new JObject
                    {
                        ["item_uid"] = r.GetString(0),
                        ["catalog_item_uid"] = r.GetString(1),
                        ["name"] = r.GetString(2),
                        ["type"] = r.GetString(3),
                        ["sku"] = r.IsDBNull(4) ? JValue.CreateNull() : (JToken)r.GetString(4),
                        ["quantity"] = r.GetInt64(5),
                        ["unit_price"] = r.GetInt64(6),
                        ["unit_cost"] = r.IsDBNull(7) || !r.IsDBNull(9) ? JValue.CreateNull() : (JToken)r.GetInt64(7),
                        ["line_total"] = r.GetInt64(8)
                    };
                    if (!r.IsDBNull(9))
                    {
                        line["instance_uid"] = r.GetString(9);
                        line["inventory_code"] = r.GetString(10);
                        line["serial_number"] = r.IsDBNull(11) ? JValue.CreateNull() : (JToken)r.GetString(11);
                        line["assignment_uid"] = r.GetString(12);
                        line["assignment_generation"] = r.GetInt32(13);
                        line["capability_proof"] = r.GetString(14);
                    }
                    items.Add(line);
                }
            payload["items"] = items;
            ReceiptWriter.Sale(c, saleId, payload, historical);
            if (snapshotOnly) return;
            OutboxWriter.Enqueue(c, SyncEventTypes.SaleCompleted, saleUid, cashierUid, Db.ParseIso(completedAt), payload);
        }

        public static void Refund(SQLiteConnection c, long refundId, bool historical = false)
        {
            JObject payload; string refundUid, userUid, createdAt;
            using (var cmd = Sql.Cmd(c, @"SELECT rf.uid, s.uid, u.uid, sh.uid, rf.reason, rf.amount_minor, rf.payment_method, rf.created_at
                                         FROM refunds rf JOIN sales s ON s.id = rf.original_sale_id JOIN users u ON u.id = rf.user_id
                                         LEFT JOIN kassa_shifts sh ON sh.id = rf.shift_id WHERE rf.id=@id", "@id", refundId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("Возврат не найден для события.");
                refundUid = r.GetString(0); userUid = r.GetString(2); createdAt = r.GetString(7);
                payload = new JObject
                {
                    ["refund_uid"] = refundUid,
                    ["original_sale_uid"] = r.GetString(1),
                    ["user_uid"] = userUid,
                    ["shift_uid"] = r.IsDBNull(3) ? JValue.CreateNull() : (JToken)r.GetString(3),
                    ["reason"] = r.GetString(4),
                    ["amount"] = r.GetInt64(5),
                    ["payment_method"] = r.GetString(6)
                };
            }
            var items = new JArray();
            using (var cmd = Sql.Cmd(c, "SELECT ri.uid, si.uid, ri.quantity, ri.amount_minor, ri.restock FROM refund_items ri JOIN sale_items si ON si.id = ri.sale_item_id WHERE ri.refund_id=@id ORDER BY ri.id", "@id", refundId))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    items.Add(new JObject { ["item_uid"] = r.GetString(0), ["sale_item_uid"] = r.GetString(1), ["quantity"] = r.GetInt64(2), ["amount"] = r.GetInt64(3), ["restock"] = r.GetInt64(4) == 1 });
            payload["items"] = items;
            ReceiptWriter.Refund(c, refundId, payload, createdAt, historical);
            OutboxWriter.Enqueue(c, SyncEventTypes.RefundCreated, refundUid, userUid, Db.ParseIso(createdAt), payload);
        }

        public static void PhysicalReturn(SQLiteConnection c, long physicalReturnId)
        {
            using (var cmd = Sql.Cmd(c, @"SELECT pr.uid,pr.user_id,pr.reason,pr.received_at,rf.uid,s.uid,si.uid,si.instance_uid,ri.uid
                                         FROM physical_returns pr JOIN refund_items ri ON ri.id=pr.refund_item_id
                                         JOIN refunds rf ON rf.id=ri.refund_id JOIN sales s ON s.id=rf.original_sale_id
                                         JOIN sale_items si ON si.id=ri.sale_item_id
                                         WHERE pr.id=@id", "@id", physicalReturnId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("Физический возврат не найден для события.");
                var physicalUid = r.GetString(0);
                var payload = new JObject
                {
                    ["return_uid"] = physicalUid, ["refund_uid"] = r.GetString(4), ["original_sale_uid"] = r.GetString(5),
                    ["user_uid"] = OutboxWriter.Uid(c, "users", r.GetInt64(1)),
                    ["sale_item_uid"] = r.GetString(6), ["instance_uid"] = r.IsDBNull(7) ? JValue.CreateNull() : (JToken)r.GetString(7),
                    ["refund_item_uid"] = r.GetString(8), ["reason"] = r.GetString(2), ["received_at"] = r.GetString(3)
                };
                OutboxWriter.Enqueue(c, SyncEventTypes.PhysicalReturnReceived, physicalUid, OutboxWriter.Uid(c, "users", r.GetInt64(1)), Db.ParseIso(r.GetString(3)), payload);
            }
        }
    }
}
