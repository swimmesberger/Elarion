using System.Security.Cryptography;
using Microsoft.AspNetCore.StaticFiles;

namespace Elarion.AspNetCore.WebUi;

/// <summary>What the build and a host that serves from a folder must decide alike about a file.</summary>
internal static class WebUiFileRules {
    private static readonly FileExtensionContentTypeProvider ContentTypes = CreateContentTypes();

    /// <summary>
    /// Whether a path (with forward slashes) is left out of the web UI: a file or folder whose name starts with a dot is
    /// a tool's own (<c>.vite/manifest.json</c>, <c>.DS_Store</c>), except <c>.well-known</c>, which is meant to be served.
    /// </summary>
    public static bool IsLeftOut(string path) {
        foreach (var segment in path.Split('/'))
            if (segment.StartsWith('.') && segment != ".well-known")
                return true;

        return false;
    }

    /// <summary>The content type; text is UTF-8, which is what web build tools write.</summary>
    public static string ContentTypeOf(string path) {
        var type = ContentTypes.TryGetContentType(path, out var known) ? known : "application/octet-stream";
        return type.StartsWith("text/", StringComparison.Ordinal) ? type + "; charset=utf-8" : type;
    }

    /// <summary>The entity tag, without quotes: the same bytes have the same tag, other bytes another one.</summary>
    public static string EntityTagOf(ReadOnlySpan<byte> content) {
        return Convert.ToHexStringLower(SHA256.HashData(content).AsSpan(0, 16));
    }

    private static FileExtensionContentTypeProvider CreateContentTypes() {
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".mjs"] = "text/javascript";
        types.Mappings[".map"] = "application/json";
        types.Mappings[".avif"] = "image/avif";
        return types;
    }
}
