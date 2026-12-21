using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Tests.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Authorization;

/// <summary>
/// What the application's own code sends in the tests of spec 0088, scenario "The application sends a handler and it
/// runs", from every context the framework runs it in. The handlers are the generated pipelines of
/// <see cref="OperationEntryTestsModule"/>, which <see cref="AddModule"/> composes into the context's host, and
/// <see cref="SendAsync"/> sends them through <see cref="IHandlerSender"/>, as code of the application does:
/// <see cref="WritePage"/>, a handler that is no operation (given 1 and 2); <see cref="Stamp"/>, an operation whose
/// permission <c>entry.stamp</c> nobody holds; and <see cref="ReadOwnNote"/>, an operation with the permission
/// <c>entry.readOwnNote</c> and a resource rule, for the note <c>n1</c>, which is ed's, and <c>n2</c>, which is nobody's
/// (given 3).
/// </summary>
internal static class ApplicationSends {
    /// <summary>
    /// What the sends answer in a scope without a user: the handler runs; who may call the operations is not asked, so
    /// <see cref="Stamp"/> runs; the resource rule of <see cref="ReadOwnNote"/> is asked, and a scope without a user is
    /// refused before a record is looked at.
    /// </summary>
    public const string WithoutAUser = "written 1, stamped, Unauthorized, Unauthorized";

    /// <summary>
    /// What the sends answer in a scope whose user is ed, who holds neither <c>entry.stamp</c> nor
    /// <c>entry.readOwnNote</c>: the resource rule admits ed's note and refuses the other.
    /// </summary>
    public const string ForEd = "written 1, stamped, own note n1, Forbidden";

    /// <summary>
    /// Composes the module into <paramref name="services"/> as a host does, with the claims user, the framework's
    /// authorization, the handler sender and a resource rule that admits ed's notes only. Registered after what the
    /// context's host registered, so the resource authorizer is this one.
    /// </summary>
    public static IServiceCollection AddModule(IServiceCollection services, HandlerRuns runs, NotesOfEd notes,
        Func<IServiceProvider, CancellationToken, ValueTask<string>>? relay = null) {
        services.AddLogging()
            .AddSingleton(runs)
            .AddSingleton(notes)
            .AddSingleton(new RelayCall(relay ?? new Func<IServiceProvider, CancellationToken, ValueTask<string>>(SendAsync)))
            .AddScoped<IResourceAuthorizer, NotesOfEdAuthorizer>()
            .AddElarionClaimsCurrentUser()
            .AddElarionAuthorization()
            .AddElarionHandlerSender();
        OperationEntryTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        return services;
    }

    /// <summary>
    /// A host of the module and what <paramref name="configure"/> adds for the context; <paramref name="relay"/> is the
    /// code <see cref="Relay"/> and <see cref="RelayOnTouched"/> run, by default <see cref="SendAsync"/>.
    /// </summary>
    public static ServiceProvider Host(HandlerRuns runs, NotesOfEd notes, Action<IServiceCollection>? configure = null,
        Func<IServiceProvider, CancellationToken, ValueTask<string>>? relay = null) {
        var services = new ServiceCollection();
        configure?.Invoke(services);
        AddModule(services, runs, notes, relay);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Sends the module's handlers through the handler sender of <paramref name="services"/>, and joins the answers.</summary>
    public static async ValueTask<string> SendAsync(IServiceProvider services, CancellationToken ct) {
        var sender = services.GetRequiredService<IHandlerSender>();
        var written = await sender.SendAsync<WritePage.Command, string>(new WritePage.Command("1"), ct);
        var stamped = await sender.SendAsync<Stamp.Command, string>(new Stamp.Command(), ct);
        var own = await sender.SendAsync<ReadOwnNote.Query, string>(new ReadOwnNote.Query("n1"), ct);
        var other = await sender.SendAsync<ReadOwnNote.Query, string>(new ReadOwnNote.Query("n2"), ct);
        return string.Join(", ", Answer(written), Answer(stamped), Answer(own), Answer(other));
    }

    /// <summary>The handlers <see cref="SendAsync"/> runs when it answers <see cref="WithoutAUser"/>.</summary>
    public static readonly string[] RanWithoutAUser = [nameof(WritePage), nameof(Stamp)];

    /// <summary>The handlers <see cref="SendAsync"/> runs when it answers <see cref="ForEd"/>.</summary>
    public static readonly string[] RanForEd = [nameof(WritePage), nameof(Stamp), nameof(ReadOwnNote)];

    private static string Answer(Result<string> result) {
        return result.IsSuccess ? result.Value : result.Error.Kind.ToString();
    }

    /// <summary>The notes that are ed's (only <c>n1</c>), and every user and note the resource rule was asked about.</summary>
    internal sealed class NotesOfEd {
        private readonly ConcurrentQueue<(string User, string Note)> _asked = new();

        public IReadOnlyList<(string User, string Note)> Asked => [.. _asked];

        public bool May(string user, string note) {
            _asked.Enqueue((user, note));
            return user == "ed" && note == "n1";
        }
    }

    private sealed class NotesOfEdAuthorizer(NotesOfEd notes) : IResourceAuthorizer {
        public ValueTask<bool> AuthorizeResourceAsync(ResourceAuthorizationContext context, CancellationToken ct) {
            return ValueTask.FromResult(notes.May(context.User.UserId, context.ResourceId?.ToString() ?? ""));
        }
    }
}
