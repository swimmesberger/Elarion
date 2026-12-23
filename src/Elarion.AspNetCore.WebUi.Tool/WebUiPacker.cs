using System.Globalization;
using System.IO.Compression;

namespace Elarion.AspNetCore.WebUi.Tool;

/// <summary>Writes the files of a built web UI, each with its compressed forms, into one pack.</summary>
public static class WebUiPacker {
    // Below this a compressed form saves less than the headers that announce it.
    private const int SmallestSaving = 64;

    private static readonly string[] CompressibleTypes = [
        "application/javascript", "application/json", "application/xml", "application/wasm", "application/x-font-ttf",
        "application/vnd.ms-fontobject", "font/ttf", "font/otf", "image/x-icon", "image/bmp"
    ];

    /// <summary>Packs a folder. The pack appears at <paramref name="output"/> only once it is complete.</summary>
    /// <param name="directory">The folder the web application was built into.</param>
    /// <param name="output">The pack to write.</param>
    /// <returns>One line that says what the pack holds.</returns>
    public static string Pack(string directory, string output) {
        var root = Path.GetFullPath(directory);
        var paths = Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Where(static path => !WebUiFileRules.IsLeftOut(path))
            // The order decides the bytes of the pack, so it must not come from the file system.
            .Order(StringComparer.Ordinal)
            .ToArray();
        var packed = paths.AsParallel().AsOrdered().Select(path => Read(root, path)).ToArray();

        var offset = 0L;
        var files = new List<WebUiPackFile>(packed.Length);
        foreach (var (path, type, contents) in packed) {
            var forms = new List<WebUiPackForm>(contents.Count);
            foreach (var (encoding, bytes) in contents) {
                forms.Add(new WebUiPackForm(encoding, offset, bytes.Length, WebUiFileRules.EntityTagOf(bytes)));
                offset += bytes.Length;
            }

            files.Add(new WebUiPackFile(path, type, forms));
        }

        output = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var unfinished = output + ".tmp";
        using (var pack = File.Create(unfinished)) {
            WebUiPack.WriteIndex(pack, files);
            foreach (var (_, _, contents) in packed)
                foreach (var (_, bytes) in contents)
                    pack.Write(bytes);
        }

        File.Move(unfinished, output, true);
        var original = packed.Sum(static file => (long)file.Contents[^1].Bytes.Length);
        var smallest = packed.Sum(static file => (long)file.Contents[0].Bytes.Length);
        return string.Create(CultureInfo.InvariantCulture,
            $"{packed.Length} files, {original / 1024d:N0} KiB, {smallest / 1024d:N0} KiB compressed");
    }

    // The forms in the order the host prefers them: Brotli, gzip, the file itself.
    private static (string Path, string Type, IReadOnlyList<(WebUiEncoding Encoding, byte[] Bytes)> Contents) Read(
        string root, string path) {
        var type = WebUiFileRules.ContentTypeOf(path);
        var bytes = File.ReadAllBytes(Path.Combine(root, path));
        var contents = new List<(WebUiEncoding, byte[])>(3);
        if (GainsFromCompression(type)) {
            AddIfSmaller(WebUiEncoding.Brotli, static target =>
                new BrotliStream(target, CompressionLevel.SmallestSize, true));
            AddIfSmaller(WebUiEncoding.Gzip, static target =>
                new GZipStream(target, CompressionLevel.SmallestSize, true));
        }

        contents.Add((WebUiEncoding.Identity, bytes));
        return (path, type, contents);

        void AddIfSmaller(WebUiEncoding encoding, Func<Stream, Stream> compress) {
            using var target = new MemoryStream();
            using (var compressor = compress(target)) compressor.Write(bytes);
            if (target.Length + SmallestSaving <= bytes.Length) contents.Add((encoding, target.ToArray()));
        }
    }

    private static bool GainsFromCompression(string contentType) {
        return contentType.StartsWith("text/", StringComparison.Ordinal)
               || contentType.EndsWith("+json", StringComparison.Ordinal)
               || contentType.EndsWith("+xml", StringComparison.Ordinal)
               || CompressibleTypes.Contains(contentType, StringComparer.Ordinal);
    }
}
