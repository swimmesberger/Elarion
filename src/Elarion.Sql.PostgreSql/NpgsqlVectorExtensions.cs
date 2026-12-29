#pragma warning disable NPG9001 // Npgsql's extension interface, marked experimental: ADR-0319 says why it is used here.
using Elarion.Sql.PostgreSql.Vectors;
using Npgsql.TypeMapping;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Npgsql;

/// <summary>Turns on the vector columns of pgvector for a data source the application builds itself (ADR-0319).</summary>
public static class NpgsqlVectorExtensions {
    /// <summary>
    /// Reads and writes the types <c>vector</c> and <c>halfvec</c> of pgvector as <c>float[]</c>, which a record needs for
    /// <c>[SqlColumn(TypeName = "vector")]</c>. Every data source <c>AddElarionPostgreSql</c> builds has it; call it on a
    /// builder of your own, whose data source the application hands over. A plain <c>float[]</c> stays a <c>real[]</c>, and a
    /// database without pgvector notices nothing.
    /// </summary>
    /// <param name="builder">The builder of the data source.</param>
    /// <typeparam name="TBuilder">
    /// The type of the builder: <see cref="NpgsqlDataSourceBuilder"/> or <see cref="NpgsqlSlimDataSourceBuilder"/>.
    /// </typeparam>
    /// <returns>The same builder for chaining.</returns>
    /// <example>
    /// <code>
    /// var dataSource = new NpgsqlDataSourceBuilder(connectionString).EnableVectors().Build();
    /// builder.Services.AddElarionPostgreSql(dataSource);
    /// </code>
    /// </example>
    public static TBuilder EnableVectors<TBuilder>(this TBuilder builder) where TBuilder : INpgsqlTypeMapper {
        ArgumentNullException.ThrowIfNull(builder);

        builder.AddTypeInfoResolverFactory(new VectorTypeInfoResolverFactory());
        return builder;
    }
}
