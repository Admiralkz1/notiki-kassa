using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;

namespace Notikikassa.Data
{
    public sealed partial class ReceiptPreview
    {
        private readonly Db _db;
        public ReceiptPreview(Db db) { _db = db; }

        public IList<string> ForSale(User actor, long saleId) => Documents(actor, saleId).ConvertAll(d => d.Text);

        public sealed class Document
        {
            public string Uid { get; internal set; }
            public bool CanIssue { get; internal set; }
            public string Status { get; internal set; }
            public string Text { get; internal set; }
        }

        public List<Document> Documents(User actor, long saleId)
        {
            Permissions.Require(actor, Permission.ViewOwnSales);
            var result = new List<Document>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"SELECT d.snapshot_json,r.state, EXISTS(SELECT 1 FROM receipt_epochs e
                WHERE e.receipt_uid=d.receipt_uid AND e.epoch=(SELECT value FROM app_meta WHERE key='receipt_epoch')
                AND (SELECT value FROM app_meta WHERE key='receipt_originals_suspended')='0'
                AND NOT EXISTS(SELECT 1 FROM receipt_original_claims x WHERE x.receipt_uid=d.receipt_uid)) FROM receipt_documents d LEFT JOIN receipt_sync r ON r.receipt_uid=d.receipt_uid
                JOIN sales s ON s.id=d.sale_id
                WHERE s.id=@id AND (s.cashier_id=@user OR @all=1) ORDER BY d.refund_id",
                "@id", saleId, "@user", actor.Id, "@all", Permissions.Has(actor, Permission.ViewAllSales) ? 1 : 0))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    using var json = new JsonTextReader(new System.IO.StringReader(reader.GetString(0))) { DateParseHandling = DateParseHandling.None };
                    var doc = JObject.Load(json);
                    var status = reader.IsDBNull(1) ? "Локальный чек" : reader.GetString(1) switch
                    {
                        "confirmed" => "Синхронизирован",
                        "review" => "Требуется сверка",
                        "rejected" => "CRM отклонила событие",
                        "acked" => "Ожидает подтверждения документа",
                        _ => "Чек сохранён локально"
                    };
                    result.Add(new Document { CanIssue = reader.GetInt32(2) == 1 && !(bool)doc["historical"], Status = status, Uid = (string)doc["receipt_uid"], Text = Render(doc) });
                }
            return result;
        }

        private static string Render(JObject doc, bool preview = true)
        {
            if ((int)doc["template_version"] != 1 || (int)doc["version"] != 1)
                throw new ValidationException("Обновите кассу для просмотра чека.");
            var text = new StringBuilder(preview ? "ПРОСМОТР · " : "");
            text.Append(doc["refund_uid"] == null ? "Продажа " : "Возврат ").AppendLine((string)doc["number"]);
            if (doc["original_number"] != null) text.Append("Исходный чек ").AppendLine((string)doc["original_number"]);
            text.Append("Продажа ").AppendLine((string)doc["sale_number"]);
            text.AppendLine(Db.ParseIso((string)doc["occurred_at"]).ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
            if ((bool)doc["historical"]) text.AppendLine("Восстановлено из истории");
            foreach (var field in new[] { "branch_name", "terminal_code", "operator_name" })
                if (!string.IsNullOrWhiteSpace((string)doc[field])) text.AppendLine((string)doc[field]);
            foreach (var item in doc["items"])
            {
                text.AppendLine().AppendLine((string)item["name"]);
                foreach (var field in new[] { "sku", "barcode", "category", "inventory_code", "serial_number" })
                    if (!string.IsNullOrWhiteSpace((string)item[field])) text.AppendLine((string)item[field]);
                text.Append((int)item["quantity"]).Append(" шт.");
                if (item["unit_price"] != null) text.Append(" × ").Append(new Money((long)item["unit_price"]));
                text.Append(" · ").AppendLine(new Money((long)item["line_total"]).ToString());
                if ((long?)item["discount"] > 0) text.Append("Скидка ").AppendLine(new Money((long)item["discount"]).ToString());
            }
            if ((long?)doc["discount"] > 0)
            {
                text.Append("До скидки ").AppendLine(new Money((long)doc["subtotal"]).ToString());
                text.Append("Скидка всего ").AppendLine(new Money((long)doc["discount"]).ToString());
            }
            text.AppendLine().Append("Итого ").Append(new Money((long)doc["total"])).Append(" · ").AppendLine((string)doc["payment_method"]);
            return text.Append("Внутренний документ Notiki. Не подтверждает фискализацию.").ToString();
        }
    }
}
