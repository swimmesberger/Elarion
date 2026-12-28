using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore;

/// <summary>
/// Round-trips the opt-in enum convention against real SQLite (in-process, no Docker, so this suite always
/// runs). Model-level assertions prove what the model claims; this proves the claim survives a real write and a
/// real read, including what the column literally holds.
/// </summary>
public sealed class ElarionValueConventionsSqliteTests : IAsyncLifetime {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_conventions_" + Guid.CreateVersion7().ToString("N") + ".db");

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    public async ValueTask InitializeAsync() {
        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() {
        try {
            File.Delete(_path);
        }
        catch (IOException) {
            // Best-effort temp cleanup; the OS reclaims it regardless.
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task StoresEnumsAsText() {
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.CreateVersion7();

        await using (var context = CreateContext()) {
            context.Widgets.Add(new ConventionWidget {
                Id = id,
                Name = "gauge",
                Count = 3,
                Status = ConventionStatus.Active,
                OptionalStatus = ConventionStatus.Retired,
                OrdinalStatus = ConventionStatus.Retired,
                CodedStatus = ConventionStatus.Active
            });
            await context.SaveChangesAsync(ct);
        }

        // What the columns literally hold: the enum reads as its name, so a human can
        // read and migrate the schema.
        await using (var connection = new SqliteConnection(ConnectionString)) {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            // Filtered by Name, not Id: how the provider encodes a Guid key is not what this test is about.
            command.CommandText =
                "SELECT Status, OptionalStatus, OrdinalStatus, CodedStatus FROM Widgets WHERE Name = $name";
            command.Parameters.AddWithValue("$name", "gauge");
            await using var reader = await command.ExecuteReaderAsync(ct);

            (await reader.ReadAsync(ct)).Should().BeTrue();
            reader.GetString(0).Should().Be("Active");
            reader.GetString(1).Should().Be("Retired");
            reader.GetInt32(2).Should().Be((int)ConventionStatus.Retired); // explicit HasConversion<int>() wins
            reader.GetString(3).Should().Be("A"); // explicit converter instance wins
        }

        await using (var context = CreateContext()) {
            var stored = await context.Widgets.SingleAsync(widget => widget.Id == id, ct);
            stored.Status.Should().Be(ConventionStatus.Active);
            stored.OptionalStatus.Should().Be(ConventionStatus.Retired);
            stored.OrdinalStatus.Should().Be(ConventionStatus.Retired);
            stored.CodedStatus.Should().Be(ConventionStatus.Active);
        }
    }

    private ConventionsDbContext CreateContext() {
        return new ConventionsDbContext(new DbContextOptionsBuilder<ConventionsDbContext>()
            .UseSqlite(ConnectionString)
            .Options);
    }
}
