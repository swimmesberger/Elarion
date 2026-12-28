using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// Tells Data Protection that the secret of a key is taken care of and hands it on as it is: <see cref="SqlKeyRingRepository"/>
/// encrypts the whole entry. Without an encryptor Data Protection warns that the key may rest in the clear. The start check
/// verifies that both are installed together.
/// </summary>
internal sealed class HandledByTheStoreEncryptor : IXmlEncryptor {
    public EncryptedXmlInfo Encrypt(XElement plaintextElement) {
        ArgumentNullException.ThrowIfNull(plaintextElement);
        return new EncryptedXmlInfo(new XElement("handledByTheStore", new XElement(plaintextElement)), typeof(NullXmlDecryptor));
    }
}
