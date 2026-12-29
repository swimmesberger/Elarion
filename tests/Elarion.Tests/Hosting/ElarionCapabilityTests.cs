using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// A module's generated registration holds each capability it uses as a compiled constant, so a module built against an
/// earlier Abstractions must name the same capability on a newer host: the values never change, and a removed member's
/// value is not reused.
/// </summary>
public sealed class ElarionCapabilityTests {
    [Fact]
    public void EachCapability_KeepsItsValue_AndTheValueOfARemovedOneIsNotReused() {
        Enum.GetValues<ElarionCapability>().ToDictionary(static capability => capability, static capability => (int)capability)
            .Should().Equal(new Dictionary<ElarionCapability, int> {
                [ElarionCapability.Validation] = 0,
                // 1 was the handler cache's (spec 0150).
                [ElarionCapability.Resilience] = 2,
                [ElarionCapability.Idempotency] = 3,
                [ElarionCapability.Auditing] = 4,
                [ElarionCapability.FeatureFlags] = 5,
                [ElarionCapability.Transactions] = 6,
                // 7 was the in-memory scheduler's (spec 0069).
                [ElarionCapability.Rpc] = 8,
                [ElarionCapability.ProtectedColumns] = 9,
                [ElarionCapability.Jobs] = 10,
                [ElarionCapability.Workflows] = 11,
                [ElarionCapability.DurableObjects] = 12,
                [ElarionCapability.EventConsumers] = 13,
                [ElarionCapability.Queues] = 14,
                [ElarionCapability.Journals] = 15,
                [ElarionCapability.RateLimiting] = 16,
                [ElarionCapability.ClientCommands] = 17,
                [ElarionCapability.Agents] = 18,
                [ElarionCapability.ClientCalls] = 19,
                [ElarionCapability.IntegrationEvents] = 20,
                [ElarionCapability.Settings] = 21,
                [ElarionCapability.AppPasswords] = 22,
                [ElarionCapability.ResourceGrants] = 23,
                [ElarionCapability.Devices] = 24,
                [ElarionCapability.DeviceUpdates] = 25,
                [ElarionCapability.Mail] = 26,
                [ElarionCapability.Webhooks] = 27,
                [ElarionCapability.WebhookReceivers] = 28
            });
    }
}
