using System.Collections.Concurrent;
using System.Data.Common;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>
/// What the read-back verbs need beyond the plan of one entity type: the version check of the <c>MERGE</c> form and
/// the names the statements give their own columns.
/// </summary>
internal static class BulkReadBack {
    /// <summary>
    /// The column that carries each source row's position, 1-based: <c>WITH ORDINALITY</c> over the arrays, a column
    /// of the staging table in the staged mechanism.
    /// </summary>
    internal const string OrdinalColumn = "elarion_ordinal";

    /// <summary>
    /// The end of the message of a failure the call finds while it reads the rows it wrote: a read-back call always
    /// runs in a transaction, and assigns nothing before it succeeded.
    /// </summary>
    internal const string FailedAfterWriting =
        "No instance was changed. A transaction of the call's own is rolled back; when the call ran in the context's " +
        "transaction, that transaction holds the written rows until it is rolled back.";

    /// <summary>The first PostgreSQL release whose <c>MERGE … RETURNING</c> exists and may name the source's columns.</summary>
    internal static readonly Version MergeReturningVersion = new(17, 0);

    /// <summary>
    /// Refuses the <c>MERGE</c> form on a server older than <see cref="MergeReturningVersion"/> (FR-027), with the
    /// server's version, the needed one, and the way out. A function of the version, so it is tested without an old
    /// server.
    /// </summary>
    internal static void EnsureMergeReturning(Version server, string entity, IEnumerable<string> generatedKey) {
        if (server >= MergeReturningVersion) return;

        throw new NotSupportedException(
            $"ExecuteInsertReadBackAsync of '{entity}' needs PostgreSQL {MergeReturningVersion.Major} or later, because " +
            $"the database generates its key ({string.Join(", ", generatedKey)}) and nothing else in a returned row " +
            "names the instance it came from: the call matches them through MERGE … RETURNING, which PostgreSQL " +
            $"{MergeReturningVersion.Major} introduced. The server is PostgreSQL {server}. Assign the key in the " +
            "application (for example a version 7 Guid), so that rows are matched by it, or upgrade the server. " +
            "Nothing was written.");
    }
}

/// <summary>
/// The read-back plan of one entity type, compiled once and kept with its <see cref="BulkCopyPlan{TEntity}"/>: the
/// columns a read-back returns (the primary key first, then every column the insert leaves to the database), one
/// compiled reader and one compiled setter per column, and whether the database generates the key.
/// </summary>
/// <remarks>
/// Like the copy plan, it compiles expression trees and makes closed generic types at run time once per entity type
/// (<c>LambdaExpression.Compile</c>, <c>Type.MakeGenericType</c>), which trimming and NativeAOT do not
/// support; EF Core does not support them either.
/// </remarks>
internal sealed class BulkReadBackPlan<TEntity> where TEntity : class {
    private static readonly MethodInfo GetFieldValueMethod =
        typeof(DbDataReader).GetMethod(nameof(DbDataReader.GetFieldValue), [typeof(int)])!;

    private static readonly MethodInfo IsDbNullMethod =
        typeof(DbDataReader).GetMethod(nameof(DbDataReader.IsDBNull), [typeof(int)])!;

