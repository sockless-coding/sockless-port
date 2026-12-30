using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Sockless.Port.Docker.Models;
using Sockless.Port.Gate;
using Sockless.Port.Stacks;

namespace Sockless.Port.Nexus;

/// <summary>What the Sockless Nexus form collects.</summary>
public sealed class NexusOptions
{
    /// <summary>The DNS name in the address bar, behind a reverse proxy; empty when it's only opened on the host itself.</summary>
    public string? Hostname { get; set; }

    /// <summary>The image's tag; empty for <c>latest</c>.</summary>
    public string? Version { get; set; }

    /// <summary>An existing network the reverse proxy reaches Nexus through; empty for none.</summary>
    public string? ProxyNetwork { get; set; }

    /// <summary>The host's IPv4 address the port is published on.</summary>
    public string? Address { get; set; } = "127.0.0.1";

    /// <summary>The port on the host; empty to publish none.</summary>
    public string? Port { get; set; } = "8090";
}

/// <param name="Field">The property of <see cref="NexusOptions"/> it's about.</param>
public sealed record NexusProblem(string Field, string Message);

/// <summary>The password and setup code of one installation, 32 random bytes each as hex: safe in <c>.env</c>, YAML and connection strings.</summary>
public sealed record NexusKeys(string Database, string SetupCode)
{
    public static NexusKeys Generate() => new(New(), New());

    /// <summary>For showing the files before they're saved.</summary>
    public static NexusKeys Placeholder { get; } = new(Hidden, Hidden);

    private const string Hidden = "(made-when-saved)";

    private static string New() => RandomNumberGenerator.GetHexString(64, lowercase: true);
}

/// <summary>
/// Makes the files of a stack that runs <see href="https://github.com/sockless-coding/sockless-nexus">Sockless Nexus</see>.
/// The compose file follows <c>deploy/compose.yaml</c> there; compare them when that one changes.
/// </summary>
public static class NexusSetup
{
    public const string Title = "Sockless Nexus";
    public const string DefaultName = "sockless-nexus";
    public const string ProjectUrl = "https://github.com/sockless-coding/sockless-nexus";

    /// <summary>
    /// Networks a reverse proxy can share with Nexus. Not those on the LAN (macvlan, ipvlan): the engine would give Nexus an
    /// address there that may be in use.
    /// </summary>
    public static IReadOnlyList<NetworkSummary> Joinable(IEnumerable<NetworkSummary> networks) =>
        [.. GateSetup.Joinable(networks).Where(n => !GateSetup.IsOnLan(n))];

