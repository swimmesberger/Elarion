namespace Elarion.Abstractions.Scheduling;

/// <summary>
/// A method with <see cref="NodeTimerAttribute"/> as the build read it (spec 0069): the values as declared, placeholders
/// included, which the timer service resolves while the application runs, and the generated code that calls the method.
/// </summary>
/// <remarks>
/// Emitted by the node timer generator into the registration of the method's module, so a timer exists only while its
/// module is switched on. A test may build one to run a method of its own.
/// </remarks>
public sealed record NodeTimerDescriptor {
    /// <summary>
    /// The timer's name: the full name of the method's type and the method, such as
    /// <c>Sample.Catalog.PriceCache.RefreshAsync</c>. Logs, spans and metrics name the timer by it.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>The type that declares the method; a run takes on its module's code (ADR-0181).</summary>
    public required Type DeclaringType { get; init; }

    /// <summary>The time between the end of one run and the start of the next, or a placeholder.</summary>
    public required string Interval { get; init; }

    /// <summary>The wait before the first run, or a placeholder; <see langword="null"/> to run with the host's start.</summary>
    public string? InitialDelay { get; init; }

    /// <summary>Whether the timer runs: a boolean or a placeholder; <see langword="null"/> for always.</summary>
    public string? Enabled { get; init; }

    /// <summary>
    /// Calls the method on the instance the run's scope resolves (or on the type, for a static method), with the run's
    /// token when the method takes one.
    /// </summary>
    public required Func<IServiceProvider, CancellationToken, ValueTask> InvokeAsync { get; init; }
}
