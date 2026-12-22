using System.Text;
using Elarion.Commands;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// Where a new script of a stream goes in the source tree, for <c>migration add</c> with or without
/// <c>--from-dbcontext</c>: the folder of the project that embeds the stream's scripts, under the resource-name prefix
/// the stream reads them by. The plan knows the assembly and the prefix of each script source; the project of an assembly
/// other than the application is found by convention, as the project file named after it (or naming it in
/// <c>&lt;AssemblyName&gt;</c>) under the root of the source tree the content root is in.
/// </summary>
internal static partial class ElarionCommands {
    /// <summary>The directories never searched for a project file.</summary>
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase) {
        "bin", "obj", "node_modules", "artifacts", "TestResults"
    };

    /// <summary>
    /// The default folder of a new script of the stream: the folder of an existing script source of the stream whose
    /// project this command finds; <c>Migrations/</c> of the content root when the stream has no script source.
    /// </summary>
    /// <exception cref="CommandException">
    /// The stream reads its scripts from an assembly whose project is not found, or by a prefix outside the project's root
    /// namespace: exit code 2, naming the <c>--output</c> to pass.
    /// </exception>
    private static string DefaultScriptFolder(CommandContext context, IReadOnlyList<StreamScriptSource> sources,
        string? streamName) {
        if (sources.Count == 0)
            return context.DefaultMigrationsDirectory;

        var candidates = new List<string>();
        foreach (var source in sources) {
            var project = FindProjectOf(context, source.AssemblyName);
            if (project is not null && FolderOf(project, source) is { } folder)
                candidates.Add(folder);
        }

        // The folder that holds scripts already wins: it is where the stream's scripts live.
        if (candidates.FirstOrDefault(c => Directory.Exists(c) && Directory.EnumerateFiles(c, "*.sql").Any()) is { } used)
            return used;
        if (candidates.Count > 0)
            return candidates[0];

        var others = sources.Select(s => s.AssemblyName).Where(a => a != context.Environment.ApplicationName)
            .Distinct().Select(a => $"{a}.csproj").ToList();
        throw new CommandException(
            $"The scripts of {StreamTitle(streamName)} are embedded from {Describe(sources)}, and this command does not "
            + "know their folder: "
            + (others.Count > 0
                ? $"it found no single {string.Join(" or ", others)} in the source tree of {context.Environment.ContentRootPath}, or the prefix is outside the project's root namespace. "
                : "the prefix is outside the project's root namespace. ")
            + "Pass --output with the folder of the project that embeds them whose resource names start with that prefix.",
            UsageError);
    }

    /// <summary>
    /// A warning when the stream does not read a script at <paramref name="path"/>: no script source of the stream covers
    /// the resource name the file gets in its project, or the stream has no script source at all. <see langword="null"/>
    /// when a source covers it.
    /// </summary>
    private static string? UnreadScriptWarning(CommandContext context, IReadOnlyList<StreamScriptSource> sources,
        string? streamName, string path) {
        var project = ProjectOfDirectory(context, Path.GetDirectoryName(path)!);
        var resource = project is null ? null : ResourceNameOf(project, path);
        if (sources.Count == 0) {
            var prefix = resource is null ? "<root namespace>.Migrations." : resource[..(resource.Length - Path.GetFileName(path).Length)];
            return $"warning: no script source of {StreamTitle(streamName)} reads {path} yet. Embed the scripts "
                   + "(<EmbeddedResource Include=\"Migrations/**/*.sql\" />) and add "
                   + $"AddElarionMigrations(o => o.AddScripts(typeof(Program).Assembly, \"{prefix}\")).";
        }

        if (project is not null && resource is not null
            && sources.Any(s => s.AssemblyName == project.AssemblyName
                                && (s.Prefix is null || resource.StartsWith(s.Prefix, StringComparison.Ordinal))))
            return null;

        string? folder;
        try {
            folder = DefaultScriptFolder(context, sources, streamName);
        }
        catch (CommandException) {
            folder = null;
        }

        return $"warning: {StreamTitle(streamName)} does not read {path}: "
               + (project is null || resource is null
                   ? "it is in no project this command knows"
                   : $"it would be embedded in {project.AssemblyName} as '{resource}'")
               + $", and the stream reads the scripts embedded from {Describe(sources)}. "
               + (folder is not null && !SamePath(folder, Path.GetDirectoryName(path)!)
                   ? $"Move it to {folder}, or add a script source that covers it."
                   : "Move it into a folder those resource names come from, or add a script source that covers it.");
    }

    /// <summary>
    /// The places the stream reads embedded scripts from: for a module's stream its scopes (any folder under the
    /// namespace), for the application's stream the sources of <see cref="MigrationOptions.AddScripts"/>.
    /// </summary>
    private static IReadOnlyList<StreamScriptSource> ScriptSourcesOf(IServiceProvider provider, string? streamName) {
        var options = provider.GetService<MigrationRunnerFactory>()?.Options;
        if (streamName is null)
            return [
                .. (options?.ScriptSources ?? [])
                    .Select(s => new StreamScriptSource(s.Assembly.GetName().Name!, s.ResourceNamePrefix, false))
                    .Distinct()
            ];

        return [
            .. provider.GetServices<MigrationStream>().Concat(options?.Streams ?? [])
                .Where(s => s.Name == streamName)
                .SelectMany(s => s.Scopes)
                .Select(s => new StreamScriptSource(s.Assembly.GetName().Name!, s.Namespace is null ? null : s.Namespace + ".", true))
                .Distinct()
        ];
    }

    /// <summary>
    /// The folder of <paramref name="project"/> whose embedded scripts <paramref name="source"/> reads: the folder the
    /// prefix names below the project's root namespace, and its <c>Migrations/</c> folder for a module's scope or a prefix
    /// that is the whole project. <see langword="null"/> when the prefix is outside the root namespace.
    /// </summary>
    private static string? FolderOf(ProjectFile project, StreamScriptSource source) {
        var prefix = source.Prefix?.TrimEnd('.');
        string relative;
        if (prefix is null || prefix == project.RootNamespace)
            relative = "";
        else if (prefix.StartsWith(project.RootNamespace + ".", StringComparison.Ordinal))
            relative = prefix[(project.RootNamespace.Length + 1)..].Replace('.', Path.DirectorySeparatorChar);
        else
            return null;

        return source.Scope || relative.Length == 0
            ? Path.Combine(project.Directory, relative, "Migrations")
            : Path.Combine(project.Directory, relative);
    }

    /// <summary>
    /// The project of the assembly named <paramref name="assemblyName"/>: the content root for the application, else the
    /// one project file of that name (or naming it in <c>&lt;AssemblyName&gt;</c>) under the root of the source tree.
    /// </summary>
    private static ProjectFile? FindProjectOf(CommandContext context, string assemblyName) {
        var contentRoot = Path.GetFullPath(context.Environment.ContentRootPath);
        if (assemblyName == context.Environment.ApplicationName)
            return ProjectIn(contentRoot) ?? new ProjectFile(contentRoot, assemblyName, assemblyName);

        if (SourceRootOf(contentRoot) is not { } root)
            return null;

        var found = new List<ProjectFile>();
        foreach (var file in ProjectFiles(root)) {
            var project = Read(file);
            if (project.AssemblyName == assemblyName) found.Add(project);
        }

        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>
    /// The project <paramref name="directory"/> is in: the nearest directory up with one project file; the content root,
    /// which is the application's project, when it is reached first.
    /// </summary>
    private static ProjectFile? ProjectOfDirectory(CommandContext context, string directory) {
        var contentRoot = Path.GetFullPath(context.Environment.ContentRootPath);
        for (var current = new DirectoryInfo(Path.GetFullPath(directory)); current is not null; current = current.Parent) {
            if (ProjectIn(current.FullName) is { } project)
                return project;
            if (SamePath(current.FullName, contentRoot))
                return new ProjectFile(contentRoot, context.Environment.ApplicationName, context.Environment.ApplicationName);
        }

        return null;
    }

    /// <summary>
    /// The root of the source tree a directory is in: the nearest directory up with a <c>.git</c>, else the highest with a
    /// solution file, at most eight levels up.
    /// </summary>
    private static string? SourceRootOf(string directory) {
        string? solution = null;
        var current = new DirectoryInfo(directory);
        for (var level = 0; current is not null && level <= 8; level++, current = current.Parent) {
            try {
                if (Directory.Exists(Path.Combine(current.FullName, ".git")) || File.Exists(Path.Combine(current.FullName, ".git")))
                    return current.FullName;
                if (current.EnumerateFiles("*.sln").Any() || current.EnumerateFiles("*.slnx").Any())
                    solution = current.FullName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                break;
            }
        }

        return solution;
    }

    /// <summary>Every project file under <paramref name="root"/>, eight levels deep, skipping build output and hidden folders.</summary>
    private static IEnumerable<string> ProjectFiles(string root) {
        var pending = new Queue<(string Directory, int Depth)>([(root, 0)]);
        while (pending.Count > 0) {
            var (directory, depth) = pending.Dequeue();
            string[] files, directories;
            try {
                files = Directory.GetFiles(directory, "*.csproj");
                directories = depth < 8 ? Directory.GetDirectories(directory) : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                continue;
            }

            foreach (var file in files) yield return file;
            foreach (var child in directories) {
                var name = Path.GetFileName(child);
                if (!name.StartsWith('.') && !SkippedDirectories.Contains(name))
                    pending.Enqueue((child, depth + 1));
            }
        }
    }

    /// <summary>The one project file in <paramref name="directory"/>; <see langword="null"/> for none or several.</summary>
    private static ProjectFile? ProjectIn(string directory) {
        try {
            var files = Directory.GetFiles(directory, "*.csproj");
            return files.Length == 1 ? Read(files[0]) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>A project file's assembly name and root namespace, as it declares them or as the SDK derives them from its name.</summary>
    private static ProjectFile Read(string file) {
        var name = Path.GetFileNameWithoutExtension(file);
        string text;
        try {
            text = File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            text = "";
        }

        var assemblyName = Property(text, "AssemblyName") ?? name;
        return new ProjectFile(Path.GetDirectoryName(Path.GetFullPath(file))!, assemblyName,
            Property(text, "RootNamespace") ?? assemblyName);

        // A literal value only: one that refers to a property ($(…)) is not resolved, and the file name stands for it.
        static string? Property(string text, string property) {
            var start = text.IndexOf($"<{property}>", StringComparison.Ordinal);
            if (start < 0) return null;

            start += property.Length + 2;
            var end = text.IndexOf($"</{property}>", start, StringComparison.Ordinal);
            var value = end < 0 ? "" : text[start..end].Trim();
            return value.Length == 0 || value.Contains('$') ? null : value;
        }
    }

    /// <summary>
    /// The manifest resource name an embedded file gets: the root namespace, each folder made an identifier as MSBuild does
    /// (a character that cannot be in one becomes <c>_</c>, a leading digit gets one), and the file name.
    /// </summary>
    private static string? ResourceNameOf(ProjectFile project, string path) {
        var relative = Path.GetRelativePath(project.Directory, Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                             || Path.IsPathRooted(relative))
            return null;

        var name = new StringBuilder(project.RootNamespace);
        if (relative != ".")
            foreach (var folder in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) {
                name.Append('.');
                if (folder.Length > 0 && char.IsDigit(folder[0])) name.Append('_');
                foreach (var c in folder) name.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            }

        return name.Append('.').Append(Path.GetFileName(path)).ToString();
    }

    private static string Describe(IReadOnlyList<StreamScriptSource> sources) {
        return string.Join(", ", sources.Select(s => s.Prefix is null
            ? $"{s.AssemblyName} (every .sql resource)"
            : $"{s.AssemblyName} (resources starting with '{s.Prefix}')"));
    }

    private static bool SamePath(string left, string right) {
        return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>One place a stream reads embedded scripts from: an assembly and the resource-name prefix of its scripts.</summary>
    /// <param name="AssemblyName">The assembly's name.</param>
    /// <param name="Prefix">The prefix a resource name starts with, ending in a dot; <see langword="null"/> for every resource.</param>
    /// <param name="Scope">Whether it is a module's scope, whose scripts may sit in any folder under its namespace.</param>
    private sealed record StreamScriptSource(string AssemblyName, string? Prefix, bool Scope);

    /// <summary>A project: its directory, the assembly it builds and the root namespace of its embedded resources.</summary>
    private sealed record ProjectFile(string Directory, string AssemblyName, string RootNamespace);
}
