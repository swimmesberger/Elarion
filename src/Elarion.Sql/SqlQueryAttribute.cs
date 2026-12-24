using System.Diagnostics.CodeAnalysis;

namespace Elarion.Sql;

/// <summary>
/// Declares a query (ADR-0194): plain SQL with <c>@name</c> placeholders on a <c>static partial</c> method, whose body
/// the generator writes. The text is fixed when the project builds, each placeholder binds the method's parameter of
/// that name with its own type, and the rows are read into the SQL record the method answers.
/// </summary>
/// <remarks>
/// <para>
/// The method is <c>static partial</c> in a <c>partial</c> type, kept in the handler that runs it, or in its module
/// when several handlers run it; no interface, no repository. Its first parameter is the session
/// (<see cref="ISqlStatementSession"/>), its last may be a <see cref="CancellationToken"/>, and every other parameter is
/// named by a placeholder: one value, or a collection bound as one array. It answers <c>Task&lt;List&lt;T&gt;&gt;</c> (every row), <c>Task&lt;T?&gt;</c> (one
/// row or <see langword="null"/>; more than one throws) or <c>Task&lt;int&gt;</c> (the rows changed), or the same as
/// <see cref="ValueTask{TResult}"/>, where <c>T</c> is a <see cref="SqlRecordAttribute">[SqlRecord]</see>.
/// </para>
/// <para>
/// A method that takes a <see cref="SqlBatch"/> instead of the session adds the query to that batch and sends nothing
/// (spec 0103). It answers a <see cref="SqlBatchResult{T}"/> of the same <c>T</c>, or a <see cref="SqlBatchResult"/> for a
/// statement run for its effect, and takes no cancellation token.
/// </para>
/// <para>
/// A declared query is a fixed-text statement: <c>db snapshot</c> describes it and the build checks it and its record
/// against the description (<c>ELSQL037</c>–<c>ELSQL041</c>). A placeholder without a parameter, or a parameter no
/// placeholder names, is <c>ELSQL069</c>; a method the generator cannot implement is <c>ELSQL070</c>; positional
/// placeholders or two statements are <c>ELSQL071</c>.
/// </para>
/// <para>
/// A parameter of type <c>T[]</c>, <see cref="List{T}"/>, <see cref="IReadOnlyList{T}"/> or
/// <see cref="IReadOnlyCollection{T}"/> is bound as one PostgreSQL array (spec 0102), its elements as single values are:
/// <c>id = ANY(@ids)</c>, <c>status &lt;&gt; ALL(@statuses)</c>, <c>unnest(@ids)</c>. An empty collection is an empty
/// array, and a nullable one makes an optional filter. The text never follows its length, so <c>IN (@ids)</c> is
/// <c>ELSQL078</c>. A provider without array parameters throws <see cref="NotSupportedException"/> when the query is
/// called, or when the batch it was added to runs.
/// </para>
/// <para>
/// An optional filter, a parenthesised group <c>(@p IS NULL OR condition)</c> where <c>p</c> is a nullable parameter, is
/// folded when the project builds (spec 0044): for every combination of such parameters being null or not, the
/// generator writes a query variant with each filter replaced by <c>(TRUE)</c> or by its condition, and the call runs
/// the variant that matches its values. Each variant means what the declared SQL means and is described, checked and
/// planned on its own. More than five such parameters is <c>ELSQL072</c> and runs the SQL as one text; a null test the
/// generator does not fold is <c>ELSQL073</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed partial class ListOpenOrders(ISqlSession db) : IHandler&lt;ListOpenOrders.Query, Result&lt;List&lt;OrderRow&gt;&gt;&gt; {
///     [SqlQuery("""
///         SELECT id, customer_id, status, total, created_at
///         FROM orders
///         WHERE customer_id = @customerId AND status = @status
///         ORDER BY created_at DESC
///         """)]
///     private static partial Task&lt;List&lt;OrderRow&gt;&gt; OpenOrdersAsync(
///         ISqlStatementSession db, CustomerId customerId, OrderStatus status, CancellationToken ct);
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SqlQueryAttribute([StringSyntax("Sql")] string sql) : Attribute {
    /// <summary>The query, as the database takes it, with <c>@name</c> placeholders.</summary>
    public string Sql { get; } = sql;

    /// <summary>
    /// Whether optional filters, <c>(@p IS NULL OR condition)</c> with <c>p</c> a nullable parameter, are folded into a
    /// query variant per combination of nulls (spec 0044). <see langword="true"/> by default; <see langword="false"/>
    /// runs the SQL as one text, as written.
    /// </summary>
    public bool FoldOptionalFilters { get; set; } = true;
}
