namespace Elarion.Sql;

/// <summary>
/// Marks the version of a keyed <see cref="SqlRecordAttribute">[SqlRecord]</see> type: the column that makes a lost
/// update visible (ADR-0137). <c>UpdateAsync(row)</c> and <c>DeleteAsync(row)</c> affect the stored row only when
/// its version equals the row's; a row changed in between is answered with a conflict error with the code
/// <c>concurrency.conflict</c>, and a row that no longer exists with a not-found error.
/// </summary>
/// <remarks>
/// <para>
/// A version is either an <see cref="int"/> or <see cref="long"/> the key statements increment by one on every
/// change, or a value the database maintains, marked <see cref="SqlGeneratedAttribute">[SqlGenerated]</see> as
/// well. On PostgreSQL the system column <c>xmin</c> is such a version: map it as
/// <c>[SqlColumn("xmin")] [SqlVersion] [SqlGenerated] public uint Version { get; init; }</c> (under
/// <c>[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]</c>, which binds a <see cref="uint"/> as
/// <c>xid</c>).
/// </para>
/// <para>
/// One property per record may carry it, the record must have a <see cref="SqlKeyAttribute">[SqlKey]</see>, and the
/// version may not be part of the key (<c>ELSQL014</c>); a version that is not generated must be an
/// <see cref="int"/> or <see cref="long"/> (<c>ELSQL015</c>). A record with a version has <c>UpdateAsync(row)</c>
/// and no <c>OverwriteAsync</c> or <c>UpsertAsync</c>.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SqlVersionAttribute : Attribute;
