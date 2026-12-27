using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Devices;
using Elarion.Devices.Client;
using Elarion.Devices.Updates;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>How a release reaches a device (spec 0131): the protocol's answers, the image, and what the client checks.</summary>
public sealed class DeviceUpdateProtocolTests : IDisposable {
    private readonly DeviceBuild _build = new();
    private readonly OneRelease _release = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Releases => [.. ReleaseVectors.Load().Releases.Select(static release => release.Name)];

    // FR-014, FR-025.
    [Fact]
    public async Task EveryAnswer_HoldsTheOffer_OnALinkAndOverHttp() {
        await using var host = await StartAsync();
        var (device, bearer) = await host.PairAsync();
        _release.Offer(_build.Release(2));

        var hello = await host.CallAsync("""{"jsonrpc":"2.0","id":1,"method":"devices.hello","params":{"softwareVersion":"1.1.0"}}""", bearer);
        var report = await host.CallAsync("""{"jsonrpc":"2.0","id":2,"method":"devices.report","params":{}}""", bearer);
        using var socket = await host.ConnectAsync(bearer);
        var linked = await socket.CallAsync("""{"jsonrpc":"2.0","id":3,"method":"devices.hello","params":{}}""");

        foreach (var answer in new[] { hello, report, linked }) {
            var update = answer["result"]!["update"]!;
            update["id"]!.GetValue<string>().Should().Be(_release.Id.ToString());
            _build.IsSigned(update["manifest"]!.GetValue<string>(),
                Convert.FromBase64String(update["signature"]!.GetValue<string>())).Should().BeTrue();
        }

        _release.Withdraw();
        (await host.CallAsync("""{"jsonrpc":"2.0","id":4,"method":"devices.report","params":{}}""", bearer))["result"]!["update"].Should().BeNull();
        _release.Asked.Should().OnlyContain(asked => asked == device.Id);
    }

    [Fact]
    public async Task WhatADeviceSaysAboutAnUpdate_IsPassedOn_AndAWrongIdIsRefused() {
        await using var host = await StartAsync();
        var (_, bearer) = await host.PairAsync();
        _release.Offer(_build.Release(2));

        await host.CallAsync($$$"""{"jsonrpc":"2.0","id":1,"method":"devices.report","params":{"update":{"id":"{{{_release.Id}}}","error":"flash is full"} } }""", bearer);
        var refused = await host.CallAsync("""{"jsonrpc":"2.0","id":2,"method":"devices.report","params":{"update":{"id":"7","error":"x"}}}""", bearer);

        _release.Failures.Should().Equal("flash is full");
        refused["error"]!["data"]!["code"]!.GetValue<string>().Should().Be(DeviceErrorCodes.ReportInvalid);
    }

    [Fact]
    public async Task WhenTheOfferCannotBeRead_TheReportIsAnsweredAllTheSame() {
        var logs = new CollectedLogs("Elarion.Devices");
        await using var host = await StartAsync(services => services.AddSingleton<ILoggerProvider>(logs));
        var (_, bearer) = await host.PairAsync();
        _release.Problem = new InvalidOperationException("the database is away");

        var answer = await host.CallAsync("""{"jsonrpc":"2.0","id":1,"method":"devices.report","params":{}}""", bearer);

        answer["result"]!["droppedEntries"]!.GetValue<int>().Should().Be(0);
        answer["result"]!["update"].Should().BeNull();
    }

