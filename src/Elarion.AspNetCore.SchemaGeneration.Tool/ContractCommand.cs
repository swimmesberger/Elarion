using System.Text;
using Elarion.Schema.Contracts;

namespace Elarion.AspNetCore.SchemaGeneration.Tool;

/// <summary>
/// The two commands that work on the generated files alone (spec 0161): <c>compare</c> reports what a page, an outsider or a
/// row of the last release does not survive, and <c>accept</c> makes the generated files the released ones.
/// </summary>
internal static class ContractCommand {
    public const string Compare = "compare";
    public const string Accept = "accept";

    public static int Run(string[] args) {
        string? folder = null, list = null, only = null;
        var project = "Elarion";
        for (var i = 1; i < args.Length; i++) {
            var option = args[i];
            var value = CommandLineOptions.ReadValue(args, ref i, option);
            switch (option) {
                case "--contracts":
                    folder = Path.GetFullPath(value);
                    break;
                case "--contract-list":
                    list = Path.GetFullPath(value);
                    break;
                case "--only" when args[0] == Accept:
                    only = value;
                    break;
                case "--project":
                    project = value;
                    break;
                default:
                    throw new CommandLineException($"Unknown option '{option}' of '{args[0]}'.");
            }
        }

        if (folder is null) throw new CommandLineException("Missing required option '--contracts <folder>'.");
        if (list is null) throw new CommandLineException("Missing required option '--contract-list <path>'.");

        var contracts = new ReleasedContracts(folder, ReadList(list));
        return args[0] == Compare
            ? RunCompare(contracts, project)
            : RunAccept(contracts, project, folder, only);
    }

    // A break never fails the command: the build that hears of it goes on, and decides itself whether a warning is an error.
    private static int RunCompare(ReleasedContracts contracts, string project) {
        foreach (var line in ContractWarnings.Describe(project, contracts.Compare(), contracts.Packages()))
            Console.WriteLine(line);
        return 0;
    }

    private static int RunAccept(ReleasedContracts contracts, string project, string folder, string? only) {
        // MSBuild takes a comma or a semicolon in a property for the start of the next one, so the names have spaces between.
        var names = (only ?? "").Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var accepted = contracts.Accept(names);
        if (accepted.Refused.Count > 0) {
            foreach (var line in ContractWarnings.Describe(project, accepted.Refused, contracts.Packages()))
                Console.WriteLine(line);
            Console.Error.WriteLine($"{project} : error {ContractWarnings.Code}: Nothing was accepted, because a released contract is broken. "
                                    + "Name each broken contract that is meant (-p:Contracts=\"<name> <name>\"), or keep the contract.");
            return 1;
        }

        Console.WriteLine(accepted.Changed.Count == 0
            ? $"The released contracts in {folder} are up to date."
            : $"Released contracts in {folder} changed: {string.Join(", ", accepted.Changed)}. Commit them.");
        return 0;
    }

    public static void WriteList(string path, IEnumerable<ContractFile> contracts) {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        File.WriteAllLines(path, contracts.Select(static file => $"{file.Name}\t{file.Path}"), Encoding.UTF8);
    }

    private static List<ContractFile> ReadList(string path) {
        if (!File.Exists(path)) throw new ContractsException($"'{path}' does not exist: build the application first.");

        return [
            .. File.ReadAllLines(path).Select(static line => line.Split('\t')).Where(static parts => parts.Length == 2)
                .Select(static parts => new ContractFile(parts[0], parts[1]))
        ];
    }
}
