using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Internal;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>What the store knows of the elements Data Protection writes: their names, their dates and how to decrypt one.</summary>
internal static class KeyRingElement {
    private static readonly XName EncryptedSecret = XName.Get("encryptedSecret", "http://schemas.asp.net/2015/03/dataProtection");

    /// <summary>
    /// The name an element is stored under, derived from the element itself, so that the same one taken over twice has one
    /// name: <c>key-&lt;id&gt;</c>, <c>revocation-&lt;id&gt;</c>, or <c>revocation-&lt;date&gt;</c> for one of every key before a date.
    /// </summary>
    public static string NameOf(XElement element) {
        switch (element.Name.LocalName) {
            case "key" when (Guid?)element.Attribute("id") is { } id:
                return $"key-{id:D}";
            case "revocation" when (string?)element.Element("key")?.Attribute("id") is { } revoked:
                return Guid.TryParse(revoked, out var key)
                    ? $"revocation-{key:D}"
                    : "revocation-" + Date(element, "revocationDate")
                        .ToUniversalTime().ToString("yyyyMMdd'T'HHmmss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
            default:
                // Nothing Data Protection 11 writes; kept rather than lost.
                return $"{element.Name.LocalName}-{Convert.ToHexStringLower(SHA256.HashData(ToBytes(element)).AsSpan(0, 16))}";
        }
    }

    public static bool IsKey(XElement element) {
        return element.Name.LocalName == "key";
    }

    public static DateTimeOffset Date(XElement element, string name) {
        return (DateTimeOffset?)element.Element(name) ?? default;
    }

    /// <summary>Whether one of <paramref name="all"/> revokes <paramref name="key"/>.</summary>
    public static bool IsRevoked(XElement key, IEnumerable<XElement> all) {
        var id = (Guid?)key.Attribute("id");
        var created = Date(key, "creationDate");
        return all.Any(element => element.Name.LocalName == "revocation"
                                  && (string?)element.Element("key")?.Attribute("id") is { } revoked
                                  && (Guid.TryParse(revoked, out var one) ? one == id : created <= Date(element, "revocationDate")));
    }

    /// <summary>The element with every secret decrypted that an encryptor of Data Protection encrypted.</summary>
    public static XElement Decrypt(XElement element, IActivator activator) {
        var document = new XDocument(new XElement(element));
        while (document.Descendants(EncryptedSecret).FirstOrDefault() is { } secret) {
            var type = (string?)secret.Attribute("decryptorType")
                       ?? throw new InvalidOperationException("An encrypted secret names no decryptor.");
            // By name, because the stored one carries the version of the assembly that wrote it.
            var decryptor = type.StartsWith(typeof(NullXmlDecryptor).FullName + ",", StringComparison.Ordinal)
                ? new NullXmlDecryptor()
                : (IXmlDecryptor)activator.CreateInstance(typeof(IXmlDecryptor), type);
            secret.ReplaceWith(decryptor.Decrypt(new XElement(secret.Elements().Single())));
        }

        return document.Root!;
    }

    public static byte[] ToBytes(XElement element) {
        return Encoding.UTF8.GetBytes(element.ToString(SaveOptions.DisableFormatting));
    }

    public static XElement FromBytes(byte[] plaintext) {
        using var stream = new MemoryStream(plaintext, writable: false);
        return XElement.Load(stream);
    }
}
