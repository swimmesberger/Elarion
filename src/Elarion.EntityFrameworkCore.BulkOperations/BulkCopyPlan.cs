using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>
/// The compiled per-entity-type COPY plan: the <c>COPY … FROM STDIN (FORMAT BINARY)</c> command and one
/// compiled writer delegate per column. Built once per (model, CLR type) and cached — the hot loop then
/// runs allocation-light typed writes with the value converter inlined into the compiled expression, no
/// per-value boxing or reflection.
/// </summary>
internal sealed class BulkCopyPlan<TEntity> where TEntity : class {
    public required string CopyCommand { get; init; }

    public required Func<NpgsqlBinaryImporter, TEntity, CancellationToken, Task>[] ColumnWriters { get; init; }

    public required bool RequiresExactRuntimeType { get; init; }

    /// <summary>The resolved target; the staged path and the upsert read their columns off it.</summary>
    public required BulkInsertTarget Target { get; init; }

    /// <summary>The delimited (schema-qualified) target table.</summary>
    public required string DelimitedTable { get; init; }

    /// <summary>Delimited column names, aligned with <see cref="ColumnWriters"/>.</summary>
    public required string[] DelimitedColumnNames { get; init; }

    /// <summary>
    /// One array builder per column, aligned with <see cref="ColumnWriters"/>, for the statement over arrays;
    /// <see langword="null"/> when a column cannot travel as an array element faithfully, which sends every call of
    /// the type through staging instead.
    /// </summary>
    public required BulkArrayColumn<TEntity>[]? ArrayColumns { get; init; }

    public string DelimitedColumnList => string.Join(", ", DelimitedColumnNames);

    /// <summary>
    /// What the read-back verbs return and how they assign it, compiled on the first read-back call of the type and
    /// kept with this plan.
    /// </summary>
    public required Lazy<BulkReadBackPlan<TEntity>> ReadBack { get; init; }

    public static BulkCopyPlan<TEntity> Create(DbContext context) {
        var target = BulkInsertTargetResolver.Resolve(context.Model, typeof(TEntity));
        var sqlHelper = context.GetService<ISqlGenerationHelper>();

        var table = sqlHelper.DelimitIdentifier(target.StoreObject.Name, target.StoreObject.Schema);
        var delimitedColumns = target.Columns.Select(c => sqlHelper.DelimitIdentifier(c.ColumnName)).ToArray();

        return new BulkCopyPlan<TEntity> {
            CopyCommand = $"COPY {table} ({string.Join(", ", delimitedColumns)}) FROM STDIN (FORMAT BINARY)",
            ColumnWriters = [.. target.Columns.Select(BuildColumnWriter)],
            ArrayColumns = BuildArrayColumns(target.Columns),
            RequiresExactRuntimeType = target.RequiresExactRuntimeType,
            Target = target,
            DelimitedTable = table,
            DelimitedColumnNames = delimitedColumns,
            ReadBack = new Lazy<BulkReadBackPlan<TEntity>>(() => BulkReadBackPlan<TEntity>.Create(target, sqlHelper))
        };
    }

    private static Func<NpgsqlBinaryImporter, TEntity, CancellationToken, Task> BuildColumnWriter(
        BulkInsertColumn column) {
        var mapping = column.Property.GetRelationalTypeMapping();
        var (npgsqlDbType, dataTypeName) = ResolveWriteType(mapping);

        var importer = Expression.Parameter(typeof(NpgsqlBinaryImporter), "importer");
        var entity = Expression.Parameter(typeof(TEntity), "entity");
        var cancellationToken = Expression.Parameter(typeof(CancellationToken), "ct");

        var body = column.IsDiscriminator
            ? BuildDiscriminatorWrite(column, mapping, npgsqlDbType, dataTypeName, importer, cancellationToken)
            : BuildMemberWrite(column, mapping, npgsqlDbType, dataTypeName, importer, entity, cancellationToken);

        return Expression
            .Lambda<Func<NpgsqlBinaryImporter, TEntity, CancellationToken, Task>>(body, importer, entity,
                cancellationToken)
            .Compile();
    }

