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

        /// <summary>
        /// Проверка повторного ввода пароля. На кассе, отозванной в CRM, закрыть смену и изъять наличные может только
        /// владелец после повторного ввода пароля (Р18); сама проверка режима — в транзакции репозитория.
        /// </summary>
        public AuthService Reauth { get; set; }

        private bool Reauthenticate(User actor, string password)
        {
            if (password == null) return false;
            if (Reauth == null) throw new System.InvalidOperationException("Повторная проверка пароля не настроена.");
            Reauth.Reauthenticate(actor, password, "revoked_terminal");
            return true;
        }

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
            // Одна касса (денежный ящик) — одна открытая смена (решение Р5). Владелец, чтобы продавать сам,
            // сначала закрывает смену кассира и открывает свою (Р20).
            if (_shifts.ListOpen().Count > 0) throw new ValidationException("На кассе уже открыта смена другого сотрудника. Сначала её нужно закрыть.");
            var now = _clock.UtcNow;
            var s = new Shift { CashierId = actor.Id, OpeningAmount = openingCash, OpenedAt = now, Status = ShiftStatus.Open };
            // Репозиторий повторно проверяет отсутствие открытой смены внутри транзакции и пишет аудит в ней же.
            s.Id = _shifts.Insert(s, new AuditRecord { UserId = actor.Id, Action = "shift_opened", EntityType = "shift", CreatedAt = now });
            return s;
        }

        /// <summary>Ожидаемые наличные = начальная + наличные продажи + внесения − изъятия − возвраты наличными.</summary>
        public Money Expected(Shift s) =>
            s.OpeningAmount + _shifts.CashSalesTotal(s.Id)
            + _shifts.MovementsTotal(s.Id, CashMovementType.CashIn)
            - _shifts.MovementsTotal(s.Id, CashMovementType.CashOut)
            - _shifts.CashRefundsTotal(s.Id);

        /// <summary>
        /// Показывать ли ожидаемую сумму этому пользователю до закрытия смены. Кассир пересчитывает наличные «вслепую»
        /// (решение владельца), иначе можно просто переписать ожидаемую сумму и скрыть недостачу. Владелец видит.
        /// </summary>
        public static bool CanSeeExpectedBeforeClose(User actor) => Permissions.Has(actor, Permission.ViewAllSales);

        public CashMovement CashIn(User actor, Money amount, string reason) => Move(actor, CashMovementType.CashIn, amount, reason, null);
        /// <param name="reauthPassword">Пароль для повторной проверки (нужен владельцу на отозванной кассе); null — без проверки.</param>
        public CashMovement CashOut(User actor, Money amount, string reason, string reauthPassword = null) => Move(actor, CashMovementType.CashOut, amount, reason, reauthPassword);

        private CashMovement Move(User actor, CashMovementType type, Money amount, string reason, string reauthPassword)
        {
            Permissions.Require(actor, Permission.CreateSale);
            reason = (reason ?? "").Trim();
            if (amount.Minor <= 0) throw new ValidationException("Сумма должна быть больше нуля.");
            if (reason.Length == 0) throw new ValidationException("Укажите основание.");
            var shift = CurrentForCashOperations(actor) ?? throw new ValidationException("Откройте смену.");
            if (type == CashMovementType.CashOut && Expected(shift).Minor < amount.Minor)
                throw new ValidationException("В кассе недостаточно наличных для изъятия этой суммы.");
            var now = _clock.UtcNow;
            var m = new CashMovement { ShiftId = shift.Id, UserId = actor.Id, Type = type, Amount = amount, Reason = reason, CreatedAt = now };
            // Остаток для изъятия и открытость смены repository перепроверяет внутри транзакции; аудит — в той же транзакции.
            var reauth = Reauthenticate(actor, reauthPassword);
            m.Id = _shifts.AddMovement(m, new AuditRecord
            {
                Reauthenticated = reauth,
                UserId = actor.Id, Action = type == CashMovementType.CashIn ? "cash_in" : "cash_out", EntityType = "shift", EntityId = shift.Id, CreatedAt = now
            });
            return m;
        }

        /// <summary>
        /// Смена, в которую пишутся наличные операции этого пользователя (внесение, изъятие, возврат):
        /// его собственная открытая смена, а для владельца без своей смены — текущая смена кассы (Р20:
        /// владелец делает возвраты и движения наличных в смене кассира, исполнителем записывается он сам).
        /// null — открытой смены нет. Если от прежней версии осталось несколько открытых смен, владелец без своей
        /// смены получает понятный отказ: выбрать смену за него нельзя.
        /// </summary>
        public Shift CurrentForCashOperations(User actor)
        {
            Permissions.Require(actor, Permission.CreateSale);
            var own = _shifts.GetOpenForUser(actor.Id);
            if (own != null || !Permissions.Has(actor, Permission.ManageShifts)) return own;
            var open = _shifts.ListOpen();
            if (open.Count > 1)
                throw new ValidationException("На кассе открыто несколько смен (осталось от прежней версии программы). Закройте лишние смены в разделе «Смена».");
            return open.Count == 1 ? open[0] : null;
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

        /// <summary>Закрытие своей смены с фактической суммой наличных.</summary>
        public Shift Close(User actor, Money actualCash, string reauthPassword = null)
        {
            Permissions.Require(actor, Permission.CreateSale);
            var s = _shifts.GetOpenForUser(actor.Id) ?? throw new ValidationException("Нет открытой смены.");
            return CloseInternal(actor, s, actualCash, "shift_closed", reauthPassword);
        }

        /// <summary>
        /// Владелец закрывает смену другого сотрудника (например, отключённого или ушедшего) по фактическому пересчёту.
        /// Смена остаётся сменой этого сотрудника; в аудите исполнителем записывается владелец.
        /// </summary>
        public Shift CloseShiftOf(User owner, long shiftId, Money actualCash, string reauthPassword = null)
        {
            Permissions.Require(owner, Permission.ManageShifts);
            var s = _shifts.GetById(shiftId) ?? throw new ValidationException("Смена не найдена.");
            if (s.Status != ShiftStatus.Open) throw new ValidationException("Смена уже закрыта.");
            return CloseInternal(owner, s, actualCash, s.CashierId == owner.Id ? "shift_closed" : "shift_closed_by_owner", reauthPassword);
        }

        private Shift CloseInternal(User actor, Shift s, Money actualCash, string action, string reauthPassword)
        {
            if (actualCash.Minor < 0) throw new ValidationException("Фактическая сумма не может быть отрицательной.");
            var expected = Expected(s);
            var now = _clock.UtcNow;
            s.ExpectedClosingAmount = expected; s.ActualClosingAmount = actualCash; s.Difference = actualCash - expected;
            s.ClosedAt = now; s.Status = ShiftStatus.Closed;
            // Репозиторий заново считает ожидаемую сумму внутри транзакции и откажет, если она изменилась.
            var reauth = Reauthenticate(actor, reauthPassword);
            _shifts.Close(s, new AuditRecord { UserId = actor.Id, Action = action, EntityType = "shift", EntityId = s.Id, CreatedAt = now, Reauthenticated = reauth });
            return s;
        }
    }
}
