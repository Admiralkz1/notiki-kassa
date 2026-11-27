using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;

namespace Notikikassa.Core.Sync
{
    /// <summary>
    /// Выполнение команд владельца из CRM (план 7.1–7.4). Касса выполняет команду только через ShiftService с его проверками;
    /// прямого SQL нет. Срок команды проверяется по часам сервера (смещение из каждого ответа CRM): истёкшая не выполняется.
    /// Повторно полученная команда не выполняется второй раз — CRM получает сохранённый результат. Запрос закрытия и закрытие
    /// без пересчёта ждут, пока кассир завершит или очистит текущий чек (команда остаётся «выполняется»).
    /// </summary>
    public class RemoteCommandProcessor
    {
        private readonly ISyncTransport _transport; private readonly IRemoteCommandStore _store; private readonly ShiftService _shifts;
        private readonly IUserRepository _users; private readonly IClock _clock; private readonly ISyncStateStore _state; private readonly IOutboxStore _outbox;
        private readonly Func<bool> _cartHasItems; private readonly string _appVersion;

        public RemoteCommandProcessor(ISyncTransport transport, IRemoteCommandStore store, ShiftService shifts, IUserRepository users, IClock clock,
            ISyncStateStore state, IOutboxStore outbox, Func<bool> cartHasItems, string appVersion)
        {
            _transport = transport; _store = store; _shifts = shifts; _users = users; _clock = clock; _state = state; _outbox = outbox;
            _cartHasItems = cartHasItems ?? (() => false); _appVersion = appVersion;
        }

        /// <summary>Есть команда, ждущая завершения текущего чека: кассиру показывается баннер.</summary>
        public bool WaitingForCart => _store.AnyWaiting();

        /// <returns>Сколько команд доведено до конечного статуса в этом цикле.</returns>
        public int Run(SyncCredentials cred)
        {
            var page = _transport.GetCommands(cred);
            _state.ServerTimeOffsetMs = (long)(page.ServerTimeUtc - _clock.UtcNow).TotalMilliseconds;
            var done = 0;
            foreach (var c in page.Commands)
                if (Handle(cred, c)) done++;
            return done;
        }

        private DateTime ServerNow => _clock.UtcNow.AddMilliseconds(_state.ServerTimeOffsetMs);

        private bool Handle(SyncCredentials cred, RemoteCommand c)
        {
            var rec = _store.Get(c.Uid);
            if (rec != null && rec.IsFinal)
            {
                if (!rec.Reported) Report(cred, rec);
                return true;
            }
            if (rec == null)
            {
                if (c.ExpiresAtUtc <= ServerNow) return Finish(cred, new RemoteCommandRecord { Uid = c.Uid, Type = c.Type, Status = "expired", ResultCode = "expired" });
                try { _transport.ReportCommand(cred, c.Uid, "executing", null, null, null); }
                catch (SyncTransportException ex) when (ex.Code == "command_expired")
                {
                    _store.Save(new RemoteCommandRecord { Uid = c.Uid, Type = c.Type, Status = "expired", ResultCode = "expired", Reported = true });
                    return true;
                }
                rec = new RemoteCommandRecord { Uid = c.Uid, Type = c.Type, Status = "waiting" };
                _store.Save(rec);
            }
            else if (c.ExpiresAtUtc <= ServerNow)
            {
                // Срок вышел, пока ждали завершения чека: начатую команду CRM уже не просрочит сама — сообщаем отказ.
                return Finish(cred, new RemoteCommandRecord { Uid = c.Uid, Type = c.Type, Status = "failed", ResultCode = "expired_while_waiting" });
            }

            var by = new RemoteInitiator { CrmUserPublicId = c.InitiatorPublicId, Name = c.InitiatorName, CommandUid = c.Uid };
            try
            {
                string eventType = null, entityUid = null, result = null;
                switch (c.Type)
                {
                    case "shift.open":
                        {
                            var target = string.IsNullOrEmpty(c.TargetStaffUid) ? null : _users.GetByUid(c.TargetStaffUid);
                            var s = _shifts.OpenFor(by, target, new Money(c.OpeningAmount ?? -1));
                            eventType = "shift.opened"; entityUid = s.Uid; result = Obj("shift_uid", s.Uid);
                            break;
                        }
                    case "shift.request_close":
                        {
                            if (_cartHasItems()) return false; // ждём завершения текущего чека (7.4, п. 3)
                            var requestUid = _shifts.RequestClose(by, c.TargetShiftUid);
                            if (requestUid != null) { eventType = "shift.close_requested"; entityUid = requestUid; }
                            result = Obj("shift_uid", c.TargetShiftUid);
                            break;
                        }
                    case "shift.cancel_close_request":
                        _shifts.CancelCloseRequest(by, c.TargetShiftUid);
                        result = Obj("shift_uid", c.TargetShiftUid);
                        break;
                    case "shift.close":
                        {
                            var already = string.IsNullOrEmpty(c.TargetShiftUid) ? null : _shifts.ShiftByUid(c.TargetShiftUid);
                            if (already != null && already.Status == ShiftStatus.Closed && already.ClosedCommandUid == c.Uid)
                            {
                                eventType = "shift.closed"; entityUid = already.Uid; result = Obj("shift_uid", already.Uid);
                                break;
                            }
                            Shift s;
                            if (c.Mode == "owner_counted")
                            {
                                if (!c.ActualAmount.HasValue) throw new CommandRejectedException("invalid_amount", "Нет фактической суммы.");
                                s = _shifts.CloseOwnerCounted(by, c.TargetShiftUid, new Money(c.ActualAmount.Value), c.Reason);
                            }
                            else if (c.Mode == "forced_unverified")
                            {
                                if (_cartHasItems()) return false;
                                s = _shifts.ForceCloseUnverified(by, c.TargetShiftUid, c.Reason);
                            }
                            else throw new CommandRejectedException("invalid_mode", "Неизвестный режим закрытия.");
                            eventType = "shift.closed"; entityUid = s.Uid;
                            result = "{\"shift_uid\":" + J(s.Uid) + ",\"expected_amount\":" + N(s.ExpectedClosingAmount?.Minor) + ",\"actual_amount\":" + N(s.ActualClosingAmount?.Minor)
                                + ",\"difference\":" + N(s.Difference?.Minor) + "}";
                            break;
                        }
                    case "state.report":
                        result = StateReport();
                        break;
                    case "sync.report":
                        result = "{\"pending\":" + _outbox.PendingCount() + ",\"rejected\":" + _outbox.Rejected(1000).Count + ",\"local_max_seq\":" + _outbox.LocalMaxSeq()
                            + ",\"last_error\":" + J(_state.LastSyncError) + ",\"app_version\":" + J(_appVersion) + "}";
                        break;
                    default:
                        throw new CommandRejectedException("unsupported", "Касса не знает такой команды: " + c.Type);
                }
                return Finish(cred, new RemoteCommandRecord
                {
                    Uid = c.Uid, Type = c.Type, Status = "completed", ResultCode = "ok", ResultJson = result,
                    EventUid = eventType == null ? null : _store.EventUid(eventType, entityUid)
                });
            }
            catch (CommandRejectedException ex) { return Finish(cred, Rejected(c, ex.Code, ex.Message)); }
            catch (ValidationException ex) { return Finish(cred, Rejected(c, "kassa_refused", ex.Message)); }
            catch (Exception ex) when (!(ex is SyncTransportException))
            {
                return Finish(cred, new RemoteCommandRecord { Uid = c.Uid, Type = c.Type, Status = "failed", ResultCode = "error", ResultJson = Obj("message", ex.Message) });
            }
        }

