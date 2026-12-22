using System.Linq.Expressions;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>Which bulk verb a call is.</summary>
internal enum BulkWriteVerb {
    /// <summary><c>ExecuteInsertAsync</c>: every row is inserted; a violated constraint fails the call.</summary>
    Insert,

    /// <summary><c>ExecuteUpsertAsync</c>: a row whose match key is stored updates it (or is left), the others insert.</summary>
    Upsert
}

/// <summary>
/// What a call asked for, as the caller said it: the verb and what the <see cref="UpsertBuilder{TEntity}"/>
/// recorded. Immutable and not yet checked against the model; <see cref="BulkWriteValidator"/> is the one place
/// that does, before the connection is used.
/// </summary>
internal sealed record BulkWriteSpec {
    /// <summary>A plain insert.</summary>
    public static BulkWriteSpec Insert { get; } = new() { Verb = BulkWriteVerb.Insert };

    /// <summary>An upsert without configuration: match on the primary key, update every written column.</summary>
    public static BulkWriteSpec Upsert { get; } = new() { Verb = BulkWriteVerb.Upsert };

    public required BulkWriteVerb Verb { get; init; }

    /// <summary>The selectors of every <c>Match</c> call, in call order; empty means the primary key.</summary>
    public IReadOnlyList<LambdaExpression> Matches { get; init; } = [];

    /// <summary>The selectors of every <c>SetProperties</c> call, in call order.</summary>
    public IReadOnlyList<LambdaExpression> SetPropertiesLists { get; init; } = [];

    /// <summary>The selectors of every <c>SetAllExcept</c> call, in call order.</summary>
    public IReadOnlyList<LambdaExpression> SetAllExceptLists { get; init; } = [];

    /// <summary>Every <c>SetProperty</c> call, in call order.</summary>
    public IReadOnlyList<BulkSetter> Setters { get; init; } = [];

    /// <summary>The conditions of every <c>Where</c> call, <c>(stored, incoming) =&gt; bool</c>, in call order.</summary>
    public IReadOnlyList<LambdaExpression> Conditions { get; init; } = [];

    /// <summary><see langword="true"/> when <c>DoNothing()</c> was called: a matching stored row is left as it is.</summary>
    public bool DoNothing { get; init; }

    /// <summary>
    /// <see langword="true"/> for <c>ExecuteInsertReadBackAsync</c> and <c>ExecuteUpsertReadBackAsync</c>: every
    /// instance whose row was written is given its stored row's primary key and generated values.
    /// </summary>
    public bool ReadBack { get; init; }

    /// <summary><see langword="true"/> when the update set was configured at all: a list or a setter.</summary>
    public bool NamesColumns => SetPropertiesLists.Count > 0 || SetAllExceptLists.Count > 0 || Setters.Count > 0;
}

/// <summary>
/// One <c>SetProperty</c> call: the property it assigns and the value it assigns, a constant or a
/// <c>(stored, incoming) =&gt; value</c> lambda.
/// </summary>
internal sealed record BulkSetter {
    /// <summary>The property selector, <c>e =&gt; e.A</c>.</summary>
    public required LambdaExpression Property { get; init; }

    /// <summary>
    /// The constant of <c>SetProperty(property, value)</c>, in the property's model type; unused when
    /// <see cref="Value"/> is set.
    /// </summary>
    public object? Constant { get; init; }

    /// <summary>The lambda of <c>SetProperty(property, (stored, incoming) =&gt; value)</c>; <see langword="null"/> for a constant.</summary>
    public LambdaExpression? Value { get; init; }
}
