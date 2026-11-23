using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    /// <summary>Ревью PR #1: В-2 (смена отключённого кассира), С-4 (слепой пересчёт).</summary>
    public class ShiftOwnerTests
    {
        private readonly FakeClock _clock = new FakeClock();
        private readonly FakeAudit _audit = new FakeAudit();
        private readonly FakeUsers _users = new FakeUsers();
        private readonly FakeShifts _shifts = new FakeShifts();
        private readonly User _owner, _cashier;

        public ShiftOwnerTests()
        {
            _owner = new AuthService(_users, _audit, _clock, new LoginThrottle(_clock), 100).CreateOwner("Владелец", "owner", "1234");
            _cashier = Users().CreateCashier(_owner, "Айдар", "aidar", "5678");
        }

        private UserService Users() => new UserService(_users, _audit, _clock, 100, _shifts);
        private ShiftService Shifts() => new ShiftService(_shifts, _audit, _clock);

        [Fact]
        public void Owner_closes_shift_of_cashier_and_shift_stays_cashiers()
        {
            var shift = Shifts().Open(_cashier, Money.FromTenge(2000));
            var closed = Shifts().CloseShiftOf(_owner, shift.Id, Money.FromTenge(1900));
            Assert.Equal(ShiftStatus.Closed, closed.Status);
            Assert.Equal(_cashier.Id, closed.CashierId);
            Assert.Equal(Money.FromTenge(-100), closed.Difference);
        }

        [Fact]
        public void Cashier_cannot_close_someone_elses_shift()
        {
            var shift = Shifts().Open(_owner, Money.Zero);
            Assert.Throws<AccessDeniedException>(() => Shifts().CloseShiftOf(_cashier, shift.Id, Money.Zero));
        }

        [Fact]
        public void Closed_shift_cannot_be_closed_again_by_owner()
        {
            var shift = Shifts().Open(_cashier, Money.Zero);
            Shifts().CloseShiftOf(_owner, shift.Id, Money.Zero);
            Assert.Throws<ValidationException>(() => Shifts().CloseShiftOf(_owner, shift.Id, Money.Zero));
        }

        [Fact]
        public void Cashier_with_open_shift_cannot_be_disabled_until_shift_is_closed()
        {
            var shift = Shifts().Open(_cashier, Money.Zero);
            Assert.Throws<ValidationException>(() => Users().SetActive(_owner, _cashier.Id, false));
            Shifts().CloseShiftOf(_owner, shift.Id, Money.Zero);
            Users().SetActive(_owner, _cashier.Id, false);
            Assert.False(_users.GetById(_cashier.Id).IsActive);
        }

        [Fact]
        public void Owner_does_not_sell_in_cashiers_shift_but_uses_it_for_cash_operations()
        {
            var shift = Shifts().Open(_cashier, Money.FromTenge(1000));
            Assert.Null(Shifts().GetOpen(_owner));                       // своей смены у владельца нет — продавать нельзя
            Assert.Equal(shift.Id, Shifts().CurrentForCashOperations(_owner).Id);
            Assert.Equal(shift.Id, Shifts().CurrentForCashOperations(_cashier).Id);
            Assert.Throws<ValidationException>(() => Shifts().Open(_owner, Money.Zero));
        }

        [Fact]
        public void Legacy_parallel_open_shifts_are_not_guessed_for_owner()
        {
            // База прежней версии: две открытые смены одновременно (запись в обход нового правила).
            var cashier2 = Users().CreateCashier(_owner, "Бота", "bota", "5678");
            _shifts.Insert(new Shift { CashierId = _cashier.Id, OpenedAt = _clock.UtcNow, Status = ShiftStatus.Open });
            _shifts.Insert(new Shift { CashierId = cashier2.Id, OpenedAt = _clock.UtcNow, Status = ShiftStatus.Open });
            Assert.Throws<ValidationException>(() => Shifts().CurrentForCashOperations(_owner));
            Assert.NotNull(Shifts().CurrentForCashOperations(_cashier)); // у кассира своя смена — однозначно
        }

        [Fact]
        public void Only_owner_sees_expected_cash_before_closing()
        {
            Assert.True(ShiftService.CanSeeExpectedBeforeClose(_owner));
            Assert.False(ShiftService.CanSeeExpectedBeforeClose(_cashier));
        }
    }
}
