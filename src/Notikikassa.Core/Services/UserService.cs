using System.Collections.Generic;
using Notikikassa.Core.Abstractions;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;

namespace Notikikassa.Core.Services
{
    /// <summary>Управление сотрудниками. Только владелец.</summary>
    public class UserService
    {
        private readonly IUserRepository _users;
        private readonly IAuditLog _audit;
        private readonly IClock _clock;
        private readonly int _iterations;
        private readonly IShiftRepository _shifts;

        public UserService(IUserRepository users, IAuditLog audit, IClock clock, int iterations = PasswordHasher.DefaultIterations, IShiftRepository shifts = null)
        {
            _users = users; _audit = audit; _clock = clock; _iterations = iterations; _shifts = shifts;
        }

        public IList<User> List(User actor)
        {
            Permissions.Require(actor, Permission.ManageUsers);
            return _users.List();
        }

        public User CreateCashier(User actor, string name, string login, string password)
        {
            Permissions.Require(actor, Permission.ManageUsers);
            var user = AuthService.BuildUser(name, login, password, Role.Cashier, _users, _clock, _iterations);
            user.Id = _users.Insert(user);
            _audit.Write(actor.Id, "cashier_created", "user", user.Id);
            return user;
        }

        public void SetActive(User actor, long userId, bool active)
        {
            Permissions.Require(actor, Permission.ManageUsers);
            var u = _users.GetById(userId) ?? throw new ValidationException("Сотрудник не найден.");
            if (u.Role == Role.Owner && !active) throw new ValidationException("Нельзя отключить владельца.");
            // Доступ сотрудника из CRM включается только в CRM; отключить его на кассе можно всегда.
            if (u.ManagedByCrm && active && !u.IsActive) throw new ValidationException("Доступ этого сотрудника управляется в CRM: включите его там.");
            // Иначе смена отключённого сотрудника осталась бы открытой навсегда: войти и закрыть её он уже не сможет.
            if (!active && _shifts?.GetOpenForUser(u.Id) != null)
                throw new ValidationException("У сотрудника открыта смена. Сначала закройте её («Смена» → «Открытые смены сотрудников»).");
            u.IsActive = active; u.UpdatedAt = _clock.UtcNow;
            _users.Update(u);
            _audit.Write(actor.Id, active ? "user_enabled" : "user_disabled", "user", u.Id);
        }

        public void ResetPassword(User actor, long userId, string newPassword)
        {
            Permissions.Require(actor, Permission.ManageUsers);
            AuthService.ValidatePassword(newPassword);
            var u = _users.GetById(userId) ?? throw new ValidationException("Сотрудник не найден.");
            PasswordHasher.Hash(newPassword, out var hash, out var salt, _iterations);
            u.PasswordHash = hash; u.PasswordSalt = salt; u.UpdatedAt = _clock.UtcNow; u.NeedsPin = false;
            _users.Update(u);
            _audit.Write(actor.Id, "password_reset", "user", u.Id);
        }

        /// <summary>
        /// Владелец задаёт сотруднику из CRM логин и PIN (Р6: PIN задаётся только на кассе и никуда не передаётся).
        /// </summary>
        public void SetPin(User actor, long userId, string login, string pin)
        {
            Permissions.Require(actor, Permission.ManageUsers);
            AuthService.ValidatePassword(pin);
            var u = _users.GetById(userId) ?? throw new ValidationException("Сотрудник не найден.");
            login = (login ?? "").Trim();
            if (login.Length < 3) throw new ValidationException("Логин должен содержать не менее 3 символов.");
            var other = _users.GetByLogin(login);
            if (other != null && other.Id != u.Id) throw new ValidationException("Такой логин уже существует.");
            PasswordHasher.Hash(pin, out var hash, out var salt, _iterations);
            u.Login = login; u.PasswordHash = hash; u.PasswordSalt = salt; u.NeedsPin = false; u.UpdatedAt = _clock.UtcNow;
            _users.Update(u);
            _audit.Write(actor.Id, "pin_set", "user", u.Id);
        }
    }
}
