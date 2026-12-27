using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elarion.Devices.Updates;

namespace Elarion.Tests.Devices;

/// <summary>What a build does: it describes an image, signs the description, and hands both over with the image.</summary>
internal sealed class DeviceBuild : IDisposable {
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public string PublicKey => _key.ExportSubjectPublicKeyInfoPem();

    public string PrivateKey => _key.ExportPkcs8PrivateKeyPem();

    public DeviceReleaseUpload Release(int number, string kind = DeviceKindsUnderTest.Configured, string[]? models = null,
        byte[]? image = null, string? version = null) {
        image ??= Encoding.UTF8.GetBytes($"software {number}");
        var manifest = new JsonObject {
            ["format"] = "elarion.device.release.v1", ["kind"] = kind, ["version"] = version ?? $"1.{number}.0", ["number"] = number,
            ["size"] = image.Length, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(image))
        };
        if (models is not null) manifest["models"] = new JsonArray([.. models.Select(static model => (JsonNode)model)]);
        return Sign(manifest.ToJsonString(), image);
    }

    public DeviceReleaseUpload Sign(string manifest, byte[] image) {
        return new DeviceReleaseUpload {
            Manifest = manifest, Image = image,
            Signature = _key.SignData(Encoding.UTF8.GetBytes(manifest), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
        };
    }

    public bool IsSigned(string manifest, byte[] signature) {
        return _key.VerifyData(Encoding.UTF8.GetBytes(manifest), signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    public void Dispose() {
        _key.Dispose();
    }
}

/// <summary>One release of <c>tests/device-protocol/releases.json</c>.</summary>
internal sealed record ReleaseVector(string Name, bool Installs, string Manifest, byte[] Signature);

/// <summary>The releases openssl signed, which a device of any language is tested with.</summary>
internal sealed record ReleaseVectors(string PublicKey, string Kind, string Model, long Number, byte[] Image, IReadOnlyList<ReleaseVector> Releases) {
    public static ReleaseVectors Load() {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "device-protocol", "releases.json")));
        var root = file.RootElement;
        var device = root.GetProperty("device");
        return new ReleaseVectors(root.GetProperty("publicKey").GetString()!, device.GetProperty("kind").GetString()!,
            device.GetProperty("model").GetString()!, device.GetProperty("number").GetInt64(), root.GetProperty("image").GetBytesFromBase64(), [
                .. root.GetProperty("releases").EnumerateArray().Select(static release => new ReleaseVector(
                    release.GetProperty("name").GetString()!, release.GetProperty("installs").GetBoolean(),
                    release.GetProperty("manifest").GetString()!, release.GetProperty("signature").GetBytesFromBase64()))
            ]);
    }
}
