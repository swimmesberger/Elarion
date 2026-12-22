using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Notebook.Text;

namespace Notebook.Api.Modules.Pages.Handlers;

/// <summary>Writes a page: a new slug creates it at revision 1, a known one replaces it and counts the revision up.</summary>
[Operation("pages.save")]
[HttpEndpoint(HttpVerb.Put, "pages")]
[AllowAnonymous]
public sealed class SavePage(PageStore pages) : IHandler<SavePage.Command, Result<Page>> {
    public sealed record Command(
        string Slug,
        [property: Description("The page's title, as its heading shows it.")]
        [property: StringLength(120, MinimumLength = 1)]
        string Title,
        RichText Body) : ICommand;

    public ValueTask<Result<Page>> HandleAsync(Command command, CancellationToken ct) {
        return ValueTask.FromResult<Result<Page>>(pages.Save(command.Slug, command.Title, command.Body));
    }
}
