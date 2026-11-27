using System;

namespace Notikikassa.Core.Services
{
    /// <summary>Ошибка бизнес-валидации; сообщение пригодно для показа пользователю.</summary>
    public class ValidationException : Exception
    {
        public ValidationException(string message) : base(message) { }
    }

    /// <summary>Команда CRM не может быть выполнена по состоянию кассы; Code уходит в CRM как result_code (план 7.2).</summary>
    public class CommandRejectedException : ValidationException
    {
        public CommandRejectedException(string code, string message) : base(message) { Code = code; }
        public string Code { get; }
    }
}
