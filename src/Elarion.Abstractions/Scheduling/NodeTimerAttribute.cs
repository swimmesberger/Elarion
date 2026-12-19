using Elarion.Abstractions.Jobs;

namespace Elarion.Abstractions.Scheduling;

/// <summary>
/// Repeats this method in memory on every node: with three nodes it runs three times. Nothing is stored, and a run cut
/// off by a crash is lost. For work the application must do once, use <c>[Job]</c> with <see cref="ScheduleAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// It goes on a method of a service in a module that returns <see cref="Task"/> or <see cref="ValueTask"/> and takes
/// nothing or a <see cref="CancellationToken"/>; another shape, a generic method or an interval the build cannot read is
/// <c>ELJOB011</c>, and so is a cron expression, which belongs to <see cref="ScheduleAttribute"/>. The method runs when
/// the host starts, or after <see cref="InitialDelay"/>, and again when <see cref="Interval"/> has passed since the end
/// of the run before, so two runs on one node never overlap. Each run has a scope of its own and runs as an application
/// call; it needs no database. A run that throws is logged, and the timer goes on.
/// </para>
/// <para>
/// Every value accepts a configuration placeholder, <c>${Key}</c> or <c>${Key:-default}</c>. A changed value takes effect
/// at once, without a restart; the host refuses to start with a configured value the build would have rejected.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Service(Scope = ServiceScope.Singleton)]
/// public sealed class PriceCache(IServiceScopeFactory scopes) {
///     [NodeTimer("5m")]
///     public async ValueTask RefreshAsync(CancellationToken ct) { … }
/// }
///
/// [NodeTimer("${Catalog:RefreshInterval:-5m}", InitialDelay = "30s", Enabled = "${Catalog:Refresh:-true}")]
/// public ValueTask RefreshAsync(CancellationToken ct) { … }
/// </code>
/// </example>
/// <param name="interval">
/// The time between the end of one run and the start of the next: a time span (<c>"00:05:00"</c>) or a number with
/// <c>ms</c>, <c>s</c>, <c>m</c>, <c>h</c> or <c>d</c> (<c>"5m"</c>), or a placeholder.
/// </param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class NodeTimerAttribute(string interval) : Attribute {
    /// <summary>
    /// The time between the end of one run and the start of the next: a time span or a number with <c>ms</c>, <c>s</c>,
    /// <c>m</c>, <c>h</c> or <c>d</c>, or a placeholder.
    /// </summary>
    public string Interval { get; } = interval;

    /// <summary>
    /// How long after the host's start the first run waits, in the format of <see cref="Interval"/>; without it the
    /// first run starts with the host.
    /// </summary>
    public string? InitialDelay { get; init; }

    /// <summary>
    /// Whether the timer runs: <c>"true"</c>, <c>"false"</c> or a placeholder. A placeholder that is not configured and
    /// has no default means enabled. A timer switched off runs again when it is switched on, as soon as its interval has
    /// passed since its last run.
    /// </summary>
    public string? Enabled { get; init; }
}
