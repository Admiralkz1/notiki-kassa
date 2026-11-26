using System;

namespace Notikikassa.Core.Domain
{
    public class User
    {
        public long Id { get; set; }
        /// <summary>Глобально уникальный идентификатор (для будущего объединения данных касс). Задаётся при создании записи.</summary>
        public string Uid { get; set; }
        public string Name { get; set; }
        public string Login { get; set; }
        public string PasswordHash { get; set; }
        public string PasswordSalt { get; set; }
        public Role Role { get; set; }
        public bool IsActive { get; set; }
        /// <summary>Сотрудник пришёл из CRM (план 5.1): активность и доступ задаются в CRM.</summary>
        public bool ManagedByCrm { get; set; }
        /// <summary>PIN ещё не задан локальным владельцем: войти нельзя (Р6, PIN в CRM не хранится).</summary>
        public bool NeedsPin { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
