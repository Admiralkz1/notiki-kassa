using Notikikassa.Core;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Services;
using Xunit;

namespace Notikikassa.Core.Tests
{
    public class CatalogEditorTests
    {
        private static CatalogItem Fields(string name) => new CatalogItem { Name = name, CategoryId = 1, SalePrice = Money.FromTenge(1000), IsActive = true };

        private (CatalogService svc, Notikikassa.Core.Domain.User owner) Setup()
        {
            var users = new FakeUsers(); var audit = new FakeAudit(); var clock = new FakeClock();
            var owner = new AuthService(users, audit, clock, new Notikikassa.Core.Security.LoginThrottle(clock), 100).CreateOwner("O", "owner", "1234");
            var cats = new FakeCategories(); var svc = new CatalogService(cats, new FakeItems(), audit, clock);
            svc.SaveCategory(owner, new Category { Name = "Мыши" });
            return (svc, owner);
        }

        [Fact]
        public void Two_saves_in_a_row_without_new_create_two_items()
        {
            var (svc, owner) = Setup();
            var editor = new CatalogEditor();
            var a = svc.Save(owner, editor.Build(Fields("A"), null)); editor.Reset();
            var b = svc.Save(owner, editor.Build(Fields("B"), null)); editor.Reset();
            Assert.NotEqual(a.Id, b.Id);
            Assert.Equal(2, svc.Search(owner, "", null).Count);
        }

        [Fact]
        public void Build_does_not_change_editor_state_even_without_reset()
        {
            var (svc, owner) = Setup();
            var editor = new CatalogEditor();
            var a = svc.Save(owner, editor.Build(Fields("A"), null));
            // «Забыли» Reset (например, исключение после сохранения): второй товар всё равно новый.
            var b = svc.Save(owner, editor.Build(Fields("B"), null));
            Assert.True(editor.IsNew);
            Assert.NotEqual(a.Id, b.Id);
        }

        [Fact]
        public void Editing_existing_keeps_id_and_old_image_until_replaced()
        {
            var editor = new CatalogEditor();
            var existing = new CatalogItem { Id = 7, Name = "Old", ImagePath = "old.jpg" };
            editor.Begin(existing);
            Assert.False(editor.IsNew);
            Assert.Contains("Old", editor.Title);
            Assert.Equal(7, editor.Build(Fields("New"), null).Id);
            Assert.Equal("old.jpg", editor.Build(Fields("New"), null).ImagePath);
            Assert.Equal("new.png", editor.Build(Fields("New"), "new.png").ImagePath);
            Assert.Equal(1000, editor.Build(Fields("New"), null).SalePrice.Minor / 100);
            Assert.Equal("old.jpg", existing.ImagePath); // исходный объект не тронут
        }

        [Fact]
        public void Reset_returns_to_new_mode()
        {
            var editor = new CatalogEditor();
            editor.Begin(new CatalogItem { Id = 3, Name = "X" });
            editor.Reset();
            Assert.True(editor.IsNew);
            Assert.Equal("Новая позиция", editor.Title);
            Assert.Equal(0, editor.Build(Fields("Y"), null).Id);
        }
    }
}
