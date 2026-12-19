using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Sockless.Port.Docker.Models;
using Sockless.Port.Stacks;

namespace Sockless.Port.Web.Infrastructure;

/// <summary>Connecting a container to a network, as asked for on the container's page and on the network's.</summary>
public static class NetworkForms
{
    /// <param name="aliases">Extra names, separated by spaces or commas.</param>
    /// <param name="address">A fixed IPv4 or IPv6 address, or empty.</param>
    /// <returns>The options, or what's wrong with the address.</returns>
    public static (NetworkConnectOptions? Options, string? Error) Parse(string? aliases, string? address)
    {
        IPAddress? ip = null;
        if (!string.IsNullOrWhiteSpace(address) && (!IPAddress.TryParse(address.Trim(), out ip) || address.Contains('/', StringComparison.Ordinal)))
            return (null, $"{address.Trim()} isn't an IP address. Enter one address without a prefix, e.g. 172.30.0.10.");
        var names = (aliases ?? "").Split([' ', ',', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return (new NetworkConnectOptions
        {
            Aliases = names.Length > 0 ? names : null,
            Ipv4Address = ip?.AddressFamily == AddressFamily.InterNetwork ? ip.ToString() : null,
            Ipv6Address = ip?.AddressFamily == AddressFamily.InterNetworkV6 ? ip.ToString() : null,
        }, null);
    }

    /// <summary>host and none take no endpoints, and a swarm overlay takes standalone containers only when attachable.</summary>
    public static bool CanConnect(NetworkSummary network) =>
        network.Driver is not ("host" or "null") && !network.Ingress && (network.Scope != "swarm" || network.Attachable);

    /// <summary>The confirmation of a change, with what happened to the stack's file; a file that couldn't follow is an error.</summary>
    public static void Report(ITempDataDictionary tempData, string done, NetworkChange change)
    {
        if (change.FileProblem is { } problem)
            Flash.Error(tempData, $"{done} {problem}");
        else
            Flash.Success(tempData, change.Note is { } note ? $"{done} {note}" : done);
    }
}