        private static RemoteCommandRecord Rejected(RemoteCommand c, string code, string message) =>
            new RemoteCommandRecord { Uid = c.Uid, Type = c.Type, Status = "rejected", ResultCode = code, ResultJson = Obj("message", message) };

        private string StateReport()
        {
            var s = _shifts.GetOpenForTerminal();
            var sb = new StringBuilder("{");
            sb.Append("\"open_shift_uid\":").Append(J(s?.Uid));
            sb.Append(",\"cashier_uid\":").Append(J(s == null ? null : _users.GetById(s.CashierId)?.Uid));
            // Ожидаемый остаток — только владельцу в CRM (кассир его до закрытия не видит).
            sb.Append(",\"expected_amount\":").Append(N(s == null ? (long?)null : _shifts.Expected(s).Minor));
            sb.Append(",\"close_requested\":").Append(s != null && s.CloseRequested ? "true" : "false");
            sb.Append(",\"cart_active\":").Append(_cartHasItems() ? "true" : "false");
            sb.Append(",\"reconcile_required\":").Append(_state.ReconcileRequired ? "true" : "false");
            sb.Append(",\"terminal_blocked\":").Append(_state.TerminalBlocked ? "true" : "false");
            sb.Append(",\"app_version\":").Append(J(_appVersion)).Append('}');
            return sb.ToString();
        }

        private bool Finish(SyncCredentials cred, RemoteCommandRecord rec)
        {
            _store.Save(rec);
            Report(cred, rec);
            return true;
        }

        /// <summary>Отправка итога; при обрыве связи итог сохранён и уйдёт в следующем цикле.</summary>
        private void Report(SyncCredentials cred, RemoteCommandRecord rec)
        {
            try { _transport.ReportCommand(cred, rec.Uid, rec.Status, rec.ResultCode, rec.ResultJson, rec.EventUid); }
            catch (SyncTransportException ex) when (ex.Kind == SyncFailureKind.Refused) { /* CRM не приняла статус (например, уже конечный) — повторять бессмысленно */ }
            rec.Reported = true;
            _store.Save(rec);
        }

        private static string Obj(string key, string value) => "{\"" + key + "\":" + J(value) + "}";

        private static string N(long? v) => v.HasValue ? v.Value.ToString(CultureInfo.InvariantCulture) : "null";

        private static string J(string v)
        {
            if (v == null) return "null";
            var sb = new StringBuilder("\"");
            foreach (var ch in v)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture)); else sb.Append(ch);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }
}
