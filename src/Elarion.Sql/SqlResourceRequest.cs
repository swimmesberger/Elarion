using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.Sql;

/// <summary>
/// What an <c>Allow</c> or <c>Require</c> method of a
/// <see cref="ResourceFilterAttribute{TEntity}">[ResourceFilter]</see> is asked: which rows, for which caller and
/// operation (ADR-0287). The caller is authenticated: no method is asked for one who is not.
/// </summary>
/// <typeparam name="TRecord">The record whose rows are authorized.</typeparam>
public sealed class SqlResourceRequest<TRecord> {
    private readonly string? _alias;

    internal SqlResourceRequest(ICurrentUser user, ResourceOperation operation, string? alias) {
        User = user;
        Operation = operation;
        _alias = alias;
    }

    internal string? Alias => _alias;

    /// <summary>The caller.</summary>
    public ICurrentUser User { get; }

    /// <summary>The operation asked, so a method can grant reading and answer <see cref="SqlRows.None"/> for the rest.</summary>
    public ResourceOperation Operation { get; }

    /// <summary>
    /// The column of the authorized row, named with the table or the alias the statement gives it. Use it for every column
    /// of the row: inside a subquery a bare name is taken by a column of the subquery's own table when it has one.
    /// </summary>
    /// <param name="column">The column token, <c>Contact.SqlColumns.Id</c>.</param>
    public SqlColumn<TRecord> Column(SqlColumn<TRecord> column) {
        ArgumentNullException.ThrowIfNull(column);
        return column.In(_alias);
    }

    /// <summary>
    /// The caller's user id as <typeparamref name="TKey"/>, parsed with the invariant culture; <see langword="false"/> when
    /// it is empty or no such value, and the method then answers <see cref="SqlRows.None"/>.
    /// </summary>
    /// <param name="userId">The id.</param>
    /// <typeparam name="TKey">The type the rows store a user id as.</typeparam>
    public bool TryGetUserId<TKey>([MaybeNullWhen(false)] out TKey userId) where TKey : IParsable<TKey> {
        if (!string.IsNullOrEmpty(User.UserId)) return TKey.TryParse(User.UserId, CultureInfo.InvariantCulture, out userId);

        userId = default;
        return false;
    }
}
