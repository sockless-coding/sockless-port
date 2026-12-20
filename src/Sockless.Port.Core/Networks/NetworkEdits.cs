using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Sockless.Port.Agents;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Agent;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Pods;
using Sockless.Port.Stacks;
using Sockless.Port.Work;

namespace Sockless.Port.Networks;

/// <summary>The network can't be edited, or not like this. Nothing was changed. The message is for people.</summary>
/// <param name="field">The <see cref="NetworkCreateSpec"/> field it's about, if one.</param>
public sealed class NetworkEditException(string message, string? field = null) : Exception(message)
{
    public string? Field { get; } = field;
}

/// <summary>How an edit ended.</summary>
/// <param name="NetworkId">The network as it is now; null when there's none any more.</param>
/// <param name="Message">What changed; null when the network is as it was.</param>
/// <param name="Error">What went wrong. With a <paramref name="Message"/>, the network changed all the same.</param>
public sealed record NetworkEditOutcome(string? NetworkId, string? Message, string? Error);

/// <summary>
/// Changes a network's settings. Engines can't, so the network is made again: its containers are
/// disconnected, it's removed, created with the new settings, and the containers are connected with
/// the aliases they had. They keep running, without this network for a moment. When the engine
/// refuses the new settings, the network is put back as it was.
/// </summary>
public sealed class NetworkEdits(StackNetworks stacks, StackJobs jobs, NetworkSubnets subnets, ILogger<NetworkEdits> logger, WorkTracker? work = null)
{
    private sealed record Member(ContainerSummary Container, JsonObject Endpoint);

    private readonly ConcurrentDictionary<(int EndpointId, string Network), bool> _editing = new();

    /// <summary>Why a network of this kind can't be edited, from what's known without asking the engine; null when it can.</summary>
    public static string? KindProblem(NetworkSummary network) =>
        network.IsPredefined ? $"{network.Name} is the engine's own network."
        : network.Scope == "swarm" || network.Driver == "overlay"
            ? $"{network.Name} spans the swarm, whose services would have to leave it first. Create another overlay network and change the services to it."
        : network.Driver is not ("bridge" or "macvlan" or "ipvlan") ? $"Sockless Port can't make a network of the driver {network.Driver ?? "unknown"} again."
        : null;

    /// <summary>The Compose project that made the network, whose file decides its settings.</summary>
    public static string? StackOf(NetworkSummary network) =>
        network.Labels?.GetValueOrDefault(ContainerLabels.ComposeProject) is { Length: > 0 } stack ? stack : null;

    /// <summary>The stack that made the network, and why its file can't be changed here; null for a network of no stack.</summary>
    public async Task<(string Stack, string? Problem)?> LinkAsync(int endpointId, NetworkSummary network, CancellationToken cancellationToken = default) =>
        StackOf(network) is { } stack ? (stack, await stacks.ProblemAsync(endpointId, stack, cancellationToken)) : null;

    /// <summary>Why the network can't be edited now; null when it can.</summary>
    /// <param name="inspect">The engine's inspect JSON.</param>
    /// <param name="attached">The containers on it, running or not.</param>
    public async Task<string?> ProblemAsync(EngineConnection connection, DockerClient client, NetworkSummary network, JsonObject inspect,
        IReadOnlyList<ContainerSummary> attached, CancellationToken cancellationToken = default)
    {
        if (KindProblem(network) is { } kind)
            return kind;
        if (inspect["ConfigOnly"]?.GetValue<bool>() == true || inspect["ConfigFrom"]?["Network"]?.GetValue<string>() is { Length: > 0 })
            return $"{network.Name} takes its settings from another network, or gives them to one.";
        if ((await client.ListNetworksAsync(cancellationToken)).Count(n => n.Name == network.Name) > 1)
            return $"There's more than one network named {network.Name}, so which one its containers mean can't be told. Remove the others first.";
        if (attached.FirstOrDefault(c => SelfContainer.Is(c.Id)) is { } self)
            return $"Sockless Port itself ({self.DisplayName}) is on {network.Name}, and could lose its connection halfway. Change this network with the Docker CLI on the host.";
        if (connection.IsAgent && attached.Count > 0
            && await AgentUpdates.FindContainerAsync(client, connection.Agent?.Info ?? new AgentInfo(), cancellationToken) is { } agent
            && attached.Any(c => c.Id == agent.Container.Id))
            return $"The agent of {connection.Name} is on {network.Name}, so changing it would cut the connection halfway. Change this network with the Docker CLI on the host.";
        if (attached.FirstOrDefault(c => ContainerLabels.SwarmServiceName(c.Labels) is not null) is { } task)
            return $"{task.DisplayName} is a task of a swarm service, which the swarm connects itself.";
        var pods = await PodMembership.LoadAsync(client, connection.Engine, cancellationToken);
        if (attached.FirstOrDefault(c => pods.Of(c.Id) is not null) is { } member)
            return $"{member.DisplayName} is in the pod {pods.Of(member.Id)!.Pod.Name}, which can't leave its network.";
        var busy = attached.Select(c => ContainerLabels.Stack(c.Labels)).Append(StackOf(network)).OfType<string>().Distinct(StringComparer.Ordinal)
            .FirstOrDefault(s => jobs.IsBusy(connection.Id, s));
        return busy is null ? null : $"Something is running on {busy}. Wait for it to finish.";
    }