    private static readonly MethodInfo NullForMethod =
        typeof(BulkReadBackPlan<TEntity>).GetMethod(nameof(NullFor), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly ConcurrentDictionary<string, Func<TEntity, bool>?> _nullChecks = new(StringComparer.Ordinal);

    private BulkInsertTarget Target { get; init; } = null!;

    /// <summary>The returned columns, in the order of the statement's <c>RETURNING</c> list; empty with a <see cref="Refusal"/>.</summary>
    public required BulkReadBackColumn<TEntity>[] Columns { get; init; }

    /// <summary>The primary key's columns (store names), the key an insert whose key the application assigns matches on.</summary>
    public required IReadOnlyList<string> PrimaryKeyColumns { get; init; }

    /// <summary>The primary key's properties whose column the database generates; empty when the application assigns it.</summary>
    public required IReadOnlyList<string> GeneratedKeyProperties { get; init; }

    /// <summary>Why the type cannot be read back (a returned property the plan cannot assign); <see langword="null"/> when it can.</summary>
    public required string? Refusal { get; init; }

    public static BulkReadBackPlan<TEntity> Create(BulkInsertTarget target, ISqlGenerationHelper sqlHelper) {
        var entityType = target.EntityType;
        var entity = entityType.DisplayName();
        var primaryKey = entityType.FindPrimaryKey()?.Properties ?? [];

        // The primary key first (written or generated), then every other generated column.
        var returned = new List<BulkInsertColumn>();
        foreach (var property in primaryKey)
            if ((target.Columns.FirstOrDefault(c => c.Property == property) ??
                 target.GeneratedColumns.FirstOrDefault(c => c.Property == property)) is { } keyColumn)
                returned.Add(keyColumn);
        returned.AddRange(target.GeneratedColumns.Where(c => !returned.Contains(c)));

        var refusal = OrdinalCollision(target, entity) ??
                      returned.Select(c => RefusalOf(c, entity)).FirstOrDefault(r => r is not null);
        return new BulkReadBackPlan<TEntity> {
            Target = target,
            Columns = refusal is null
                ? [.. returned.Select(c => BuildColumn(c, sqlHelper.DelimitIdentifier(c.ColumnName), entity))]
                : [],
            PrimaryKeyColumns = [.. primaryKey.Select(p => p.GetColumnName(target.StoreObject)!)],
            GeneratedKeyProperties = [
                .. primaryKey.Where(p => target.Columns.All(c => c.Property != p)).Select(p => p.Name)
            ],
            Refusal = refusal
        };
    }

    /// <summary>
    /// A compiled check of whether an instance's value of the written column <paramref name="columnName"/> is null,
    /// compiled on first use; <see langword="null"/> when the column's value never is.
    /// </summary>
    public Func<TEntity, bool>? NullCheck(string columnName) {
        return _nullChecks.GetOrAdd(columnName, static (name, target) => {
            var column = target.Columns.First(c => c.ColumnName == name);
            var entity = Expression.Parameter(typeof(TEntity), "entity");
            var (isNull, _) = BulkCopyPlan<TEntity>.BuildProviderValue(column, column.Property.GetRelationalTypeMapping(),
                entity);
            return isNull is null ? null : Expression.Lambda<Func<TEntity, bool>>(isNull, entity).Compile();
        }, Target);
    }

    // The read-back's source rows carry the written columns and the ordinal side by side (the staging table, the
    // arrays' column list), so a written column of the ordinal's name would be the same column twice.
    private static string? OrdinalCollision(BulkInsertTarget target, string entity) {
        if (target.Columns.FirstOrDefault(c => c.ColumnName == BulkReadBack.OrdinalColumn) is not { } column)
            return null;

        var path = string.Join(".", [.. column.ComplexPath.Select(c => c.Name), column.Property.Name]);
        return $"'{entity}.{path}' is stored in a column named '{BulkReadBack.OrdinalColumn}', the name the read-back " +
               "gives the position of each source row. Map the property to another column name, or write with " +
               "ExecuteInsertAsync or ExecuteUpsertAsync, which read nothing back.";
    }

    // A returned value is assigned through the member EF Core itself would set (its access mode), and through every
    // complex property on the way that is a struct, whose copy is written back.
    private static string? RefusalOf(BulkInsertColumn column, string entity) {
        var path = string.Join(".", [.. column.ComplexPath.Select(c => c.Name), column.Property.Name]);
        foreach (var step in column.ComplexPath)
            if (BulkCopyPlan<TEntity>.GetClrMember(step) is var member && MemberType(member).IsValueType &&
                WritableMember(step) is null)
                return Refused(step.Name);

        return WritableMember(column.Property) is null ? Refused(column.Property.Name) : null;

        string Refused(string member) {
            return $"'{entity}.{path}' is read back (the primary key, or a value the database generates), but " +
                   $"'{member}' has no setter or writable field the read-back could assign. Give it a setter (an init " +
                   "accessor will do), or insert with ExecuteInsertAsync, which reads nothing back.";
        }
    }

    private static MemberInfo? WritableMember(IPropertyBase property) {
        var field = property.FieldInfo is { IsInitOnly: false } f ? f : null;
        var setter = property.PropertyInfo is { SetMethod: not null } p ? p : null;
        return property.GetPropertyAccessMode() switch {
            PropertyAccessMode.Field => field,
            PropertyAccessMode.Property => setter,
            PropertyAccessMode.PreferField => (MemberInfo?)field ?? setter,
            _ => (MemberInfo?)setter ?? field
        };
    }

    private static Type MemberType(MemberInfo member) {
        return member is PropertyInfo property ? property.PropertyType : ((FieldInfo)member).FieldType;
    }

    private static BulkReadBackColumn<TEntity> BuildColumn(BulkInsertColumn column, string delimited, string entity) {
        var property = column.Property;
        var modelType = property.ClrType;
        var mapping = property.GetRelationalTypeMapping();

        // Read the provider value as the provider's own CLR type, then convert it as EF Core's materializer does.
        var reader = Expression.Parameter(typeof(DbDataReader), "reader");
        var ordinal = Expression.Parameter(typeof(int), "ordinal");
        var converter = mapping.Converter;
        var providerType = converter?.ProviderClrType ?? mapping.ClrType;
        providerType = Nullable.GetUnderlyingType(providerType) ?? providerType;
        Expression value = Expression.Call(reader, GetFieldValueMethod.MakeGenericMethod(providerType), ordinal);
        if (converter is not null) {
            var parameterType = converter.ConvertFromProviderExpression.Parameters[0].Type;
            if (value.Type != parameterType) value = Expression.Convert(value, parameterType);
            value = Expression.Invoke(converter.ConvertFromProviderExpression, value);
        }

        if (value.Type != modelType) value = Expression.Convert(value, modelType);
        var canHoldNull = !modelType.IsValueType || Nullable.GetUnderlyingType(modelType) is not null;
        Expression whenNull = canHoldNull
            ? Expression.Default(modelType)
            : Expression.Call(NullForMethod.MakeGenericMethod(modelType), Expression.Constant(
                $"The database returned NULL for '{entity}.{property.Name}' (column {column.ColumnName}), whose type " +
                $"'{modelType.Name}' cannot hold null. " + BulkReadBack.FailedAfterWriting));
        var read = Expression.Lambda(
                typeof(Func<,,>).MakeGenericType(typeof(DbDataReader), typeof(int), modelType),
                Expression.Condition(Expression.Call(reader, IsDbNullMethod, ordinal), whenNull, value),
                reader, ordinal)
            .Compile();

        var instance = Expression.Parameter(typeof(TEntity), "entity");
        var assigned = Expression.Parameter(modelType, "value");
        var assign = Expression.Lambda(
                typeof(Action<,>).MakeGenericType(typeof(TEntity), modelType),
                AssignThrough(instance, column.ComplexPath, 0, WritableMember(property)!, assigned),
                instance, assigned)
            .Compile();

        return (BulkReadBackColumn<TEntity>)Activator.CreateInstance(
            typeof(BulkReadBackColumn<,>).MakeGenericType(typeof(TEntity), modelType), delimited, read, assign)!;
    }

    // instance.c1.c2.leaf = value, where a null complex property on the way leaves nothing to assign, and a struct on
    // the way is copied, assigned and written back.
    private static Expression AssignThrough(
        Expression instance,
        IReadOnlyList<IComplexProperty> path,
        int depth,
        MemberInfo leaf,
        Expression value) {
        if (depth == path.Count) {
            var memberType = MemberType(leaf);
            return Expression.Assign(Expression.MakeMemberAccess(instance, leaf),
                value.Type == memberType ? value : Expression.Convert(value, memberType));
        }

        var step = path[depth];
        var read = Expression.MakeMemberAccess(instance, BulkCopyPlan<TEntity>.GetClrMember(step));
        var local = Expression.Variable(read.Type, step.Name);
        if (Nullable.GetUnderlyingType(read.Type) is { } underlying) {
            var inner = Expression.Variable(underlying, step.Name + "Value");
            return Expression.Block([local, inner],
                Expression.Assign(local, read),
                Expression.IfThen(Expression.Property(local, nameof(Nullable<int>.HasValue)),
                    Expression.Block(
                        Expression.Assign(inner, Expression.Property(local, nameof(Nullable<int>.Value))),
                        AssignThrough(inner, path, depth + 1, leaf, value),
                        Expression.Assign(Expression.MakeMemberAccess(instance, WritableMember(step)!),
                            Expression.Convert(inner, read.Type)))));
        }

        if (read.Type.IsValueType)
            return Expression.Block([local],
                Expression.Assign(local, read),
                AssignThrough(local, path, depth + 1, leaf, value),
                Expression.Assign(Expression.MakeMemberAccess(instance, WritableMember(step)!), local));

        return Expression.Block([local],
            Expression.Assign(local, read),
            Expression.IfThen(Expression.ReferenceNotEqual(local, Expression.Constant(null, read.Type)),
                AssignThrough(local, path, depth + 1, leaf, value)));
    }

    private static T NullFor<T>(string message) {
        throw new InvalidOperationException(message);
    }
}

/// <summary>One returned column: its delimited name, and the buffer a call reads it into.</summary>
internal abstract class BulkReadBackColumn<TEntity> where TEntity : class {
    protected BulkReadBackColumn(string delimitedName) {
        DelimitedName = delimitedName;
    }

