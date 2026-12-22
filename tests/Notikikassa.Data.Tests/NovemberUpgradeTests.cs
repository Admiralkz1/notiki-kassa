using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Notikikassa.Data.Tests
{
    public class NovemberUpgradeTests
    {
        private static void Prepare(Db db, int version)
        {
            new MigrationRunner(db, MigrationRunner.LoadEmbedded().Where(m => m.Key <= version)).Migrate();
            using var c = db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO users(name,login,password_hash,password_salt,role,created_at,updated_at)
                VALUES('Test','test','h','s','owner',@time,@time);
                INSERT INTO categories(name,created_at) VALUES('Test',@time);
                INSERT INTO catalog_items(type,category_id,name,sale_price_minor,created_at,updated_at)
                VALUES('service',1,'A',100,@time,@time),('service',1,'B',200,@time,@time);
                INSERT INTO kassa_shifts(cashier_id,opening_amount_minor,opened_at,status) VALUES(1,0,@time,'open');
                INSERT INTO sales(sale_number,cashier_id,shift_id,subtotal_minor,total_minor,payment_method,status,created_at,completed_at)
                VALUES('A1',1,1,300,300,'cash','completed',@time,@time);
                INSERT INTO sale_items(sale_id,catalog_item_id,item_name_snapshot,item_type_snapshot,quantity,unit_price_minor,line_total_minor)
                VALUES(1,1,'A','service',1,100,100),(1,2,'B','service',1,200,200);";
            cmd.Parameters.AddWithValue("@time", Db.Iso(DateTime.UtcNow));
            cmd.ExecuteNonQuery();
        }

        [Theory]
        [InlineData(7)]
        [InlineData(8)]
        public void Preserves_services_and_enqueues_history_once(int version)
        {
            using var t = new TempDb();
            Prepare(t.Db, version);
            var runner = new MigrationRunner(t.Db);
            Assert.Equal(runner.LatestVersion, runner.Migrate());
            Assert.True(runner.IntegrityOk());
            var history = new HistoryBackfill(t.Db);
            Assert.Equal(2, history.Run());
            Assert.Equal(0, history.Run());
        }

        [Theory]
        [InlineData("DELETE FROM sale_items")]
        [InlineData("UPDATE sales SET total_minor=1")]
        [InlineData("UPDATE catalog_items SET type='product'")]
        public void Data_loss_rolls_back_the_whole_upgrade(string change)
        {
            using var t = new TempDb();
            Prepare(t.Db, 7);
            var runner = new MigrationRunner(t.Db, MigrationRunner.LoadEmbedded().Where(m => m.Key <= 8)
                .Concat(new[] { new KeyValuePair<int, string>(9, change) }));
            Assert.Contains("расхождение", Assert.Throws<InvalidOperationException>(() => runner.Migrate()).Message);
            Assert.Equal(7, runner.CurrentVersion());
            using var c = t.Db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sale_items i JOIN sales s ON s.id=i.sale_id JOIN catalog_items k ON k.id=i.catalog_item_id WHERE s.total_minor=300 AND k.type='service'";
            Assert.Equal(2L, Convert.ToInt64(cmd.ExecuteScalar()));
        }
    }
}
