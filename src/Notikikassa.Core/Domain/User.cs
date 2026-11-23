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
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
