using System.Data.SQLite;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Services;

namespace Notikikassa.Data
{
    public enum KassaOperation { Sale, Refund, OpenShift, CloseShift, CashIn, CashOut }

    /// <summary>
    /// Режимы кассы (план интеграции 6.1, решения Р18, Р19). Проверяется внутри транзакции каждой финансовой операции.
    /// Отсутствие интернета — не режим и ничего не запрещает.
    /// • Подтверждённый отзыв кассы в CRM (terminal_blocked): запрещены продажи, возвраты, открытие смены и внесения;
    ///   закрыть смену и изъять наличные может только владелец после повторного ввода пароля.
    /// • Сверка после восстановления копии (reconcile_required): запрещены все денежные операции.
    /// </summary>
    internal static class KassaGuard
    {
        public static void Check(SQLiteConnection c, KassaOperation op, AuditRecord audit)
        {
            if (Sql.Text(c, "SELECT value FROM app_meta WHERE key='reconcile_required'") == "1")
                throw new ValidationException("Требуется сверка с CRM: база восстановлена из резервной копии. Денежные операции недоступны до сверки — подключите кассу к интернету.");
            if (Sql.Text(c, "SELECT value FROM app_meta WHERE key='terminal_blocked'") != "1") return;

            var ownerReauth = audit != null && audit.Reauthenticated && audit.UserId.HasValue
                && Sql.Text(c, "SELECT role FROM users WHERE id=@u AND is_active=1", "@u", audit.UserId.Value) == "owner";
            if ((op == KassaOperation.CloseShift || op == KassaOperation.CashOut) && ownerReauth) return;
            throw new ValidationException(op == KassaOperation.CloseShift || op == KassaOperation.CashOut
                ? "Касса отключена в CRM. Закрыть смену и изъять наличные может только владелец после повторного ввода пароля."
                : "Касса отключена в CRM: продажи, возвраты, открытие смены и внесения запрещены до повторной регистрации. Данные сохранены.");
        }
    }
}
