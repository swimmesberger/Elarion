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
    public async Task Setup() {
        var key = RandomNumberGenerator.GetBytes(32);
        _response = HmacChallengeVerifier.ComputeResponse(key, _nonce);
        var clear = new InMemoryDeviceKeyStore();
        var encrypted = new EncryptedKeyStore(new DataProtectionColumnProtector(new EphemeralDataProtectionProvider()));
        await clear.PutAsync(_deviceId, key);
        await encrypted.PutAsync(_deviceId, key);
        _clear = new HmacChallengeVerifier(clear);
        _encrypted = new HmacChallengeVerifier(encrypted);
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
    private sealed class EncryptedKeyStore(IColumnProtector protector) : IDeviceKeyStore {
        private string _stored = "";

        public ValueTask<ReadOnlyMemory<byte>?> GetKeyAsync(string deviceId, CancellationToken cancellationToken = default) {
            var opened = protector.Unprotect($"elarion.devices.key/{deviceId}", ProtectedValue.FromStored(_stored));
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Convert.FromBase64String(opened.Plaintext));
        }

        public ValueTask PutAsync(string deviceId, ReadOnlyMemory<byte> key, CancellationToken cancellationToken = default) {
            _stored = protector.Protect($"elarion.devices.key/{deviceId}", Convert.ToBase64String(key.Span)).Stored;
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> RemoveAsync(string deviceId, CancellationToken cancellationToken = default) {
            throw new NotSupportedException();
        }
    }
}
