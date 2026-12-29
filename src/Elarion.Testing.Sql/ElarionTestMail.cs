using System.Net;
using System.Text.RegularExpressions;
using Elarion.Abstractions.Mail;
using Elarion.Mail;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// The mails of the host under test (spec 0158, FR-044): <see cref="ListAsync"/> answers them with their content, and
/// <see cref="AnswerNext"/> says what the mail service answers. <see cref="ElarionTestFixture.Mail"/>, or
/// <see cref="TenantStoreTestFixture.MailIn"/> for one tenant's store.
/// </summary>
/// <remarks>
/// The host composes the package <c>Elarion.Mail</c> and captures its mails (<c>Elarion:Mail:Service</c> set to <c>Capture</c>), so nothing
/// leaves the machine. A mail is sent by <see cref="ElarionTestQueues.RunDueAsync"/>, as every message of a queue.
/// </remarks>
/// <example>
/// <code>
/// await host.RunInScopeAsync((services, ct) =&gt; services.GetRequiredService&lt;Invitations&gt;().InviteAsync("ada@example.com", ct));
/// await host.Queues.RunDueAsync();
///
/// var invitation = (await host.Mail.ListAsync()).Should().ContainSingle().Which;
/// invitation.State.Should().Be(MailState.Captured);
/// var link = invitation.Links.Should().ContainSingle().Which;
/// </code>
/// </example>
public sealed class ElarionTestMail {
    private readonly ElarionTestFixture _fixture;
    private readonly string? _tenantId;

    internal ElarionTestMail(ElarionTestFixture fixture, string? tenantId) {
        _fixture = fixture;
        _tenantId = tenantId;
    }

    /// <summary>The committed mails, oldest first: those that wait and those that ended.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host composes no mail.</exception>
    public async Task<IReadOnlyList<TestMail>> ListAsync(CancellationToken cancellationToken = default) {
        var support = Support(_fixture.Services);
        await using var scope = _fixture.CreateScope(null, _tenantId);
        return TestMail.From(await support.ListAsync(scope.ServiceProvider, cancellationToken));
    }

    /// <summary>
    /// Says what the mail service answers to the next call instead of taking the mail: a bounce, a refusal, or no answer. Several are
    /// answered in turn.
    /// </summary>
    /// <param name="answers">The answers, in order.</param>
    /// <exception cref="InvalidOperationException">The host composes no mail.</exception>
    public void AnswerNext(params ReadOnlySpan<MailTestAnswer> answers) {
        var support = Support(_fixture.Services);
        foreach (var answer in answers) support.AnswerNext(answer);
    }

    internal static IMailTestSupport Support(IServiceProvider services) {
        return services.GetService<IMailTestSupport>()
               ?? throw new InvalidOperationException(
                   "The host under test composes no mail, so it has none to list. Reference the package Elarion.Mail in the application (a "
                   + "host with a SQL database then registers it), or call AddElarionMail in the host.");
    }
}

/// <summary>The mails a test scope sees on its own session (<see cref="ElarionTestScope.Mail"/>).</summary>
public sealed class ElarionTestScopeMail {
    private readonly IServiceProvider _services;

    internal ElarionTestScopeMail(IServiceProvider services) {
        _services = services;
    }

    /// <summary>The mails as the scope's session sees them, oldest first.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host composes no mail.</exception>
    public async Task<IReadOnlyList<TestMail>> ListAsync(CancellationToken cancellationToken = default) {
        return TestMail.From(await ElarionTestMail.Support(_services).ListAsync(_services, cancellationToken));
    }
}

/// <summary>A mail of the host under test.</summary>
public sealed partial record TestMail {
    private readonly OutgoingMail? _mail;

    private TestMail(MailListing listing) {
        (Info, _mail, OnceKey) = listing;
    }

    /// <summary>Its id.</summary>
    public Guid Id => Info.Id;

    /// <summary>What is known of it.</summary>
    public MailInfo Info { get; }

    /// <summary>Where it stands.</summary>
    public MailState State => Info.State;

    /// <summary>The key it was enqueued with, or <see langword="null"/>.</summary>
    public string? OnceKey { get; }

    /// <summary>What was enqueued.</summary>
    /// <exception cref="InvalidOperationException">
    /// The content is gone, as that of a confidential mail or of a file is after a mail service took the mail.
    /// </exception>
    public OutgoingMail Content => _mail
                                   ?? throw new InvalidOperationException(
                                       $"The content of the mail {Id} was deleted when it was {State}. A host that captures its mails "
                                       + "(Elarion:Mail:Service set to Capture) keeps it.");

    /// <summary>The <c>http</c> and <c>https</c> links of the text and the HTML part, each once, in the order they are there.</summary>
    /// <exception cref="InvalidOperationException">The content is gone.</exception>
    public IReadOnlyList<Uri> Links => [
        .. InText().Matches(Content.Text ?? "").Select(static match => match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']'))
            .Concat(InHtml().Matches(Content.Html ?? "").Select(static match => WebUtility.HtmlDecode(match.Groups[2].Value.Trim())))
            .Select(static link => Uri.TryCreate(link, UriKind.Absolute, out var uri) ? uri : null)
            .OfType<Uri>().Distinct()
    ];

    internal static IReadOnlyList<TestMail> From(IReadOnlyList<MailListing> listings) {
        return [.. listings.Select(static listing => new TestMail(listing))];
    }

    [GeneratedRegex("""https?://[^\s<>"]+""")]
    private static partial Regex InText();

    [GeneratedRegex("""href\s*=\s*(["'])(\s*https?://.*?)\1""", RegexOptions.IgnoreCase)]
    private static partial Regex InHtml();
}
