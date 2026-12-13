using Elarion.Abstractions.Hosting;

namespace Elarion.Hosting;

/// <summary>
/// <c>composition [--output &lt;file&gt;|-]</c> on the application's command line (ADR-0163): writes the composition
/// document (<see cref="ElarionCompositionDocument"/>) to <c>elarion-composition.json</c> in the content root, to
/// another file, or with <c>-</c> to the output. It needs no database and builds no provider. The composition registers
/// it, so every host composed with <c>AddElarion</c> has it.
/// </summary>
internal sealed class CompositionCommand : IElarionCommand {
    public const int Success = 0;
    public const int Failure = 1;
    public const int UsageError = 2;

    private const string Usage =
        """
        Elarion composition command (dotnet run -- composition):
          composition [--output <file>|-]  write the composition document (elarion-composition.json in the content
                                           root): the modules, their assemblies and versions, dependencies, schemas,
                                           ports and who implements them, the capabilities the handlers use and
                                           whether the host provides them, permissions, flags and jobs; - writes
                                           it to standard output
        """;

    public static readonly CompositionCommand Instance = new();

    private CompositionCommand() {
    }

    public IReadOnlyList<string> Groups { get; } = ["composition"];

    public async Task<int> RunAsync(ElarionCommandContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var output = context.Output;
        string? target = null;
        var args = context.Arguments;
        for (var i = 1; i < args.Count; i++)
            switch (args[i]) {
                case "help" or "--help" or "-h":
                    await output.WriteLineAsync(Usage).ConfigureAwait(false);
                    return Success;
                case "--output" when i + 1 < args.Count && target is null:
                    target = args[++i];
                    break;
                default:
                    await output.WriteLineAsync($"Unknown argument '{args[i]}'.").ConfigureAwait(false);
                    await output.WriteLineAsync(Usage).ConfigureAwait(false);
                    return UsageError;
            }

        if (!ElarionCompositionDocument.IsComposed(context.Services)) {
            await output.WriteLineAsync(
                "composition: the host is not composed with builder.AddElarion(…); call RunElarionCommandAsync after it.")
                .ConfigureAwait(false);
            return Failure;
        }

        if (target == "-") {
            using var buffer = new MemoryStream();
            ElarionCompositionDocument.Write(context.Services, context.Configuration, buffer);
            await output.WriteAsync(System.Text.Encoding.UTF8.GetString(buffer.ToArray())).ConfigureAwait(false);
            return Success;
        }

        var path = Path.GetFullPath(target ?? ElarionCompositionDocument.FileName,
            context.Environment.ContentRootPath);
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);

        await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            ElarionCompositionDocument.Write(context.Services, context.Configuration, file);

        await output.WriteLineAsync($"composition: wrote {path}").ConfigureAwait(false);
        return Success;
    }
}
