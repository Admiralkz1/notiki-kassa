using System.Collections.Generic;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Core.Services
{
    /// <summary>История продаж. Кассир видит только свои продажи, владелец — все.</summary>
    public class SaleQueryService
    {
        private readonly ISaleQueryRepository _repo;
        public SaleQueryService(ISaleQueryRepository repo) { _repo = repo; }

        public IList<SaleSummary> Search(User actor, SaleFilter filter)
        {
            Permissions.Require(actor, Permission.ViewOwnSales);
            var f = (filter ?? new SaleFilter()).Clone();
            if (!Permissions.Has(actor, Permission.ViewAllSales)) f.CashierId = actor.Id; // принудительно, что бы ни пришло из UI
            return _repo.Search(f);
        }

        public SaleDetails GetDetails(User actor, long saleId)
        {
            Permissions.Require(actor, Permission.ViewOwnSales);
            var d = _repo.GetDetails(saleId);
            if (d == null || (!Permissions.Has(actor, Permission.ViewAllSales) && d.Sale.CashierId != actor.Id))
                throw new ValidationException("Продажа не найдена.");
            return d;
        }
    }
}
