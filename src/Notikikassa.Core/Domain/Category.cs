using System;

namespace Notikikassa.Core.Domain
{
    public class Category
    {
        public long Id { get; set; }
        /// <summary>Глобально уникальный идентификатор (для будущего объединения данных касс). Задаётся при создании записи.</summary>
        public string Uid { get; set; }
        public string Name { get; set; }
        public int SortOrder { get; set; }
        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; }
    }
}
