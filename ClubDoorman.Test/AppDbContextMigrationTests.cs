using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ClubDoorman.Test;

public class AppDbContextMigrationTests
{
    [Test]
    public async Task Migrate_BuildsTheCurrentModel_WithoutBlacklistTable()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

        await db.Database.MigrateAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'BlacklistedUsers'";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.Database.HasPendingModelChanges(), Is.False);
            Assert.That(await command.ExecuteScalarAsync(), Is.Zero);
        }
    }
}
