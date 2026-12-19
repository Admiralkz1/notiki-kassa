using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Notikikassa.Core.Domain
{
    /// <summary>Публичные данные эксклюзивного назначения. Capability существует только в DPAPI-хранилище.</summary>
    public class SerializedAssignment
    {
        public string AssignmentUid { get; set; }
        public int Generation { get; set; }
        public string InstanceUid { get; set; }
        public string InventoryCode { get; set; }
        public string SerialNumber { get; set; }
        public string CatalogItemUid { get; set; }
        public string Name { get; set; }
        public string Sku { get; set; }
        public long SalePrice { get; set; }
        public bool MatchesScan(string input)
        {
            var code = input?.Trim();
            return !string.IsNullOrEmpty(code)
                && (string.Equals(InventoryCode, code, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(SerialNumber, code, StringComparison.OrdinalIgnoreCase));
        }

        public string Capability { get; set; }
    }

    public static class SerializedSaleSignature
    {
        public static string Create(
            string capability,
            string terminalPublicId,
            string databaseId,
            string assignmentUid,
            int generation,
            string saleUid,
            string saleItemUid,
            string instanceUid,
            string catalogItemUid,
            string inventoryCode,
            string serialNumber,
            long unitPrice,
            long lineTotal)
        {
            if (string.IsNullOrWhiteSpace(capability)) throw new ArgumentException("Отсутствует capability назначения.");
            var canonical = string.Join("|", new[]
            {
                "sale-v3", terminalPublicId ?? "", databaseId ?? "", assignmentUid ?? "",
                generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
                saleUid ?? "", saleItemUid ?? "", instanceUid ?? "", catalogItemUid ?? "",
                inventoryCode ?? "", serialNumber ?? "",
                unitPrice.ToString(System.Globalization.CultureInfo.InvariantCulture), "",
                lineTotal.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(capability)))
            {
                var bytes = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical));
                var result = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) result.Append(b.ToString("x2"));
                return result.ToString();
            }
        }
    }
}
