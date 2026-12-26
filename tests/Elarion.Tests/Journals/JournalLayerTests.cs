using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Journals;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Journals;

/// <summary>A layer with a journal and a consumer of its own, by public API only, and what is recorded of a call (spec 0113).</summary>
public sealed class JournalLayerTests(JournalSqliteFixture fixture) : IClassFixture<JournalSqliteFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0113_FR027_ALayer_RegistersAJournalAndAConsumerByName_AndSendsOnInTheTransactionOfItsPosition() {
        await using var node = await fixture.StartAsync(services: static services => {
            services.AddSingleton(new JournalDescriptor { Name = "layer.log" });
            services.AddSingleton(new JournalConsumerDescriptor {
                Name = "layer-reader", Journal = "layer.log", Start = JournalStart.Beginning, BatchSize = 50,
                OpenAsync = static (_, entries, _) => new ValueTask<object>(entries),
                DispatchAsync = static async (services, request, ct) => {
                    var entries = (IReadOnlyList<StoredEntry>)request;
                    await using var unit = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct);
                    await services.GetRequiredService<IJournal<NoteEntry>>().AppendManyAsync(
                        [.. entries.Select(static entry => new NoteEntry(entry.Body, (int)entry.Number!.Value))], ct);
                    await services.GetRequiredService<IMessageContext>().CompleteAsync(ct);
                    await unit.CommitAsync(ct);
                    return null;
                }
            });
        });
        await using (var scope = node.Host.CreateScope())
            await scope.Get<IJournalStore>().AppendAsync("layer.log",
                [.. Enumerable.Range(1, 60).Select(static number => new NewEntry { Id = Guid.CreateVersion7(), Name = "any", Key = "k", Body = $"b{number}" })], Ct);
        await node.WaitAsync(async () => await node.InfoAsync("layer-reader") is { End: 60, Behind: 0 } && node.Got("note-outside").Count == 60);

        Assert.Equal(Enumerable.Range(1, 60), node.Got("note-outside").Order());
        Assert.Equal(60, await node.ValueAsync<long>(new SqlStatement($"SELECT last_number FROM elarion_journals WHERE name = 'notes'")));
    }

    [Fact]
    public async Task Spec0125_FR006_ALayer_SaysTheRoleOfAnEntry_AndOneItCannotRead_HoldsNobodyUp() {
        ConcurrentQueue<string> got = new();
        MutableRoleLease lease = new() { Role = "plant" };
        await using var node = await fixture.StartAsync(services: services => {
            services.AddSingleton<IRoleLeaseRegistry>(new FakeRoleLeaseRegistry(lease));
            services.AddSingleton(new JournalDescriptor { Name = "layer.roles" });
            services.AddSingleton(new JournalConsumerDescriptor {
                Name = "layer-roles", Journal = "layer.roles", Start = JournalStart.Beginning, BatchSize = 50,
                RoleOf = static (_, entry) => entry.Body switch {
                    "bad" => throw new FormatException("unreadable"),
                    _ when entry.Body.StartsWith("plant", StringComparison.Ordinal) => "plant",
                    _ => null
                },
                OpenAsync = static (_, entries, _) => new ValueTask<object>(entries),
                DispatchAsync = (_, request, _) => {
                    foreach (var entry in (IReadOnlyList<StoredEntry>)request) got.Enqueue(entry.Body);
                    return new ValueTask<AppError?>((AppError?)null);
                }
            });
        });
        await using (var scope = node.Host.CreateScope())
            await scope.Get<IJournalStore>().AppendAsync("layer.roles", [
                .. new[] { ("a", "plant 1"), ("b", "any 1"), (null, "plant 0"), ("a", "plant 2"), ("c", "bad"), ("b", "any 2"), ("a", "plant 3") }
                    .Select(static entry => new NewEntry { Id = Guid.CreateVersion7(), Name = "any", Key = entry.Item1, Body = entry.Item2 })
            ], Ct);
        await node.WaitAsync(async () => await node.InfoAsync("layer-roles") is { End: 7, Behind: 0, Waiting: 4, Dead: 0 });
        Assert.Equal(["any 1", "any 2", "bad"], got.Order());

        lease.IsHeld = true;
        await node.DoneAsync("layer-roles");
        Assert.Equal(["plant 1", "plant 2", "plant 3"], got.Where(static body => body.StartsWith("plant", StringComparison.Ordinal) && body != "plant 0"));
        Assert.Equal(7, got.Count);
    }

    [Fact]
    public async Task Spec0113_FR029_ACall_IsASpanUnderTheAppend_AndEntriesAndDistanceAreMetrics() {
        using var source = new ActivitySource($"journal-test-{Guid.NewGuid():N}");
        using var spans = new ActivityCollector(JournalTelemetry.ActivitySourceName, source.Name);
        using var metrics = new MeterCollector(JournalTelemetry.MeterName);
        await using var node = await fixture.StartAsync();
        ActivityTraceId trace;
        using (var request = source.StartActivity("request")) {
            trace = request!.TraceId;
            await node.AppendAsync(new OrderPaid("traced", 1));
        }

        await node.DoneAsync("order-state", "order-paid");
        await node.WaitAsync(() => Task.FromResult(Calls().Length == 2));
        Assert.Equal(["journal order-paid", "journal order-state"], Calls().Select(static span => span.DisplayName).Order());
        Assert.All(Calls(), static span => {
            Assert.Equal(ActivityKind.Consumer, span.Kind);
            Assert.Equal(("orders", "done", 1), (span.GetTag(JournalTelemetry.JournalTag), span.GetTag(JournalTelemetry.OutcomeTag), span.GetTag("elarion.journal.batch_size")));
        });
        Assert.Contains(metrics.Measurements, static m => m.InstrumentName == "elarion.journals.appended" && m.HasTag(JournalTelemetry.JournalTag, "orders"));
        Assert.Contains(metrics.Measurements, static m => m.InstrumentName == "elarion.journals.handled" && m.HasTag(JournalTelemetry.ConsumerTag, "order-paid")
                                                          && m.HasTag(JournalTelemetry.OutcomeTag, "done"));
        Assert.Contains(metrics.Measurements, static m => m.InstrumentName == "elarion.journals.call.duration" && m.HasTag(JournalTelemetry.ConsumerTag, "order-state"));
        await node.WaitAsync(() => {
            metrics.RecordObservableInstruments();
            return Task.FromResult(metrics.Measurements.Any(static m => m.InstrumentName == "elarion.journals.behind"
                                                                        && m.HasTag(JournalTelemetry.ConsumerTag, "order-paid")));
        });

        // Other tests may record at the same time.
        Activity[] Calls() {
            return [.. spans.Activities.Where(span => span.Source.Name == JournalTelemetry.ActivitySourceName && span.TraceId == trace)];
        }
    }

    [Fact]
    public async Task Spec0113_FR032_OnSqlite_TheConsumerTakesThePositionUnderItsFormerNameOver() {
        await using var node = await fixture.StartAsync(false, static services => {
            for (var i = 0; i < services.Count; i++)
                if (services[i].ImplementationInstance is JournalConsumerDescriptor { Name: "order-paid" } consumer)
                    services[i] = ServiceDescriptor.Singleton(consumer with { Aliases = ["order-mail"] });
        });
        await node.AppendAsync(new OrderPaid("a", 1));
        // As a build stored it that knew the consumer under its former name.
        await using (var scope = node.Host.CreateScope()) {
            await scope.Session.ExecuteAsync($"UPDATE elarion_journal_consumers SET name = 'order-mail', pause_note = 'kept' WHERE name = 'order-paid'", Ct);
            await scope.Session.ExecuteAsync($"UPDATE elarion_journal_slices SET consumer = 'order-mail' WHERE consumer = 'order-paid'", Ct);
        }

        node.Host.Services.GetRequiredService<JournalDatabase>().Forget();
        await node.AppendAsync(new OrderPaid("a", 2));
        await node.StartAsync();
        await node.DoneAsync("order-paid");
        Assert.Equal([1, 2], node.Got("order-paid"));
        Assert.Equal("kept", (await node.InfoAsync("order-paid")).PauseNote);
        Assert.Equal(0, await node.ValueAsync<long>(new SqlStatement($"SELECT count(*) FROM elarion_journal_slices WHERE consumer = 'order-mail'")));
    }

    [Fact]
    public async Task Spec0113_FR031_AnIdleNode_AsksOnceAPoll_HoweverManyConsumersThereAre() {
        await using var node = await fixture.StartAsync(services: static services => {
            for (var i = 0; i < 30; i++)
                services.AddSingleton(new JournalConsumerDescriptor {
                    Name = $"idle-{i}", Journal = "orders",
                    OpenAsync = static (_, entries, _) => new ValueTask<object>(entries[0]),
                    DispatchAsync = static (_, _, _) => new ValueTask<AppError?>((AppError?)null)
                });
        });
        await node.WaitAsync(() => Task.FromResult(node.Worker.SliceCount == 34 * 16));
        // Its lease and the assignment have a rhythm of their own.
        node.Options.LeaseDuration = TimeSpan.FromMinutes(10);
        await Task.Delay(300, Ct);

        var log = new StatementCounter(node.Host.Services.GetRequiredService<ISqlCatalogDatabase>().GetDataSource().ConnectionString);
        var polls = node.Worker.Polls;
        using (SqlCommandListeners.Add(log)) await node.WaitAsync(() => Task.FromResult(node.Worker.Polls >= polls + 20));
        var asked = node.Worker.Polls - polls;
        Assert.InRange(log.Count, asked - 2, asked + 4);
    }

    private sealed class StatementCounter(string connectionString) : ISqlCommandListener {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void OnCommand(DbCommand command) {
            if (command.Connection?.ConnectionString == connectionString && command.CommandText.Contains("elarion_journal", StringComparison.Ordinal))
                Interlocked.Increment(ref _count);
        }
    }
}
