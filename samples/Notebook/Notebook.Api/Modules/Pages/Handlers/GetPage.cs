using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;

namespace Notebook.Api.Modules.Pages.Handlers;

/// <summary>One page by its slug; an unknown slug is <c>404</c>.</summary>
[Operation("pages.get")]
[HttpEndpoint("pages/{slug}")]
[AllowAnonymous]
public sealed class GetPage(PageStore pages) : IHandler<GetPage.Query, Result<Page>> {
    public sealed record Query(string Slug) : IQuery;

    public ValueTask<Result<Page>> HandleAsync(Query query, CancellationToken ct) {
        return ValueTask.FromResult(pages.Find(query.Slug) is { } page
            ? Result<Page>.Success(page)
            : AppError.NotFound($"No page '{query.Slug}'."));
    }
}
