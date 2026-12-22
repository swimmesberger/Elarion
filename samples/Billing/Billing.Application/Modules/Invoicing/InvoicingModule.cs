using Elarion.Abstractions.Modules;

namespace Billing.Application.Modules.Invoicing;

/// <summary>A feature module — on by default; the host names it switchable, so <c>Modules:Invoicing:Enabled</c>
/// can switch it off. When disabled, its handlers, endpoints, JSON metadata, and jobs with their schedules all
/// disappear together.</summary>
[AppModule("Invoicing")]
public static partial class InvoicingModule;
