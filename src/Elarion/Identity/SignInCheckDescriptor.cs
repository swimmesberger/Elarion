using Elarion.Abstractions.Identity;

namespace Elarion.Identity;

/// <summary>One registered sign-in check: its name in the log and the metrics, and how a scope creates it.</summary>
internal sealed class SignInCheckDescriptor(Type type, Func<IServiceProvider, ISignInCheck> create) {
    public Type Type { get; } = type;

    public string Name { get; } = type.Name.Split('`')[0];

    public ISignInCheck Create(IServiceProvider scope) {
        return create(scope);
    }
}
