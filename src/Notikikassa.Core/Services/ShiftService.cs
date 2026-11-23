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

        /// <summary>Ожидаемые наличные = начальная + наличные продажи + внесения − изъятия − возвраты наличными.</summary>
        public Money Expected(Shift s) =>
            s.OpeningAmount + _shifts.CashSalesTotal(s.Id)
            + _shifts.MovementsTotal(s.Id, CashMovementType.CashIn)
            - _shifts.MovementsTotal(s.Id, CashMovementType.CashOut)
            - _shifts.CashRefundsTotal(s.Id);

        public CashMovement CashIn(User actor, Money amount, string reason) => Move(actor, CashMovementType.CashIn, amount, reason);
        public CashMovement CashOut(User actor, Money amount, string reason) => Move(actor, CashMovementType.CashOut, amount, reason);

        private CashMovement Move(User actor, CashMovementType type, Money amount, string reason)
        {
            Permissions.Require(actor, Permission.CreateSale);
            reason = (reason ?? "").Trim();
            if (amount.Minor <= 0) throw new ValidationException("Сумма должна быть больше нуля.");
            if (reason.Length == 0) throw new ValidationException("Укажите основание.");
            var shift = _shifts.GetOpenForUser(actor.Id) ?? throw new ValidationException("Откройте смену.");
            if (type == CashMovementType.CashOut && Expected(shift).Minor < amount.Minor)
                throw new ValidationException("В кассе недостаточно наличных для изъятия этой суммы.");
            var m = new CashMovement { ShiftId = shift.Id, UserId = actor.Id, Type = type, Amount = amount, Reason = reason, CreatedAt = _clock.UtcNow };
            m.Id = _shifts.AddMovement(m);
            _audit.Write(actor.Id, type == CashMovementType.CashIn ? "cash_in" : "cash_out", "shift", shift.Id);
            return m;
        }

        public System.Collections.Generic.IList<CashMovement> Movements(User actor, long shiftId)
        {
            Permissions.Require(actor, Permission.CreateSale);
            // Кассир видит движения только своей открытой смены; владелец — любой.
            if (!Permissions.Has(actor, Permission.ViewAllSales) && _shifts.GetOpenForUser(actor.Id)?.Id != shiftId)
                throw new AccessDeniedException(Permission.ViewAllSales);
            return _shifts.Movements(shiftId);
        }

        /// <summary>Смены всех кассиров — только владелец.</summary>
        public System.Collections.Generic.IList<Shift> ListAll(User actor)
        {
            Permissions.Require(actor, Permission.ViewAllSales);
            return _shifts.ListAll();
        }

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
