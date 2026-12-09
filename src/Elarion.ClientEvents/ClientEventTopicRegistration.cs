using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.ClientEvents;

/// <summary>The topics one <c>AddElarionClientEvents</c> call declared; the catalog composes all of them.</summary>
internal sealed record ClientEventTopicRegistration(IReadOnlyList<ClientEventTopic> Topics);
