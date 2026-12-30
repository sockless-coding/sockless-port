using Sockless.Port.Access;
using Sockless.Port.Audit;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Vulnerabilities;

namespace Sockless.Port.Web.Infrastructure;

/// <summary>
/// The list of endpoints and their containers for other programs, such as Sockless Nexus:
/// <c>GET /api/inventory</c>, with a token an administrator made. It reads only. Environment
/// variables, labels, commands and mounts are left out, because they can hold secrets.
/// <c>GET /api/inventory/images</c> has what the scans of images found.
/// </summary>
public static class InventoryApi
{
    public const string Path = "/api/inventory";
    public const string ImagesPath = "/api/inventory/images";
    public const string RateLimitPolicy = "inventory-api";

    /// <summary>Calls per client address per minute. Each one asks every engine.</summary>
    public const int PerMinute = 20;

    public sealed record Inventory(IReadOnlyList<Endpoint> Endpoints);

    /// <param name="Address">Where its agent is reached; null for the local engine and for agents that dial in.</param>
    /// <param name="Problem">Why its containers aren't known, or null. An empty list only means "none" when this is null.</param>
    public sealed record Endpoint(int Id, string Name, string? Address, string? Engine, string? Problem, IReadOnlyList<Container> Containers);

    /// <param name="ImageId">Finds the image's scan in <see cref="Images"/>. <c>sha256:…</c></param>
    /// <param name="NetworkMode">For example <c>host</c>, or <c>container:vpn</c> when it uses another container's network.</param>
    public sealed record Container(string Id, string Name, string? Image, string? State, bool Unhealthy, string? Stack, string? Service, string? NetworkMode,
        IReadOnlyList<Port> Ports, IReadOnlyList<Network> Networks, string? ImageId = null);

    /// <summary>A published port.</summary>
    /// <param name="Ip">The address it listens on; null for every address.</param>
    public sealed record Port(string? Ip, int Public, int Private, string Type);

    /// <param name="Mac">Null while the container doesn't run. The engine makes up another one each time it makes the container, unless one was set.</param>
    /// <param name="Driver">For example <c>macvlan</c>, which puts the container on the LAN with this address; null when the network is gone.</param>
    public sealed record Network(string Name, string? Ip, string? Mac = null, string? Driver = null);

    public sealed record Images(IReadOnlyList<Image> Scans);

    /// <summary>An image that was scanned. The counts leave out findings whose risk was accepted.</summary>
    /// <param name="Findings">Only those with a fix, worst first.</param>
    public sealed record Image(string Id, string? Name, DateTimeOffset ScannedAt, DateTimeOffset? DatabaseUpdatedAt, string? Os, bool OsEndOfLife,
        int Critical, int High, int Medium, int Low, int Unknown, int Fixable, int Accepted, IReadOnlyList<Finding> Findings);

    public sealed record Finding(string Id, string Package, string? Installed, string? Fixed, string Severity, string? Title);

    public static void MapInventoryApi(this IEndpointRouteBuilder app)
    {
        app.MapGet(Path, GetAsync).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);
        app.MapGet(ImagesPath, GetImagesAsync).AllowAnonymous().RequireRateLimiting(RateLimitPolicy);
    }

    /// <returns>The refusal; null when the call may be answered.</returns>
    private static async Task<IResult?> RefuseAsync(HttpContext context, InventoryTokens tokens, AuditLog audit)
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
        return null;
    }

    private static async Task<IResult> GetImagesAsync(HttpContext context, ImageScans scans, InventoryTokens tokens, AuditLog audit)
    {
        if (await RefuseAsync(context, tokens, audit) is { } refused)
            return refused;
        return Results.Json(new Images([.. (await scans.OpenAsync(context.RequestAborted)).Select(s => Describe(s.ImageName, s.Scan))]));
    }

    private static Image Describe(string? name, ScanResult scan)
    {
        var (summary, counts) = (scan.Summary, scan.Summary.Counts);
        return new(summary.ImageId, name, summary.ScannedAt, summary.DatabaseUpdatedAt, summary.Os, summary.OsEndOfLife,
            counts.Critical, counts.High, counts.Medium, counts.Low, counts.Unknown, counts.Fixable, summary.Accepted,
            [.. scan.Findings.Select(f => new Finding(f.Id, f.Package, f.InstalledVersion, f.FixedVersion, f.Severity.ToString(), f.Title))]);
    }

    private static async Task<IResult> GetAsync(HttpContext context, EngineConnections connections, InventoryTokens tokens, AuditLog audit)
    {
        if (await RefuseAsync(context, tokens, audit) is { } refused)
            return refused;
        var reads = await EndpointReads.ReadAsync(connections.All, ReadEngineAsync, context.RequestAborted);
        return Results.Json(new Inventory([.. reads.Select(read => new Endpoint(read.Connection.Id, read.Connection.Name,
            (read.Connection.Address as TcpAddress)?.Host, read.Connection.Engine?.DisplayName, read.Problem?.Reason, read.Value ?? []))]));

        static async Task<IReadOnlyList<Container>> ReadEngineAsync(EngineConnection connection, DockerClient? client, CancellationToken ct)
        {
            var networks = client!.ListNetworksAsync(ct);
            var containers = client.ListContainersAsync(all: true, ct);
            await Task.WhenAll(networks, containers);
            return Describe(await containers, await networks);
        }
    }

    public static IReadOnlyList<Container> Describe(IReadOnlyList<ContainerSummary> containers, IReadOnlyList<NetworkSummary> networks) =>
        [.. containers.Where(c => !ContainerLabels.IsHelper(c.Labels)).Select(c => new Container(c.Id, c.DisplayName, c.Image, c.State, c.IsUnhealthy,
            ContainerLabels.Stack(c.Labels),
            c.Labels?.GetValueOrDefault(ContainerLabels.ComposeService) ?? ContainerLabels.SwarmServiceName(c.Labels),
            NetworkMode(c, containers),
            Ports(c),
            [.. (c.NetworkSettings?.Networks ?? new Dictionary<string, EndpointSettings>())
                .OrderBy(n => n.Key, StringComparer.Ordinal)
                .Select(n => new Network(n.Key, string.IsNullOrEmpty(n.Value.IpAddress) ? null : n.Value.IpAddress,
                    string.IsNullOrEmpty(n.Value.MacAddress) ? null : n.Value.MacAddress, Driver(n.Key, n.Value, networks)))],
            string.IsNullOrEmpty(c.ImageId) ? null : ImageScans.Normalize(c.ImageId)))
            .OrderBy(c => c.Name, StringComparer.Ordinal)];

    /// <summary>By id where the engine gives one: names of networks needn't be unique.</summary>
    private static string? Driver(string name, EndpointSettings endpoint, IReadOnlyList<NetworkSummary> networks) =>
        (networks.FirstOrDefault(n => n.Id == endpoint.NetworkId) ?? networks.FirstOrDefault(n => n.Name == name))?.Driver;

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
