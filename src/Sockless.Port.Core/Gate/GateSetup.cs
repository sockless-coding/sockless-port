using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sockless.Port.Docker.Models;
using Sockless.Port.Stacks;

namespace Sockless.Port.Gate;

/// <summary>Whether Traefik's ports are published on the host.</summary>
public enum GatePorts
{
    /// <summary>Yes, unless the edge network gives Traefik an address of its own on the LAN (macvlan, ipvlan).</summary>
    Auto,
    Publish,
    None,
}

/// <summary>What the Sockless Gate form collects.</summary>
public sealed class GateOptions
{
    /// <summary>The DNS name of Gate's own page.</summary>
    public string? Hostname { get; set; }

    /// <summary>The image's tag; empty for <c>latest</c>.</summary>
    public string? Version { get; set; }

    /// <summary>An existing network visitors come in through; empty for a new one in the stack.</summary>
    public string? EdgeNetwork { get; set; }

    /// <summary>Traefik's fixed IPv4 address on <see cref="EdgeNetwork"/>; empty lets the engine pick one.</summary>
    public string? EdgeAddress { get; set; }

    public GatePorts Ports { get; set; }

    public string? HttpPort { get; set; } = "80";

    public string? HttpsPort { get; set; } = "443";

    /// <summary>The host's IPv4 address on the LAN, the only one Gate's own page is published on. Only for published ports.</summary>
    public string? GateAddress { get; set; }

    /// <summary>The host's port for Gate's own page.</summary>
    public string? GatePort { get; set; } = "8444";

    /// <summary>Existing networks of the apps Traefik sends visitors to.</summary>
    public List<string> Networks { get; set; } = [];

    /// <summary>Who may open LAN-only sites and Gate's own page: addresses in CIDR form, separated by spaces, commas or lines.</summary>
    public string? LanRanges { get; set; } = "192.168.0.0/16, 10.0.0.0/8";

    /// <summary>Enrols CrowdSec in the CrowdSec console; empty to leave it out.</summary>
    public string? EnrollKey { get; set; }
}

/// <param name="Field">The property of <see cref="GateOptions"/> it's about.</param>
public sealed record GateProblem(string Field, string Message);

/// <summary>The passwords and keys of one installation, 32 random bytes each as hex: safe in <c>.env</c>, YAML and connection strings.</summary>
public sealed record GateKeys(string Database, string TraefikConfig, string Bouncer, string CrowdSec, string SetupCode)
{
    public static GateKeys Generate() => new(New(), New(), New(), New(), New());

    /// <summary>For showing the files before they're saved.</summary>
    public static GateKeys Placeholder { get; } = new(Hidden, Hidden, Hidden, Hidden, Hidden);

    private const string Hidden = "(made-when-saved)";

    private static string New() => RandomNumberGenerator.GetHexString(64, lowercase: true);
}

/// <summary>
/// Makes the files of a stack that runs <see href="https://github.com/sockless-coding/sockless-gate">Sockless Gate</see>.
/// Its own compose file mounts files from its repository; here they're in the compose file (<c>Gate/files/</c>),
/// since a stack's folder isn't on the engine's host.
/// </summary>
public static partial class GateSetup
{
    public const string Title = "Sockless Gate";
    public const string DefaultName = "sockless-gate";
    public const string ProjectUrl = "https://github.com/sockless-coding/sockless-gate";

    /// <summary>The first engine API with a gateway priority (Docker 28).</summary>
    public static readonly Version GatewayPriorityApi = new(1, 48);

    /// <summary>Traefik's port for Gate's own page, the entry point <c>admin</c> in its files. The one for sites doesn't lead there.</summary>
    private const int AdminPort = 8444;

    private const string ResourcePrefix = "Sockless.Port.Gate/";
    private const string UpstreamRanges = "[\"192.168.0.0/16\", \"10.0.0.0/8\"]";

    /// <summary>
    /// Traefik fills this in when it reads the file. The ranges reach it as a variable rather than in the config, because
    /// Compose replaces a container when its variables change, but not when only a config's content does.
    /// </summary>
    private const string OurRanges = "{{ regexSplit \"[ ,;]+\" (env \"LAN_RANGES\") -1 | toJson }}";

