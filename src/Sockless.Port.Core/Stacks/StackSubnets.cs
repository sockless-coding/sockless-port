using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sockless.Port.Containers;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Networks;

namespace Sockless.Port.Stacks;

/// <summary>What a deploy adds to a stack's file, so its networks get their subnets from the endpoint's ranges.</summary>
/// <param name="Override">A compose file (as JSON) merged over the stack's own.</param>
/// <param name="Lines">What was chosen, for the job's log.</param>
public sealed record StackSubnetPlan(string Override, IReadOnlyList<string> Lines, SubnetReservation? Reservation) : IDisposable
{
    public void Dispose() => Reservation?.Dispose();
}

/// <summary>
/// Gives a Compose stack's bridge networks subnets from the endpoint's address ranges, through an
/// override file rather than the stack's own. A network whose file sets its addresses keeps those,
/// and one that exists already isn't touched. Networks made this way carry <see cref="Label"/>: later
/// deploys name the same subnet again, because Compose makes a network anew when its settings change.
/// </summary>
public static class StackSubnets
{
    public const string Label = "sockless-port.subnet";

    /// <returns>Null when there's nothing to add.</returns>
    /// <exception cref="SubnetsExhaustedException">The ranges are full.</exception>
    public static async Task<StackSubnetPlan?> PlanAsync(ComposeCli compose, NetworkSubnets subnets, EngineConnection connection, string stack, string directory,
        StackSource? source, CancellationToken cancellationToken)
    {
        if (connection.Client is not { } client)
            return null;
        var networks = await client.ListNetworksAsync(cancellationToken);
        if (connection.NetworkPool is null && !networks.Any(n => Chosen(n) is not null && n.Labels!.GetValueOrDefault(ContainerLabels.ComposeProject) == stack))
            return null;

        var config = await compose.RunAsync(new ComposeRequest(stack, ["config", "--format", "json"], ProjectDirectory: directory, Source: source),
            cancellationToken: cancellationToken);
        // A file Compose rejects fails in the deploy itself, with Compose's own message.
        if (!config.Succeeded)
            return null;
        JsonObject? model;
        try
        {
            model = JsonNode.Parse(config.Stdout) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        var (kept, missing) = Split(model?["networks"] as JsonObject, networks, connection.NetworkPool is not null);
        if (kept.Count == 0 && missing.Count == 0)
            return null;
        var reservation = missing.Count == 0 ? null : subnets.Reserve(connection, networks, missing.Count);
        var chosen = missing.Select((m, i) => (m.Key, m.Name, Subnet: reservation!.Subnets[i].ToString())).ToList();
        return new StackSubnetPlan(Render([.. kept, .. chosen.Select(c => (c.Key, c.Subnet))]),
            [.. chosen.Select(c => $"The network {c.Name} gets {c.Subnet}, from the address ranges of {connection.Name}.")], reservation);
    }

    /// <summary>The file's networks that have a chosen subnet already, and those that need one (only with <paramref name="choose"/>).</summary>
    internal static (List<(string Key, string Subnet)> Kept, List<(string Key, string Name)> Missing) Split(JsonObject? declared,
        IReadOnlyList<NetworkSummary> networks, bool choose)
    {
        var kept = new List<(string, string)>();
        var missing = new List<(string, string)>();
        foreach (var (key, node) in declared ?? [])
        {
            if (node is not JsonObject network || network["name"]?.GetValue<string>() is not { } name || network["external"]?.GetValue<bool>() == true
                || network["driver"]?.GetValue<string>() is not (null or "" or "bridge") || network["enable_ipv4"]?.GetValue<bool>() == false
                || network["ipam"] is JsonObject { Count: > 0 })
                continue;
            if (networks.FirstOrDefault(n => n.Name == name) is not { } live)
            {
                if (choose)
                    missing.Add((key, name));
            }
            else if (Chosen(live) is { } subnet)
            {
                kept.Add((key, subnet));
            }
        }
        return (kept, missing);
    }

    /// <summary>The subnet Sockless Port chose for the network; null when it didn't.</summary>
    private static string? Chosen(NetworkSummary network) =>
        network.Labels?.ContainsKey(Label) == true
            ? NetworkSubnets.SubnetsOf(network).Where(s => s.BaseAddress.AddressFamily == AddressFamily.InterNetwork).Select(s => s.ToString()).FirstOrDefault()
            : null;

    internal static string Render(IReadOnlyList<(string Key, string Subnet)> networks)
    {
        var result = new JsonObject();
        foreach (var (key, subnet) in networks)
        {
            result[key] = new JsonObject
            {
                ["ipam"] = new JsonObject { ["config"] = new JsonArray(new JsonObject { ["subnet"] = subnet }) },
                ["labels"] = new JsonObject { [Label] = subnet },
            };
        }
        return new JsonObject { ["networks"] = result }.ToJsonString();
    }
}
