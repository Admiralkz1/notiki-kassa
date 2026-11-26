using System;
using Notikikassa.Core.Domain;

namespace Notikikassa.Core.Security
{
    public enum Permission
    {
        ViewCatalog,
        ManageCatalog,
        ViewPurchasePrice,
        ManageUsers,
        CreateSale,
        ViewOwnSales,
        ViewAllSales,
        ViewAnalytics,
        Refund,
        ManageBackups,
        /// <summary>Закрыть смену другого сотрудника (владелец).</summary>
        ManageShifts,
        /// <summary>Подключение кассы к CRM (регистрация по коду) — владелец.</summary>
        ManageCrmConnection
    }

    public static class Permissions
    {
        public static bool Has(Role role, Permission p)
        {
            if (role == Role.Owner) return true;
            switch (p)
            {
                case Permission.ViewCatalog:
                case Permission.CreateSale:
                case Permission.ViewOwnSales:
                    return true;
                default:
                    return false;
            }
        }

        public static bool Has(User user, Permission p) => user != null && user.IsActive && Has(user.Role, p);

        public static void Require(User user, Permission p)
        {
            if (!Has(user, p)) throw new AccessDeniedException(p);
        }
    }

    public class AccessDeniedException : Exception
    {
        public AccessDeniedException(Permission p) : base("Недостаточно прав для этого действия.") { Permission = p; }
        public Permission Permission { get; }
    }
}
