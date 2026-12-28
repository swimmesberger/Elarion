using System.Collections;
using System.Linq.Expressions;
using Elarion.Abstractions.Authorization;

namespace Elarion.EntityFrameworkCore.Authorization;

/// <summary>
/// Names a set of the store a query runs against, without holding the store (ADR-0131): a placeholder a rule can be
/// composed over once, in a static field, and that the store's query provider replaces with its own set when the query
/// is compiled.
/// </summary>
/// <remarks>
/// <para>
/// A rule that reads another set (the owners of a <c>(kind, id)</c> pointer, the links of a row) otherwise captures a
/// <c>DbContext</c>, so it has to be built per scope and every caller has to pass the context along. With a placeholder
/// the rule is a value like any other: <c>QueryAuthorizers.Via(QuerySets.Of&lt;Contact&gt;(), …)</c>, or
/// <c>QuerySets.Of&lt;Link&gt;().Any(…)</c> inside a <c>Rows</c> or <c>ForUser</c> expression.
/// </para>
/// <para>
/// Entity Framework Core resolves it when the context's options call <c>UseElarionQuerySets()</c>
/// (<c>Elarion.EntityFrameworkCore</c>). A placeholder that reaches a provider which does not resolve it fails when
/// it is enumerated, with a message that says so; LINQ to Objects is such a provider, so a rule tested against
/// in-memory rows is given the rows themselves.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // A task about a contact is visible to whoever may read that contact; the rule is one static value.
/// public static readonly IQueryAuthorizer&lt;TaskItem&gt; Access = QueryAuthorizers.Via&lt;TaskItem, Contact&gt;(
///     QuerySets.Of&lt;Contact&gt;(),
///     (task, contact) =&gt; task.ContactId == contact.Id,
///     ContactAccess.Rule);
/// </code>
/// </example>
public static class QuerySets {
    /// <summary>The queried store's set of <typeparamref name="T"/>, with the store's query filters.</summary>
    /// <typeparam name="T">The entity type.</typeparam>
    public static IQueryable<T> Of<T>()
        where T : class {
        return Placeholder<T>.Filtered;
    }

    /// <summary>
    /// The queried store's set of <typeparamref name="T"/> without the store's query filters (soft-deleted or
    /// archived rows included). Entity Framework Core lifts query filters for the whole query such a set is part of.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    public static IQueryable<T> Unfiltered<T>()
        where T : class {
        return Placeholder<T>.Unfiltered;
    }

    /// <summary>
    /// Replaces every placeholder in <paramref name="expression"/> with the set <paramref name="source"/> answers for
    /// it. A query provider integration calls this on the query before it is compiled.
    /// </summary>
    /// <param name="expression">The query expression.</param>
    /// <param name="source">The store's sets.</param>
    /// <returns><paramref name="expression"/> itself when it holds no placeholder.</returns>
    public static Expression Resolve(Expression expression, IQuerySetSource source) {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(source);
        return new Resolver(source).Visit(expression);
    }

    private interface IPlaceholder {
        IQueryable Resolve(IQuerySetSource source);
    }

    // One instance per entity type and kind, so the same rule yields the same expression tree on every call and a
    // provider's compiled-query cache finds it again.
    private sealed class Placeholder<T> : IOrderedQueryable<T>, IQueryProvider, IPlaceholder
        where T : class {
        public static readonly Placeholder<T> Filtered = new(false);
        public static readonly Placeholder<T> Unfiltered = new(true);

        private readonly bool _unfiltered;

        private Placeholder(bool unfiltered) {
            _unfiltered = unfiltered;
            Expression = new PlaceholderExpression(this, typeof(IQueryable<T>));
        }

        public Type ElementType => typeof(T);

        public Expression Expression { get; }

        public IQueryProvider Provider => this;

        public IQueryable Resolve(IQuerySetSource source) {
            return _unfiltered ? source.Unfiltered<T>() : source.Set<T>();
        }

        public IEnumerator<T> GetEnumerator() {
            throw Unresolved();
        }

        IEnumerator IEnumerable.GetEnumerator() {
            throw Unresolved();
        }

        public IQueryable CreateQuery(Expression expression) {
            throw Unresolved();
        }

        public IQueryable<TElement> CreateQuery<TElement>(Expression expression) {
            throw Unresolved();
        }

        public object Execute(Expression expression) {
            throw Unresolved();
        }

        public TResult Execute<TResult>(Expression expression) {
            throw Unresolved();
        }

        public override string ToString() {
            return $"QuerySets.{(_unfiltered ? "Unfiltered" : "Of")}<{typeof(T).Name}>()";
        }

        private InvalidOperationException Unresolved() {
            return new InvalidOperationException(
                $"{this} stands for the set of {typeof(T).Name} of the store a query runs against and was not resolved. "
                + "Entity Framework Core resolves it when the DbContext options call UseElarionQuerySets(). A provider "
                + "that does not resolve placeholders (LINQ to Objects) must be given the set itself.");
        }
    }

    // The placeholder as a node of its own. A constant holding the placeholder would be its own expression, which a
    // provider that prints or inlines a queryable's expression follows without end.
    private sealed class PlaceholderExpression(IPlaceholder placeholder, Type type) : Expression {
        public IPlaceholder Placeholder => placeholder;

        public override ExpressionType NodeType => ExpressionType.Extension;

        public override Type Type => type;

        public override bool CanReduce => true;

        // What a compiler that knows no extension nodes (LINQ to Objects) runs: the placeholder itself, which fails
        // with its own message when it is enumerated.
        public override Expression Reduce() {
            return Constant(placeholder, type);
        }

        // Visitors pass the node through unreduced, so it reaches the provider's resolver as it is.
        protected override Expression VisitChildren(ExpressionVisitor visitor) {
            return this;
        }

        // A provider that cannot translate the node prints it in its own error, so the print carries the fix.
        public override string ToString() {
            return $"{placeholder} /* unresolved placeholder: call UseElarionQuerySets() on the DbContext options */";
        }
    }

    private sealed class Resolver(IQuerySetSource source) : ExpressionVisitor {
        protected override Expression VisitExtension(Expression node) {
            return node is PlaceholderExpression { Placeholder: var placeholder }
                ? placeholder.Resolve(source).Expression
                : base.VisitExtension(node);
        }

        // A placeholder a provider's parameter extraction evaluated and kept as a constant.
        protected override Expression VisitConstant(ConstantExpression node) {
            return node.Value is IPlaceholder placeholder ? placeholder.Resolve(source).Expression : node;
        }

        // A placeholder written inside a rule's lambda that the provider has not evaluated yet.
        protected override Expression VisitMethodCall(MethodCallExpression node) {
            if (node.Method.DeclaringType == typeof(QuerySets) && node.Arguments.Count == 0
                && node.Method.Invoke(null, null) is IPlaceholder placeholder)
                return placeholder.Resolve(source).Expression;

            return base.VisitMethodCall(node);
        }
    }
}

/// <summary>The sets of one store, for <see cref="QuerySets.Resolve"/>.</summary>
public interface IQuerySetSource {
    /// <summary>The store's set of <typeparamref name="T"/>, with its query filters.</summary>
    IQueryable<T> Set<T>()
        where T : class;

    /// <summary>The store's set of <typeparamref name="T"/> without its query filters.</summary>
    IQueryable<T> Unfiltered<T>()
        where T : class;
}
