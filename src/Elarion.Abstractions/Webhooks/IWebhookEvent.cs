namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// Marks a record as an event for the outside (spec 0159, ADR-0312): what the servers of customers get of what happened in the application.
/// It needs <see cref="WebhookEventAttribute"/>, which gives it its name.
/// </summary>
/// <remarks>
/// It is a contract with people nobody can ask to change: adding a member is safe, renaming or removing one breaks them. So it is a type of
/// its own and never a domain, integration or client event, which are the inside of the application; a consumer of the internal event makes
/// it. The build refuses a type that is both (<c>ELWHK004</c>).
/// </remarks>
public interface IWebhookEvent;
