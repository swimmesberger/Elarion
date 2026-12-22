using AwesomeAssertions;
using Elarion.Jobs;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The shares of the queues of one priority by their weights (spec 0093, ADR-0253), without a database: which queue gets
/// each free place of a claim, over many claims.
/// </summary>
public sealed class QueueSharesTests {
    private const string Basic = "basic";
    private const string Normal = "normal";
    private const string Premium = "premium";

    private readonly QueueShares _shares = new();

    [Fact]
    public void Spec0093_FR006_FR011_TheStartsOfThreeTiers_RepeatOneExactOrder() {
        var starts = Claims(places: 1, claims: 36, Tiers());

        Letters(starts).Should().Be(string.Concat(Enumerable.Repeat("ppnpppnpppnb", 3)));
    }

    [Fact]
    public void Spec0093_FR006_AnyTwelveStartsInARow_HoldOneThreeAndEight() {
        var starts = Claims(places: 1, claims: 1_200, Tiers());

        for (var from = 0; from + 12 <= starts.Count; from++)
            Counts(starts.Skip(from).Take(12)).Should().Be((1, 3, 8), "from start {0}", from);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(12)]
    [InlineData(100)]
    public void Spec0093_FR007_TheSharesHold_HoweverManyPlacesAClaimHas(int places) {
        var starts = Claims(places, claims: 1_200 / places, Tiers());

        // The same order as places that come free one by one.
        Letters(starts).Should().Be(string.Concat(Enumerable.Repeat("ppnpppnpppnb", 100)));
    }

