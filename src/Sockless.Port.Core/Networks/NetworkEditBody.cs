using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Sockless.Port.Docker.Models;

namespace Sockless.Port.Networks;

/// <summary>
/// The create body for a network like an existing one, made from its raw inspect JSON so settings
/// the form doesn't have are kept.
/// </summary>
internal static class NetworkEditBody
{
    /// <param name="inspect">The network as the engine has it.</param>
    /// <param name="network">The same, typed (its IP ranges are right on every Podman).</param>
    /// <param name="changes">What the form asks for; null to make the network again as it was.</param>
    /// <param name="addressesOnly">Keep everything but the addresses, whatever <paramref name="changes"/> says.</param>
    public static JsonObject Build(JsonObject inspect, NetworkSummary network, NetworkCreateRequest? changes = null, bool addressesOnly = false)
    {
        var body = new JsonObject { ["Name"] = network.Name, ["Driver"] = network.Driver };
        foreach (var key in (string[])["Internal", "Attachable", "EnableIPv4", "EnableIPv6", "Options", "Labels"])
        {
            if (inspect[key] is { } value)
                body[key] = value.DeepClone();
        }
        if (changes is not null)
        {
            body["EnableIPv6"] = changes.EnableIpv6;
            if (!addressesOnly)
            {
                body["Internal"] = changes.Internal;
                body["Options"] = Map(changes.Options);
                body["Labels"] = Map(changes.Labels);
            }
        }

        var ipam = new JsonObject();
        foreach (var key in (string[])["Driver", "Options"])
        {
            if (inspect["IPAM"]?[key] is { } value)
                ipam[key] = value.DeepClone();
        }
        ipam["Config"] = new JsonArray([.. Configs(network, changes).Select(c => (JsonNode)Config(c, inspect))]);
        body["IPAM"] = ipam;
        return body;
    }

    /// <summary>
    /// The network's subnets after the edit. The form has one per address family: it replaces the first,
    /// and further ones stay. Without IPv6, all of that family go.
    /// </summary>
    public static IReadOnlyList<NetworkIpamConfig> Configs(NetworkSummary network, NetworkCreateRequest? changes)
    {
        var current = (network.Ipam?.Config ?? []).Where(c => c.Subnet is { Length: > 0 }).Select(Clean).ToList();
        if (changes is null)
            return current;
        var wanted = changes.Ipam?.Config ?? [];
        var v4 = current.Where(c => !IsV6(c)).Skip(1);
        var v6 = changes.EnableIpv6 ? current.Where(IsV6).Skip(1) : [];
        // The form has no IPv6 gateway or range: those stay while the subnet does.
        return [.. wanted.Where(c => !IsV6(c)), .. v4, .. wanted.Where(IsV6).Select(w => current.FirstOrDefault(c => c.Subnet == w.Subnet) ?? w), .. v6];
    }

    public static bool IsV6(NetworkIpamConfig config) =>
        IPNetwork.TryParse(config.Subnet ?? "", out var subnet) && subnet.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6;

    /// <summary>Podman says "" for what isn't set, and spells a range that isn't a block as start-end, which can't be given back.</summary>
    private static NetworkIpamConfig Clean(NetworkIpamConfig config) => config with
    {
        Gateway = config.Gateway is { Length: > 0 } gateway ? gateway : null,
        IpRange = config.IpRange is { Length: > 0 } range && range.Contains('/', StringComparison.Ordinal) ? range : null,
    };

    private static JsonObject Config(NetworkIpamConfig config, JsonObject inspect)
    {
        var result = new JsonObject { ["Subnet"] = config.Subnet };
        if (config.Gateway is not null)
            result["Gateway"] = config.Gateway;
        if (config.IpRange is not null)
            result["IPRange"] = config.IpRange;
        // Addresses reserved for other devices only mean something in the same subnet.
        var same = (inspect["IPAM"]?["Config"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c => c["Subnet"]?.GetValue<string>() == config.Subnet);
        if (same?["AuxiliaryAddresses"] is { } reserved)
            result["AuxiliaryAddresses"] = reserved.DeepClone();
        return result;
    }

    private static JsonObject Map(IReadOnlyDictionary<string, string>? values) =>
        new((values ?? new Dictionary<string, string>()).Select(v => KeyValuePair.Create(v.Key, (JsonNode?)JsonValue.Create(v.Value))));
}