    private static BulkArrayColumn<TEntity>[]? BuildArrayColumns(IReadOnlyList<BulkInsertColumn> columns) {
        var arrayColumns = new BulkArrayColumn<TEntity>[columns.Count];
        for (var i = 0; i < columns.Count; i++) {
            var mapping = columns[i].Property.GetRelationalTypeMapping();
            var (dbType, dataTypeName) = ResolveWriteType(mapping);
            if (!TravelsAsArrayElement(mapping, dbType, dataTypeName)) return null;
            arrayColumns[i] = BuildArrayColumn(columns[i], mapping, dbType, dataTypeName);
        }

        return arrayColumns;
    }

    // The array parameter is addressed as the COPY writer addresses the column: by NpgsqlDbType, or by the same
    // facet-stripped type name with "[]". An array column cannot travel: unnest of an array of arrays flattens it.
    // Mapped PostgreSQL enums, ranges and multiranges are left to staging, since no test of this package covers
    // their arrays; staging writes them with the same COPY writers as the direct path.
    private static bool TravelsAsArrayElement(RelationalTypeMapping mapping, NpgsqlDbType? dbType, string? dataTypeName) {
        if (mapping is Npgsql.EntityFrameworkCore.PostgreSQL.Storage.Internal.Mapping.NpgsqlEnumTypeMapping) return false;

        if (dbType is { } type)
            return (type & (NpgsqlDbType.Array | NpgsqlDbType.Range | NpgsqlDbType.Multirange)) == 0;

        return dataTypeName is not null
               && !dataTypeName.EndsWith(']')
               && !dataTypeName.StartsWith('_')
               && !dataTypeName.EndsWith("range", StringComparison.OrdinalIgnoreCase);
    }

    private static BulkArrayColumn<TEntity> BuildArrayColumn(
        BulkInsertColumn column,
        RelationalTypeMapping mapping,
        NpgsqlDbType? dbType,
        string? dataTypeName) {
        var entity = Expression.Parameter(typeof(TEntity), "entity");

        Expression? isNull;
        Expression value;
        if (column.IsDiscriminator) {
            var providerValue = mapping.Converter is { } converter
                ? converter.ConvertToProvider(column.DiscriminatorValue)
                : column.DiscriminatorValue;
            var providerType = mapping.Converter?.ProviderClrType ?? mapping.ClrType;
            providerType = Nullable.GetUnderlyingType(providerType) ?? providerType;
            (isNull, value) = providerValue is null
                ? (Expression.Constant(true), Expression.Default(providerType))
                : ((Expression?)null, (Expression)Expression.Constant(providerValue, providerType));
        }
        else {
            (isNull, value) = BuildProviderValue(column, mapping, entity);
        }

        // A value type that can be null travels as Nullable<T>[], which Npgsql sends with NULL elements.
        var elementType = isNull is not null && value.Type.IsValueType
            ? typeof(Nullable<>).MakeGenericType(value.Type)
            : value.Type;
        var body = value.Type == elementType ? value : Expression.Convert(value, elementType);
        if (isNull is not null) body = Expression.Condition(isNull, Expression.Default(elementType), body);

        var reader = Expression
            .Lambda(typeof(Func<,>).MakeGenericType(typeof(TEntity), elementType), body, entity)
            .Compile();
        return (BulkArrayColumn<TEntity>)Activator.CreateInstance(
            typeof(BulkArrayColumn<,>).MakeGenericType(typeof(TEntity), elementType), reader, dbType,
            dataTypeName is null ? null : dataTypeName + "[]")!;
    }

