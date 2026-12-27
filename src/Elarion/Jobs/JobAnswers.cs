using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Results;

namespace Elarion.Jobs;

/// <summary>
/// The answer of a job that runs as a workflow step (spec 0083, FR-012): the success value of its handler, told
/// to the run that waits for it. Called by the code the generator emits for a <c>[Job]</c> handler; an
/// application does not call it.
/// </summary>
/// <remarks>
/// The step that ends a message in the command transaction hands the response over
/// (<see cref="Pipeline.MessageCompletionDecorator{TRequest,TResponse}"/>); a <c>[NoTransaction]</c> job's generated
/// dispatch does with <see cref="Answered{TResponse}"/>. The end of the job then tells it to the run that waits.
/// Outside a job that is a step, both cost one check.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class JobAnswers {
    /// <summary>
    /// The JSON of <paramref name="value"/> with the metadata of <paramref name="options"/>, which the module's generated
    /// JSON context describes, so it works on a NativeAOT host; <see langword="null"/> for a <see cref="Unit"/>.
    /// </summary>
    /// <exception cref="NotSupportedException">The options have no metadata of <typeparamref name="T"/>.</exception>
    public static string? Serialize<T>(T value, JsonSerializerOptions options) {
        ArgumentNullException.ThrowIfNull(options);
        if (typeof(T) == typeof(Unit)) return null;

        return JsonSerializer.Serialize(value, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));
    }

    /// <summary>
    /// Hands the response of the dispatched command to the job of the scope of <paramref name="services"/>, which keeps
    /// its answer when it is a workflow step; does nothing for any other job.
    /// </summary>
    public static void Answered<TResponse>(IServiceProvider services, TResponse response) {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService(typeof(IJobContext)) is JobRun { ExpectsAnswer: true } run) run.Answered(response);
    }
}