    /// <summary>The form's values for the network as it is.</summary>
    public static NetworkCreateSpec SpecOf(NetworkSummary network)
    {
        var configs = NetworkEditBody.Configs(network, null);
        var v4 = configs.FirstOrDefault(c => !NetworkEditBody.IsV6(c));
        return new NetworkCreateSpec
        {
            Name = network.Name,
            Driver = network.Driver ?? "",
            Subnet = v4?.Subnet,
            // The first address is what engines choose themselves. Left out, the gateway follows a new subnet.
            Gateway = v4?.Gateway is { } gateway && !IsFirst(gateway, v4.Subnet!) ? gateway : null,
            IpRange = v4?.IpRange,
            EnableIpv6 = network.EnableIpv6,
            Ipv6Subnet = configs.FirstOrDefault(NetworkEditBody.IsV6)?.Subnet,
            Internal = network.Internal,
            Options = Lines(network.Options),
            Labels = Lines(network.Labels),
        };
    }

    private static string Lines(IReadOnlyDictionary<string, string>? values) =>
        string.Join('\n', (values ?? new Dictionary<string, string>()).OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value}"));

    /// <summary>Makes the network again with the settings in <paramref name="request"/>.</summary>
    /// <param name="request">From <see cref="NetworkCreateSpecBuilder"/>. Without an IPv4 subnet, one is taken from the endpoint's address ranges.
    /// For a stack's network only the addresses count: its file has the rest.</param>
    /// <param name="updateStack">Also write the addresses into the compose file of the stack that made the network.</param>
    /// <param name="by">Who asked, for the list of background work.</param>
    /// <exception cref="NetworkEditException">It can't be done. Nothing was changed.</exception>
    /// <exception cref="ComposeEditException">The stack's file can't follow. Nothing was changed.</exception>
    public async Task<NetworkEditOutcome> ApplyAsync(EngineConnection connection, DockerClient client, string networkId, NetworkCreateRequest request, bool updateStack,
        string? by = null, CancellationToken cancellationToken = default)
    {
        var (network, json) = await client.InspectNetworkAsync(networkId, cancellationToken);
        if (!_editing.TryAdd((connection.Id, network.Id), true))
            throw new NetworkEditException($"{network.Name} is being changed already. Wait for it to finish.");
        try
        {
            return await ApplyAsync(connection, client, network, JsonNode.Parse(json)!.AsObject(), request, updateStack, by, cancellationToken);
        }
        finally
        {
            _editing.TryRemove((connection.Id, network.Id), out _);
        }
    }

    private async Task<NetworkEditOutcome> ApplyAsync(EngineConnection connection, DockerClient client, NetworkSummary network, JsonObject inspect,
        NetworkCreateRequest request, bool updateStack, string? by, CancellationToken cancellationToken)
    {
        var attached = NetworkUsage.ByNetwork(await client.ListContainersAsync(all: true, cancellationToken))[network.Name].ToList();
        if (await ProblemAsync(connection, client, network, inspect, attached, cancellationToken) is { } problem)
            throw new NetworkEditException(problem);

        var others = (await client.ListNetworksAsync(cancellationToken)).Where(n => n.Id != network.Id).ToList();
        using var reservation = NeedsSubnet(network, request) ? Choose(connection, others) : null;
        if (reservation is not null)
        {
            IReadOnlyList<NetworkIpamConfig> configs = [new NetworkIpamConfig { Subnet = reservation.Subnets[0].ToString() }, .. request.Ipam?.Config ?? []];
            request = request with { Ipam = new NetworkIpam { Config = configs } };
        }

        var stack = StackOf(network);
        var body = NetworkEditBody.Build(inspect, network, request, addressesOnly: stack is not null);
        var before = NetworkEditBody.Build(inspect, network);
        var wanted = NetworkEditBody.Configs(network, request);
        if (IsSame(body, before, wanted))
            throw new NetworkEditException($"These are the settings {network.Name} has already.");
        if (network.Driver == "bridge")
            CheckOverlap(wanted, others);

        var members = new List<Member>();
        foreach (var container in attached)
        {
            var (_, containerJson) = await client.InspectContainerAsync(container.Id, cancellationToken);
            if (JsonNode.Parse(containerJson)?["NetworkSettings"]?["Networks"]?[network.Name] is not JsonObject endpoint)
                continue;
            CheckFixedAddress(container, endpoint, wanted);
            members.Add(new Member(container, ContainerCreateBody.CleanEndpoint(endpoint, container.Id.Length >= 12 ? container.Id[..12] : container.Id)));
        }

        if (!updateStack || stack is null)
            return await RecreateAsync(connection, client, network, body, before, members, by);

        NetworkEditOutcome? outcome = null;
        var change = await stacks.ChangeFileAsync(connection, stack, compose => ComposeNetworkAddresses.Set(compose, stack, network, wanted),
            async () =>
            {
                outcome = await RecreateAsync(connection, client, network, body, before, members, by);
                return outcome.Message is not null;
            },
            $"Wrote the addresses into the compose file of {stack} too. The next deploy of {stack} makes the network once more, from the file.", cancellationToken);
        return outcome! with
        {
            Message = outcome.Message is null ? null : $"{outcome.Message} {change.Note}".TrimEnd(),
            Error = outcome.Error ?? change.FileProblem,
        };
    }