    private static Expression BuildDiscriminatorWrite(
        BulkInsertColumn column,
        RelationalTypeMapping mapping,
        NpgsqlDbType? npgsqlDbType,
        string? dataTypeName,
        ParameterExpression importer,
        ParameterExpression cancellationToken) {
        // The discriminator is a per-entity-type constant, so its provider conversion runs once here.
        var providerValue = mapping.Converter is { } converter
            ? converter.ConvertToProvider(column.DiscriminatorValue)
            : column.DiscriminatorValue;
        if (providerValue is null) return Expression.Call(importer, WriteNullAsyncMethod, cancellationToken);

        var providerType = mapping.Converter?.ProviderClrType ?? mapping.ClrType;
        return BuildWriteCall(importer, Expression.Constant(providerValue, providerType), npgsqlDbType, dataTypeName,
            cancellationToken);
    }

    private static Expression BuildMemberWrite(
        BulkInsertColumn column,
        RelationalTypeMapping mapping,
        NpgsqlDbType? npgsqlDbType,
        string? dataTypeName,
        ParameterExpression importer,
        ParameterExpression entity,
        ParameterExpression cancellationToken) {
        var (isNull, nonNullValue) = BuildProviderValue(column, mapping, entity);
        var write = BuildWriteCall(importer, nonNullValue, npgsqlDbType, dataTypeName, cancellationToken);
        return isNull is null
            ? write
            : Expression.Condition(isNull, Expression.Call(importer, WriteNullAsyncMethod, cancellationToken), write);
    }

    /// <summary>
    /// The provider value of a member column, split into "is it null" (<see langword="null"/> when it never is) and
    /// the non-null provider value, with the value converter inlined. The COPY writers and the array columns both
    /// read a row through it, so the two mechanisms send the same values.
    /// </summary>
    internal static (Expression? IsNull, Expression Value) BuildProviderValue(
        BulkInsertColumn column,
        RelationalTypeMapping mapping,
        ParameterExpression entity) {
        var property = column.Property;

        // Walk the complex-property chain first: a null anywhere along it nulls the column. The null
        // checks are combined with OrElse in chain order, so the value branch (and the leaf null check
        // itself) only evaluates once every step is known non-null.
        var nullChecks = new List<Expression>();
        Expression instance = entity;
        foreach (var complexProperty in column.ComplexPath) {
            instance = Expression.MakeMemberAccess(instance, GetClrMember(complexProperty));
            if (Nullable.GetUnderlyingType(instance.Type) is not null) {
                nullChecks.Add(Expression.Not(Expression.Property(instance, nameof(Nullable<int>.HasValue))));
                instance = Expression.Property(instance, nameof(Nullable<int>.Value));
            }
            else if (!instance.Type.IsValueType) {
                nullChecks.Add(Expression.ReferenceEqual(instance, Expression.Constant(null, instance.Type)));
            }
        }

        var value = Expression.MakeMemberAccess(instance, GetClrMember(property));
        var modelType = value.Type;
        var underlyingModelType = Nullable.GetUnderlyingType(modelType);

        // Split the value into "is it null" and "the non-null model value" so the converter (which EF
        // declares over the non-nullable model type) composes without null-propagation inside it.
        Expression nonNullValue = value;
        if (underlyingModelType is not null) {
            nullChecks.Add(Expression.Not(Expression.Property(value, nameof(Nullable<int>.HasValue))));
            nonNullValue = Expression.Property(value, nameof(Nullable<int>.Value));
        }
        else if (!modelType.IsValueType) {
            nullChecks.Add(Expression.ReferenceEqual(value, Expression.Constant(null, modelType)));
        }

        var isNull = nullChecks.Count == 0 ? null : nullChecks.Aggregate(Expression.OrElse);

        if (mapping.Converter is { } converter) {
            var parameterType = converter.ConvertToProviderExpression.Parameters[0].Type;
            if (nonNullValue.Type != parameterType) nonNullValue = Expression.Convert(nonNullValue, parameterType);
            nonNullValue = Expression.Invoke(converter.ConvertToProviderExpression, nonNullValue);
            if (Nullable.GetUnderlyingType(nonNullValue.Type) is not null)
                // A converter declared over nullable types cannot yield null for the non-null input we
                // feed it (EF composes null handling outside converters), so unwrap for the typed write.
                nonNullValue = Expression.Property(nonNullValue, nameof(Nullable<int>.Value));
        }

        return (isNull, nonNullValue);
    }

