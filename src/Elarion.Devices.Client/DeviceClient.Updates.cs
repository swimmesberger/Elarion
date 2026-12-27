using System.Net;
using System.Net.Http.Headers;
using Elarion.DeviceProtocol;
using Elarion.DeviceReleases;

namespace Elarion.Devices.Client;

// The releases a device is offered (spec 0131): what it checks, how it gets the image, and what it says when it cannot.
public sealed partial class DeviceClient {
    private const int DownloadAttempts = 5;

    // How long the server may say nothing while the image is read. A link that died silently would keep the read forever.
    private static readonly TimeSpan DownloadSilence = TimeSpan.FromSeconds(45);

    private int _installing;
    private CancellationToken? _life;
    private volatile DeviceUpdateMessage? _offer;
    private volatile string? _taken;
    private Task _update = Task.CompletedTask;

    // The server repeats an offer with every answer. On a link it is installed beside everything else; a device that asks does
    // it when it is through with what is open.
    private void Note(DeviceUpdateMessage? offer) {
        if (offer is null || _options.Install is null || offer.Id == _taken) return;
        _offer = offer;
        if (_life is { } life && Volatile.Read(ref _installing) == 0) _update = TryAsync(() => InstallNotedAsync(life));
    }

    private async Task InstallNotedAsync(CancellationToken cancellationToken) {
        // Not in the middle of a command, whose outcome a restart would lose.
        if (_offer is not { } offer || _executing is not null || Interlocked.Exchange(ref _installing, 1) != 0) return;
        try {
            _offer = null;
            string? error;
            try {
                error = await InstallAsync(offer, cancellationToken).ConfigureAwait(false);
            }
            catch (DeviceClientException ex) {
                // An image that cannot be fetched says nothing about the release: the network is bad, or the offer has ended. The
                // server repeats an offer for as long as it holds, and knows how long it waits.
                _options.OnProblem?.Invoke(ex);
                return;
            }

            if (error is null) {
                _taken = offer.Id;
                return;
            }

            var answer = await SendReportAsync(new DeviceReportMessage {
                Update = new DeviceUpdateFailureMessage { Id = offer.Id, Error = Shorten(error) }
            }, cancellationToken).ConfigureAwait(false);
            if (!answer.IsSuccess) throw Refused(answer.Error);
        }
        finally {
            _offer = null;
            Volatile.Write(ref _installing, 0);
        }
    }

    // Null when it is installed. Everything is checked against what is built into the device; the server is only the messenger.
    private async Task<string?> InstallAsync(DeviceUpdateMessage offer, CancellationToken cancellationToken) {
        var software = _options.Software!;
        var signature = new byte[256];
        if (!Convert.TryFromBase64String(offer.Signature, signature, out var length)
            || !DeviceReleaseKeys.Verify(software.PublicKeys, offer.Manifest, signature.AsSpan(0, length)))
            return "No key of this device fits the signature of the release.";
        var (manifest, problem) = DeviceReleaseManifest.Read(offer.Manifest);
        if (manifest is null) return problem;
        if (manifest.Kind != software.Kind) return $"The release is for '{manifest.Kind}' and not for '{software.Kind}'.";
        if (!manifest.Fits(_options.HardwareModel)) return $"The release does not fit the hardware '{_options.HardwareModel}'.";
        if (manifest.Number <= software.Number)
            return $"The release has the number {manifest.Number}, and this device runs {software.Number}.";
        var image = await DownloadAsync(offer.Id, manifest.Size, cancellationToken).ConfigureAwait(false);
        if (image is null || !manifest.Describes(image)) return "The image is not the one that was signed.";
        try {
            await _options.Install!(new DeviceClientUpdate { Version = manifest.Version, Number = manifest.Number, Image = image },
                cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            return ex.Message;
        }
    }

    // A download that is interrupted goes on where it ended. Null when the server holds an image of another size.
    private async Task<byte[]?> DownloadAsync(string id, int size, CancellationToken cancellationToken) {
        var image = new byte[size];
        var have = 0;
        for (var failures = 0;;) {
            var before = have;
            try {
                await SignedInAsync(async authorization => have = await ReadImageAsync(id, image, have, count => have = count,
                    authorization, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                return have == size ? image : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                                       || ex is DeviceClientException { Status: null or >= 500 }
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)) {
                failures = have > before ? 1 : failures + 1;
                if (failures == DownloadAttempts)
                    throw new DeviceClientException("The image could not be fetched: "
                                                    + (ex is OperationCanceledException ? "the server fell silent." : ex.Message),
                        innerException: ex);
                _options.OnProblem?.Invoke(ex);
                await Task.Delay(DelayOf(failures, TimeSpan.Zero, null), _options.Time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<int> ReadImageAsync(string id, byte[] image, int from, Action<int> progress, string authorization,
        CancellationToken cancellationToken) {
        var address = new UriBuilder(_options.Address);
        address.Path = $"{address.Path.TrimEnd('/')}/updates/{Uri.EscapeDataString(id)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, address.Uri);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
        using var silence = new CancellationTokenSource(DownloadSilence, _options.Time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, silence.Token);
        // Asked as an invoker, an HttpClient would answer once it has the whole image, and an interrupted one would be lost.
        using var response = await (_http is HttpClient client
            ? client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, both.Token)
            : _http.SendAsync(request, both.Token)).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            throw new DeviceClientException($"The image was answered with {(int)response.StatusCode}.", (int)response.StatusCode,
                response.Headers.RetryAfter?.Delta);
        var have = response.StatusCode == HttpStatusCode.PartialContent ? from : 0;
        if ((response.Content.Headers.ContentRange?.Length ?? have + response.Content.Headers.ContentLength) is { } whole && whole != image.Length)
            return -1;
        await using var body = await response.Content.ReadAsStreamAsync(both.Token).ConfigureAwait(false);
        while (have < image.Length) {
            silence.CancelAfter(DownloadSilence);
            var read = await body.ReadAsync(image.AsMemory(have), both.Token).ConfigureAwait(false);
            if (read == 0) throw new IOException($"The image ended after {have} of {image.Length} bytes.");
            have += read;
            progress(have);
        }

        return have;
    }
}
