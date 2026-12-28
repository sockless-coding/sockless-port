using Sockless.Port.Access;
using Sockless.Port.Audit;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;

namespace Sockless.Port.Web.Infrastructure;

/// <summary>
/// The list of endpoints and their containers for other programs, such as Sockless Nexus:
/// <c>GET /api/inventory</c>, with a token an administrator made. It reads only. Environment
/// variables, labels, commands and mounts are left out, because they can hold secrets.
/// </summary>
public static class InventoryApi
{
    public const string Path = "/api/inventory";
    public const string RateLimitPolicy = "inventory-api";

    /// <summary>Calls per client address per minute. Each one asks every engine.</summary>
    public const int PerMinute = 20;

    public sealed record Inventory(IReadOnlyList<Endpoint> Endpoints);

    /// <param name="Address">Where its agent is reached; null for the local engine and for agents that dial in.</param>
    /// <param name="Problem">Why its containers aren't known, or null. An empty list only means "none" when this is null.</param>
    public sealed record Endpoint(int Id, string Name, string? Address, string? Engine, string? Problem, IReadOnlyList<Container> Containers);

    /// <param name="NetworkMode">For example <c>host</c>, or <c>container:vpn</c> when it uses another container's network.</param>
    public sealed record Container(string Id, string Name, string? Image, string? State, bool Unhealthy, string? Stack, string? Service, string? NetworkMode,
        IReadOnlyList<Port> Ports, IReadOnlyList<Network> Networks);

    /// <summary>A published port.</summary>
    /// <param name="Ip">The address it listens on; null for every address.</param>
    public sealed record Port(string? Ip, int Public, int Private, string Type);

    public sealed record Network(string Name, string? Ip);

    public static void MapInventoryApi(this IEndpointRouteBuilder app) =>
        app.MapGet(Path, GetAsync).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);

    private static async Task<IResult> GetAsync(HttpContext context, EngineConnections connections, InventoryTokens tokens, AuditLog audit)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        if (!await tokens.IsValidAsync(header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : null, context.RequestAborted))
        {
            await audit.WriteAsync(new AuditRecord(null, "anonymous", "Settings: inventory API", null, null, null, AuditOutcome.Denied,
                "The call didn't carry a valid token.", context.Connection.RemoteIpAddress?.ToString()));
            return Results.Json(new StackApi.Error("The token is missing or wrong."), statusCode: StatusCodes.Status401Unauthorized);
        }

        context.Response.Headers.CacheControl = "no-store";
        var reads = await EndpointReads.ReadAsync(connections.All, (_, client, ct) => client!.ListContainersAsync(all: true, ct), context.RequestAborted);
        return Results.Json(new Inventory([.. reads.Select(read => new Endpoint(read.Connection.Id, read.Connection.Name,
            (read.Connection.Address as TcpAddress)?.Host, read.Connection.Engine?.DisplayName, read.Problem?.Reason, Describe(read.Value ?? [])))]));
    }

    public static IReadOnlyList<Container> Describe(IReadOnlyList<ContainerSummary> containers) =>
        [.. containers.Where(c => !ContainerLabels.IsHelper(c.Labels)).Select(c => new Container(c.Id, c.DisplayName, c.Image, c.State, c.IsUnhealthy,
            ContainerLabels.Stack(c.Labels),
            c.Labels?.GetValueOrDefault(ContainerLabels.ComposeService) ?? ContainerLabels.SwarmServiceName(c.Labels),
            NetworkMode(c, containers),
            Ports(c),
            [.. (c.NetworkSettings?.Networks ?? new Dictionary<string, EndpointSettings>())
                .OrderBy(n => n.Key, StringComparer.Ordinal)
                .Select(n => new Network(n.Key, string.IsNullOrEmpty(n.Value.IpAddress) ? null : n.Value.IpAddress))]))
            .OrderBy(c => c.Name, StringComparer.Ordinal)];

    /// <summary>An engine lists a port for every address twice, for IPv4 and IPv6.</summary>
    private static IReadOnlyList<Port> Ports(ContainerSummary container) =>
        [.. (container.Ports ?? [])
            .Where(p => p.PublicPort > 0)
            .Select(p => new Port(p.Ip is null or "" or "0.0.0.0" or "::" ? null : p.Ip, p.PublicPort, p.PrivatePort, p.Type ?? "tcp"))
            .Distinct()
            .OrderBy(p => p.Public).ThenBy(p => p.Type, StringComparer.Ordinal)];

    /// <summary>The engine names the other container by its id; a name says more.</summary>
    private static string? NetworkMode(ContainerSummary container, IReadOnlyList<ContainerSummary> all)
    {
        const string other = "container:";
        var mode = container.HostConfig?.NetworkMode;
        return mode?.StartsWith(other, StringComparison.Ordinal) == true && all.FirstOrDefault(c => c.Id == mode[other.Length..]) is { } found
            ? other + found.DisplayName
            : mode;
    }
}
