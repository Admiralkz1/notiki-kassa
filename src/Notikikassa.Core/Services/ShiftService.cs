using System.Linq;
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
        public System.Collections.Generic.IList<PaymentTotals> Payments(User actor, long shiftId)
        {
            Permissions.Require(actor, Permission.CreateSale);
            var all = CanSeeExpectedBeforeClose(actor);
            if (!all && _shifts.GetOpenForUser(actor.Id)?.Id != shiftId)
                throw new AccessDeniedException(Permission.ViewAllSales);
            var rows = _shifts.PaymentBreakdown(shiftId);
            return PaymentMethods.Selectable.Concat(rows.Select(r => r.Method)).Distinct()
                .Where(m => all || m != PaymentMethod.Cash)
                .Select(m => rows.FirstOrDefault(r => r.Method == m) ?? new PaymentTotals { Method = m }).ToList();
        }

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
            var reauth = Reauthenticate(actor, reauthPassword);
            s.CloseMode = "counted_local"; s.ClosedByUserId = actor.Id;
            return Finish(s, actualCash, new AuditRecord { UserId = actor.Id, Action = action, EntityType = "shift", EntityId = s.Id, Reauthenticated = reauth });
        }

        /// <summary>Пересчитывает ожидаемое и закрывает; actual = null — закрытие без пересчёта (Р16).</summary>
        private Shift Finish(Shift s, Money? actual, AuditRecord audit)
        {
            var expected = Expected(s);
            var now = _clock.UtcNow;
            s.ExpectedClosingAmount = expected; s.ActualClosingAmount = actual; s.Difference = actual.HasValue ? actual.Value - expected : (Money?)null;
            s.ClosedAt = now; s.Status = ShiftStatus.Closed;
            audit.CreatedAt = now;
            // Репозиторий заново считает ожидаемую сумму внутри транзакции и откажет, если она изменилась.
            _shifts.Close(s, audit);
            return s;
        }

        // ---------------- Команды владельца из CRM (план 7.2–7.5) ----------------
        // Исполнитель — владелец в CRM, локальным пользователем он не является: audit.user_id = NULL, он сам — в details.

        /// <summary>Текущая смена кассы (одна касса — одна смена, Р5); null — смены нет.</summary>
        public Shift GetOpenForTerminal()
        {
            var open = _shifts.ListOpen();
            return open.Count == 0 ? null : open[0];
        }

        private static string Details(RemoteInitiator by, string extraKey = null, string extraValue = null)
        {
            string J(string v) => v == null ? "null" : "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";
            return "{\"crm_user_public_id\":" + J(by?.CrmUserPublicId) + ",\"name\":" + J(by?.Name) + ",\"command_uid\":" + J(by?.CommandUid)
                + (extraKey == null ? "" : ",\"" + extraKey + "\":" + J(extraValue)) + "}";
        }

        private AuditRecord Remote(RemoteInitiator by, string action, long? entityId, string extraKey = null, string extraValue = null) =>
            new AuditRecord { UserId = null, Action = action, EntityType = "shift", EntityId = entityId, CreatedAt = _clock.UtcNow, Details = Details(by, extraKey, extraValue) };

        /// <summary>Смена по uid (для повторно полученной команды); null — нет.</summary>
        public Shift ShiftByUid(string shiftUid) => string.IsNullOrEmpty(shiftUid) ? null : _shifts.GetByUid(shiftUid);

        private Shift OpenByUid(string shiftUid)
        {
            var s = string.IsNullOrEmpty(shiftUid) ? null : _shifts.GetByUid(shiftUid);
            if (s == null || s.Status != ShiftStatus.Open) throw new CommandRejectedException("state_changed", "Смена не найдена или уже закрыта.");
            return s;
        }

        /// <summary>Удалённое открытие смены на сотрудника (7.3): продавать он сможет после входа со своим PIN.</summary>
        public Shift OpenFor(RemoteInitiator by, User target, Money openingCash)
        {
            if (target == null || !target.IsActive || !Permissions.Has(target, Permission.CreateSale))
                throw new CommandRejectedException("staff_unavailable", "Сотрудник не найден, отключён или не может продавать.");
            if (target.NeedsPin) throw new CommandRejectedException("staff_needs_pin", "Сотруднику не задан PIN на кассе.");
            if (openingCash.Minor < 0) throw new CommandRejectedException("invalid_amount", "Начальная сумма не может быть отрицательной.");
            var open = GetOpenForTerminal();
            if (open != null)
            {
                // Повтор той же команды — уже выполнена; иначе на кассе открыта другая смена.
                if (by?.CommandUid != null && open.OpenedCommandUid == by.CommandUid) return open;
                throw new CommandRejectedException("already_open", "На кассе уже открыта смена.");
            }
            var s = new Shift { CashierId = target.Id, OpeningAmount = openingCash, OpenedAt = _clock.UtcNow, Status = ShiftStatus.Open, OpenedVia = "remote", OpenedCommandUid = by?.CommandUid };
            s.Id = _shifts.Insert(s, Remote(by, "shift_opened_remote", null, "target_user_uid", target.Uid));
            return s;
        }

        /// <summary>Запрос закрытия по команде CRM (7.4): новые операции в смене запрещаются.</summary>
        /// <returns>uid нового запроса; null — запрос уже был (повтор безопасен).</returns>
        public string RequestClose(RemoteInitiator by, string shiftUid)
        {
            var s = OpenByUid(shiftUid);
            if (_shifts.HasActiveCloseRequest(s.Id)) return null;
            var uid = Identity.NewUid();
            _shifts.RequestClose(s.Id, uid, "remote", by?.CommandUid, Details(by), _clock.UtcNow, Remote(by, "shift_close_requested_remote", s.Id));
            return uid;
        }

        /// <summary>Владелец на кассе начинает закрытие смены кассира.</summary>
        public void RequestCloseLocal(User owner, long shiftId)
        {
            Permissions.Require(owner, Permission.ManageShifts);
            var s = _shifts.GetById(shiftId);
            if (s == null || s.Status != ShiftStatus.Open) throw new ValidationException("Смена не найдена или уже закрыта.");
            if (_shifts.HasActiveCloseRequest(s.Id)) return;
            _shifts.RequestClose(s.Id, Identity.NewUid(), "local", null, null, _clock.UtcNow,
                new AuditRecord { UserId = owner.Id, Action = "shift_close_requested", EntityType = "shift", EntityId = s.Id, CreatedAt = _clock.UtcNow });
        }

        public void CancelCloseRequest(RemoteInitiator by, string shiftUid)
        {
            var s = OpenByUid(shiftUid);
            if (!_shifts.CancelCloseRequest(s.Id, by?.CommandUid, _clock.UtcNow, Remote(by, "shift_close_request_cancelled_remote", s.Id)))
                throw new CommandRejectedException("not_requested", "Запроса закрытия нет.");
        }

        public void CancelCloseRequestLocal(User owner, long shiftId)
        {
            Permissions.Require(owner, Permission.ManageShifts);
            if (!_shifts.CancelCloseRequest(shiftId, null, _clock.UtcNow, new AuditRecord { UserId = owner.Id, Action = "shift_close_request_cancelled", EntityType = "shift", EntityId = shiftId, CreatedAt = _clock.UtcNow }))
                throw new ValidationException("Запроса закрытия нет.");
        }

        /// <summary>Закрытие суммой, пересчитанной владельцем (Р16, Р21: пароль и 2FA проверены в CRM). Только после запроса закрытия.</summary>
        public Shift CloseOwnerCounted(RemoteInitiator by, string shiftUid, Money actualCash, string reason)
        {
            var s = OpenByUid(shiftUid);
            if (actualCash.Minor < 0) throw new CommandRejectedException("invalid_amount", "Фактическая сумма не может быть отрицательной.");
            if (!_shifts.HasActiveCloseRequest(s.Id)) throw new CommandRejectedException("not_requested", "Сначала нужен запрос закрытия смены.");
            s.CloseMode = "owner_counted"; s.ClosedByUserId = null; s.CloseReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(); s.ClosedCommandUid = by?.CommandUid;
            return Finish(s, actualCash, Remote(by, "shift_closed_owner_counted", s.Id));
        }

        /// <summary>Закрытие без пересчёта (Р16): причина обязательна, фактическая сумма остаётся неизвестной.</summary>
        public Shift ForceCloseUnverified(RemoteInitiator by, string shiftUid, string reason)
        {
            reason = (reason ?? "").Trim();
            if (reason.Length == 0) throw new CommandRejectedException("reason_required", "Укажите причину закрытия без пересчёта.");
            var s = OpenByUid(shiftUid);
            if (!_shifts.HasActiveCloseRequest(s.Id))
                _shifts.RequestClose(s.Id, Identity.NewUid(), "remote", by?.CommandUid, Details(by), _clock.UtcNow, Remote(by, "shift_close_requested_remote", s.Id));
            s.CloseMode = "forced_unverified"; s.ClosedByUserId = null; s.CloseReason = reason; s.ClosedCommandUid = by?.CommandUid;
            return Finish(s, null, Remote(by, "shift_closed_forced_unverified", s.Id, "reason", reason));
        }

        /// <summary>Пересчёт наличных после закрытия без пересчёта (владелец кассы). Закрытие не меняется.</summary>
        public ShiftCount RecordCount(User actor, string shiftUid, Money actualCash)
        {
            Permissions.Require(actor, Permission.ManageShifts);
            if (actualCash.Minor < 0) throw new ValidationException("Фактическая сумма не может быть отрицательной.");
            var s = _shifts.GetByUid(shiftUid) ?? throw new ValidationException("Смена не найдена.");
            if (s.Status != ShiftStatus.Closed || s.CloseMode != "forced_unverified" || !s.ExpectedClosingAmount.HasValue)
                throw new ValidationException("Пересчёт вносится только для смены, закрытой без пересчёта.");
            var now = _clock.UtcNow;
            var count = new ShiftCount { Uid = Identity.NewUid(), ShiftId = s.Id, ActualAmount = actualCash, Difference = actualCash - s.ExpectedClosingAmount.Value, CountedByUserId = actor.Id, CountedAt = now };
            count.Id = _shifts.RecordCount(count, new AuditRecord { UserId = actor.Id, Action = "shift_count_recorded", EntityType = "shift", EntityId = s.Id, CreatedAt = now });
            return count;
        }
    }
}
