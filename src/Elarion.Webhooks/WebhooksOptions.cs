using System.Globalization;
using System.Net;
using Elarion.Webhooks.GuardedHttp;
using Microsoft.Extensions.Configuration;

namespace Elarion.Webhooks;

/// <summary>
/// The options of outgoing webhooks (spec 0159), bound from the configuration section <see cref="SectionName"/>. An application sets none
/// of them, except where the servers it calls are in its own network. They are read once, when the host starts.
/// </summary>
public sealed class WebhooksOptions {
    /// <summary>The configuration section: <c>Elarion:Webhooks</c>.</summary>
    public const string SectionName = "Elarion:Webhooks";

    /// <summary>How many endpoints there may be; for each tenant, where one instance serves several.</summary>
    public int MaxEndpoints { get; set; } = 20;

    /// <summary>How long an event and what became of it are kept, in days. Within this time it can be sent again.</summary>
    public int KeepDays { get; set; } = 30;

    /// <summary>How many calls a node makes at the same time. They take no place of the application's other queues.</summary>
    public int MaxConcurrentDeliveries { get; set; } = 16;

    /// <summary>
    /// Networks that are called although their addresses are not public, for example <c>10.20.0.0/16</c>. Whoever may create an endpoint can
    /// reach every server in them, so name the smallest one that has the receivers.
    /// </summary>
    public IList<string> AllowedNetworks { get; set; } = [];

    /// <summary>The ports a URL may have.</summary>
    public IList<int> AllowedPorts { get; set; } = [443];

    /// <summary>Whether a URL may be <c>http</c>. Only a host in Development starts with it.</summary>
    public bool AllowHttp { get; set; }

    /// <summary>
    /// The proxy that makes the calls, for example <c>http://proxy.example:3128</c>. It resolves the names of the URLs, so it decides which
    /// addresses are called, and the host cannot check them: it has to refuse the inner network itself.
    /// </summary>
    public string? Proxy { get; set; }

    internal void ReadFrom(IConfiguration section) {
        MaxEndpoints = ReadWhole(section, nameof(MaxEndpoints)) ?? MaxEndpoints;
        KeepDays = ReadWhole(section, nameof(KeepDays)) ?? KeepDays;
        MaxConcurrentDeliveries = ReadWhole(section, nameof(MaxConcurrentDeliveries)) ?? MaxConcurrentDeliveries;
        // A list replaces the one from code: nobody looks for a second place that allows a network.
        if (ReadList(section, nameof(AllowedNetworks)) is { } networks) AllowedNetworks = networks;
        if (ReadList(section, nameof(AllowedPorts)) is { } ports)
            AllowedPorts = [.. ports.Select(text => PortOf(text) ?? throw Refused(section, nameof(AllowedPorts), "a list of ports from 1 to 65535"))];
        if (Text(section, nameof(AllowHttp)) is { } http)
            AllowHttp = bool.TryParse(http, out var value) ? value : throw Refused(section, nameof(AllowHttp), "true or false");
        Proxy = Text(section, nameof(Proxy)) ?? Proxy;
    }

    /// <summary>What a call may do, or an exception that names the option that cannot be used.</summary>
    internal GuardedHttpRules ToRules(bool isDevelopment) {
        Require(MaxEndpoints >= 1, nameof(MaxEndpoints), "a whole number from 1");
        Require(KeepDays >= 1, nameof(KeepDays), "a whole number from 1");
        Require(MaxConcurrentDeliveries >= 1, nameof(MaxConcurrentDeliveries), "a whole number from 1");
        Require(AllowedPorts.Count > 0 && AllowedPorts.All(static port => port is >= 1 and <= 65535), nameof(AllowedPorts), "a list of ports from 1 to 65535");
        Require(!AllowHttp || isDevelopment, nameof(AllowHttp),
            "false outside Development: the events of an application do not travel in the clear");
        var networks = new List<IPNetwork>(AllowedNetworks.Count);
        foreach (var text in AllowedNetworks) {
            Require(IPNetwork.TryParse(text, out var network), nameof(AllowedNetworks), $"a list of networks like 10.20.0.0/16, and '{text}' is none");
            networks.Add(network);
        }

        Uri? proxy = null;
        if (Proxy is { } address) {
            // The value may have a password, so the message does not repeat it.
            Require(Uri.TryCreate(address, UriKind.Absolute, out proxy) && proxy.Scheme is "http" or "https", nameof(Proxy),
                "an absolute http or https URL");
        }

        return new GuardedHttpRules { AllowedNetworks = networks, AllowedPorts = [.. AllowedPorts], AllowHttp = AllowHttp, Proxy = proxy };
    }

    private static void Require(bool holds, string option, string rule) {
        if (!holds) throw new InvalidOperationException($"The option '{SectionName}:{option}' must be {rule}.");
    }

    private static int? PortOf(string text) {
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : null;
    }

    private static int? ReadWhole(IConfiguration section, string key) {
        if (Text(section, key) is not { } text) return null;

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw Refused(section, key, "a whole number from 1");
    }

    // As an array of the configuration, or as one value with commas, which is easier in an environment variable.
    private static List<string>? ReadList(IConfiguration section, string key) {
        var list = section.GetSection(key).GetChildren().Select(static child => child.Value).OfType<string>().ToList();
        if (list.Count == 0 && Text(section, key) is { } text) list = [.. text.Split(',')];
        list = [.. list.Select(static item => item.Trim()).Where(static item => item.Length > 0)];
        return list.Count == 0 ? null : list;
    }

    private static string? Text(IConfiguration section, string key) {
        return section[key] is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
    }

    private static InvalidOperationException Refused(IConfiguration section, string key, string rule) {
        return new InvalidOperationException(
            $"The configuration value '{(section as IConfigurationSection)?.Path ?? SectionName}:{key}' must be {rule}.");
    }
}
