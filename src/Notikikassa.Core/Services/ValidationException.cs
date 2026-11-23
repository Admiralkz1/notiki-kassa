using System;

namespace Notikikassa.Core.Services
{
    /// <summary>Ошибка бизнес-валидации; сообщение пригодно для показа пользователю.</summary>
    public class ValidationException : Exception
    {
        public ValidationException(string message) : base(message) { }
    }
}
