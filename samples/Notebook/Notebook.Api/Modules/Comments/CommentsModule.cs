using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Notebook.Text;

namespace Notebook.Api.Modules.Comments;

/// <summary>
/// The comments on the notebook's pages, each a body of formatted text and the readers' reactions. Like the Pages module,
/// it reaches <see cref="RichText"/> and leaves it out of its own generated metadata
/// (<c>CommentsModuleElarionJsonMetadata</c>); it also reaches <see cref="Reaction"/> as a nullable and as a dictionary
/// key, both resolved through the shared metadata of Notebook.Text.
/// </summary>
[AppModule("Comments")]
public static partial class CommentsModule;

/// <summary>A comment on the page with <see cref="PageSlug"/>, with the number of readers who reacted each way.</summary>
public sealed record Comment(
    Guid Id,
    string PageSlug,
    RichText Body,
    Reaction? Mood,
    IReadOnlyDictionary<Reaction, int> Reactions);

/// <summary>The comments, in memory, in the order they were added.</summary>
[Service(Scope = ServiceScope.Singleton)]
public sealed class CommentStore {
    private readonly Lock _lock = new();
    private readonly List<Comment> _comments = [];

    public Comment Add(string pageSlug, RichText body, Reaction? mood) {
        var comment = new Comment(Guid.CreateVersion7(), pageSlug, body, mood, new Dictionary<Reaction, int>());
        lock (_lock) {
            _comments.Add(comment);
        }

        return comment;
    }

    public Comment? React(Guid id, Reaction reaction) {
        lock (_lock) {
            var index = _comments.FindIndex(comment => comment.Id == id);
            if (index < 0) return null;

            var comment = _comments[index];
            var reactions = new Dictionary<Reaction, int>(comment.Reactions);
            reactions[reaction] = reactions.GetValueOrDefault(reaction) + 1;
            return _comments[index] = comment with { Reactions = reactions };
        }
    }

    public List<Comment> OnPage(string pageSlug) {
        lock (_lock) {
            return _comments.FindAll(comment => comment.PageSlug == pageSlug);
        }
    }
}
