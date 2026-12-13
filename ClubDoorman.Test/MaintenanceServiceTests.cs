using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubDoorman.Test;

public sealed class MaintenanceServiceTests
{
    [Test]
    public async Task RemovesHalfApprovedUsersAlreadyApprovedBeyondSqliteVariableLimit()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.ApprovedUsers.AddRange(Enumerable.Range(1, 40_000).Select(id => new ApprovedUser { Id = id }));
            db.HalfApprovedUsers.AddRange(new HalfApprovedUser { Id = 7 }, new HalfApprovedUser { Id = 50_000 });
            await db.SaveChangesAsync();
        }

        var maintenance = new MaintenanceService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MaintenanceService>.Instance
        );
        await maintenance.PerformMaintenance(CancellationToken.None);

        using (var scope = provider.CreateScope())
        {
            var remaining = await scope
                .ServiceProvider.GetRequiredService<AppDbContext>()
                .HalfApprovedUsers.Select(u => u.Id)
                .ToListAsync();
            Assert.That(remaining, Is.EqualTo(new long[] { 50_000 }));
        }
    }
}