    /// <summary>A network with IPv4 whose subnet was left empty in the form.</summary>
    private static bool NeedsSubnet(NetworkSummary network, NetworkCreateRequest request) =>
        !(request.Ipam?.Config ?? []).Any(c => !NetworkEditBody.IsV6(c)) && NetworkEditBody.Configs(network, null).Any(c => !NetworkEditBody.IsV6(c));

    private SubnetReservation Choose(EngineConnection connection, IReadOnlyList<NetworkSummary> others)
    {
        try
        {
            return subnets.Reserve(connection, others)
                   ?? throw new NetworkEditException("Enter a subnet, e.g. 172.30.0.0/24.", nameof(NetworkCreateSpec.Subnet));
        }
        catch (SubnetsExhaustedException ex)
        {
            throw new NetworkEditException(ex.Message, nameof(NetworkCreateSpec.Subnet));
        }
    }

    /// <summary>Whether nothing would change. A gateway left empty is the engine's choice, the first address.</summary>
    private static bool IsSame(JsonObject body, JsonObject before, IReadOnlyList<NetworkIpamConfig> wanted)
    {
        static JsonObject Settings(JsonObject body)
        {
            var copy = body.DeepClone().AsObject();
            copy.Remove("IPAM");
            foreach (var key in (string[])["Options", "Labels"])
            {
                if (copy[key] is null or JsonObject { Count: 0 })
                    copy.Remove(key);
            }
            return copy;
        }
        if (!JsonNode.DeepEquals(Settings(body), Settings(before)))
            return false;
        var current = ((JsonArray)before["IPAM"]!["Config"]!).OfType<JsonObject>().ToList();
        return current.Count == wanted.Count && wanted.All(w => current.Any(c =>
            c["Subnet"]!.GetValue<string>() == w.Subnet && c["IPRange"]?.GetValue<string>() == w.IpRange
            && (c["Gateway"]?.GetValue<string>() is var gateway && gateway == w.Gateway
                || w.Gateway is null && c["Gateway"]?.GetValue<string>() is { } first && IsFirst(first, w.Subnet!))));
    }

    /// <summary>Whether an IPv4 gateway is the subnet's first address.</summary>
    private static bool IsFirst(string gateway, string subnet) =>
        IPNetwork.TryParse(subnet, out var parsed) && parsed.BaseAddress.AddressFamily == AddressFamily.InterNetwork
        && SubnetMath.Address(SubnetMath.Bounds(parsed).First + 1).ToString() == gateway;

    /// <summary>The engine refuses this too, but only once the network is gone.</summary>
    private static void CheckOverlap(IReadOnlyList<NetworkIpamConfig> wanted, IReadOnlyList<NetworkSummary> others)
    {
        foreach (var config in wanted)
        {
            var subnet = IPNetwork.Parse(config.Subnet!);
            foreach (var other in others.Where(o => o.Driver == "bridge"))
            {
                if (NetworkSubnets.SubnetsOf(other).Where(s => SubnetMath.Overlap(s, subnet)).Select(s => s.ToString()).FirstOrDefault() is { } taken)
                {
                    throw new NetworkEditException($"{subnet} overlaps {taken} of the network {other.Name}.",
                        NetworkEditBody.IsV6(config) ? nameof(NetworkCreateSpec.Ipv6Subnet) : nameof(NetworkCreateSpec.Subnet));
                }
            }
        }
    }

