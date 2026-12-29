#pragma warning disable NPG9001 // Npgsql's extension interface, marked experimental: ADR-0319 says why it is used here.
using Npgsql.Internal;
using Npgsql.Internal.Postgres;

namespace Elarion.Sql.PostgreSql.Vectors;

/// <summary>Maps pgvector's <c>vector</c> and <c>halfvec</c> to <c>float[]</c> (ADR-0319).</summary>
internal sealed class VectorTypeInfoResolverFactory : PgTypeInfoResolverFactory {
    /// <inheritdoc />
    public override IPgTypeInfoResolver CreateResolver() {
        return new Resolver();
    }

    /// <inheritdoc />
    public override IPgTypeInfoResolver? CreateArrayResolver() {
        return null;
    }

    private sealed class Resolver : IPgTypeInfoResolver {
        // The names without a schema: the extension is installed in any. Each is its type's default mapping, which reading a
        // value and binding a NULL need.
        private readonly TypeInfoMappingCollection _mappings = Mappings();

        private static TypeInfoMappingCollection Mappings() {
            var mappings = new TypeInfoMappingCollection();
            mappings.AddType<float[]>("vector",
                static (options, mapping, _) => mapping.CreateInfo(options, new VectorConverter(half: false)), isDefault: true);
            mappings.AddType<float[]>("halfvec",
                static (options, mapping, _) => mapping.CreateInfo(options, new VectorConverter(half: true)), isDefault: true);
            return mappings;
        }

        public PgTypeInfo? GetTypeInfo(Type? type, DataTypeName? dataTypeName, PgSerializerOptions options) {
            // A float[] of which nothing else is known is a real[], as everywhere; answering here would turn it into a vector.
            return dataTypeName is null ? null : _mappings.Find(type, dataTypeName, options);
        }
    }
}
