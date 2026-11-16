using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Core.Services
{
    public class ShiftService
    {
        private readonly IShiftRepository _shifts;
        private readonly IAuditLog _audit;
        private readonly IClock _clock;

        public ShiftService(IShiftRepository shifts, IAuditLog audit, IClock clock) { _shifts = shifts; _audit = audit; _clock = clock; }

        public Shift GetOpen(User actor)
        {
            Permissions.Require(actor, Permission.CreateSale);
            return _shifts.GetOpenForUser(actor.Id);
        }

        public Shift Open(User actor, Money openingCash)
        {
            Permissions.Require(actor, Permission.CreateSale);
            if (openingCash.Minor < 0) throw new ValidationException("Начальная сумма не может быть отрицательной.");
            if (_shifts.GetOpenForUser(actor.Id) != null) throw new ValidationException("Смена уже открыта.");
            var s = new Shift { CashierId = actor.Id, OpeningAmount = openingCash, OpenedAt = _clock.UtcNow, Status = ShiftStatus.Open };
            s.Id = _shifts.Insert(s);
            _audit.Write(actor.Id, "shift_opened", "shift", s.Id);
            return s;
        }

        /// <summary>Ожидаемые наличные = начальная сумма + наличные продажи (возвраты и движения — NC-04).</summary>
        public Money Expected(Shift s) => s.OpeningAmount + _shifts.CashSalesTotal(s.Id);

        public Shift Close(User actor, Money actualCash)
        {
            Permissions.Require(actor, Permission.CreateSale);
            if (actualCash.Minor < 0) throw new ValidationException("Фактическая сумма не может быть отрицательной.");
            var s = _shifts.GetOpenForUser(actor.Id) ?? throw new ValidationException("Нет открытой смены.");
            var expected = Expected(s);
            s.ExpectedClosingAmount = expected; s.ActualClosingAmount = actualCash; s.Difference = actualCash - expected;
            s.ClosedAt = _clock.UtcNow; s.Status = ShiftStatus.Closed;
            _shifts.Close(s);
            _audit.Write(actor.Id, "shift_closed", "shift", s.Id);
            return s;
        }
    }
}