    /// <summary>The delimited column name, as the <c>RETURNING</c> list names it.</summary>
    public string DelimitedName { get; }

    /// <summary>A buffer of one value per instance of a call.</summary>
    public abstract BulkReadBackValues<TEntity> Allocate(int count);
}

/// <summary>The values one call read for one column, held until the call has succeeded.</summary>
internal abstract class BulkReadBackValues<TEntity> where TEntity : class {
    /// <summary>Reads the column at <paramref name="ordinal"/> of the current row, converted to the model value.</summary>
    public abstract void Read(DbDataReader reader, int ordinal, int slot);

    /// <summary>Assigns the value read for <paramref name="slot"/> to its instance.</summary>
    public abstract void Assign(int slot, TEntity entity);
}

/// <summary>A returned column whose model value is a <typeparamref name="TValue"/>, read and assigned without boxing.</summary>
internal sealed class BulkReadBackColumn<TEntity, TValue>(
    string delimitedName,
    Func<DbDataReader, int, TValue> read,
    Action<TEntity, TValue> assign)
    : BulkReadBackColumn<TEntity>(delimitedName)
    where TEntity : class {
    public override BulkReadBackValues<TEntity> Allocate(int count) {
        return new Values(new TValue[count], read, assign);
    }

    private sealed class Values(TValue[] values, Func<DbDataReader, int, TValue> read, Action<TEntity, TValue> assign)
        : BulkReadBackValues<TEntity> {
        public override void Read(DbDataReader reader, int ordinal, int slot) {
            values[slot] = read(reader, ordinal);
        }

        public override void Assign(int slot, TEntity entity) {
            assign(entity, values[slot]);
        }
    }
}

/// <summary>
/// What one read-back call read: for each returned row, the instance it belongs to (by the source position the row
/// carries in its first column) and its values. Nothing is assigned until <see cref="Assign"/>, which the call runs
/// only after its statement and, for a transaction of its own, the commit succeeded.
/// </summary>
internal sealed class BulkReadBackBuffer<TEntity> where TEntity : class {
    private readonly TEntity[] _instances;
    private readonly BulkReadBackValues<TEntity>[] _values;
    private readonly bool[] _read;
    private readonly string _what;

