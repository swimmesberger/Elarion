using System.Text;

namespace Elarion.AspNetCore.WebUi;

/// <summary>How the content of a form is encoded; the value is what the pack stores.</summary>
internal enum WebUiEncoding : byte {
    Identity = 0,
    Gzip = 1,
    Brotli = 2
}

/// <summary>One form of a file as the pack describes it: the bytes at <paramref name="Offset"/> of the contents.</summary>
internal readonly record struct WebUiPackForm(WebUiEncoding Encoding, long Offset, long Length, string EntityTag);

/// <summary>One file of the web UI: its path without a leading slash, its content type and its forms.</summary>
internal sealed record WebUiPackFile(string Path, string ContentType, IReadOnlyList<WebUiPackForm> Forms);

/// <summary>
/// The pack: every file of the web UI in one resource. It starts with a signature and the length of the index, then
/// follows the index, then the contents, one form after the other.
/// </summary>
/// <remarks>
/// The build tool writes it and the package reads it. Both compile this file and travel in one NuGet package, so the
/// format needs no compatibility between versions; the signature only catches a file that is no pack.
/// </remarks>
internal static class WebUiPack {
    public const string ResourceName = "Elarion.WebUi.pack";

    private const long Signature = 0x31_49_55_42_45_57_4C_45; // "ELWEBUI1", little-endian

    /// <summary>Writes the signature and the index; the contents follow in the order of the offsets.</summary>
    public static void WriteIndex(Stream pack, IReadOnlyCollection<WebUiPackFile> files) {
        using var index = new MemoryStream();
        using (var writer = new BinaryWriter(index, Encoding.UTF8, true)) {
            writer.Write(files.Count);
            foreach (var file in files) {
                writer.Write(file.Path);
                writer.Write(file.ContentType);
                writer.Write((byte)file.Forms.Count);
                foreach (var form in file.Forms) {
                    writer.Write((byte)form.Encoding);
                    writer.Write(form.Offset);
                    writer.Write(form.Length);
                    writer.Write(form.EntityTag);
                }
            }
        }

        using var header = new BinaryWriter(pack, Encoding.UTF8, true);
        header.Write(Signature);
        header.Write((int)index.Length);
        header.Flush();
        index.WriteTo(pack);
    }

    /// <summary>Reads the index and leaves the stream at the first byte of the contents.</summary>
    public static IReadOnlyList<WebUiPackFile> ReadIndex(Stream pack) {
        using var reader = new BinaryReader(pack, Encoding.UTF8, true);
        if (reader.ReadInt64() != Signature)
            throw new InvalidDataException($"The resource {ResourceName} is no web UI written by the Elarion build.");

        reader.ReadInt32();
        var files = new WebUiPackFile[reader.ReadInt32()];
        for (var i = 0; i < files.Length; i++) {
            var path = reader.ReadString();
            var contentType = reader.ReadString();
            var forms = new WebUiPackForm[reader.ReadByte()];
            for (var j = 0; j < forms.Length; j++)
                forms[j] = new WebUiPackForm(
                    (WebUiEncoding)reader.ReadByte(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadString());

            files[i] = new WebUiPackFile(path, contentType, forms);
        }

        return files;
    }
}
