using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Notebook.Text;

namespace Notebook.Api.Modules.Comments.Handlers;

/// <summary>Counts one more reaction of a kind on a comment; an unknown comment is <c>404</c>.</summary>
[Operation("comments.react")]
[HttpEndpoint("comments/reactions")]
[AllowAnonymous]
public sealed class ReactToComment(CommentStore comments) : IHandler<ReactToComment.Command, Result<Comment>> {
    public sealed record Command(Guid CommentId, Reaction Reaction) : ICommand;

    public ValueTask<Result<Comment>> HandleAsync(Command command, CancellationToken ct) {
        return ValueTask.FromResult(comments.React(command.CommentId, command.Reaction) is { } comment
            ? Result<Comment>.Success(comment)
            : AppError.NotFound($"No comment '{command.CommentId}'."));
    }
}
