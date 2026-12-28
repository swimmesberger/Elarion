namespace Elarion.AspNetCore.SchemaGeneration.Tool;

internal sealed record CommandLineOptions(
    string AssemblyPath,
    string OutputPath,
    string? FileListPath,
    string? ProjectName,
    string? FrameworkName,
    string EnvironmentName,
    string[] ApplicationArguments,
    bool ShowHelp,
    string? Module = null,
    IReadOnlyList<string>? UiPackages = null,
    IReadOnlyList<string>? CheckedUiPackages = null,
    string? DocumentsPath = null,
    string? ContractListPath = null) {
    /// <summary>The UI package folders whose module schemas are written in the same run (ADR-0214).</summary>
    public IReadOnlyList<string> UiPackages { get; } = UiPackages ?? [];

    /// <summary>
    /// The UI package folders whose <c>rpc-schema.json</c> is checked against their module's schema in the same run: the
    /// copies of packaged modules' UI packages, which the application does not own (ADR-0215).
    /// </summary>
    public IReadOnlyList<string> CheckedUiPackages { get; } = CheckedUiPackages ?? [];

    public const string HelpText = """
                                   Elarion operation schema generation tool.

                                   Required:
                                     --assembly <path>       Path to the application assembly to load.
                                     --output <path>         Path where rpc-schema.json should be written.

                                   Optional:
                                     --file-list <path>      Path to write a newline-delimited list of generated files.
                                     --project <name>        Project name for diagnostics.
                                     --framework <name>      Target framework moniker for diagnostics.
                                     --environment <name>    DOTNET_ENVIRONMENT/ASPNETCORE_ENVIRONMENT value. Defaults to Development.
                                     --module <name>         Export one module: its operations and vocabulary.
                                     --ui-package <folder>   A UI package folder whose package.json names its module
                                                             ("elarion": { "module": "<name>" }); that module's schema is
                                                             written to <folder>/rpc-schema.json in the same run.
                                                             Repeatable.
                                     --check-ui-package <folder>
                                                             A UI package folder copied from a module's package; the
                                                             tool fails when its rpc-schema.json differs from its
                                                             module's schema, apart from the prefix. Repeatable.
                                     --documents <folder>    The folder the host's documents are written below, each
                                                             at its own path (an OpenAPI document at
                                                             openapi/<name>.json). Defaults to the folder of --output.
                                     --contract-list <path>  Path to write the list of the generated files a release
                                                             promises, for compare and accept.
                                     --help                  Show help.

                                   Any arguments after -- are passed to the application entry point.

                                   dotnet-elarion-getrpcschema compare --contracts <folder> --contract-list <path>
                                                             Compares the generated files with the released ones in
                                                             <folder> and prints a warning per broken contract.
                                   dotnet-elarion-getrpcschema accept --contracts <folder> --contract-list <path>
                                                             Makes the generated files the released ones. Fails when a
                                                             contract is broken, unless --only names it.
                                     --only "<name> <name>"  Accept these contracts and leave the others; * is all.
                                     --project <name>        Project name for diagnostics.
                                   """;

    public static CommandLineOptions Parse(string[] args) {
        string? assemblyPath = null;
        string? outputPath = null;
        string? fileListPath = null;
        string? projectName = null;
        string? frameworkName = null;
        var environmentName = "Development";
        string? module = null;
        var uiPackages = new List<string>();
        var checkedUiPackages = new List<string>();
        string? documentsPath = null;
        string? contractListPath = null;
        var applicationArguments = Array.Empty<string>();

        for (var i = 0; i < args.Length; i++) {
            var arg = args[i];
            if (arg == "--") {
                applicationArguments = args[(i + 1)..];
                break;
            }

            if (arg is "--help" or "-h")
                return new CommandLineOptions(
                    string.Empty,
                    string.Empty,
                    null,
                    null,
                    null,
                    environmentName,
                    applicationArguments,
                    true);

            var value = ReadValue(args, ref i, arg);
            switch (arg) {
                case "--assembly":
                    assemblyPath = value;
                    break;
                case "--output":
                    outputPath = value;
                    break;
                case "--file-list":
                    fileListPath = value;
                    break;
                case "--project":
                    projectName = value;
                    break;
                case "--framework":
                    frameworkName = value;
                    break;
                case "--environment":
                    environmentName = value;
                    break;
                case "--module":
                    module = value;
                    break;
                case "--ui-package":
                    uiPackages.Add(value);
                    break;
                case "--check-ui-package":
                    checkedUiPackages.Add(value);
                    break;
                case "--documents":
                    documentsPath = value;
                    break;
                case "--contract-list":
                    contractListPath = value;
                    break;
                default:
                    throw new CommandLineException($"Unknown option '{arg}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(assemblyPath))
            throw new CommandLineException("Missing required option '--assembly <path>'.");

        if (string.IsNullOrWhiteSpace(outputPath))
            throw new CommandLineException("Missing required option '--output <path>'.");

        return new CommandLineOptions(
            assemblyPath,
            outputPath,
            fileListPath,
            projectName,
            frameworkName,
            environmentName,
            applicationArguments,
            false,
            module,
            uiPackages,
            checkedUiPackages,
            documentsPath,
            contractListPath);
    }

    internal static string ReadValue(string[] args, ref int index, string option) {
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new CommandLineException($"Missing value for option '{option}'.");

        index++;
        return args[index];
    }
}

internal sealed class CommandLineException(string message) : Exception(message);
