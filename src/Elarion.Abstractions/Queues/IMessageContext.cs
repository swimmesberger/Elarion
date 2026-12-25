namespace Elarion.Abstractions.Queues;

/// <summary>Tells a handler which message its scope handles (ADR-0268), as <c>IJobContext</c> does for a job.</summary>
/// <example>
/// <code>
/// [NoTransaction]
/// public sealed class MailSender(IMail mail, IMessageContext message) : IHandler&lt;SendMail&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(SendMail m, CancellationToken ct) {
///         await mail.SendAsync(m.To, m.Text, idempotencyKey: message.Id.ToString("N"), ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
public interface IMessageContext {
    /// <summary>The id of the one message; <see langword="null"/> in a batch and outside a queue.</summary>
    Guid? MessageId { get; }

    /// <summary>The id of the one message, the same in every attempt: the key to send to another system.</summary>
    /// <exception cref="InvalidOperationException">The scope handles no single message.</exception>
    Guid Id => MessageId ?? throw new InvalidOperationException(
        "IMessageContext.Id was read where there is no single message: in a batch, whose ids Batch<T>.IdOf(index) answers, "
        + "or in a handler that no queue called. A handler that also runs outside a queue reads MessageId.");

    /// <summary>Which attempt this is, starting at 1; the highest of a batch, and 0 outside a queue.</summary>
    int Attempt { get; }
}
