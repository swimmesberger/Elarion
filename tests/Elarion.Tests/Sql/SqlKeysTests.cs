using AwesomeAssertions;
using Elarion.Sql;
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
}
