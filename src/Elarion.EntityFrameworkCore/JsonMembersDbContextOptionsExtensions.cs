using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.EntityFrameworkCore;

/// <summary>
/// Makes EF Core translate the <see cref="JsonMember"/> reads for PostgreSQL (ADR-0122): a call in an order, a filter
/// or a projection becomes SQL over the <c>jsonb</c> column that tests a member's text before it casts it, so one
/// malformed stored value never fails the query.
/// </summary>
/// <remarks>
/// <para>
/// The translation needs PostgreSQL (16 or later, for <c>regexp_like</c> and <c>pg_input_is_valid</c>). On another
/// relational provider a query that reaches a <see cref="JsonMember"/> call throws an
/// <see cref="InvalidOperationException"/> that names the provider; SQLite has no test for "this text is a date" that
/// could keep the rules. On a provider that evaluates in memory the call is harmless: the method bodies run.
/// </para>
/// <para>
/// Without this call an order or a filter that reaches a <see cref="JsonMember"/> call fails to translate. In the final
/// projection EF Core evaluates the call on the loaded text instead, which gives the same answer.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// builder.Services.AddDbContext&lt;AppDbContext&gt;(options =&gt; options
///     .UseNpgsql(connectionString)
///     .UseElarionJsonMembers());
/// </code>
/// </example>
public static class JsonMembersDbContextOptionsExtensions {
    /// <summary>Translates the <see cref="JsonMember"/> reads for PostgreSQL.</summary>
    /// <param name="optionsBuilder">The context's options.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static DbContextOptionsBuilder UseElarionJsonMembers(this DbContextOptionsBuilder optionsBuilder) {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        AddExtension(optionsBuilder);
        return optionsBuilder;
    }

    /// <inheritdoc cref="UseElarionJsonMembers(DbContextOptionsBuilder)"/>
    public static DbContextOptionsBuilder<TContext> UseElarionJsonMembers<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder)
        where TContext : DbContext {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        AddExtension(optionsBuilder);
        return optionsBuilder;
    }

    private static void AddExtension(DbContextOptionsBuilder optionsBuilder) {
        // Calling it twice keeps the one extension.
        if (optionsBuilder.Options.FindExtension<JsonMembersOptionsExtension>() is not null) return;

        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(new JsonMembersOptionsExtension());
    }
}

/// <summary>
/// Registers the <see cref="JsonMember"/> translator in the context's internal service provider. The plugin is a
/// relational service; a provider that is not relational never resolves it, so the registration is harmless there.
/// </summary>
internal sealed class JsonMembersOptionsExtension : IDbContextOptionsExtension {
    private DbContextOptionsExtensionInfo? _info;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) {
        new EntityFrameworkRelationalServicesBuilder(services)
            .TryAdd<IMethodCallTranslatorPlugin, JsonMemberTranslatorPlugin>();
    }

    public void Validate(IDbContextOptions options) {
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension) {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "using Elarion JSON members ";

        // The extension has no settings: every context that has it can share one internal service provider.
        public override int GetServiceProviderHashCode() {
            return 0;
        }

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) {
            return other is ExtensionInfo;
        }

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) {
            debugInfo["Elarion:JsonMembers"] = "1";
        }
    }
}