    private const string UpstreamKey = "<TRAEFIK_CONFIG_KEY from .env>";

    /// <summary>The stack's own networks; an existing one with such a name gets another key in the file.</summary>
    private static readonly string[] OwnNetworks = ["edge", "control", "data", "outbound"];

    /// <summary>Networks Traefik can join.</summary>
    public static IReadOnlyList<NetworkSummary> Joinable(IEnumerable<NetworkSummary> networks) =>
        [.. networks.Where(n => !n.IsPredefined && n.Driver is not ("host" or "null") && (n.Scope != "swarm" || n.Attachable)).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The network gives its containers addresses on the LAN, so publishing ports on the host has no use.</summary>
    public static bool IsOnLan(NetworkSummary? network) => network?.Driver is "macvlan" or "ipvlan";

    /// <param name="networks">The engine's networks; null when it can't be asked.</param>
    /// <param name="edge">The edge network as inspected, with its containers, when known.</param>
    public static IReadOnlyList<GateProblem> Problems(GateOptions options, IReadOnlyList<NetworkSummary>? networks, NetworkSummary? edge = null)
    {
        List<GateProblem> problems = [];
        var hostname = options.Hostname?.Trim() ?? "";
        if (hostname.Length is 0 or > 253 || !HostnamePattern().IsMatch(hostname))
            problems.Add(new(nameof(options.Hostname), "Enter the full DNS name of Gate's page, e.g. gate.example.com."));
        if (options.Version?.Trim() is { Length: > 0 } version && !TagPattern().IsMatch(version))
            problems.Add(new(nameof(options.Version), "Enter a release such as 2026.12.1, or leave it empty for the newest."));
        if (options.EnrollKey?.Trim() is { Length: > 0 } key && !EnrollKeyPattern().IsMatch(key))
            problems.Add(new(nameof(options.EnrollKey), "Enter only the key: the last word of the command the CrowdSec console shows."));

        var joinable = networks is null ? null : Joinable(networks);
        var edgeName = options.EdgeNetwork?.Trim() ?? "";
        edge ??= joinable?.FirstOrDefault(n => n.Name == edgeName);
        if (edgeName.Length > 0)
        {
            if (Missing(edgeName, joinable) is { } missing)
                problems.Add(new(nameof(options.EdgeNetwork), missing));
            else if (edge?.Internal == true)
                problems.Add(new(nameof(options.EdgeNetwork), $"{edgeName} is internal: it has no way in or out."));
        }
        if (options.EdgeAddress?.Trim() is { Length: > 0 } address && AddressProblem(address, edgeName, edge) is { } wrong)
            problems.Add(new(nameof(options.EdgeAddress), wrong));

        foreach (var name in options.Networks)
        {
            if (Missing(name, joinable) is { } missing)
            {
                problems.Add(new(nameof(options.Networks), missing));
                break;
            }
        }

        if (Publishes(options, edge))
        {
            if (Port(options.HttpPort) is null)
                problems.Add(new(nameof(options.HttpPort), "Enter a port from 1 to 65535."));
            if (Port(options.HttpsPort) is not { } https)
                problems.Add(new(nameof(options.HttpsPort), "Enter a port from 1 to 65535."));
            else if (Port(options.HttpPort) == https)
                problems.Add(new(nameof(options.HttpsPort), "Use another port than for HTTP."));
            if (Port(options.GatePort) is not { } gate)
                problems.Add(new(nameof(options.GatePort), "Enter a port from 1 to 65535."));
            else if (gate == Port(options.HttpPort) || gate == Port(options.HttpsPort))
                problems.Add(new(nameof(options.GatePort), "Use another port than for the sites."));
            var host = options.GateAddress?.Trim() ?? "";
            if (!IPAddress.TryParse(host, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork || parsed.ToString() != host)
                problems.Add(new(nameof(options.GateAddress), "Enter the host's IPv4 address on your LAN, e.g. 192.168.1.10."));
            else if (parsed.Equals(IPAddress.Any))
                problems.Add(new(nameof(options.GateAddress), "0.0.0.0 is every network of the host. Enter its address on your LAN, so Gate's page stays there."));
        }

        var ranges = Ranges(options.LanRanges);
        if (ranges.Count == 0)
            problems.Add(new(nameof(options.LanRanges), "Enter at least one range: without it nobody can open Gate's page."));
        else if (ranges.FirstOrDefault(r => !IPNetwork.TryParse(r, out _)) is { } bad)
            problems.Add(new(nameof(options.LanRanges), $"{bad} isn't a range. Add a prefix length, e.g. 192.168.1.0/24, or /32 for one address."));
        else if (ranges.FirstOrDefault(r => r.EndsWith("/0", StringComparison.Ordinal)) is { } everyone)
            problems.Add(new(nameof(options.LanRanges), $"{everyone} is the whole internet. Gate's page must stay on your own networks."));
        return problems;
    }

    /// <summary>Where Gate's own page will be. Call <see cref="Problems"/> first.</summary>
    public static string PageUrl(GateOptions options, NetworkSummary? edge = null) =>
        $"https://{options.Hostname!.Trim().ToLowerInvariant()}:{(Publishes(options, edge) ? Port(options.GatePort) : AdminPort)}";

    /// <summary>The stack's files. Call <see cref="Problems"/> first.</summary>
    /// <param name="edge">The existing edge network, when there's one and it's known.</param>
    /// <param name="engineApi">The engine's API version, when known: older ones refuse a gateway priority.</param>
    public static StackContent Files(GateOptions options, GateKeys keys, NetworkSummary? edge = null, Version? engineApi = null)
    {
        var edgeName = options.EdgeNetwork?.Trim() ?? "";
        var existingEdge = edgeName.Length > 0;
        var address = options.EdgeAddress?.Trim() ?? "";
        var apps = options.Networks.Distinct(StringComparer.Ordinal).Where(n => n != edgeName).Select(n => (Name: n, Key: NetworkKey(n))).ToList();
        var priority = (existingEdge || apps.Count > 0) && (engineApi is null || engineApi >= GatewayPriorityApi);

        List<string> joined = [];
        if (address.Length == 0 && !priority)
            joined.Add("edge: {}");
        else
        {
            joined.Add("edge:");
            if (address.Length > 0)
                joined.Add($"  ipv4_address: {IPAddress.Parse(address)}");
            if (priority)
                joined.Add("  gw_priority: 100  # replies leave the way requests came in");
        }
        joined.Add("control: {}");
        joined.AddRange(apps.Select(n => $"{Key(n.Key)}: {{}}"));

        List<string> networks = existingEdge ? ["edge:", $"  name: {Quoted(edgeName)}", "  external: true"] : ["edge: {}"];
        networks.AddRange(["control:", "  internal: true", "data:", "  internal: true"]);
        if (existingEdge)
            networks.AddRange(["# For CrowdSec's updates. It stays off the edge network, where it could take an address that's in use.", "outbound: {}"]);
        foreach (var (name, key) in apps)
        {
            networks.Add($"{Key(key)}:");
            if (name != key)
                networks.Add($"  name: {Quoted(name)}");
            networks.Add("  external: true");
        }

        // start-crowdsec.sh copies /gate/files to /etc/crowdsec, where the folders are the same except for the parsers'.
        var crowdsec = Resources().Where(r => r.StartsWith("crowdsec/", StringComparison.Ordinal) && r.Count(c => c == '/') == 2)
            .Select(r => (Path: r, Name: "crowdsec-" + r["crowdsec/".Length..].Replace('/', '-'),
                Target: "/gate/files/" + r["crowdsec/".Length..].Replace("parsers/", "parsers/s02-enrich/", StringComparison.Ordinal)))
            .ToList();

        List<string> configs = [];
        void Config(string name, string content)
        {
            configs.Add($"{name}:");
            configs.Add("  content: |");
            configs.AddRange(content.TrimEnd('\n').Split('\n').Select(line => line.Length == 0 ? "" : "    " + line));
        }
        Config("traefik.yml", Replace(Literal("traefik/traefik.example.yml"), UpstreamKey, "${TRAEFIK_CONFIG_KEY:?}"));
        Config("traefik-gate.yml", Literal("traefik/dynamic/gate.yml"));
        Config("traefik-middlewares.yml", Replace(Literal("traefik/dynamic/middlewares.yml"), UpstreamRanges, OurRanges));
        Config("traefik-run.sh", Literal("traefik/run.sh"));
        Config("traefik-rotate.sh", Literal("traefik/rotate.sh"));
        Config("crowdsec-start.sh", Literal("start-crowdsec.sh"));
        Config("crowdsec-run.sh", Literal("crowdsec/run.sh"));
        Config("crowdsec-acquis.yaml", Literal("crowdsec/acquis.yaml"));
        foreach (var (path, name, _) in crowdsec)
            Config(name, Literal(path));

        var compose = Fill(Resource("compose.yaml"), new(StringComparer.Ordinal)
        {
            ["ports"] = Publishes(options, edge) ? ["ports:", "  - \"${HTTP_PORT:-80}:80\"", "  - \"${HTTPS_PORT:-443}:443\"",
                "  # Gate's page, on the LAN address only. Never forward this port in your router.", $"  - \"${{GATE_ADDRESS:?}}:${{GATE_PORT:-{AdminPort}}}:{AdminPort}\""] : [],
            ["traefik-networks"] = joined,
            ["crowdsec-configs"] = [.. crowdsec.SelectMany(c => new[] { $"- source: {c.Name}", $"  target: {c.Target}" })],
            ["crowdsec-networks"] = [existingEdge ? "- outbound" : "- edge", "- control"],
            ["networks"] = networks,
            ["configs"] = configs,
        });
        return StackContent.Normalize(compose, Env(options, keys, Publishes(options, edge)));
    }

    private static IReadOnlyList<string> Ranges(string? text) =>
        (text ?? "").Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);

    private static string Env(GateOptions options, GateKeys keys, bool publishes)
    {
        var env = new StringBuilder();
        void Add(string comment, string name, string value) => env.Append("# ").Append(comment).Append('\n').Append(name).Append('=').Append(value).Append('\n');
        Add("The address of Sockless Gate's page on your LAN.", "GATE_HOSTNAME", options.Hostname!.Trim().ToLowerInvariant());
        Add("Asked for once, when the first administrator is created.", "GATE_SETUP_CODE", keys.SetupCode);
        Add("A release such as 2026.12.1, or latest.", "GATE_VERSION", options.Version?.Trim() is { Length: > 0 } version ? version : "latest");
        Add("Who may open Gate's page and LAN-only sites.", "LAN_RANGES", string.Join(", ", Ranges(options.LanRanges)));
        if (publishes)
        {
            Add("Traefik's ports on the host.", "HTTP_PORT", $"{Port(options.HttpPort)}");
            env.Append("HTTPS_PORT=").Append(Port(options.HttpsPort)).Append('\n');
            Add("Gate's page is only published on this address: the host's on your LAN. Traefik can't start when the host doesn't have it.", "GATE_ADDRESS", options.GateAddress!.Trim());
            env.Append("GATE_PORT=").Append(Port(options.GatePort)).Append('\n');
        }
        Add("Enrols CrowdSec in the CrowdSec console. Empty: it isn't enrolled.", "CROWDSEC_ENROLL_KEY", options.EnrollKey?.Trim() ?? "");
        Add("The database keeps the password it was first started with, so changing it later locks Sockless Gate out.", "DB_PASSWORD", keys.Database);
        Add("Between the containers of this stack.", "TRAEFIK_CONFIG_KEY", keys.TraefikConfig);
        env.Append("CROWDSEC_BOUNCER_KEY=").Append(keys.Bouncer).Append("\nCROWDSEC_PASSWORD=").Append(keys.CrowdSec).Append('\n');
        return env.ToString();
    }

    private static bool Publishes(GateOptions options, NetworkSummary? edge) => options.Ports switch
    {
        GatePorts.Publish => true,
        GatePorts.None => false,
        _ => !IsOnLan(edge),
    };

    private static string? Missing(string name, IReadOnlyList<NetworkSummary>? joinable)
    {
        if (joinable is null)
            return "The engine isn't reachable, so its networks can't be checked. Try again when it's online.";
        return joinable.Any(n => n.Name == name) ? null : $"There's no network named {name} that Traefik can join.";
    }

    private static string? AddressProblem(string text, string edgeName, NetworkSummary? edge)
    {
        if (edgeName.Length == 0)
            return "Choose an existing edge network to use a fixed address. A new one is only inside this host.";
        if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != text)
            return "Enter one IPv4 address, e.g. 192.168.1.26.";
        var blocks = (edge?.Ipam?.Config ?? []).Where(c => IPNetwork.TryParse(c.Subnet ?? "", out var n) && n.BaseAddress.AddressFamily == AddressFamily.InterNetwork).ToList();
        if (blocks.Count == 0)
            return null;
        var block = blocks.FirstOrDefault(c => IPNetwork.Parse(c.Subnet!).Contains(address));
        if (block is null)
            return $"{text} isn't in {edgeName}, which has {string.Join(" and ", blocks.Select(c => c.Subnet))}.";
        if (block.Gateway == text)
            return $"{text} is the gateway of {edgeName}.";
        if (IsEndOf(IPNetwork.Parse(block.Subnet!), address))
            return $"{text} is the first or last address of {block.Subnet}, which no container can have.";
        return edge?.Containers?.Values.FirstOrDefault(c => c.Ipv4Address?.Split('/')[0] == text) is { } user ? $"{user.Name} already has {text}." : null;
    }

