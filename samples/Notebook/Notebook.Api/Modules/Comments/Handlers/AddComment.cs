using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Notebook.Text;

namespace Notebook.Api.Modules.Comments.Handlers;

/// <summary>Adds a comment to a page, with the commenter's own mood when one is given.</summary>
[Operation("comments.add")]
[HttpEndpoint("comments")]
[AllowAnonymous]
public sealed class AddComment(CommentStore comments) : IHandler<AddComment.Command, Result<Comment>> {
    public sealed record Command(string PageSlug, RichText Body, Reaction? Mood = null) : ICommand;

    public ValueTask<Result<Comment>> HandleAsync(Command command, CancellationToken ct) {
        return ValueTask.FromResult<Result<Comment>>(comments.Add(command.PageSlug, command.Body, command.Mood));
    }
}
