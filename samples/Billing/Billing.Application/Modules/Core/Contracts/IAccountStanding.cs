using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Results;

namespace Billing.Application.Modules.Core.Contracts;

/// <summary>The Core module's published <em>account-standing</em> policy — the domain rule that decides
/// whether a customer may be invoiced right now (e.g. their outstanding balance would exceed a credit limit).
/// This is a genuine cross-module domain call: the <c>Invoicing</c> module consults it before raising an
/// invoice, and Core owns the policy. It is published as a <c>[ModuleContract]</c> — the sanctioned way one
/// module depends on another (ADR-0002) — so Invoicing calls a stable, intent-revealing surface instead of
/// reaching into Core's internals or reimplementing the rule. The implementation stays Core-internal.
///
/// <para>Contrast with the two mechanisms it is <em>not</em>: it is not a platform <em>port</em> (that is for
/// intent-only infrastructure like sending email), and it is not framework-provided — this is bespoke billing
/// policy the app owns. Cross-cutting concerns the framework already solves (auditing via <c>[Auditable]</c>,
/// validation, authorization) never need a contract like this.</para></summary>
[ModuleContract]
public interface IAccountStanding {
    /// <summary>Returns <see cref="CreditLimitExceeded"/> when invoicing <paramref name="clientId"/> for
    /// <paramref name="amountCents"/> would breach the customer's credit limit; otherwise success. A union like a
    /// handler's result (ADR-0170): the handler that asks returns the refusal as its own declared error.</summary>
    ValueTask<Result<Unit, CreditLimitExceeded>> EnsureCanInvoiceAsync(
        Guid clientId, long amountCents, CancellationToken ct = default);
}

/// <summary>The customer's outstanding invoices plus the new amount would pass the credit limit.</summary>
/// <param name="OutstandingCents">What the customer owes now, in minor units.</param>
/// <param name="AmountCents">The amount of the refused invoice.</param>
/// <param name="LimitCents">The credit limit.</param>
[ModuleContract]
[DeclaredError("accounts.credit_limit_exceeded", ErrorKind.BusinessRule,
    Message = "The invoice would pass the customer's credit limit.")]
public sealed partial record CreditLimitExceeded(long OutstandingCents, long AmountCents, long LimitCents);
