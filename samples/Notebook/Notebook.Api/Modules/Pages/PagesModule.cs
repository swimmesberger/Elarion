using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Notebook.Text;

namespace Notebook.Api.Modules.Pages;

/// <summary>
/// The pages of the notebook, each a title and a body of formatted text. The module's generated JSON metadata
/// (<c>PagesModuleElarionJsonMetadata</c>) describes <see cref="Page"/> and the requests of its handlers, but not
/// <see cref="RichText"/> or anything it reaches: those come from the shared metadata of Notebook.Text.
/// </summary>
[AppModule("Pages")]
public static partial class PagesModule;

/// <summary>A page as stored: the body is formatted text of the shared kernel.</summary>
public sealed record Page(string Slug, string Title, RichText Body, int Revision);

/// <summary>The pages, in memory; a save replaces the page and counts its revision up.</summary>
[Service(Scope = ServiceScope.Singleton)]
public sealed class PageStore {
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Page> _pages = new(StringComparer.Ordinal);

    public Page Save(string slug, string title, RichText body) {
        lock (_lock) {
            var revision = _pages.TryGetValue(slug, out var current) ? current.Revision + 1 : 1;
            var page = new Page(slug, title, body, revision);
            _pages[slug] = page;
            return page;
        }
    }

    public Page? Find(string slug) {
        lock (_lock) {
            return _pages.GetValueOrDefault(slug);
        }
    }
}
