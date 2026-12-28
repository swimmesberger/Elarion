using System.Data.Common;
using AwesomeAssertions;
using Elarion.Sql;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>The keys <c>ByKeys</c> makes (ADR-0179): they hold the values they were given instead of a copy.</summary>
public sealed class SqlKeysTests {
    [Fact]
    public void ByKeys_OfAnArrayOrAList_HoldsThemAsTheyAre() {
        string[] array = ["a", "b"];
        List<string> list = ["a", "b"];

        WriteSetting.ByKeys(array).TryGetValues<string>(out var fromArray).Should().BeTrue();
        WriteSetting.ByKeys(list).TryGetValues<string>(out var fromList).Should().BeTrue();

        fromArray.Should().BeSameAs(array);
        fromList.Should().BeSameAs(list);
    }

    [Fact]
    public void ByKeys_OfAnotherSequence_CopiesItIntoAnArrayOnce() {
        var reads = 0;
        var values = new[] { "a", "b", "c" }.Select(value => {
            reads++;
            return value;
        });

        var keys = WriteSetting.ByKeys(values);

        keys.TryGetValues<string>(out var held).Should().BeTrue();
        held.Should().BeOfType<string[]>().Which.Should().Equal("a", "b", "c");
        reads.Should().Be(3);
        keys.TryGetValues<int>(out _).Should().BeFalse();
    }

    [Fact]
    public void ByKeys_IsAListOfTheKeys() {
        var keys = WriteSetting.ByKeys(["a", "b"]);

        keys.Count.Should().Be(2);
        keys[1].Should().Be(WriteSetting.ByKey("b"));
        keys.Should().Equal(WriteSetting.ByKey("a"), WriteSetting.ByKey("b"));
    }

    [Fact]
    public void ByKeys_ReadsAListWhenAStatementRuns_NotWhenTheKeysAreMade() {
        List<string> list = ["a"];
        var keys = WriteSetting.ByKeys(list);

        list.Add("b");

        keys.Should().Equal(WriteSetting.ByKey("a"), WriteSetting.ByKey("b"));
    }

    [Fact]
    public void BindingKeysMadeOfValues_CopiesThemIntoNoNewArray() {
        List<long> values = [.. Enumerable.Range(1, 1000).Select(static value => (long)value)];
        var keys = SqlKeys<long>.Of(values, static value => value);
        var statement = new SummingStatement();
        using var command = new SqliteCommand();
        keys.BindList(command, statement);
        statement.BindArrays(command, keys);

        const int iterations = 100;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++) {
            keys.BindList(command, statement);
            statement.BindArrays(command, keys);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Zero expected, but the runtime empties the shared pool in a garbage collection when memory is short, and the
        // next binding then fills it again with one array. A tenth of an array per binding absorbs that without letting
        // a new array for each binding (8,000 bytes) pass.
        var bytesPerBinding = allocated / (iterations * 2d);
        bytesPerBinding.Should().BeLessThan(values.Count * sizeof(long) / 10d,
            "the list and the array binders read the keys from a pooled array (ADR-0179)");
        statement.Sum.Should().Be((iterations + 1) * 2 * 500_500L);
    }

    [Fact]
    public void BindingKeysMadeOfAList_ReadsTheListAsItIsWhenTheStatementRuns() {
        List<long> values = [1, 2];
        var keys = SqlKeys<long>.Of(values, static value => value);
        var statement = new RecordingStatement();
        using var command = new SqliteCommand();
        keys.BindList(command, statement);

        values.Add(3);
        keys.BindList(command, statement);

        statement.Bound.Should().BeEquivalentTo([new long[] { 1, 2 }, [1, 2, 3]],
            options => options.WithStrictOrdering());
    }

    /// <summary>A statement that adds up the keys it is given, so that binding them allocates nothing of its own.</summary>
    private sealed class SummingStatement() : SqlKeysStatement<long>("", "", "", 1) {
        public long Sum { get; private set; }

        public override void BindArrays(DbCommand command, ReadOnlySpan<long> keys) {
            foreach (var key in keys) Sum += key;
        }

        public override void BindList(DbCommand command, ReadOnlySpan<long> keys) {
            foreach (var key in keys) Sum += key;
        }
    }

    /// <summary>A statement that keeps a copy of the keys of each binding.</summary>
    private sealed class RecordingStatement() : SqlKeysStatement<long>("", "", "", 1) {
        public List<long[]> Bound { get; } = [];

        public override void BindArrays(DbCommand command, ReadOnlySpan<long> keys) {
            Bound.Add(keys.ToArray());
        }

        public override void BindList(DbCommand command, ReadOnlySpan<long> keys) {
            Bound.Add(keys.ToArray());
        }
    }
}
