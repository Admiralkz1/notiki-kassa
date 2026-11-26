using System;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Core.Services
{
    public class AuthService
    {
        private readonly IUserRepository _users;
        private readonly IAuditLog _audit;
        private readonly IClock _clock;
        private readonly LoginThrottle _throttle;
        private readonly int _iterations;

        public AuthService(IUserRepository users, IAuditLog audit, IClock clock, LoginThrottle throttle, int iterations = PasswordHasher.DefaultIterations)
        {
            _users = users; _audit = audit; _clock = clock; _throttle = throttle; _iterations = iterations;
        }

        /// <summary>Первый запуск: в базе нет ни одного владельца.</summary>
        public bool NeedsFirstRun() => !_users.OwnerExists();

        public User CreateOwner(string name, string login, string password)
        {
            if (_users.OwnerExists()) throw new ValidationException("Владелец уже создан.");
            var user = BuildUser(name, login, password, Role.Owner, _users, _clock, _iterations);
            user.Id = _users.Insert(user);
            _audit.Write(user.Id, "owner_created", "user", user.Id);
            return user;
        }

        public User Login(string login, string password)
        {
            login = (login ?? "").Trim();
            if (_throttle.IsLocked(login, out var left))
                throw new ValidationException($"Слишком много неверных попыток. Повторите через {(int)Math.Ceiling(left.TotalMinutes)} мин.");

            var user = _users.GetByLogin(login);
            // Всегда считаем хэш, чтобы время ответа не выдавало существование логина.
            var ok = user != null && user.IsActive && !user.NeedsPin && PasswordHasher.Verify(password, user.PasswordHash, user.PasswordSalt, _iterations);
            if (!ok)
            {
                _throttle.RegisterFailure(login);
                if (user != null && user.IsActive && user.NeedsPin)
                {
                    _audit.Write(user.Id, "login_failed_needs_pin", "user", user.Id);
                    throw new ValidationException("Для этого сотрудника ещё не задан PIN. Попросите владельца задать его в разделе «Сотрудники».");
                }
                _audit.Write(user?.Id, "login_failed", "user", user?.Id);
                throw new ValidationException("Неверный логин или пароль.");
            }
            _throttle.Reset(login);
            _audit.Write(user.Id, "login", "user", user.Id);
            return user;
        }

        /// <summary>
        /// Повторная проверка пароля уже вошедшего пользователя перед опасным действием (восстановление копии).
        /// Учитывает ограничение попыток; результат пишется в аудит.
        /// </summary>
        public void Reauthenticate(User user, string password, string purpose)
        {
            if (user == null) throw new ValidationException("Нет пользователя.");
            if (_throttle.IsLocked(user.Login, out var left))
                throw new ValidationException($"Слишком много неверных попыток. Повторите через {(int)Math.Ceiling(left.TotalMinutes)} мин.");
            var current = _users.GetById(user.Id);
            var ok = current != null && current.IsActive && !current.NeedsPin && PasswordHasher.Verify(password, current.PasswordHash, current.PasswordSalt, _iterations);
            if (!ok)
            {
                _throttle.RegisterFailure(user.Login);
                _audit.Write(user.Id, "reauth_failed:" + purpose, "user", user.Id);
                throw new ValidationException("Неверный пароль.");
            }
            _throttle.Reset(user.Login);
            _audit.Write(user.Id, "reauth:" + purpose, "user", user.Id);
        }

        internal static User BuildUser(string name, string login, string password, Role role, IUserRepository users, IClock clock, int iterations)
        {
            name = (name ?? "").Trim();
            login = (login ?? "").Trim();
            if (name.Length == 0) throw new ValidationException("Укажите имя.");
            if (login.Length < 3) throw new ValidationException("Логин должен содержать не менее 3 символов.");
            ValidatePassword(password);
            if (users.GetByLogin(login) != null) throw new ValidationException("Такой логин уже существует.");
            PasswordHasher.Hash(password, out var hash, out var salt, iterations);
            var now = clock.UtcNow;
            return new User { Name = name, Login = login, PasswordHash = hash, PasswordSalt = salt, Role = role, IsActive = true, CreatedAt = now, UpdatedAt = now };
        }

        internal static void ValidatePassword(string password)
        {
            if (string.IsNullOrEmpty(password) || password.Length < 4)
                throw new ValidationException("Пароль или PIN должен содержать не менее 4 символов.");
        }
    }
}
