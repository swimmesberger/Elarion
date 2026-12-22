namespace Elarion.Abstractions.Workflows;

/// <summary>
/// A signal of a workflow (spec 0083, FR-017): a value that arrives from outside while a run waits for it, such as a
/// person's approval. Declare it once, as a <c>public static readonly</c> field of the workflow class; the run waits for
/// it with <see cref="IWorkflowRun.WaitAsync{T}(Signal{T}, TimeSpan)"/> and a command sends it with
/// <see cref="IWorkflows.SignalAsync{T}(Signal{T}, string, T, CancellationToken)"/>, so both sides use one name and one
/// type.
/// </summary>
/// <remarks>
/// <para>
/// The name is stored with every signal that is sent and every wait that is recorded, so it is a stored contract: one
/// name per signal of a workflow, from 1 to <see cref="MaxNameLength"/> characters, letters, digits, <c>'_'</c> and
/// <c>'-'</c> in dot-separated segments that start with a letter. Two signals of one name in one workflow are the build
/// error <c>ELWF006</c>, a signal that is not a <c>static readonly</c> field of its workflow <c>ELWF004</c>, and one whose
/// name the build cannot read <c>ELWF005</c>.
/// </para>
/// <para>
/// The value is stored as JSON with the metadata of the workflow's module, which the build describes: the value type is
/// a root of the module's generated JSON metadata, as a workflow's input is, and is never read by reflection. A value is
/// a class, so a wait that timed out answers <see langword="null"/> and a pattern such as
/// <c>approval is not { Granted: true }</c> covers both.
/// </para>
/// </remarks>
public abstract class Signal {
    /// <summary>The longest name of a signal, in characters.</summary>
    public const int MaxNameLength = 100;

    private protected Signal(string name) {
        ArgumentNullException.ThrowIfNull(name);
        if (NameProblem(name) is { } problem)
            throw new ArgumentException($"The signal name '{name}' cannot be used: {problem}.", nameof(name));

        Name = name;
    }

    /// <summary>The signal's name, unique among the signals of its workflow.</summary>
    public string Name { get; }

    /// <summary>The type of the signal's value.</summary>
    public abstract Type ValueType { get; }

    /// <inheritdoc />
    public override string ToString() => Name;

    // The rules of a job's name, which the build checks with the same words (ELWF005), shorter by the room a wait's record
    // name needs around it.
    private static string? NameProblem(string name) {
        if (name.Length == 0) return "it is empty; name what arrives (\"approval\")";
        if (name.Length > MaxNameLength) return $"it is longer than {MaxNameLength} characters";

        foreach (var segment in name.Split('.')) {
            if (segment.Length == 0 || !char.IsAsciiLetter(segment[0]))
                return "each dot-separated segment starts with a letter (\"approval\")";

            foreach (var c in segment)
                if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-')
                    return $"'{c}' is not allowed; use letters, digits, '_' and '-' in dot-separated segments";
        }

        return null;
    }
}

/// <summary>A signal whose value is a <typeparamref name="T"/> (spec 0083, FR-017).</summary>
/// <typeparam name="T">The value's type, a class with JSON metadata in the workflow's module.</typeparam>
/// <example>
/// <code>
/// [Workflow("stacks.safeDeploy")]
/// public sealed class SafeDeploy : IWorkflow&lt;SafeDeploy.Input&gt; {
///     public static readonly Signal&lt;Approval&gt; Approval = new("approval");
///
///     public async ValueTask&lt;Result&gt; RunAsync(Input input, IWorkflowRun run) {
///         var approval = await run.WaitAsync(Approval, timeout: TimeSpan.FromDays(3));
///         if (approval is not { Granted: true }) return AppError.BusinessRule("The deployment was not approved.");
///         …
///     }
/// }
///
/// await workflows.SignalAsync(SafeDeploy.Approval, $"stack:{stackId}", new Approval(true), ct);
/// </code>
/// </example>
public sealed class Signal<T> : Signal where T : class {
    /// <summary>Declares the signal <paramref name="name"/>.</summary>
    /// <param name="name">The signal's name, unique among the signals of its workflow.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> breaks the rules of a signal's name.</exception>
    public Signal(string name) : base(name) { }

    /// <inheritdoc />
    public override Type ValueType => typeof(T);
}
