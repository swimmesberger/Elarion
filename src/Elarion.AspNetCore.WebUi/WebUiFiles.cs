using System.Collections.Frozen;
using System.Reflection;
using Microsoft.Net.Http.Headers;

namespace Elarion.AspNetCore.WebUi;

/// <summary>One form of a file, ready to be served.</summary>
/// <param name="Encoding">How its bytes are encoded.</param>
/// <param name="Length">The number of its bytes.</param>
/// <param name="EntityTag">Its strong entity tag.</param>
/// <param name="Open">Opens a stream of its own for each request, at the first byte of the form.</param>
internal sealed record WebUiForm(WebUiEncoding Encoding, long Length, EntityTagHeaderValue EntityTag, Func<Stream> Open);

/// <summary>One file with its forms, in the order the server prefers them.</summary>
internal sealed record WebUiFile(string ContentType, string CacheControl, IReadOnlyList<WebUiForm> Forms);

/// <summary>Where the files of a web UI come from.</summary>
internal interface IWebUiFiles {
    /// <summary>Whether there is a web UI at all.</summary>
    bool HasIndex { get; }

    /// <summary>The file at a path without a leading slash, or <see langword="null"/>.</summary>
    WebUiFile? Find(string path);
}

/// <summary>
/// The files the build packed into an assembly. Only the index is read into memory. The runtime maps the assembly or the
/// native executable, and a manifest resource stream reads from that mapping, so a file's bytes go from the mapped pages
/// straight into the response's buffers, and the operating system may drop the pages again.
/// </summary>
internal sealed class EmbeddedWebUiFiles : IWebUiFiles {
    private readonly FrozenDictionary<string, WebUiFile> _files;

    private EmbeddedWebUiFiles(FrozenDictionary<string, WebUiFile> files) {
        _files = files;
    }

    public bool HasIndex => _files.ContainsKey("index.html");

    public WebUiFile? Find(string path) {
        return _files.GetValueOrDefault(path);
    }

    /// <summary>The web UI of an assembly; without files when its build found none.</summary>
    public static EmbeddedWebUiFiles From(Assembly assembly, Func<string, string> cacheControl) {
        return assembly.GetManifestResourceInfo(WebUiPack.ResourceName) is null
            ? new EmbeddedWebUiFiles(FrozenDictionary<string, WebUiFile>.Empty)
            : From(() => assembly.GetManifestResourceStream(WebUiPack.ResourceName)!, cacheControl);
    }

    /// <summary>The web UI of a pack, which <paramref name="open"/> opens anew for each read.</summary>
    public static EmbeddedWebUiFiles From(Func<Stream> open, Func<string, string> cacheControl) {
        using var pack = open();
        var index = WebUiPack.ReadIndex(pack);
        var contents = pack.Position;
        return new EmbeddedWebUiFiles(index.ToFrozenDictionary(
            static file => file.Path,
            file => new WebUiFile(file.ContentType, cacheControl(file.Path), [
                .. file.Forms.Select(form => new WebUiForm(form.Encoding, form.Length,
                    new EntityTagHeaderValue($"\"{form.EntityTag}\""), () => OpenAt(open, contents + form.Offset)))
            ]),
            StringComparer.Ordinal));
    }

    private static Stream OpenAt(Func<Stream> open, long position) {
        var stream = open();
        stream.Position = position;
        return stream;
    }
}

/// <summary>
/// The files of a folder, read anew for each request, for work on the web application: the folder may appear, change and
/// go while the host runs. A file is read whole, because its entity tag must be that of the bytes that are sent.
/// </summary>
internal sealed class FolderWebUiFiles(string directory, Func<string, string> cacheControl) : IWebUiFiles {
    private readonly string _root = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;

    public bool HasIndex => File.Exists(_root + "index.html");

    public WebUiFile? Find(string path) {
        // Which names are left out is decided as the build decides it, which also keeps "..", a dot name, out.
        if (path.Contains('\0') || path.Contains('\\') || WebUiFileRules.IsLeftOut(path)) return null;

        var file = Path.GetFullPath(path, _root);
        if (!file.StartsWith(_root, StringComparison.Ordinal) || !File.Exists(file)) return null;

        var content = File.ReadAllBytes(file);
        var form = new WebUiForm(WebUiEncoding.Identity, content.Length,
            new EntityTagHeaderValue($"\"{WebUiFileRules.EntityTagOf(content)}\""), () => new MemoryStream(content, false));
        return new WebUiFile(WebUiFileRules.ContentTypeOf(path), cacheControl(path), [form]);
    }
}
