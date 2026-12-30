using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Stores;
using Elarion.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>What the sign-in checks of a test know: who was closed, and what they were asked.</summary>
internal sealed class SignInScript {
    private readonly ConcurrentDictionary<string, bool> _closed = new(StringComparer.Ordinal);

    /// <summary>Each question: the key of the store it was asked in and the ids of the principals.</summary>
    public ConcurrentQueue<(string? Store, string[] Ids)> Questions { get; } = new();

    /// <summary>What happens before an answer: it can wait or throw.</summary>
    public Func<CancellationToken, Task>? BeforeAnswer { get; set; }

    public void Close(string userId) {
        _closed[userId] = true;
    }

    public bool IsClosed(ClaimsPrincipal principal) {
        return principal.FindFirst("sub")?.Value is { } id && _closed.ContainsKey(id);
    }

    public static ClaimsPrincipal Person(string userId, params Claim[] more) {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId), .. more], "test"));
    }

    /// <summary>Waits until <paramref name="condition"/> holds, at most <paramref name="limit"/> (15 seconds).</summary>
    public static async Task Eventually(Func<bool> condition, TimeSpan? limit = null) {
        var watch = Stopwatch.StartNew();
        while (!condition()) {
            Assert.True(watch.Elapsed < (limit ?? TimeSpan.FromSeconds(15)), "It did not happen in time.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>A check of an application with accounts of its own, as <see cref="SignInScript"/> says.</summary>
internal sealed class ScriptedSignInCheck(SignInScript script, IScopeStore? store = null) : ISignInCheck {
    public async ValueTask<IReadOnlyCollection<ClaimsPrincipal>> FindEndedAsync(IReadOnlyList<ClaimsPrincipal> principals,
        CancellationToken cancellationToken) {
        script.Questions.Enqueue((store?.Current.Key,
            [.. principals.Select(static principal => principal.FindFirst("sub")?.Value ?? "")]));
        if (script.BeforeAnswer is { } before) await before(cancellationToken);
        return [.. principals.Where(script.IsClosed)];
    }
}

internal static class SignInScriptExtensions {
    /// <summary>Registers <see cref="ScriptedSignInCheck"/>.</summary>
    public static IServiceCollection AddScriptedSignInCheck(this IServiceCollection services, SignInScript script) {
        services.TryAddSingleton(script);
        return services.AddElarionSignInCheck<ScriptedSignInCheck>();
    }

    /// <summary>Starts what asks the checks again, for a provider that no host runs.</summary>
    public static async Task<OpenSignIns> StartSignInsAsync(this IServiceProvider services) {
        var signIns = services.GetRequiredService<OpenSignIns>();
        await signIns.StartAsync(TestContext.Current.CancellationToken);
        return signIns;
    }
}
