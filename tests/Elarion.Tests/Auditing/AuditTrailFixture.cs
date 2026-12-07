using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Pipeline;
using Elarion.Auditing;
using Elarion.Auditing.PostgreSql;
using Elarion.Pipeline;
using Elarion.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Elarion.Tests.Auditing;

/// <summary>
/// The audit trail on the SQL session (ADR-0045, ADR-0145), in an EF Core host and an EF-free host, on databases whose
/// audit-log table the trail's migration stream created.
/// </summary>
public sealed class AuditTrailFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlAuditing();
    }
}

/// <summary>One row of <c>elarion_audit_log</c>, as a test reads it back.</summary>
public sealed record AuditLogLine(
    string Action,
    string Outcome,
    string? ResourceType,
    string? ResourceId,
    string? ErrorKind,
    string? Changes,
    DateTimeOffset OccurredAt);

/// <summary>
/// The audit decorators in the generated pipeline's order — outer <see cref="AuditDecorator{TRequest,TResponse}"/>,
/// <see cref="TransactionDecorator{TRequest,TResponse}"/>, <see cref="AuditCommitDecorator{TRequest,TResponse}"/>,
/// handler — over a scope's own services, and the audit log read back on a connection of its own.
/// </summary>
public static class AuditPipeline {
    public const string Action = "properties.update";

    /// <summary>Runs <paramref name="body"/> as an audited command in <paramref name="services"/>' scope.</summary>
    public static async Task<Result<string>> RunAsync(
        IServiceProvider services,
        Func<IAuditScope, CancellationToken, Task<Result<string>>> body,
        CancellationToken ct,
        bool failCommit = false,
        Func<IHandler<DemoCommand, Result<string>>, IHandler<DemoCommand, Result<string>>>? wrapTransaction = null) {
        var auditScope = services.GetRequiredService<AuditScope>();
        var trail = services.GetRequiredService<IAuditTrail>();
        var unitOfWork = services.GetRequiredService<IUnitOfWork>();
        if (failCommit) unitOfWork = new FailingCommitUnitOfWork(unitOfWork);

        var handler = new DelegateHandler(auditScope, body);
        var commit = new AuditCommitDecorator<DemoCommand, Result<string>>(handler, auditScope, trail);
        IHandler<DemoCommand, Result<string>> transaction =
            new TransactionDecorator<DemoCommand, Result<string>>(commit, unitOfWork, [], []);
        if (wrapTransaction is not null)
            // The position between the outer audit decorator and the transaction — where cache invalidation and
            // other post-commit decorators live in the generated chain.
            transaction = wrapTransaction(transaction);

        var metadata = new HandlerMetadata(typeof(DelegateHandler), typeof(DemoCommand), typeof(Result<string>));
        var outer = new AuditDecorator<DemoCommand, Result<string>>(
            transaction, metadata, Action, "Properties", auditScope, trail, null);

        return await outer.HandleAsync(new DemoCommand(), ct);
    }

    /// <summary>The records about <paramref name="resourceId"/>, oldest first.</summary>
    public static async Task<IReadOnlyList<AuditLogLine>> ReadAsync(
        string connectionString, string resourceId, CancellationToken ct) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT action, outcome, resource_type, resource_id, error_kind, changes, occurred_at_utc
            FROM elarion_audit_log WHERE resource_id = $1 ORDER BY occurred_at_utc, id
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = resourceId });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var lines = new List<AuditLogLine>();
        while (await reader.ReadAsync(ct))
            lines.Add(new AuditLogLine(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6)));
        return lines;
    }

    public sealed record DemoCommand : ICommand;

    /// <summary>
    /// A COMMIT that fails: the SQL session's transaction rolls back and the commit throws, as when the connection
    /// drops at COMMIT.
    /// </summary>
    private sealed class FailingCommitUnitOfWork(IUnitOfWork inner) : IUnitOfWork {
        public bool SupportsRollback => inner.SupportsRollback;

        public async ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            return new Scope(await inner.BeginAsync(options, ct));
        }

        private sealed class Scope(IUnitOfWorkScope inner) : IUnitOfWorkScope {
            public bool OwnsTransaction => inner.OwnsTransaction;

            public async ValueTask CommitAsync(CancellationToken ct) {
                await inner.RollbackAsync(ct);
                throw new InvalidOperationException("commit lost");
            }

            public ValueTask RollbackAsync(CancellationToken ct) {
                return inner.RollbackAsync(ct);
            }

            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
                return inner.CreateSavepointAsync(name, ct);
            }

            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
                return inner.RollbackToSavepointAsync(name, ct);
            }

            public ValueTask DisposeAsync() {
                return inner.DisposeAsync();
            }
        }
    }

    private sealed class DelegateHandler(
        IAuditScope scope,
        Func<IAuditScope, CancellationToken, Task<Result<string>>> body
    ) : IHandler<DemoCommand, Result<string>> {
        public async ValueTask<Result<string>> HandleAsync(DemoCommand request, CancellationToken ct) {
            return await body(scope, ct);
        }
    }
}

/// <summary>The post-commit failure position: cache invalidation (or any later decorator) throwing after the
/// transaction decorator returned.</summary>
public sealed class ThrowAfterCommitDecorator(IHandler<AuditPipeline.DemoCommand, Result<string>> inner)
    : IHandler<AuditPipeline.DemoCommand, Result<string>> {
    public async ValueTask<Result<string>> HandleAsync(AuditPipeline.DemoCommand request, CancellationToken ct) {
        await inner.HandleAsync(request, ct);
        throw new TimeoutException("cache invalidation down");
    }
}

/// <summary>
/// An application context with an <c>[Audited]</c> business entity, enlisted in the session beside the trail, so the
/// change-capture tests can prove the record carries the diffs of the handler's writes.
/// </summary>
public sealed class AuditIntegrationDbContext(DbContextOptions<AuditIntegrationDbContext> options)
    : DbContext(options) {
    public const string CreateTable =
        "CREATE TABLE properties (id uuid PRIMARY KEY, name text NOT NULL, street text NOT NULL, secret text NOT NULL)";

    public DbSet<AuditedProperty> Properties => Set<AuditedProperty>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<AuditedProperty>(builder => {
            builder.ToTable("properties");
            builder.HasKey(property => property.Id);
            builder.Property(property => property.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(property => property.Name).HasColumnName("name");
            builder.Property(property => property.Street).HasColumnName("street");
            builder.Property(property => property.Secret).HasColumnName("secret");
        });
    }
}

/// <summary>An opted-in entity with one excluded column, exercising the capture policy edges.</summary>
[Audited]
public sealed class AuditedProperty {
    public required Guid Id { get; init; }

    public required string Name { get; set; }

    public required string Street { get; set; }

    /// <summary>Never captured — the <c>[AuditIgnore]</c> assertion target.</summary>
    [AuditIgnore]
    public string Secret { get; set; } = "";
}
