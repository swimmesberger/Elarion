using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Jobs;

/// <summary>
/// Tells a test of each call of one method of a service, while the call is under way: for what happens in the middle of a change of
/// many, such as a caller who goes away.
/// </summary>
public class CallObserver : DispatchProxy {
    private object _inner = null!;
    private string _method = "";
    private Action<int> _called = null!;
    private Counter _calls = null!;

    /// <summary>Puts the observer in front of the registered <typeparamref name="TService"/>.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="method">The name of the method.</param>
    /// <param name="called">Gets how many calls of the method there were in the host, this one included.</param>
    public static void Decorate<TService>(IServiceCollection services, string method, Action<int> called) where TService : class {
        var registered = services.Last(static service => service.ServiceType == typeof(TService));
        services.Remove(registered);
        var calls = new Counter();
        services.Add(new ServiceDescriptor(typeof(TService), provider => {
            var proxy = Create<TService, CallObserver>();
            var observer = (CallObserver)(object)proxy;
            observer._inner = registered.ImplementationFactory?.Invoke(provider)
                              ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!);
            (observer._method, observer._called, observer._calls) = (method, called, calls);
            return proxy;
        }, registered.Lifetime));
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) {
        var answer = targetMethod!.Invoke(_inner, args);
        if (targetMethod.Name == _method) _called(Interlocked.Increment(ref _calls.Value));
        return answer;
    }

    private sealed class Counter {
        public int Value;
    }
}