    // FR-015.
    [Fact]
    public async Task TheImage_IsDownloadedWithTheToken_InRanges() {
        await using var host = await StartAsync();
        var (_, bearer) = await host.PairAsync();
        var files = _build.Release(2);
        _release.Offer(files);

        using var whole = await GetAsync($"/device/updates/{_release.Id}", bearer);
        whole.StatusCode.Should().Be(HttpStatusCode.OK);
        whole.Headers.CacheControl!.NoStore.Should().BeTrue();
        whole.Headers.AcceptRanges.Should().Contain("bytes");
        whole.Content.Headers.ContentLength.Should().Be(files.Image.Length);
        (await whole.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(files.Image.ToArray());
        using var rest = await GetAsync($"/device/updates/{_release.Id}", bearer, new RangeHeaderValue(4, null));
        rest.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await rest.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(files.Image[4..].ToArray());

        foreach (var (path, credential, status) in new[] {
                     ($"/device/updates/{_release.Id}", null, HttpStatusCode.Unauthorized),
                     ($"/device/updates/{Guid.CreateVersion7()}", bearer, HttpStatusCode.NotFound),
                     ("/device/updates/7", bearer, HttpStatusCode.NotFound)
                 }) {
            using var refused = await GetAsync(path, credential);
            refused.StatusCode.Should().Be(status);
        }

        async Task<HttpResponseMessage> GetAsync(string path, string? credential, RangeHeaderValue? range = null) {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (credential is not null) request.Headers.TryAddWithoutValidation("Authorization", credential);
            request.Headers.Range = range;
            return await host.Client.SendAsync(request, Ct);
        }
    }

    // FR-025: a host without the package.
    [Fact]
    public async Task AHostWithoutUpdates_OffersNothing() {
        await using var host = await DeviceProtocolHost.StartAsync();
        var (_, bearer) = await host.PairAsync();

        (await host.CallAsync("""{"jsonrpc":"2.0","id":1,"method":"devices.hello","params":{}}""", bearer))["result"]!["update"].Should().BeNull();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/device/updates/{Guid.CreateVersion7()}");
        request.Headers.TryAddWithoutValidation("Authorization", bearer);
        using var image = await host.Client.SendAsync(request, Ct);
        image.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // FR-018, FR-023: what openssl signed, checked by the client as firmware has to.
    [Theory]
    [MemberData(nameof(Releases))]
    public async Task TheClient_InstallsWhatFits_AndSaysWhyItInstallsNothingElse(string name) {
        var vectors = ReleaseVectors.Load();
        var vector = vectors.Releases.Single(release => release.Name == name);
        await using var host = await StartAsync();
        var (device, bearer) = await host.PairAsync();
        _release.Offer(new DeviceReleaseUpload { Manifest = vector.Manifest, Signature = vector.Signature, Image = vectors.Image });
        var installed = new ConcurrentQueue<DeviceClientUpdate>();
        await using var client = Client(host, bearer, device.Id, vectors, (update, _) => {
            installed.Enqueue(update);
            return ValueTask.CompletedTask;
        });

        (await client.PollAsync(Ct)).IsSuccess.Should().BeTrue();
        await client.PollAsync(Ct);

        if (vector.Installs) {
            installed.Should().ContainSingle("a repeated offer is not installed twice").Which.Image.ToArray().Should().Equal(vectors.Image);
            _release.Failures.Should().BeEmpty();
        }
        else {
            installed.Should().BeEmpty();
            _release.Failures.Should().ContainSingle().Which.Should().NotBeEmpty();
        }
    }

    [Fact]
    public async Task OnALink_AnUpdateIsInstalledToo_AndAFailedInstallationIsReported() {
        var vectors = ReleaseVectors.Load();
        await using var host = await StartAsync();
        var (device, bearer) = await host.PairAsync();
        _release.Offer(new DeviceReleaseUpload {
            Manifest = vectors.Releases[0].Manifest, Signature = vectors.Releases[0].Signature, Image = vectors.Image
        });
        await using var client = Client(host, bearer, device.Id, vectors, static (_, _) => throw new IOException("flash is full"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var run = client.RunAsync(stop.Token);
        await DeviceOpenWorkContractTests.Eventually(() => !_release.Failures.IsEmpty);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(20), Ct).ContinueWith(static _ => { }, TaskScheduler.Default);

        _release.Failures.Should().Equal("flash is full");
    }

    [Fact]
    public async Task ADownloadThatIsCut_GoesOnWhereItEnded() {
        var vectors = ReleaseVectors.Load();
        await using var host = await StartAsync();
        var (device, bearer) = await host.PairAsync();
        _release.Offer(new DeviceReleaseUpload {
            Manifest = vectors.Releases[0].Manifest, Signature = vectors.Releases[0].Signature, Image = vectors.Image
        });
        var installed = 0;
        var cutting = new CuttingHandler(host.Server.CreateHandler(), 300);
        await using var client = Client(host, bearer, device.Id, vectors, (_, _) => {
            installed++;
            return ValueTask.CompletedTask;
        }, cutting);

        await client.PollAsync(Ct);

        installed.Should().Be(1);
        cutting.Ranges.Should().Equal(null, 300, 600, 900);
    }

    // The network and an offer that has ended say nothing about the release, so they are no failed installation.
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task AnImageThatCannotBeFetched_IsNoFailedInstallation(HttpStatusCode status) {
        var vectors = ReleaseVectors.Load();
        await using var host = await StartAsync();
        var (device, bearer) = await host.PairAsync();
        _release.Offer(new DeviceReleaseUpload {
            Manifest = vectors.Releases[0].Manifest, Signature = vectors.Releases[0].Signature, Image = vectors.Image
        });
        var installed = 0;
        var network = new BrokenHandler(host.Server.CreateHandler()) { Status = status };
        await using var client = Client(host, bearer, device.Id, vectors, (_, _) => {
            installed++;
            return ValueTask.CompletedTask;
        }, network, new HurriedTime());

        (await client.PollAsync(Ct)).IsSuccess.Should().BeTrue();
        _release.Failures.Should().BeEmpty();
        network.Status = null;
        await client.PollAsync(Ct);

        installed.Should().Be(1);
    }

    [Fact]
    public async Task ADownloadThatFallsSilent_IsAskedForAgain() {
        var vectors = ReleaseVectors.Load();
        await using var host = await StartAsync();
        var (device, bearer) = await host.PairAsync();
        _release.Offer(new DeviceReleaseUpload {
            Manifest = vectors.Releases[0].Manifest, Signature = vectors.Releases[0].Signature, Image = vectors.Image
        });
        var installed = 0;
        var network = new BrokenHandler(host.Server.CreateHandler()) { IsSilentOnce = true };
        await using var client = Client(host, bearer, device.Id, vectors, (_, _) => {
            installed++;
            return ValueTask.CompletedTask;
        }, network, new HurriedTime());

        await client.PollAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        installed.Should().Be(1);
    }

    public void Dispose() {
        _build.Dispose();
    }

    private Task<DeviceProtocolHost> StartAsync(Action<IServiceCollection>? configure = null) {
        return DeviceProtocolHost.StartAsync(services => {
            services.AddSingleton<IDeviceUpdates>(_release);
            configure?.Invoke(services);
        });
    }

    private static DeviceClient Client(DeviceProtocolHost host, string bearer, string device, ReleaseVectors vectors,
        Func<DeviceClientUpdate, CancellationToken, ValueTask> install, HttpMessageHandler? http = null,
        TimeProvider? time = null) {
        return new DeviceClient(new DeviceClientOptions {
            Address = new Uri("http://localhost/device"), HardwareModel = vectors.Model, SoftwareVersion = "1.4.2",
            Memory = new Remembered { State = new DeviceClientState { DeviceId = device, Token = bearer[(bearer.IndexOf('.') + 1)..] } },
            Http = new HttpMessageInvoker(http ?? host.Server.CreateHandler()), Time = time ?? TimeProvider.System,
            Connect = async (address, authorization, ct) => {
                var sockets = host.Server.CreateWebSocketClient();
                sockets.SubProtocols.Add("elarion.device.v1");
                sockets.ConfigureRequest = request => request.Headers.Authorization = authorization;
                return await sockets.ConnectAsync(address, ct);
            }
        }.OnUpdate(new DeviceClientSoftware { Kind = vectors.Kind, Number = vectors.Number, PublicKeys = [vectors.PublicKey] }, install));
    }

    private sealed class Remembered : IDeviceClientMemory {
        public DeviceClientState State { get; set; } = new();

        public ValueTask<DeviceClientState> LoadAsync(CancellationToken cancellationToken) {
            return ValueTask.FromResult(State);
        }

        public ValueTask SaveAsync(DeviceClientState state, CancellationToken cancellationToken) {
            State = state;
            return ValueTask.CompletedTask;
        }
    }

    // Answers an image with an error, or once with a body that never comes.
    private sealed class BrokenHandler(HttpMessageHandler inner) : DelegatingHandler(inner) {
        public HttpStatusCode? Status { get; set; }

        public bool IsSilentOnce { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            if (request.Method != HttpMethod.Get) return base.SendAsync(request, cancellationToken);
            if (Status is { } status) return Task.FromResult(new HttpResponseMessage(status));
            if (!IsSilentOnce) return base.SendAsync(request, cancellationToken);
            IsSilentOnce = false;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StreamContent(new System.IO.Pipelines.Pipe().Reader.AsStream())
            });
        }
    }

    // Waits a hundredth of what it is told.
    private sealed class HurriedTime : TimeProvider {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
            return new HurriedTimer(System.CreateTimer(callback, state, Hurry(dueTime), Hurry(period)));
        }

        private static TimeSpan Hurry(TimeSpan time) {
            return time == Timeout.InfiniteTimeSpan ? time : time / 100;
        }

        private sealed class HurriedTimer(ITimer timer) : ITimer {
            public bool Change(TimeSpan dueTime, TimeSpan period) {
                return timer.Change(Hurry(dueTime), Hurry(period));
            }

            public void Dispose() {
                timer.Dispose();
            }

            public ValueTask DisposeAsync() {
                return timer.DisposeAsync();
            }
        }
    }

