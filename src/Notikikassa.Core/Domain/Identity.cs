using System;
using System.Text.RegularExpressions;
using Notikikassa.Core.Services;

namespace Notikikassa.Core.Domain
{
    public static class Identity
    {
        /// <summary>Новый глобальный идентификатор записи: GUID из 32 hex-символов в нижнем регистре.</summary>
        public static string NewUid() => Guid.NewGuid().ToString("N");
    }

    /// <summary>Код кассы/филиала для номеров продаж и будущего объединения данных. Необязателен.</summary>
    public static class TerminalCode
    {
        public const int MaxLength = 6;
        public const int MaxBranchNameLength = 60;
        private static readonly Regex Valid = new Regex("^[A-Z0-9]{1," + MaxLength + "}$", RegexOptions.Compiled);

        /// <summary>Приводит ввод к виду кода: обрезает пробелы, верхний регистр. Пустая строка = код не задан.</summary>
        public static string Normalize(string input) => (input ?? "").Trim().ToUpperInvariant();

        public static bool IsValid(string normalized) => !string.IsNullOrEmpty(normalized) && Valid.IsMatch(normalized);

        /// <summary>Возвращает нормализованный код ("" — не задан) или бросает ValidationException.</summary>
        public static string Validate(string input)
        {
            var code = Normalize(input);
            if (code.Length == 0) return "";
            if (!IsValid(code))
                throw new ValidationException($"Код кассы — от 1 до {MaxLength} символов: латинские буквы A–Z и цифры.");
            return code;
        }

        public static string ValidateBranchName(string input)
        {
            var name = (input ?? "").Trim();
            if (name.Length > MaxBranchNameLength) throw new ValidationException($"Название филиала — не длиннее {MaxBranchNameLength} символов.");
            return name;
        }
    }
}
