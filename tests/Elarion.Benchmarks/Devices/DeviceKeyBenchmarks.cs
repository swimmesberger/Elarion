using System.Security.Claims;
using System.Security.Cryptography;
using BenchmarkDotNet.Attributes;
using Elarion.Abstractions.Protection;
using Elarion.DataProtection;
using Elarion.Devices;
using Microsoft.AspNetCore.DataProtection;

namespace Elarion.Benchmarks.Devices;

/// <summary>
/// What checking a device's response costs with its key encrypted at rest (ADR-0262), against a key in the clear. Both
/// read the key from memory, so the difference is the decryption alone, without the statement that reads the row.
/// </summary>
[MemoryDiagnoser]
public class DeviceKeyBenchmarks {
    private readonly string _deviceId = Guid.CreateVersion7().ToString();
    private readonly byte[] _nonce = HmacChallengeVerifier.CreateNonce();
    private HmacChallengeVerifier _clear = null!;
    private HmacChallengeVerifier _encrypted = null!;
    private byte[] _response = null!;

    [GlobalSetup]
    public void Setup() {
        var key = RandomNumberGenerator.GetBytes(32);
        _response = HmacChallengeVerifier.ComputeResponse(key, _nonce);
        var protector = new DataProtectionColumnProtector(new EphemeralDataProtectionProvider());
        _clear = new HmacChallengeVerifier(new Credentials(key, null));
        _encrypted = new HmacChallengeVerifier(new Credentials(key, protector));
    }

    [Benchmark(Baseline = true)]
    public async Task<ClaimsPrincipal?> KeyInTheClear() {
        return await _clear.VerifyAsync(_deviceId, _nonce, _response);
    }

    [Benchmark]
    public async Task<ClaimsPrincipal?> KeyEncryptedAtRest() {
        return await _encrypted.VerifyAsync(_deviceId, _nonce, _response);
    }

    // The durable store's work on a key, without its database.
    private sealed class Credentials(byte[] key, IColumnProtector? protector) : IDeviceCredentials {
        private readonly string? _stored = protector?.Protect("elarion.devices.key", Convert.ToBase64String(key)).Stored;

        public ValueTask<DeviceKeyMatch?> FindKeyAsync(string deviceId, CancellationToken cancellationToken = default) {
            var opened = protector is null
                ? key
                : Convert.FromBase64String(
                    protector.Unprotect("elarion.devices.key", ProtectedValue.FromStored(_stored!)).Plaintext);
            return ValueTask.FromResult<DeviceKeyMatch?>(new DeviceKeyMatch {
                Device = new DeviceIdentity { Id = deviceId, Kind = "meter", Name = "Meter", Generation = 1 }, Key = opened
            });
        }

        public ValueTask<DeviceTokenMatch?> VerifyTokenAsync(string deviceId, string token,
            CancellationToken cancellationToken = default) {
            throw new NotSupportedException();
        }
    }
}
