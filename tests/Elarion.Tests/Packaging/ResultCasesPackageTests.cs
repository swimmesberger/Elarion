using System.Diagnostics;
using System.IO.Compression;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Packaging;

/// <summary>
/// What the packed packages do to an application's build (ADR-0210, decisions 6 and 10), on the real
/// <c>Elarion.Abstractions</c> and <c>Elarion</c> packages and a fixture outside the repository: the contracts package
/// brings the generator that writes a declared error's members, into a contract assembly that references nothing else
/// and, once, into an assembly that gets it through the core; the core's build file makes a <c>switch</c> expression
/// that misses a case an error, and <c>ELRPC032</c> does the same for a <c>switch</c> statement over a result and for
/// a catch-all that throws. The fixture is built by the SDK's compiler, which binds the patterns of a union; the
/// analyzer's own tests compile with the generators' older Roslyn, which does not.
/// </summary>
public sealed class ResultCasesPackageTests : IDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _directory = Directory.CreateTempSubdirectory("elarion-result-cases-").FullName;

    public void Dispose() {
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task ThePackages_WriteADeclaredErrorsMembers_AndRefuseASwitchThatMissesACase() {
        var root = FindRepositoryRoot();
        var version = $"0.1.0-result-cases.{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        var feed = Path.Combine(_directory, "feed");
        foreach (var package in (string[])["Elarion.Abstractions", "Elarion"]) {
            var packed = await DotnetAsync(root, "pack", Path.Combine(root, "src", package, package + ".csproj"),
                "--configuration", TestConfiguration, "--no-build", "--output", feed, $"-p:PackageVersion={version}");
            packed.ExitCode.Should().Be(0, packed.ToString());
        }

        using (var contracts = ZipFile.OpenRead(Path.Combine(feed, $"Elarion.Abstractions.{version}.nupkg")))
            contracts.Entries.Select(static entry => entry.FullName)
                .Should().Contain("analyzers/dotnet/cs/Elarion.Abstractions.Generators.dll");

        var application = WriteFixture(feed, version);

        // Every case has an arm and a section. The contract assembly references the contracts package alone; the
        // application references the core alone and declares an error of its own, so the generator reached it through
        // the core's dependency, and reached it once: a second copy would write every member a second time.
        var complete = await BuildAsync(application);
        complete.ExitCode.Should().Be(0, complete.ToString());

        var missingArm = await BuildAsync(application, "-p:Missing=ARM");
        missingArm.ExitCode.Should().NotBe(0, missingArm.ToString());
        missingArm.StandardOutput.Should().Contain("error CS8509").And.NotContain("error ELRPC032");

        // CS8509 is the compiler's warning; an application that wants it back says so.
        var optedOut = await BuildAsync(application, "-p:Missing=ARM", "-p:OptOut=true");
        optedOut.ExitCode.Should().Be(0, optedOut.ToString());
        optedOut.StandardOutput.Should().Contain("warning CS8509");

        var missingSection = await BuildAsync(application, "-p:Missing=SECTION");
        missingSection.ExitCode.Should().NotBe(0, missingSection.ToString());
        missingSection.StandardOutput.Should().Contain("error ELRPC032").And.Contain("'OrderClosed'")
            .And.NotContain("error CS8509");

        // A catch-all that throws hides the cases the arms before it left, in an expression and in a statement; the
        // compiler accepts both.
        var hidden = await BuildAsync(application, "-p:Missing=CATCHALL");
        hidden.ExitCode.Should().NotBe(0, hidden.ToString());
        hidden.StandardOutput.Should().Contain("does not handle 'OrderClosed', 'AppError'").And.NotContain("error CS8509");
        hidden.StandardOutput.Split('\n').Where(static line => line.Contains("error ELRPC032"))
            .Select(static line => line[..line.IndexOf(": error", StringComparison.Ordinal)]).Distinct()
            .Should().HaveCount(2, "the expression and the statement are each reported: " + hidden);
    }

    private string WriteFixture(string feed, string version) {
        // The two packed packages are extracted into a folder of the fixture; everything else is read from the
        // machine's package folder, so a run leaves nothing behind there.
        var machinePackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        Write("Directory.Build.props",
            $"""
             <Project>
               <PropertyGroup>
                 <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                 <Nullable>enable</Nullable>
                 <ImplicitUsings>enable</ImplicitUsings>
                 <RestoreAdditionalProjectSources>{feed}</RestoreAdditionalProjectSources>
                 <RestorePackagesPath>{Path.Combine(_directory, "packages")}</RestorePackagesPath>
                 <RestoreAdditionalProjectFallbackFolders>{machinePackages}</RestoreAdditionalProjectFallbackFolders>
               </PropertyGroup>
             </Project>
             """);
        Write("Contract/Contract.csproj",
            $"""
             <Project Sdk="Microsoft.NET.Sdk">
               <ItemGroup>
                 <PackageReference Include="Elarion.Abstractions" Version="{version}" />
               </ItemGroup>
             </Project>
             """);
        Write("Contract/Orders.cs",
            """
            using Elarion.Abstractions;

            namespace Fixture.Contract;

            public sealed record Order(int Id);

            [DeclaredError("orders.not_found", ErrorKind.NotFound)]
            public sealed partial record OrderNotFound(int Id);

            [DeclaredError("orders.closed", ErrorKind.Conflict, Message = "The order is closed.")]
            public sealed partial record OrderClosed;

            public interface IOrders {
                Result<Order, OrderNotFound, OrderClosed> Find(int id);
            }
            """);
        Write("Application/Application.csproj",
            $"""
             <Project Sdk="Microsoft.NET.Sdk">
               <PropertyGroup>
                 <DefineConstants Condition="'$(Missing)' != ''">$(DefineConstants);MISSING_$(Missing)</DefineConstants>
                 <WarningsNotAsErrors Condition="'$(OptOut)' == 'true'">$(WarningsNotAsErrors);CS8509</WarningsNotAsErrors>
               </PropertyGroup>
               <ItemGroup>
                 <PackageReference Include="Elarion" Version="{version}" />
                 <ProjectReference Include="..\Contract\Contract.csproj" />
               </ItemGroup>
             </Project>
             """);
        Write("Application/Orders.cs",
            """
            using Elarion.Abstractions;
            using Fixture.Contract;

            namespace Fixture.Application;

            [DeclaredError("orders.held", ErrorKind.BusinessRule)]
            public sealed partial record OrderHeld(string Message);

            public sealed class Orders : IOrders {
                public Result<Order, OrderNotFound, OrderClosed> Find(int id) {
                    if (id == 0) return new OrderNotFound(id);
                    if (id == 1) return new OrderClosed();
                    return new Order(id);
                }

                public static Result<Order, OrderHeld> Hold(Order order) {
                    if (order.Id > 100) return new OrderHeld("Too many.");
                    return order;
                }

                public static string Expression(Result<Order, OrderNotFound, OrderClosed> result) => result switch {
                    Order order => "order " + order.Id,
                    OrderNotFound missing => "missing " + missing.Id,
            #if !MISSING_ARM
                    OrderClosed => "closed",
            #endif
                    AppError error => error.Code
                };

                public static string Statement(Result<Order, OrderNotFound, OrderClosed> result) {
                    var text = "";
                    switch (result) {
                        case Order order:
                            text = "order " + order.Id;
                            break;
                        case OrderNotFound missing:
                            text = "missing " + missing.Id;
                            break;
            #if !MISSING_SECTION
                        case OrderClosed:
                            text = "closed";
                            break;
            #endif
                        case AppError error:
                            text = error.Code;
                            break;
                    }

                    return text;
                }

                // A case taken apart is handled as much as one that is named: every pattern on a member always matches.
                public static string TakenApart(Result<Order, OrderNotFound, OrderClosed> result) {
                    switch (result) {
                        case Order(var id): return "order " + id;
                        case OrderNotFound { Id: var id }: return "missing " + id;
                        case OrderClosed { }: return "closed";
                        case AppError { Code: string code }: return code;
                    }

                    throw new InvalidOperationException();
                }
            #if MISSING_CATCHALL

                public static string HiddenInAnExpression(Result<Order, OrderNotFound, OrderClosed> result) => result switch {
                    Order order => "order " + order.Id,
                    OrderNotFound(var id) => "missing " + id,
                    _ => throw new InvalidOperationException()
                };

                public static string HiddenInAStatement(Result<Order, OrderNotFound, OrderClosed> result) {
                    switch (result) {
                        case Order order: return "order " + order.Id;
                        case OrderNotFound(var id): return "missing " + id;
                        case var _: throw new InvalidOperationException();
                    }
                }
            #endif
            }
            """);
        return Path.Combine(_directory, "Application");
    }

    private void Write(string file, string content) {
        var path = Path.Combine(_directory, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static Task<CommandResult> BuildAsync(string project, params string[] properties) {
        // No build server outlives the run: the fixture's folder is deleted after it.
        return DotnetAsync(project,
            ["build", "--configuration", TestConfiguration, "-nodeReuse:false", "-p:UseSharedCompilation=false", .. properties]);
    }

    private static async Task<CommandResult> DotnetAsync(string workingDirectory, params string[] arguments) {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath ? hostPath : "dotnet";
        var startInfo = new ProcessStartInfo(dotnet) {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            WorkingDirectory = workingDirectory
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";

        using var process = Process.Start(startInfo)!;
        var standardOutput = process.StandardOutput.ReadToEndAsync(Ct);
        var standardError = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return new CommandResult(process.ExitCode, await standardOutput, await standardError);
    }

    private static string TestConfiguration =>
        new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent?.Name ?? "Debug";

    private static string FindRepositoryRoot() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx")))
                return directory.FullName;
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }

    private sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError) {
        public override string ToString() {
            return $"exit code {ExitCode}\n{StandardOutput}\n{StandardError}";
        }
    }
}