    [Fact]
    public void Spec0093_FR012_EqualWeights_TakeTurnsByStart_AlsoBesideAQueueWithoutWork() {
        QueueRoom[] rooms = [Room("a", 1), Room("b", 1), Room("c", 1)];

        Claims(places: 1, claims: 6, rooms).Should().Equal("a", "b", "c", "a", "b", "c");
        var withoutB = Claims(places: 1, claims: 60, rooms, busy: static queue => queue != "b");
        withoutB.Count(static queue => queue == "a").Should().Be(30, "the empty queue's turns go to both others");
        withoutB.Count(static queue => queue == "c").Should().Be(30);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    public void Spec0093_FR009_FR010_AQueueAloneTakesEveryPlace_AndTheOthersComeBackWithoutARunToCatchUp(int places) {
        foreach (var alone in new[] { Basic, Normal, Premium }) {
            Claims(places, claims: 600 / places, Tiers(), busy: queue => queue == alone)
                .Should().HaveCount(600).And.OnlyContain(queue => queue == alone);

            // The others banked none of the 600 starts, and the one that had them owes none: the shares hold at once, to
            // the one start by which the first turns of the returning queues may come early or late.
            for (var starts = 12; starts <= 120; starts += 12) {
                var (basic, normal, premium) = Counts(Claims(places: 1, claims: 12, Tiers()));
                basic.Should().BeInRange(0, 2);
                normal.Should().BeInRange(2, 4);
                premium.Should().BeInRange(7, 9);
            }

            Counts(Claims(places: 1, claims: 120, Tiers())).Should().Be((10, 30, 80));
        }
    }

    [Fact]
    public void Spec0093_FR010_AQueueThatRunsOutWithinAClaim_BanksNothingForTheRestOfIt() {
        var premium = 1;
        var first = Claim(100, Tiers(), queue => queue != Premium || premium-- > 0);

        first.Count(static queue => queue == Premium).Should().Be(1);
        Counts(Claims(places: 1, claims: 12, Tiers())).Should().Be((1, 3, 8));
    }

    [Fact]
    public void Spec0093_FR014_TheShareOfAQueueAtItsLimit_GoesToTheOthersByTheirWeights() {
        QueueRoom[] rooms = [Room(Basic, 1), Room(Normal, 3), Room(Premium, 8, room: 4)];

        Counts(Claim(12, rooms)).Should().Be((2, 6, 4));
        rooms[2] = rooms[2] with { Room = 0 };
        Counts(Claim(8, rooms)).Should().Be((2, 6, 0));
    }

    [Fact]
    public void Spec0093_FR013_AHigherPriorityGoesFirst_WhateverTheWeights_AndTheQueuesBelowShareTheRest() {
        QueueRoom[] rooms = [
            Room(Basic, 1), Room(Normal, 3), Room("urgent", 1, room: 4, priority: 5), Room("filler", 1000, priority: -1)
        ];

        var starts = Claim(12, rooms);

        starts.Take(4).Should().OnlyContain(static queue => queue == "urgent");
        Counts(starts).Should().Be((2, 6, 0));
        starts.Should().NotContain("filler");
    }

    [Fact]
    public void Spec0093_FR006_StartsOfAnotherPriority_DoNotMoveTheShares() {
        // Each priority has a present of its own: the starts below or above must not count as time that passed here.
        QueueRoom[] rooms = [.. Tiers(), Room("urgent-a", 1, priority: 5), Room("urgent-b", 7, priority: 5)];
        var tiers = new List<string>();
        for (var claim = 0; claim < 120; claim++) {
            Claim(3, rooms, static queue => queue.StartsWith("urgent", StringComparison.Ordinal));
            tiers.AddRange(Claim(1, rooms, static queue => !queue.StartsWith("urgent", StringComparison.Ordinal)));
        }

        Letters(tiers).Should().Be(string.Concat(Enumerable.Repeat("ppnpppnpppnb", 10)));
    }

    [Fact]
    public void Spec0093_FR001_AChangedWeight_AppliesAtTheNextClaim_WithoutWaitingOutTheFormerOne() {
        QueueRoom[] before = [Room("a", 1000), Room("b", 1)];
        Claims(places: 1, claims: 10, before).Should().OnlyContain(static queue => queue == "a");

        QueueRoom[] after = [Room("a", 1), Room("b", 11)];
        var starts = Claims(places: 1, claims: 12, after);

        starts.Count(static queue => queue == "b").Should().BeInRange(10, 11);
        Claims(places: 1, claims: 120, after).Count(static queue => queue == "b").Should().BeInRange(109, 111);
    }

    [Fact]
    public void Spec0093_FR011_AClaimThatRollsBack_CountsNoStart() {
        var expected = Claims(places: 1, claims: 5, Tiers());
        var shares = new QueueShares();
        var starts = new List<string>();
        for (var claim = 0; claim < 5; claim++) {
            Walk(shares.Begin(Tiers()), 7, static _ => true);
            var turns = shares.Begin(Tiers());
            starts.AddRange(Walk(turns, 1, static _ => true));
            shares.Keep(turns);
        }

        starts.Should().Equal(expected);
    }

    [Fact]
    public void Spec0093_FR008_WhateverComesAndGoes_NoQueueWithWorkFallsMoreStartsBehindThanItsPriorityHasQueues() {
        for (var seed = 0; seed < 300; seed++) {
            var random = new Random(seed);
            var rooms = Enumerable.Range(0, random.Next(2, 7))
                .Select(index => Room("q" + index, random.Next(4) == 0 ? random.Next(1, 1001) : random.Next(1, 13)))
                .ToArray();
            var shares = new QueueShares();
            for (var stretch = 0; stretch < 12; stretch++) {
                var busy = rooms.Where(_ => random.Next(3) > 0).ToDictionary(static room => room.Queue, static room => room.Weight);
                double weights = busy.Values.Sum();
                var got = busy.Keys.ToDictionary(static queue => queue, static _ => 0);
                var starts = 0;
                for (var claim = random.Next(1, 80); claim > 0; claim--) {
                    var turns = shares.Begin(rooms);
                    foreach (var queue in Walk(turns, random.Next(1, 9), busy.ContainsKey)) {
                        got[queue]++;
                        starts++;
                        foreach (var (name, weight) in busy)
                            (starts * weight / weights - got[name]).Should().BeLessThanOrEqualTo(rooms.Length,
                                "seed {0}, stretch {1}, start {2}, queue {3}", seed, stretch, starts, name);
                    }

                    shares.Keep(turns);
                }
            }
        }
    }

    [Theory]
    [InlineData(1, 1, 1, 1, 1, 1)]
    [InlineData(1, 3, 8)]
    [InlineData(1, 1000)]
    [InlineData(5, 15, 4, 1)]
    public void Spec0093_FR018_WhileOneQueueHasWork_ClaimsOfOnePlace_ReadNoMoreQueuesThanTheRotationDid(params int[] weights) {
        var rooms = weights.Select(static (weight, index) => Room("q" + index, weight)).ToArray();
        foreach (var busy in rooms.Select(static room => room.Queue)) {
            var shares = new QueueShares();
            var asked = 0;
            for (var claim = 0; claim < 1_000; claim++) {
                var turns = shares.Begin(rooms);
                Walk(turns, 1, queue => {
                    asked++;
                    return queue == busy;
                }).Should().Equal(busy);
                shares.Keep(turns);
            }

            // The rotation began every poll at another queue, so it read half of the others on average.
            (asked / 1_000d).Should().BeLessThanOrEqualTo((weights.Length + 1) / 2d + 0.01, "only {0} has work", busy);
        }
    }

    [Fact]
    public void Spec0093_FR008_BesideAQueueOfAHigherPriority_NoQueueBelowFallsBehindItsShareOfWhatIsLeft() {
        for (var seed = 0; seed < 200; seed++) {
            var random = new Random(seed);
            QueueRoom[] below = [.. Enumerable.Range(0, 4).Select(index => Room("q" + index, random.Next(1, 20)))];
            double weights = below.Sum(static room => room.Weight);
            var got = below.ToDictionary(static room => room.Queue, static _ => 0);
            var shares = new QueueShares();
            for (var claim = 0; claim < 150; claim++) {
                QueueRoom[] rooms = [.. below, Room("above", random.Next(1, 20), room: random.Next(0, 5), priority: 1)];
                var turns = shares.Begin(rooms);
                foreach (var queue in Walk(turns, random.Next(1, 9), static _ => true).Where(got.ContainsKey)) {
                    got[queue]++;
                    var starts = got.Values.Sum();
                    foreach (var room in below)
                        (starts * room.Weight / weights - got[room.Queue]).Should().BeLessThanOrEqualTo(below.Length,
                            "seed {0}, claim {1}, queue {2}", seed, claim, room.Queue);
                }

                shares.Keep(turns);
            }
        }
    }

    private static QueueRoom Room(string queue, int weight, int room = int.MaxValue, int priority = 0) {
        return new QueueRoom(queue, room, priority, weight);
    }

    private static QueueRoom[] Tiers() {
        return [Room(Basic, 1), Room(Normal, 3), Room(Premium, 8)];
    }

    private List<string> Claims(int places, int claims, QueueRoom[] rooms, Func<string, bool>? busy = null) {
        var starts = new List<string>();
        for (var claim = 0; claim < claims; claim++) starts.AddRange(Claim(places, rooms, busy));
        return starts;
    }

    // One claim that commits: each free place goes to the queue whose turn it is, while it has work and room.
    private List<string> Claim(int places, QueueRoom[] rooms, Func<string, bool>? busy = null) {
        var turns = _shares.Begin(rooms);
        var starts = Walk(turns, places, busy ?? (static _ => true));
        _shares.Keep(turns);
        return starts;
    }

    private static List<string> Walk(QueueShares.Turns turns, int places, Func<string, bool> busy) {
        var starts = new List<string>();
        while (starts.Count < places && turns.Next() is { } next) {
            if (starts.Count(queue => queue == next.Queue) < next.Room && busy(next.Queue)) {
                starts.Add(next.Queue);
                turns.Started(next.Queue);
            }
            else {
                turns.PassOver(next.Queue);
            }
        }

        return starts;
    }

    private static string Letters(IEnumerable<string> starts) {
        return string.Concat(starts.Select(static queue => queue[0]));
    }

    private static (int Basic, int Normal, int Premium) Counts(IEnumerable<string> starts) {
        var list = starts.ToList();
        return (list.Count(static queue => queue == Basic), list.Count(static queue => queue == Normal),
            list.Count(static queue => queue == Premium));
    }
}
