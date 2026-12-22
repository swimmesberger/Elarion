using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;

namespace Notebook.Api.Modules.Comments.Handlers;

/// <summary>The comments on a page, in the order they were added.</summary>
[Operation("comments.list")]
[HttpEndpoint("pages/{pageSlug}/comments")]
[AllowAnonymous]
public sealed class ListComments(CommentStore comments) : IHandler<ListComments.Query, Result<List<Comment>>> {
    public sealed record Query(string PageSlug) : IQuery;

    public ValueTask<Result<List<Comment>>> HandleAsync(Query query, CancellationToken ct) {
        return ValueTask.FromResult<Result<List<Comment>>>(comments.OnPage(query.PageSlug));
    }
}
