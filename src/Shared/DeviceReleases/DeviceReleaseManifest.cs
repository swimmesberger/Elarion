using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Elarion.DeviceReleases;

/// <summary>
/// What the build says about an image and signs (spec 0131). The server and a device in .NET read it with this same code, and
/// firmware by the published protocol.
/// </summary>
internal sealed record DeviceReleaseManifest {
    /// <summary>The format this version reads.</summary>
    public const string CurrentFormat = "elarion.device.release.v1";

    public const int MaxLength = 4 * 1024;

    private const int MaxText = 64;
    private const int MaxModels = 32;

    // A second member of the same name could be read as one value here and as the other by the device.
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 8 };

    public required string Kind { get; init; }

    public required string Version { get; init; }

    public required long Number { get; init; }

    /// <summary>The hardware models it fits; every one when empty.</summary>
    public required IReadOnlyList<string> Models { get; init; }

    public required int Size { get; init; }

    public required string Sha256 { get; init; }

    /// <summary>Reads the text of a manifest. Members it does not know are left alone.</summary>
    /// <returns>The manifest, or what is wrong with it.</returns>
    public static (DeviceReleaseManifest? Manifest, string? Problem) Read(string text) {
        if (text.Length > MaxLength) return (null, $"The manifest has more than {MaxLength} characters.");
        try {
            using var document = JsonDocument.Parse(text, Strict);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "The manifest is no JSON object.");
            if (Text(root, "format") != CurrentFormat) return (null, $"The manifest's format is not '{CurrentFormat}'.");
            if (Text(root, "kind") is not { } kind) return (null, Missing("kind"));
            if (Text(root, "version") is not { } version) return (null, Missing("version"));
            if (!root.TryGetProperty("number", out var said) || said.ValueKind != JsonValueKind.Number
                || !said.TryGetInt64(out var number) || number < 1 || number > int.MaxValue)
                return (null, $"The manifest's 'number' is a whole number from 1 to {int.MaxValue}.");
            if (!root.TryGetProperty("size", out said) || said.ValueKind != JsonValueKind.Number
                || !said.TryGetInt32(out var size) || size < 1)
                return (null, "The manifest's 'size' is the number of bytes of the image.");
            if (Text(root, "sha256") is not { Length: 64 } sha256 || sha256.AsSpan().ContainsAnyExcept("0123456789abcdef"))
                return (null, "The manifest's 'sha256' is the digest of the image as 64 lowercase hexadecimal digits.");
            var models = new List<string>();
            if (root.TryGetProperty("models", out said)) {
                if (said.ValueKind != JsonValueKind.Array || said.GetArrayLength() > MaxModels)
                    return (null, $"The manifest's 'models' is an array of at most {MaxModels} hardware models.");
                foreach (var item in said.EnumerateArray()) {
                    if (item.ValueKind != JsonValueKind.String || !IsText(item.GetString()!))
                        return (null, $"A hardware model of the manifest has 1 to {MaxText} characters.");
                    models.Add(item.GetString()!);
                }
            }

            return (new DeviceReleaseManifest {
                Kind = kind, Version = version, Number = number, Models = models, Size = size, Sha256 = sha256
            }, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) {
            // A text that is no valid UTF-16 is refused when it is read, not when it is parsed.
            return (null, "The manifest is no JSON, or names a member twice.");
        }

        static string Missing(string member) {
            return $"The manifest's '{member}' has 1 to {MaxText} characters.";
        }
    }

    /// <summary>Whether <paramref name="image"/> is the one the manifest names.</summary>
    public bool Describes(ReadOnlySpan<byte> image) {
        return image.Length == Size && Convert.ToHexStringLower(SHA256.HashData(image)) == Sha256;
    }

    /// <summary>Whether it fits a device of this hardware; one that names no model gets what fits every one.</summary>
    public bool Fits(string? model) {
        return Models.Count == 0 || (model is not null && Models.Contains(model));
    }

    private static string? Text(JsonElement root, string member) {
        return root.TryGetProperty(member, out var said) && said.ValueKind == JsonValueKind.String
                                                         && said.GetString() is { } text && IsText(text)
            ? text
            : null;
    }

    private static bool IsText(string text) {
        return text.Length is > 0 and <= MaxText && !text.Any(char.IsControl);
    }
}

/// <summary>The public keys a release is checked with.</summary>
internal static class DeviceReleaseKeys {
    private const string P256 = "1.2.840.10045.3.1.7";

    /// <summary>What is wrong with a key; null when it is the public key of a P-256 pair.</summary>
    public static string? ProblemOf(string? pem) {
        if (string.IsNullOrWhiteSpace(pem)) return "it is empty";
        // The one that signs is of the build alone: whoever reads the server's memory or files would have it.
        if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
            return "it is a private key, which belongs to the build alone; give the server the public one "
                   + "(openssl pkey -in release-key.pem -pubout)";
        try {
            using var key = ECDsa.Create();
            key.ImportFromPem(pem);
            return key.ExportParameters(false).Curve.Oid.Value == P256 ? null : "it is of another curve than P-256";
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException) {
            return "it is no public key in PEM";
        }
    }

    /// <summary>Whether one of the keys signed the manifest.</summary>
    public static bool Verify(IEnumerable<string> publicKeys, string manifest, ReadOnlySpan<byte> signature) {
        var signed = Encoding.UTF8.GetBytes(manifest);
        foreach (var pem in publicKeys) {
            using var key = ECDsa.Create();
            key.ImportFromPem(pem);
            if (key.VerifyData(signed, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) return true;
        }

        return false;
    }
}