    /// <param name="networks">The engine's networks; null when it can't be asked.</param>
    public static IReadOnlyList<NexusProblem> Problems(NexusOptions options, IReadOnlyList<NetworkSummary>? networks)
    {
        List<NexusProblem> problems = [];
        if (options.Version?.Trim() is { Length: > 0 } version && !GateSetup.TagPattern().IsMatch(version))
            problems.Add(new(nameof(options.Version), "Enter a release such as 2026.12.8, or leave it empty for the newest."));

        var network = Network(options);
        if (network.Length > 0)
        {
            if (networks is null)
                problems.Add(new(nameof(options.ProxyNetwork), "The engine isn't reachable, so its networks can't be checked. Try again when it's online."));
            else if (Joinable(networks).All(n => n.Name != network))
                problems.Add(new(nameof(options.ProxyNetwork), $"There's no network named {network} that Nexus can join."));
        }

        var onlyLocal = false;
        if (Publishes(options))
        {
            if (GateSetup.Port(options.Port) is null)
                problems.Add(new(nameof(options.Port), "Enter a port from 1 to 65535, or leave it empty to publish none."));
            var address = options.Address?.Trim() ?? "";
            if (!IPAddress.TryParse(address, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork || parsed.ToString() != address)
                problems.Add(new(nameof(options.Address), "Enter an IPv4 address of the host, e.g. 192.168.1.10, or 127.0.0.1 for the host only."));
            else if (parsed.Equals(IPAddress.Any))
                problems.Add(new(nameof(options.Address), "0.0.0.0 is every network of the host. Enter its address on your LAN, so Nexus stays there."));
            else
                onlyLocal = IPAddress.IsLoopback(parsed);
        }
        else if (network.Length == 0)
            problems.Add(new(nameof(options.Port), "Enter a port, or choose the reverse proxy's network: otherwise nothing can reach Nexus."));

        var hostname = Hostname(options);
        if (hostname.Length > 0)
        {
            if (hostname.Length > 253 || !GateSetup.HostnamePattern().IsMatch(hostname))
                problems.Add(new(nameof(options.Hostname), "Enter a full DNS name, e.g. nexus.example.com."));
        }
        else if (problems.Count == 0 && (network.Length > 0 || !onlyLocal))
            problems.Add(new(nameof(options.Hostname), "Enter the name your reverse proxy has for Nexus. Without one, it only answers on the host itself, at 127.0.0.1."));
        return problems;
    }

    /// <summary>Where Nexus will be. Call <see cref="Problems"/> first.</summary>
    public static string PageUrl(NexusOptions options) =>
        Hostname(options) is { Length: > 0 } hostname ? $"https://{hostname}" : $"http://localhost:{GateSetup.Port(options.Port)}";

    /// <summary>Where a reverse proxy on <see cref="NexusOptions.ProxyNetwork"/> finds Nexus; null without one.</summary>
    /// <param name="stack">The container's name is used: unlike the service's, no other stack on the network has it.</param>
    public static string? BackendUrl(NexusOptions options, string stack) => Network(options).Length > 0 ? $"http://{stack}-nexus-1:8080" : null;

    /// <summary>The stack's files. Call <see cref="Problems"/> first.</summary>
    /// <param name="engineApi">The engine's API version, when known: older ones refuse a gateway priority.</param>
    public static StackContent Files(NexusOptions options, NexusKeys keys, Version? engineApi = null)
    {
        var network = Network(options);
        var ports = Publishes(options) ? """
                ports:
                  # Plain HTTP, for a reverse proxy with TLS. Browsers only keep the sign-in over HTTPS, or on localhost.
                  # Never forward this port in your router.
                  - "${NEXUS_ADDRESS:-127.0.0.1}:${NEXUS_PORT:-8090}:8080"

            """ : "";
        var priority = engineApi is null || engineApi >= GateSetup.GatewayPriorityApi;
        var joined = network.Length == 0 ? "networks: [lan, data]" : $$"""
            networks:
                  lan:{{(priority ? "\n        gw_priority: 100  # the way to your devices" : " {}")}}
                  data: {}
                  proxy: {}
            """;
        var proxy = network.Length == 0 ? "" : $"""
              # Where the reverse proxy reaches Nexus.
              proxy:
                name: {GateSetup.Quoted(network)}
                external: true

            """;
        var compose = $$"""
            services:
              nexus:
                image: ghcr.io/sockless-coding/sockless-nexus:${NEXUS_VERSION:-latest}
                restart: unless-stopped
            {{ports}}    environment:
                  ConnectionStrings__Nexus: Host=db;Database=nexus;Username=nexus;Password=${DB_PASSWORD:?set it in .env}
                  Nexus__SetupCode: ${NEXUS_SETUP_CODE:-}
                  Nexus__KeysPath: /keys
                  Nexus__VulnerabilityFeeds: ${NEXUS_VULNERABILITY_FEEDS:-true}
                  Nexus__ChangesNeedTwoFactor: ${NEXUS_CHANGES_NEED_TWO_FACTOR:-true}
                  AllowedHosts: ${NEXUS_HOSTNAME:-localhost};localhost
                volumes: [keys:/keys]
                read_only: true
                tmpfs: [/tmp]
                cap_drop: [ALL]
                security_opt: ["no-new-privileges:true"]
                {{joined}}

              db:
                image: postgres:18
                restart: unless-stopped
                environment:
                  POSTGRES_DB: nexus
                  POSTGRES_USER: nexus
                  POSTGRES_PASSWORD: ${DB_PASSWORD:?set it in .env}
                volumes: [db:/var/lib/postgresql]
                networks: [data]

            networks:
              lan: {}
              data:
                internal: true
            {{proxy}}
            volumes:
              # Belongs together with the database in a backup: without the keys, stored secrets can't be read.
              keys: {}
              db: {}
            """;
        return StackContent.Normalize(compose, Env(options, keys));
    }

    private static string Env(NexusOptions options, NexusKeys keys)
    {
        var env = new StringBuilder();
        void Add(string comment, string name, string value) => env.Append("# ").Append(comment).Append('\n').Append(name).Append('=').Append(value).Append('\n');
        Add("The name in the address bar, behind a reverse proxy. Empty: it only answers to localhost.", "NEXUS_HOSTNAME", Hostname(options));
        Add("Asked for once, when the first administrator is created.", "NEXUS_SETUP_CODE", keys.SetupCode);
        Add("A release such as 2026.12.8, or latest.", "NEXUS_VERSION", options.Version?.Trim() is { Length: > 0 } version ? version : "latest");
        if (Publishes(options))
        {
            Add("The port on the host, only published on this address of it.", "NEXUS_ADDRESS", options.Address!.Trim());
            env.Append("NEXUS_PORT=").Append(GateSetup.Port(options.Port)).Append('\n');
        }
        Add("Downloads public lists of vulnerabilities once a day, and compares them in Nexus. false turns that off.", "NEXUS_VULNERABILITY_FEEDS", "true");
        Add("Changing devices and software takes an Admin with two-factor sign-in. With false, the password of an Admin is enough.", "NEXUS_CHANGES_NEED_TWO_FACTOR", "true");
        Add("The database keeps the password it was first started with, so changing it later locks Sockless Nexus out.", "DB_PASSWORD", keys.Database);
        return env.ToString();
    }

    private static string Hostname(NexusOptions options) => options.Hostname?.Trim().ToLowerInvariant() ?? "";

    private static string Network(NexusOptions options) => options.ProxyNetwork?.Trim() ?? "";

    private static bool Publishes(NexusOptions options) => !string.IsNullOrWhiteSpace(options.Port);
}
