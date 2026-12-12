using System;
using System.Data.SQLite;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notikikassa.Core.Domain;

namespace Notikikassa.Data
{
    // Called on the repository connection, before the financial transaction commits.
    // Never serialize the event: it also contains costs and terminal proofs.
    internal static class ReceiptWriter
    {
        private static JObject Header(SQLiteConnection c, ReceiptIdentity id, JObject payload, string actor, string time, bool historical)
        {
            var doc = new JObject
            {
                ["version"] = 1, ["template_version"] = 1, ["currency"] = "KZT",
                ["receipt_uid"] = id.Uid, ["number"] = id.Number,
                ["occurred_at"] = time, ["created_at"] = Db.Iso(DateTime.UtcNow),
                ["operator_uid"] = actor, ["shift_uid"] = payload["shift_uid"],
                ["payment_method"] = payload["payment_method"], ["historical"] = historical
            };
            if (!historical)
            {
                foreach (var key in new[] { "branch_name", "terminal_code" })
                {
                    var value = Sql.Text(c, "SELECT value FROM app_meta WHERE key=@key", "@key", key);
                    if (!string.IsNullOrWhiteSpace(value)) doc[key] = value;
                }
                doc["operator_name"] = Sql.Text(c, "SELECT name FROM users WHERE uid=@uid", "@uid", actor);
            }
            return doc;
        }

        internal static void Sale(SQLiteConnection c, long saleId, JObject payload, bool historical)
        {
            var id = ReceiptIdentity.Sale((string)payload["sale_uid"]);
            if (historical && Sql.Scalar(c, "SELECT COUNT(*) FROM receipt_documents WHERE receipt_uid=@u", "@u", id.Uid) != 0) return;
            var doc = Header(c, id, payload, (string)payload["cashier_uid"], (string)payload["completed_at"], historical);
            foreach (var key in new[] { "sale_uid", "sale_number", "subtotal", "discount", "total" }) doc[key] = payload[key];
            doc["paid"] = payload["total"];
            doc["payments"] = new JArray(new JObject { ["method"] = payload["payment_method"], ["amount"] = payload["total"] });
            var items = new JArray();
            foreach (JObject row in payload["items"])
            {
                var line = new JObject();
                foreach (var key in new[] { "item_uid", "catalog_item_uid", "name", "type", "sku", "quantity", "unit_price", "line_total", "instance_uid", "inventory_code", "serial_number" })
                    if (row[key] != null) line[key] = row[key];
                line["discount"] = checked((long)row["quantity"] * (long)row["unit_price"] - (long)row["line_total"]);
                if (!historical)
                {
                    using (var cmd = Sql.Cmd(c, @"SELECT ci.barcode, cat.name FROM catalog_items ci
                        JOIN categories cat ON cat.id=ci.category_id WHERE ci.uid=@u", "@u", (string)row["catalog_item_uid"]))
                    using (var r = cmd.ExecuteReader())
                        if (r.Read())
                        {
                            if (!r.IsDBNull(0)) line["barcode"] = r.GetString(0);
                            line["category"] = r.GetString(1);
                        }
                }
                items.Add(line);
            }
            doc["items"] = items;
            Save(c, doc, saleId, null, null);
        }

        internal static void Refund(SQLiteConnection c, long refundId, JObject payload, string time, bool historical)
        {
            var id = ReceiptIdentity.Refund((string)payload["refund_uid"]);
            if (historical && Sql.Scalar(c, "SELECT COUNT(*) FROM receipt_documents WHERE receipt_uid=@u", "@u", id.Uid) != 0) return;
            var saleId = Sql.Scalar(c, "SELECT original_sale_id FROM refunds WHERE id=@id", "@id", refundId);
            var original = ReceiptIdentity.Sale((string)payload["original_sale_uid"]);
            var json = Sql.Text(c, "SELECT snapshot_json FROM receipt_documents WHERE receipt_uid=@u", "@u", original.Uid);
            if (json.Length == 0)
            {
                // A pre-upgrade sale may have no receipt. Never enqueue a second sale.
                SyncEventBuilder.Sale(c, saleId, historical: true, snapshotOnly: true);
                json = Sql.Text(c, "SELECT snapshot_json FROM receipt_documents WHERE receipt_uid=@u", "@u", original.Uid);
            }
            var sale = JObject.Parse(json);
            var source = sale["items"].ToDictionary(x => (string)x["item_uid"]);
            var doc = Header(c, id, payload, (string)payload["user_uid"], time, historical);
            doc["original_receipt_uid"] = original.Uid;
            doc["original_number"] = original.Number;
            doc["sale_uid"] = sale["sale_uid"];
            doc["sale_number"] = sale["sale_number"];
            doc["refund_uid"] = payload["refund_uid"];
            doc["total"] = payload["amount"];
            var items = new JArray();
            foreach (JObject row in payload["items"])
            {
                var sold = source[(string)row["sale_item_uid"]];
                var line = new JObject();
                foreach (var key in new[] { "name", "sku", "type", "catalog_item_uid", "instance_uid", "inventory_code", "serial_number", "barcode", "category" })
                    if (sold[key] != null) line[key] = sold[key];
                line["item_uid"] = row["item_uid"];
                line["sale_item_uid"] = row["sale_item_uid"];
                line["quantity"] = row["quantity"];
                line["line_total"] = row["amount"];
                items.Add(line);
            }
            doc["items"] = items;
            Save(c, doc, saleId, refundId, original.Uid);
        }

        private static void Save(SQLiteConnection c, JObject doc, long saleId, long? refundId, string original)
        {
            using (var cmd = Sql.Cmd(c, @"INSERT INTO receipt_documents
                (receipt_uid,number,sale_id,refund_id,original_receipt_uid,occurred_at,created_at,snapshot_json)
                VALUES(@uid,@n,@sale,@refund,@original,@time,@created,@json)",
                "@uid", (string)doc["receipt_uid"], "@n", (string)doc["number"], "@sale", saleId, "@refund", refundId,
                "@original", original, "@time", (string)doc["occurred_at"], "@created", (string)doc["created_at"],
                "@json", doc.ToString(Formatting.None))) cmd.ExecuteNonQuery();
        }
    }
}