    /// <summary>The address is the network's own or its broadcast address.</summary>
    private static bool IsEndOf(IPNetwork network, IPAddress address)
    {
        if (network.PrefixLength >= 31)
            return false;
        var host = BitConverter.ToUInt32([.. address.GetAddressBytes().Reverse()]) & (uint.MaxValue >> network.PrefixLength);
        return host == 0 || host == uint.MaxValue >> network.PrefixLength;
    }

    internal static int? Port(string? text) => int.TryParse(text?.Trim(), out var port) && port is >= 1 and <= 65535 ? port : null;

    private static string NetworkKey(string name)
    {
        while (OwnNetworks.Contains(name, StringComparer.Ordinal))
            name += "-external";
        return name;
    }

    /// <summary>Quoted unless it can only be read as that name.</summary>
    private static string Key(string key) => PlainKey().IsMatch(key) && !YamlWord().IsMatch(key) ? key : Quoted(key);

    internal static string Quoted(string value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>Puts lines in place of each <c>#{name}</c>, indented like it.</summary>
    private static string Fill(string template, Dictionary<string, IReadOnlyList<string>> parts)
    {
        var result = new StringBuilder();
        foreach (var line in template.TrimEnd('\n').Split('\n'))
        {
            if (Marker().Match(line) is not { Success: true } marker)
            {
                result.Append(line).Append('\n');
                continue;
            }
            foreach (var part in parts[marker.Groups["name"].Value])
                result.Append(part.Length == 0 ? "" : marker.Groups["indent"].Value + part).Append('\n');
        }
        return result.ToString();
    }

    private static string Replace(string text, string old, string value) =>
        text.Contains(old, StringComparison.Ordinal) ? text.Replace(old, value, StringComparison.Ordinal)
            : throw new InvalidOperationException($"Gate's files changed: '{old}' is gone.");

    private static IEnumerable<string> Resources() =>
        typeof(GateSetup).Assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Select(n => n[ResourcePrefix.Length..]).Order(StringComparer.Ordinal);

    private static string Resource(string path)
    {
        using var stream = typeof(GateSetup).Assembly.GetManifestResourceStream(ResourcePrefix + path)
            ?? throw new InvalidOperationException($"{path} is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return StackContent.NormalizeText(reader.ReadToEnd());
    }

    /// <summary>A file with its <c>$</c> doubled, so Compose leaves it as it is.</summary>
    private static string Literal(string path) => Resource(path).Replace("$", "$$", StringComparison.Ordinal);

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+$")]
    internal static partial Regex HostnamePattern();

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$")]
    internal static partial Regex TagPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{8,128}$")]
    private static partial Regex EnrollKeyPattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_.-]*$")]
    private static partial Regex PlainKey();

    [GeneratedRegex("^(?:true|false|yes|no|on|off|y|n|null)$", RegexOptions.IgnoreCase)]
    private static partial Regex YamlWord();

    [GeneratedRegex(@"^(?<indent> *)#\{(?<name>[a-z-]+)\}$")]
    private static partial Regex Marker();
}
