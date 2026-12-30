using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Inbox.Tests;

/// <summary>
/// The sample's host with its workers, started once per test class against a migrated PostgreSQL database of its own (ADR-0154). A
/// test talks to it as the web UI does, over its operations. The tests skip without a container runtime.
/// </summary>
public sealed class InboxHost() : ElarionTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime {
    // The tests write their requests as anonymous types; the application itself serializes without reflection.
    private static readonly JsonSerializerOptions Requests = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private WebApplicationFactory<Program>? _factory;

    /// <summary>Calls an operation as the demo administrator and answers its result.</summary>
    public async Task<JsonElement> CallAsync(string operation, object request, CancellationToken ct) {
        using var client = _factory!.CreateClient();
        using var response = await client.PostAsJsonAsync($"/rpc/{operation}", request, Requests, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.IsSuccessStatusCode, $"{operation}: {(int)response.StatusCode} {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }

    /// <summary>Skips the test when no container runtime runs.</summary>
    public void SkipWhenUnavailable() {
        Assert.SkipWhen(UnavailableReason is not null, UnavailableReason ?? "");
    }

    protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken cancellationToken) {
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:inbox", database.ConnectionString));
        return ValueTask.FromResult(_factory.Services);
    }

    protected override async ValueTask StopHostAsync() {
        if (_factory is not null) await _factory.DisposeAsync();
    }
}
