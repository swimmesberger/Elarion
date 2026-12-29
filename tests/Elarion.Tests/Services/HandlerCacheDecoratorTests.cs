using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Caching;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Elarion.Pipeline;
using Elarion.Tests.Caching;

namespace Elarion.Tests.Services;

public sealed class HandlerCacheDecoratorTests {
    [Fact]
    public async Task CacheInvalidationDecorator_WhenResultSucceeds_InvalidatesTags() {
        var cache = new RecordingHandlerCache();
        var inner = new StaticHandler<Request, Result<Response>>(new Response { Value = "ok" });
        var decorator = new CacheInvalidationDecorator<Request, Result<Response>>(
            inner,
            cache,
            new TestEviction(HandlerCacheScope.Global, "items"));

        await decorator.HandleAsync(new Request(), CancellationToken.None);

        cache.InvalidatedTags.Should().Equal("items");
    }

    // Spec 0150, FR-002: the failed command hands its eviction over as well, and the rollback of its transaction takes it back.
    [Fact]
    public async Task CacheInvalidationDecorator_WhenResultFails_LeavesItToTheRollback() {
        var cache = new RecordingHandlerCache();
        var decorator = new CacheInvalidationDecorator<Request, Result<Response>>(
            new StaticHandler<Request, Result<Response>>(AppError.Validation("invalid")),
            cache,
            new TestEviction(HandlerCacheScope.Global, "items"));

        await decorator.HandleAsync(new Request(), CancellationToken.None);

        cache.InvalidatedTags.Should().Equal("items");
    }

    [Fact]
    public async Task CacheInvalidationDecorator_WhenTheEvictionFailsToo_AnswersTheCommandsOwnFailure() {
        var refused = new CacheInvalidationDecorator<Request, Result<Response>>(
            new StaticHandler<Request, Result<Response>>(AppError.Validation("invalid")),
            new RecordingHandlerCache { Failure = new InvalidOperationException("no user") },
            new TestEviction(HandlerCacheScope.CurrentUser, "items"));
        var thrown = new CacheInvalidationDecorator<Request, Result<Response>>(
            new ThrowingHandler(),
            new RecordingHandlerCache { Failure = new InvalidOperationException("no user") },
            new TestEviction(HandlerCacheScope.CurrentUser, "items"));

        (await refused.HandleAsync(new Request(), CancellationToken.None)).Error.Message.Should().Be("invalid");
        await FluentActions.Awaiting(() => thrown.HandleAsync(new Request(), CancellationToken.None).AsTask())
            .Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task CacheDecorator_WhenInvoked_DelegatesToHandlerCache() {
        var cache = new RecordingHandlerCache();
        var inner = new StaticHandler<Request, Result<Response>>(new Response { Value = "ok" });
        var decorator = new CacheDecorator<Request, Result<Response>>(
            inner,
            cache,
            new TestResultCachePolicy<Request, Response>("test", HandlerCacheScope.Global, "items"));

        var result = await decorator.HandleAsync(new Request { Id = 42 }, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Value.Should().Be("ok");
        cache.CreatedKeys.Should().Equal(new Request { Id = 42 }.ToString());
    }

    [Fact]
    public async Task HandlerCache_GetOrCreate_EmitsHitAndMissTraceSpans() {
        using var activities = new ActivityCollector(HandlerCacheTelemetry.ActivitySourceName);
        using var meters = new MeterCollector(HandlerCacheTelemetry.MeterName);
        await using var provider = CreateCacheProvider();
        await using var scope = provider.CreateAsyncScope();
        var cache = scope.ServiceProvider.GetRequiredService<IHandlerCache>();
        var factoryCalls = 0;

        var first = await cache.GetOrCreateAsync(
            new TestCachePolicy<Request, string>("test", HandlerCacheScope.Global, "items"),
            new Request { Id = 7 },
            _ => {
                factoryCalls++;
                return ValueTask.FromResult("cached");
            },
            TestContext.Current.CancellationToken);
        var second = await cache.GetOrCreateAsync(
            new TestCachePolicy<Request, string>("test", HandlerCacheScope.Global, "items"),
            new Request { Id = 7 },
            _ => {
                factoryCalls++;
                return ValueTask.FromResult("not-used");
            },
            TestContext.Current.CancellationToken);

        first.Should().Be("cached");
        second.Should().Be("cached");
        factoryCalls.Should().Be(1);
        activities.Activities.Should().Contain(activity =>
            activity.DisplayName == "handler cache get" &&
            Equals(activity.GetTag("handler.cache.outcome"), "miss-factory-executed") &&
            Equals(activity.GetTag("handler.cache.factory_executed"), true));
        activities.Activities.Should().Contain(activity =>
            activity.DisplayName == "handler cache get" &&
            Equals(activity.GetTag("handler.cache.outcome"), "cached-or-coalesced") &&
            Equals(activity.GetTag("handler.cache.factory_executed"), false));
        meters.Measurements.Should().Contain(measurement =>
            measurement.InstrumentName == "handler.cache.operation.count" &&
            measurement.HasTag("handler.cache.operation", "get") &&
            measurement.HasTag("handler.cache.outcome", "cached-or-coalesced"));
    }

    [Fact]
    public async Task HandlerCache_Invalidate_EmitsTraceSpan() {
        using var activities = new ActivityCollector(HandlerCacheTelemetry.ActivitySourceName);
        await using var provider = CreateCacheProvider();
        await using var scope = provider.CreateAsyncScope();
        var cache = scope.ServiceProvider.GetRequiredService<IHandlerCache>();

        await cache.InvalidateWithCommitAsync(new TestEviction(HandlerCacheScope.Global, "items"), TestContext.Current.CancellationToken);

        activities.Activities.Should().Contain(activity =>
            activity.DisplayName == "handler cache invalidate" &&
            Equals(activity.GetTag("handler.cache.operation"), "invalidate") &&
            Equals(activity.GetTag("handler.cache.outcome"), "success"));
    }

    private sealed record Request {
        public int Id { get; init; }
    }

    private sealed record Response {
        public required string Value { get; init; }
    }

    private sealed class StaticHandler<TRequest, TResponse>(TResponse response) : IHandler<TRequest, TResponse> {
        public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
            return ValueTask.FromResult(response);
        }
    }

    private sealed class ThrowingHandler : IHandler<Request, Result<Response>> {
        public ValueTask<Result<Response>> HandleAsync(Request request, CancellationToken ct) {
            throw new NotSupportedException();
        }
    }

    private sealed class RecordingHandlerCache : IHandlerCache {
        public List<string> CreatedKeys { get; } = [];
        public List<string> InvalidatedTags { get; } = [];
        public Exception? Failure { get; init; }

        public async ValueTask<TResponse> GetOrCreateAsync<TRequest, TResponse>(
            IHandlerCachePolicy<TRequest, TResponse> policy,
            TRequest request,
            Func<CancellationToken, ValueTask<TResponse>> factory,
            CancellationToken ct) {
            CreatedKeys.Add(policy.CreateKey(request));

            return await factory(ct);
        }

        public ValueTask InvalidateWithCommitAsync(IHandlerCacheInvalidationPolicy policy, CancellationToken ct) {
            InvalidatedTags.AddRange(policy.Tags);

            return Failure is null ? ValueTask.CompletedTask : ValueTask.FromException(Failure);
        }
    }

    private static ServiceProvider CreateCacheProvider() {
        var services = new ServiceCollection();
        services.AddSingleton(new JsonSerializerOptions {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        });
        services.AddElarionHandlerCaching();
        return services.BuildServiceProvider();
    }
}
