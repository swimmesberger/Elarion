using AwesomeAssertions;
using Elarion.DataProtection.PostgreSql;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Xunit;

namespace Elarion.Tests.KeyRing;

/// <summary>
/// The master key changes while two nodes run (spec 0100, FR-021 to FR-024, SC-003): every entry is there once per master
/// key, so each node reads what the other writes at every step.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MasterKeyChangeTests(KeyRingFixture fixture) : IClassFixture<KeyRingFixture> {
    private readonly string _a = MasterKey.Generate();
    private readonly string _b = MasterKey.Generate();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0100_FR021_FR022_FR023_FR024_TheMasterKeyChanges_NodeByNode_WhileBothRead() {
        var database = await fixture.CreateDatabaseAsync(Ct);
        var onA = new KeyRingNodeSettings(database) { MasterKey = _a };
        var onBoth = onA with { MasterKey = _b, PreviousMasterKey = _a };
        var onB = onA with { MasterKey = _b };
        var ids = string.Join(",", new[] { KeyRingStoreTests.Id(_a), KeyRingStoreTests.Id(_b) }.Order(StringComparer.Ordinal));
        var payloads = new List<string>();

        await using (var first = await KeyRingNode.StartAsync(onA, Ct)) payloads.Add(first.Protect("0"));
        await using (var old = await KeyRingNode.StartAsync(onA, Ct)) {
            // Node 1 comes back with both, node 2 still runs on A alone.
            await using var both = await KeyRingNode.StartAsync(onBoth, Ct);
            (await KeyRingTable.CopiesAsync(database, Ct)).Should().ContainSingle().Which.Should().EndWith($" {ids}");
            ReadEachOther(old, both, payloads);

            NewKey(old);
            both.Get<IKeyManager>().GetAllKeys().Should().HaveCount(2);
            (await KeyRingTable.CopiesAsync(database, Ct)).Should().OnlyContain(static copies => copies.Contains(','),
                "the node with both added the copy the old one could not write");
            NewKey(both);
            old.Get<IKeyManager>().GetAllKeys().Should().HaveCount(3);
            (await KeyRingTable.CopiesAsync(database, Ct)).Should().HaveCount(3).And.OnlyContain(copies => copies.EndsWith($" {ids}"));
            ReadEachOther(old, both, payloads);

            // Node 2 can still be restarted with A alone, which is the way back.
            await using var back = await KeyRingNode.StartAsync(onA, Ct);
            ReadEachOther(back, both, payloads);
        }

        // Before the previous key is left out everywhere, retiring is refused by a host that still holds it.
        var early = await KeyRingCommandTests.RunAsync(onBoth, "retire-master-key");
        early.ExitCode.Should().Be(1);
        early.Error.Should().Contain("Elarion:KeyRing:PreviousMasterKey is still set");

        await using var one = await KeyRingNode.StartAsync(onB, Ct);
        await using var two = await KeyRingNode.StartAsync(onB, Ct);
        var retired = await KeyRingCommandTests.RunAsync(onB, "retire-master-key");

        retired.ExitCode.Should().Be(0, retired.Error);
        retired.Output.Should().Contain("Deleted 3 copies");
        (await KeyRingTable.CopiesAsync(database, Ct)).Should().HaveCount(3)
            .And.OnlyContain(copies => copies.EndsWith($" {KeyRingStoreTests.Id(_b)}"));
        (await KeyRingNode.RefusalAsync(onA, Ct)).Should().Contain("does not open with this host's master key");
        NewKey(one);
        two.Get<IKeyManager>().GetAllKeys().Should().HaveCount(4);
        ReadEachOther(one, two, payloads);
    }

    [Fact]
    public async Task Spec0100_FR024_AnEntryWithoutACopyUnderTheCurrentMasterKey_IsNamed_AndNothingIsDeleted() {
        var onA = new KeyRingNodeSettings(await fixture.CreateDatabaseAsync(Ct)) { MasterKey = _a };
        await using (var node = await KeyRingNode.StartAsync(onA, Ct)) { }

        await using (var node = await KeyRingNode.StartAsync(onA with { MasterKey = _b, PreviousMasterKey = _a }, Ct)) { }

        await using (var node = await KeyRingNode.StartAsync(onA, Ct)) NewKey(node);

        var before = await KeyRingTable.RowsAsync(onA.Database, Ct);
        var alone = (await KeyRingTable.CopiesAsync(onA.Database, Ct)).Single(static copies => !copies.Contains(',')).Split(' ')[0];

        var result = await KeyRingCommandTests.RunAsync(onA with { MasterKey = _b }, "retire-master-key");

        result.ExitCode.Should().Be(1);
        result.Error.Should().Contain(alone).And.Contain("Nothing was deleted");
        (await KeyRingTable.RowsAsync(onA.Database, Ct)).Should().Equal(before);
    }

    [Fact]
    public async Task ADamagedCopy_IsRefused_WhileTheOtherStillOpens() {
        var onA = new KeyRingNodeSettings(await fixture.CreateDatabaseAsync(Ct)) { MasterKey = _a };
        var onBoth = onA with { MasterKey = _b, PreviousMasterKey = _a };
        await using (var node = await KeyRingNode.StartAsync(onA, Ct)) { }

        await using (var node = await KeyRingNode.StartAsync(onBoth, Ct)) { }

        await KeyRingTable.ExecuteAsync(onA.Database,
            $"UPDATE elarion_key_ring SET payload = set_byte(payload, 40, (get_byte(payload, 40) + 1) % 256) WHERE master_key_id = '{KeyRingStoreTests.Id(_b)}'", Ct);

        (await KeyRingNode.RefusalAsync(onBoth, Ct)).Should().Contain("was changed");
        (await KeyRingCommandTests.RunAsync(onA with { MasterKey = _b }, "retire-master-key")).ExitCode.Should().Be(1);
        await using var stillOnA = await KeyRingNode.StartAsync(onA, Ct);
    }

    // Each reads what either protected, now and before.
    private static void ReadEachOther(KeyRingNode one, KeyRingNode other, List<string> payloads) {
        payloads.Add(one.Protect(payloads.Count.ToString()));
        payloads.Add(other.Protect(payloads.Count.ToString()));
        for (var i = 0; i < payloads.Count; i++) {
            one.Unprotect(payloads[i]).Should().Be(i.ToString());
            other.Unprotect(payloads[i]).Should().Be(i.ToString());
        }
    }

    private static void NewKey(KeyRingNode node) {
        var now = DateTimeOffset.UtcNow;
        node.Get<IKeyManager>().CreateNewKey(now, now.AddDays(90));
    }
}
