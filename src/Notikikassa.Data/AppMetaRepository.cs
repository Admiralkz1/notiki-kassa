using System;
using Notikikassa.Core.Domain;

namespace Notikikassa.Data
{
    /// <summary>
    /// Идентичность этой кассы, хранящаяся в самой базе (поэтому едет с резервными копиями и восстановлением):
    /// database_id — случайный идентификатор базы, terminal_code — код кассы/филиала для номеров продаж, branch_name — название филиала.
    /// Не копируйте файл базы на другой компьютер: у двух касс окажется один database_id.
    /// </summary>
    public class AppMetaRepository
    {
        public const string DatabaseIdKey = "database_id";
        public const string TerminalCodeKey = "terminal_code";
        public const string BranchNameKey = "branch_name";

        private readonly Db _db;
        internal Db Database => _db;
        public AppMetaRepository(Db db) { _db = db; }

        public string Get(string key)
        {
            using (var c = _db.Open()) return Sql.Text(c, "SELECT value FROM app_meta WHERE key = @k", "@k", key);
        }

        public void Set(string key, string value)
        {
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "INSERT INTO app_meta(key, value) VALUES(@k, @v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", "@k", key, "@v", value ?? ""))
                cmd.ExecuteNonQuery();
        }

        public string DatabaseId => Get(DatabaseIdKey);
        public string TerminalCode => Get(TerminalCodeKey);
        public string BranchName => Get(BranchNameKey);

        /// <summary>Сохраняет название филиала и код кассы после проверки. Номера уже созданных продаж не меняются.</summary>
        public void SaveIdentity(string branchName, string terminalCode)
        {
            var name = Notikikassa.Core.Domain.TerminalCode.ValidateBranchName(branchName);
            var code = Notikikassa.Core.Domain.TerminalCode.Validate(terminalCode);
            Set(BranchNameKey, name); Set(TerminalCodeKey, code);
        }

    }
}