    private static void CheckFixedAddress(ContainerSummary container, JsonObject endpoint, IReadOnlyList<NetworkIpamConfig> wanted)
    {
        foreach (var (key, field) in ((string, string)[])[("IPv4Address", nameof(NetworkCreateSpec.Subnet)), ("IPv6Address", nameof(NetworkCreateSpec.Ipv6Subnet))])
        {
            if (endpoint["IPAMConfig"]?[key]?.GetValue<string>() is { Length: > 0 } text && IPAddress.TryParse(text, out var address)
                && !wanted.Any(c => IPNetwork.Parse(c.Subnet!).Contains(address)))
            {
                throw new NetworkEditException(
                    $"{container.DisplayName} has the fixed address {address}, which would be outside the network. Disconnect it first, then connect it again with another address.",
                    field);
            }
        }
    }

    // ---------------------------------------------------------------- making it again

    /// <summary>Takes no cancellation token on purpose: a closed browser mustn't leave containers without their network.</summary>
    private async Task<NetworkEditOutcome> RecreateAsync(EngineConnection connection, DockerClient client, NetworkSummary network, JsonObject body, JsonObject before,
        IReadOnlyList<Member> members, string? by)
    {
        using var item = work?.Start(WorkKind.Network, $"Changing the network {network.Name}", connection.Id, connection.Name, network.Name, by);
        var disconnected = new List<Member>();
        string? id = network.Id;
        try
        {
            foreach (var member in members)
            {
                await client.DisconnectNetworkAsync(network.Id, member.Container.Id);
                disconnected.Add(member);
            }
            await client.RemoveNetworkAsync(network.Id);
            id = null;
            id = (await client.CreateNetworkFromJsonAsync(body)).Id;
        }
        catch (Exception ex) when (IsEngineFailure(ex))
        {
            logger.LogWarning(ex, "Changing the network {Network} on endpoint {Endpoint} failed; putting it back", network.Name, connection.Id);
            var error = $"{network.Name} wasn't changed: {EngineErrors.Sentence(ex.Message)}";
            if (id is null)
            {
                try
                {
                    id = (await client.CreateNetworkFromJsonAsync(before)).Id;
                }
                catch (Exception again) when (IsEngineFailure(again))
                {
                    logger.LogError(again, "Couldn't make the network {Network} on endpoint {Endpoint} again", network.Name, connection.Id);
                    error = $"{error} Making it again as it was failed too, so the network is gone: {EngineErrors.Sentence(again.Message)}"
                            + Names(" Create it, then connect these containers: ", disconnected);
                    item?.Fail(error);
                    return new NetworkEditOutcome(null, null, error);
                }
            }
            var lost = await ConnectAsync(client, id, disconnected, item);
            error += lost.Count == 0 ? " It's back as it was." : Names(" It's back as it was, but these containers couldn't be connected to it again: ", lost);
            item?.Fail(error);
            return new NetworkEditOutcome(id, null, error);
        }

        var left = await ConnectAsync(client, id, disconnected, item);
        var subnets = ((JsonArray)body["IPAM"]!["Config"]!).Select(c => c!["Subnet"]!.GetValue<string>()).ToList();
        var message = $"Changed the network {network.Name}.{(subnets.Count == 0 ? "" : $" Its subnet is {string.Join(" and ", subnets)}.")}";
        if (left.Count == 0)
        {
            item?.Succeed(message);
            return new NetworkEditOutcome(id, message, null);
        }
        var partly = message + Names(" These containers couldn't be connected to it again: ", left);
        item?.Fail(partly);
        return new NetworkEditOutcome(id, message, partly);
    }

    /// <returns>The containers the engine wouldn't connect.</returns>
    private async Task<List<Member>> ConnectAsync(DockerClient client, string networkId, IReadOnlyList<Member> members, WorkItem? item)
    {
        var left = new List<Member>();
        var done = 0;
        // Fixed addresses first, before another container is given one of them.
        foreach (var member in members.OrderBy(m => m.Endpoint["IPAMConfig"] is JsonObject { Count: > 0 } ? 0 : 1))
        {
            try
            {
                await client.ConnectNetworkAsync(networkId, member.Container.Id, member.Endpoint.DeepClone().AsObject());
            }
            catch (Exception ex) when (IsEngineFailure(ex))
            {
                logger.LogWarning(ex, "Couldn't connect {Container} to the network {Network} again", member.Container.DisplayName, networkId);
                left.Add(member);
            }
            item?.Report(++done, members.Count);
        }
        return left;
    }

    private static string Names(string lead, IReadOnlyList<Member> members) =>
        members.Count == 0 ? "" : $"{lead}{string.Join(", ", members.Select(m => m.Container.DisplayName))}.";

    private static bool IsEngineFailure(Exception ex) =>
        ex is DockerApiException or HttpRequestException or IOException or TimeoutException or OperationCanceledException or ObjectDisposedException
            or JsonException or InvalidDataException;
}
