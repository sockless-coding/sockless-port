using System.Net;
using System.Net.Sockets;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;

namespace Sockless.Port.Networks;

/// <summary>Every subnet of the endpoint's address ranges is in use. The message is for people.</summary>
public sealed class SubnetsExhaustedException(string message) : Exception(message);

/// <summary>Subnets kept for networks that are about to be created, until this is disposed.</summary>
public sealed class SubnetReservation : IDisposable
{
    private readonly Action _release;

    internal SubnetReservation(IReadOnlyList<IPNetwork> subnets, Action release) => (Subnets, _release) = (subnets, release);

    public IReadOnlyList<IPNetwork> Subnets { get; }

    public void Dispose() => _release();
}

/// <summary>
/// Picks free subnets from an endpoint's address ranges (<see cref="EngineConnection.NetworkPool"/>).
/// What's picked stays reserved until its network exists, so two deploys at once don't get the same one.
/// </summary>
public sealed class NetworkSubnets
{
    private readonly Lock _gate = new();
    private readonly List<(int EndpointId, IPNetwork Subnet)> _reserved = [];

    /// <returns>The subnets; null when the endpoint has no ranges, so the engine chooses.</returns>
    /// <param name="networks">The engine's networks, whose subnets are in use.</param>
    /// <exception cref="SubnetsExhaustedException">Fewer than <paramref name="count"/> are free.</exception>
    public SubnetReservation? Reserve(EngineConnection connection, IEnumerable<NetworkSummary> networks, int count = 1)
    {
        if (connection.NetworkPool is not { } pool)
            return null;
        var used = networks.SelectMany(SubnetsOf).ToList();
        var picked = new List<IPNetwork>();
        lock (_gate)
        {
            used.AddRange(_reserved.Where(r => r.EndpointId == connection.Id).Select(r => r.Subnet));
            while (picked.Count < count)
            {
                if (pool.FirstFree(used) is not { } free)
                {
                    throw new SubnetsExhaustedException(
                        $"No /{pool.Size} is free in the address ranges of {connection.Name} ({string.Join(", ", pool.Ranges)}). Remove networks nobody uses, or have an administrator add a range to the endpoint's settings.");
                }
                picked.Add(free);
                used.Add(free);
            }
            _reserved.AddRange(picked.Select(p => (connection.Id, p)));
        }
        return new SubnetReservation(picked, () => Release(connection.Id, picked));
    }

    private void Release(int endpointId, IReadOnlyList<IPNetwork> subnets)
    {
        lock (_gate)
        {
            foreach (var subnet in subnets)
                _reserved.Remove((endpointId, subnet));
        }
    }

    /// <summary>Creates a network. A bridge network without an IPv4 subnet gets one from the endpoint's ranges, if it has any.</summary>
    /// <exception cref="SubnetsExhaustedException">The ranges are full. Nothing was created.</exception>
    public async Task<NetworkCreateResponse> CreateAsync(EngineConnection connection, DockerClient client, NetworkCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Driver is not (null or "bridge") || connection.NetworkPool is null
            || (request.Ipam?.Config ?? []).Any(c => IPNetwork.TryParse(c.Subnet ?? "", out var s) && s.BaseAddress.AddressFamily == AddressFamily.InterNetwork))
            return await client.CreateNetworkAsync(request, cancellationToken);

        using var reservation = Reserve(connection, await client.ListNetworksAsync(cancellationToken));
        IEnumerable<NetworkIpamConfig> own = reservation is null ? [] : [new NetworkIpamConfig { Subnet = reservation.Subnets[0].ToString() }];
        return await client.CreateNetworkAsync(request with
        {
            Ipam = new NetworkIpam { Driver = request.Ipam?.Driver ?? "default", Options = request.Ipam?.Options, Config = [.. own, .. request.Ipam?.Config ?? []] },
        }, cancellationToken);
    }

    public static IEnumerable<IPNetwork> SubnetsOf(NetworkSummary network) =>
        (network.Ipam?.Config ?? []).Select(c => IPNetwork.TryParse(c.Subnet ?? "", out var subnet) ? subnet : (IPNetwork?)null).OfType<IPNetwork>();
}
