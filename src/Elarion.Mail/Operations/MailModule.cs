using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Modules;

namespace Elarion.Mail.Operations;

/// <summary>
/// The Mail module (spec 0158, FR-048): the operations with which a person looks at the mails of the application and does what the package
/// never does by itself. A host has them when it names the module (<c>[assembly: OptInModules("Mail")]</c>, ADR-0317) and a SQL
/// database; each operation requires the permission of its own name, which no role holds until the host grants it, alone or through the
/// sets <c>mail:read</c> and <c>mail:operate</c> (<c>ElarionPermissionSets.Mail.Read</c>, <c>ElarionPermissionSets.Mail.Operate</c>).
/// </summary>
/// <remarks>
/// <para>
/// The operations are on the operation wire, over connections and on MCP; never an agent's own tool. They reach the mails of the store the
/// call is in; where the host keeps several stores a call in none of them, or in the application's own, which has no mails, is refused.
/// What a confidential mail says is in no answer.
/// </para>
/// <para>
/// Without the module there are no operations and no permissions for them, and the mails are sent and followed all the same.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("Mail")]
///
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("support", ElarionPermissionSets.Mail.Read)
///     .Grant("operator", ElarionPermissionSets.Mail.Operate)));
/// </code>
/// </example>
[AppModule("Mail", OptIn = true)]
[PermissionSet("read", "Look at mails",
    Description = "List the mails of the application and read one with its text, unless it is confidential. Changes nothing.",
    Permissions = [MailModule.List, MailModule.Get])]
[PermissionSet("operate", "Operate mails",
    Description = "Look at the mails, send one again that did not arrive, say of an uncertain one whether it was sent, and cancel one that waits.",
    Permissions = [MailModule.List, MailModule.Get, MailModule.SendAgain, MailModule.Settle, MailModule.Cancel])]
public static partial class MailModule {
    /// <summary>The largest page <c>mail.list</c> answers. A larger <see cref="ListMails.Size"/> is clamped to it.</summary>
    public const int MaxPageSize = 100;

    /// <summary>The operation <c>mail.list</c>, and its permission.</summary>
    public const string List = "mail.list";

    /// <summary>The operation <c>mail.get</c>, and its permission.</summary>
    public const string Get = "mail.get";

    /// <summary>The operation <c>mail.sendAgain</c>, and its permission.</summary>
    public const string SendAgain = "mail.sendAgain";

    /// <summary>The operation <c>mail.settle</c>, and its permission.</summary>
    public const string Settle = "mail.settle";

    /// <summary>The operation <c>mail.cancel</c>, and its permission.</summary>
    public const string Cancel = "mail.cancel";

    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;
}

/// <summary>The error codes of the Mail module's operations, beside those of <see cref="MailErrorCodes"/>.</summary>
public static class MailOperationErrors {
    /// <summary>No mail of the store has the id.</summary>
    public const string NotFound = "mail.not_found";

    /// <summary>A cursor that the list did not answer.</summary>
    public const string MalformedCursor = "mail.malformed_cursor";

    /// <summary>
    /// The host keeps several stores, and the call is in none of them, or in the application's own, which has no mails. Repeat it in one.
    /// </summary>
    public const string StoreRequired = "mail.store_required";

    /// <summary>The mail waits, was sent or was cancelled, so there is nothing to send again.</summary>
    public const string NotUndelivered = "mail.not_undelivered";

    /// <summary>The mail service says that the mail was sent in the meantime.</summary>
    public const string SentMeanwhile = "mail.sent_meanwhile";

    /// <summary>The mail service had the mail and does not say now what became of it, so sending it again could send it twice.</summary>
    public const string ReceiptUnknown = "mail.receipt_unknown";

    /// <summary>Only an uncertain mail can be settled.</summary>
    public const string NotUncertain = "mail.not_uncertain";
}
