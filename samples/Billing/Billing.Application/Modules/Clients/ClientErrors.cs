using Elarion.Abstractions;

namespace Billing.Application.Modules.Clients;

/// <summary>
/// No client of the current account has the id: a declared error (ADR-0170). A handler names it as a case of its result,
/// so the operation's contract, the schema and the generated client carry the code and the id, and a caller in process
/// switches over it.
/// </summary>
[DeclaredError("clients.not_found", ErrorKind.NotFound, Message = "The client does not exist.")]
public sealed partial record ClientNotFound(Guid ClientId);

/// <summary>The current account already has a client with the email.</summary>
[DeclaredError("clients.email_taken", ErrorKind.Conflict, Message = "A client with this email already exists.")]
public sealed partial record ClientEmailTaken(string Email);
