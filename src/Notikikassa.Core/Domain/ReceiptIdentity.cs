using System;
using System.Text.RegularExpressions;

namespace Notikikassa.Core.Domain
{
    // Identity depends only on the operation, never the outbox event or the current terminal.
    public sealed class ReceiptIdentity
    {
        public string Uid { get; }
        public string Number { get; }

        public static ReceiptIdentity Sale(string saleUid) => new ReceiptIdentity("ks", saleUid);
        public static ReceiptIdentity Refund(string refundUid) => new ReceiptIdentity("kr", refundUid);

        private ReceiptIdentity(string prefix, string operationUid)
        {
            if (operationUid == null || !Regex.IsMatch(operationUid, @"\A[0-9a-f]{32}\z"))
                throw new ArgumentException("Некорректный UID операции.", nameof(operationUid));

            Uid = prefix + "-" + operationUid;
            Number = (prefix + "-" + operationUid.Substring(0, 8) + "-" + operationUid.Substring(8, 8)
                + "-" + operationUid.Substring(16, 8) + "-" + operationUid.Substring(24)).ToUpperInvariant();
        }
    }
}
