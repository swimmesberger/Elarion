using Elarion.Testing;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The grant snapshot (ADR-0217): <c>Billing.Api/elarion-grants.json</c> lists what each role the host grants to may do,
/// the TimeTracking module's permission sets expanded. A module version that widens a set, or a module that the admin
/// role now covers, changes the file, and this test rewrites it and fails: commit it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class GrantsTests(BillingHost host) : IClassFixture<BillingHost> {
    [Fact]
    public async Task TheEffectivePermissionsOfEveryRole_AreTheCommittedOnes() {
        host.SkipWhenUnavailable();

        await ElarionGrantSnapshot.VerifyAsync(
            host.Services, Path.Combine(ApiFolder(), ElarionGrantSnapshot.FileName), TestContext.Current.CancellationToken);
    }

    // The test runs from the build output below the sample's folder, the one that holds Billing.Api.
    private static string ApiFolder() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            var api = Path.Combine(directory.FullName, "Billing.Api");
            if (File.Exists(Path.Combine(api, "Program.cs"))) return api;
        }

        throw new InvalidOperationException($"No Billing.Api folder above {AppContext.BaseDirectory}.");
    }
}