    // A network that ends each image after so many bytes.
    private sealed class CuttingHandler(HttpMessageHandler inner, int bytes) : DelegatingHandler(inner) {
        public List<long?> Ranges { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method != HttpMethod.Get) return response;
            Ranges.Add(request.Headers.Range?.Ranges.Single().From);
            var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            // The headers still say how long it was to be.
            var cut = new ByteArrayContent(content[..Math.Min(bytes, content.Length)]) {
                Headers = { ContentLength = content.Length, ContentRange = response.Content.Headers.ContentRange }
            };
            response.Content = cut;
            return response;
        }
    }
}

/// <summary>One release that every device is offered until it fails.</summary>
internal sealed class OneRelease : IDeviceUpdates {
    private DeviceReleaseUpload? _files;

    public Guid Id { get; private set; }

    public Exception? Problem { get; set; }

    public ConcurrentQueue<string> Asked { get; } = new();

    public ConcurrentQueue<string> Failures { get; } = new();

    public void Offer(DeviceReleaseUpload files) {
        (_files, Id) = (files, Guid.CreateVersion7());
    }

    public void Withdraw() {
        _files = null;
    }

    public ValueTask<DeviceUpdateOffer?> NextAsync(string deviceId, DeviceUpdateFailure? failure = null, CancellationToken cancellationToken = default) {
        if (Problem is not null) throw Problem;
        Asked.Enqueue(deviceId);
        if (failure is not null) {
            Failures.Enqueue(failure.Error);
            Withdraw();
        }

        return ValueTask.FromResult(_files is null ? null : new DeviceUpdateOffer { Id = Id, Manifest = _files.Manifest, Signature = _files.Signature });
    }

    public ValueTask<DeviceUpdateImage?> OpenImageAsync(string deviceId, Guid releaseId, CancellationToken cancellationToken = default) {
        return ValueTask.FromResult(_files is null || releaseId != Id
            ? null
            : new DeviceUpdateImage { Content = new MemoryStream(_files.Image.ToArray()), Sha256 = "digest" });
    }
}