    internal static MemberInfo GetClrMember(IPropertyBase property) {
        return (MemberInfo?)property.PropertyInfo ?? property.FieldInfo
            ?? throw new NotSupportedException(
                $"The property '{property.DeclaringType.DisplayName()}.{property.Name}' has no CLR member to read.");
    }

    private static Expression BuildWriteCall(
        ParameterExpression importer,
        Expression providerValue,
        NpgsqlDbType? npgsqlDbType,
        string? dataTypeName,
        ParameterExpression cancellationToken) {
        return npgsqlDbType is { } dbType
            ? Expression.Call(
                importer,
                WriteAsyncWithDbTypeMethod.MakeGenericMethod(providerValue.Type),
                providerValue,
                Expression.Constant(dbType),
                cancellationToken)
            : Expression.Call(
                importer,
                WriteAsyncWithNameMethod.MakeGenericMethod(providerValue.Type),
                providerValue,
                Expression.Constant(dataTypeName!),
                cancellationToken);
    }

    // Resolve the per-column write addressing once at plan time: prefer the mapping's NpgsqlDbType
    // (exact, no per-write name lookup); mappings that are only name-addressed (mapped enums, some
    // plugin types) fall back to the facet-stripped store type name.
    private static (NpgsqlDbType? NpgsqlDbType, string? DataTypeName) ResolveWriteType(RelationalTypeMapping mapping) {
        if (mapping is Npgsql.EntityFrameworkCore.PostgreSQL.Storage.Internal.Mapping.NpgsqlTypeMapping npgsqlMapping)
            try {
                return (npgsqlMapping.NpgsqlDbType, null);
            }
            catch (InvalidOperationException) {
                // Name-addressed mapping without an NpgsqlDbType.
            }

        return (null, StripFacets(mapping.StoreType));
    }

    // "character varying(3)" → "character varying", "numeric(18,2)" → "numeric",
    // "character varying(3)[]" → "character varying[]": binary COPY resolves handlers by base type name.
    private static string StripFacets(string storeType) {
        var open = storeType.IndexOf('(');
        if (open < 0) return storeType;

        var close = storeType.IndexOf(')', open);
        var prefix = storeType[..open].TrimEnd();
        return close < 0 ? prefix : prefix + storeType[(close + 1)..];
    }

    private static readonly MethodInfo WriteNullAsyncMethod =
        typeof(NpgsqlBinaryImporter).GetMethod(nameof(NpgsqlBinaryImporter.WriteNullAsync))!;

    private static readonly MethodInfo WriteAsyncWithDbTypeMethod = GetWriteAsyncMethod(typeof(NpgsqlDbType));

    private static readonly MethodInfo WriteAsyncWithNameMethod = GetWriteAsyncMethod(typeof(string));

    private static MethodInfo GetWriteAsyncMethod(Type secondParameterType) {
        return typeof(NpgsqlBinaryImporter)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Single(m =>
                m.Name == nameof(NpgsqlBinaryImporter.WriteAsync)
                && m.IsGenericMethodDefinition
                && m.GetParameters() is [_, var second, var last]
                && second.ParameterType == secondParameterType
                && last.ParameterType == typeof(CancellationToken));
    }
}

/// <summary>
/// Plan cache keyed by model so recycled models release their plans; within a model, one plan per CLR
/// entity type.
/// </summary>
internal static class BulkCopyPlanCache {
    private static readonly ConditionalWeakTable<IModel, ConcurrentDictionary<Type, object>> Cache = new();

    public static BulkCopyPlan<TEntity> Get<TEntity>(DbContext context) where TEntity : class {
        var plans = Cache.GetValue(context.Model, static _ => new ConcurrentDictionary<Type, object>());
        return (BulkCopyPlan<TEntity>)plans.GetOrAdd(
            typeof(TEntity),
            static (_, ctx) => BulkCopyPlan<TEntity>.Create(ctx),
            context);
    }
}
