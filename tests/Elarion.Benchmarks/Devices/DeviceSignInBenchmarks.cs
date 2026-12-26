using System.Security.Claims;
using BenchmarkDotNet.Attributes;
using Elarion.Devices;
using Elarion.Devices.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Benchmarks.Devices;

/// <summary>
/// What the device scheme adds to a request: one without a credential, and one whose device signs in. The device is in
/// memory, so the statement that reads its row is not part of it.
/// </summary>
[MemoryDiagnoser]
public class DeviceSignInBenchmarks {
    private string _authorization = null!;
    private ServiceProvider _services = null!;

    [GlobalSetup]
    public async Task Setup() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionInMemoryDevices();
        services.AddAuthentication(DeviceAuthenticationDefaults.AuthenticationScheme).AddElarionDevices();
        _services = services.BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        var devices = scope.ServiceProvider.GetRequiredService<IDevices>();
        var device = await devices.CreateAsync(new DeviceCreateOptions { Kind = "meter", Name = "Meter" });
        var code = await devices.IssueCodeAsync(device.Value.Id);
        var paired = await devices.PairAsync(new DevicePairingRequest { Code = code.Value.Code });
        _authorization = $"Bearer {device.Value.Id}.{paired.Value.Token}";
        if (await SignedIn() is null) throw new InvalidOperationException("The device did not sign in.");
    }

    [GlobalCleanup]
    public ValueTask Cleanup() {
        return _services.DisposeAsync();
    }

    [Benchmark(Baseline = true)]
    public Task<ClaimsPrincipal?> Anonymous() {
        return AuthenticateAsync(null);
    }

    [Benchmark]
    public Task<ClaimsPrincipal?> SignedIn() {
        return AuthenticateAsync(_authorization);
    }

    private async Task<ClaimsPrincipal?> AuthenticateAsync(string? authorization) {
        await using var scope = _services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        if (authorization is not null) context.Request.Headers.Authorization = authorization;
        return (await context.AuthenticateAsync()).Principal;
    }
}