    public BulkReadBackBuffer(TEntity[] instances, BulkReadBackColumn<TEntity>[] columns, string what) {
        _instances = instances;
        _values = [.. columns.Select(c => c.Allocate(instances.Length))];
        _read = new bool[instances.Length];
        _what = what;
    }

    /// <summary>The number of rows read, which is the number of rows written.</summary>
    public long Rows { get; private set; }

    public void Read(DbDataReader reader) {
        // The ordinal is NULL when a written row matched no source row on the key, which only a key the database
        // compares otherwise than its unique index could cause; and a source row matched twice means two written
        // rows share its key, which a filtered unique index allows for rows it does not cover. Either way the
        // instances cannot be told apart, so the call fails, and its transaction is rolled back.
        if (reader.IsDBNull(0)) throw Ambiguous("a written row matched no instance");

        var ordinal = reader.GetInt64(0);
        if (ordinal < 1 || ordinal > _instances.Length || _read[ordinal - 1])
            throw Ambiguous("two written rows matched the same instance");

        var slot = (int)(ordinal - 1);
        for (var i = 0; i < _values.Length; i++) _values[i].Read(reader, i + 1, slot);
        _read[slot] = true;
        Rows++;
    }

    public void Assign() {
        for (var slot = 0; slot < _instances.Length; slot++) {
            if (!_read[slot]) continue;
            foreach (var column in _values) column.Assign(slot, _instances[slot]);
        }
    }

    private InvalidOperationException Ambiguous(string what) {
        return new InvalidOperationException(
            $"The read-back of {_what} cannot tell which instance a written row belongs to: {what}. Rows are matched " +
            "on the key, so every instance needs a key value no other instance of the call shares in the table's " +
            "unique index. " + BulkReadBack.FailedAfterWriting);
    }
}
