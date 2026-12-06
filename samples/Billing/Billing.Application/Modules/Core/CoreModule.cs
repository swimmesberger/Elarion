using Elarion.Abstractions.Modules;

namespace Billing.Application.Modules.Core;

/// <summary>The foundation module. The host does not name it in <c>[assembly: SwitchableModules]</c>, so it is
/// always on, and because <c>Invoicing</c> injects its credit policy it initializes first: the dependency is derived
/// from the injection, not declared. It owns shared domain capabilities other modules build on — such as the
/// account-standing (credit) policy, published as a <c>[ModuleContract]</c> that <c>Invoicing</c> consults before
/// raising an invoice.</summary>
[AppModule("Core")]
public static partial class CoreModule;
