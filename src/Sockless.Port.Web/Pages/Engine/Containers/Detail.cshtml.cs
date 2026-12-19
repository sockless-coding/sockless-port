using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Images;
using Sockless.Port.Registries;
using Sockless.Port.Stacks;
using Sockless.Port.Vulnerabilities;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Containers;

/// <summary>A container's overview, and the handler for every action taken from its pages.</summary>
public sealed partial class DetailModel(EngineConnections connections, RegistryCredentials registries, ImageUpdates updates, ImageScans scans, StackNetworks networks)
    : ContainerPageModel(connections)
{
    /// <summary>The container's tabs: route suffix → (page, label).</summary>
    public static readonly IReadOnlyList<(string Tab, string Page, string Label)> Tabs =
    [
        ("", "/Engine/Containers/Detail", "Overview"),
        ("logs", "/Engine/Containers/Logs", "Logs"),
        ("stats", "/Engine/Containers/Stats", "Stats"),
        ("console", "/Engine/Containers/Console", "Console"),
        ("files", "/Engine/Containers/Files", "Files"),
        ("backups", "/Engine/Containers/Backups", "Snapshots and backups"),
        ("inspect", "/Engine/Containers/Inspect", "Inspect"),
    ];

    /// <summary>The last update check's result for the container's image, if it was checked.</summary>
    public UpdateStatus? ImageUpdate => updates.ForContainer(EndpointId, Container?.Image, Container?.Config?.Image);

    /// <summary>The vulnerability scan of the container's image.</summary>
    public ScanFlag ImageScan { get; private set; } = ScanFlag.None;

    /// <summary>The Compose stack the container is in, and whether its file can follow a network change.</summary>
    public StackNetworkLink? StackLink { get; private set; }

    /// <summary>Networks the container can be connected to.</summary>
    public IReadOnlyList<NetworkSummary> OtherNetworks { get; private set; } = [];

    /// <summary>Why the container's networks can't be changed; null when they can.</summary>
    public string? NetworksFixed => Container?.HostConfig?.NetworkMode switch
    {
        _ when SwarmService is { } service => $"It's a task of the swarm service {service}: change the service's networks instead.",
        _ when Pod is { } member => $"It shares the network of the pod {member.Pod.Name}.",
        "host" => "It uses the host's network, which is chosen when a container is created.",
        "none" => "It was created without a network, so it can't be connected to one. Recreate it with a network instead.",
        { } mode when mode.StartsWith("container:", StringComparison.Ordinal) => "It shares another container's network: change that container's networks instead.",
        _ => null,
    };

    /// <summary>Sockless Port runs in this container, so a lost network may cut it off.</summary>
    public bool IsSelf => Container is { } container && SelfContainer.Is(container.Id);

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        await LoadScanAsync(cancellationToken);
        await LoadNetworksAsync(cancellationToken);
    }

    private async Task LoadNetworksAsync(CancellationToken cancellationToken)
    {
        if (!CanWrite || Client is not { } client || Container is null || NetworksFixed is not null)
            return;
        StackLink = await networks.LinkAsync(EndpointId, Container.Config?.Labels, cancellationToken);
        try
        {
            OtherNetworks = [.. (await client.ListNetworksAsync(cancellationToken))
                .Where(n => NetworkForms.CanConnect(n) && Container.NetworkSettings?.Networks?.ContainsKey(n.Name) != true)
                .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
        {
            // The overview still shows everything else; without the list there's no connect form.
        }
    }

    /// <param name="network">The network's ID or name.</param>
    /// <param name="updateStack">Also add the network to the compose file of the container's stack.</param>
    public async Task<IActionResult> OnPostConnectNetworkAsync(string? network, string? aliases, string? address, bool updateStack)
    {
        var (options, error) = NetworkForms.Parse(aliases, address);
        if ((NetworkProblem(network) ?? error) is { } problem)
            Flash.Error(TempData, problem);
        else
            await ChangeNetworkAsync(network!, n => $"Connected {DisplayName} to {n}.{(IsRunning ? "" : " It joins when it starts.")}",
                (client, found) => networks.ConnectAsync(Connection, client, ContainerId, Container?.Config?.Labels, found, options!, updateStack, HttpContext.RequestAborted));
        return BackTo(null);
    }

    /// <param name="network">The network's ID or name.</param>
    /// <param name="updateStack">Also take the network out of the compose file of the container's stack.</param>
    public async Task<IActionResult> OnPostDisconnectNetworkAsync(string? network, bool updateStack)
    {
        if (NetworkProblem(network) is { } problem)
            Flash.Error(TempData, problem);
        else
            await ChangeNetworkAsync(network!, n => $"Disconnected {DisplayName} from {n}.",
                (client, found) => networks.DisconnectAsync(Connection, client, ContainerId, Container?.Config?.Labels, found, force: false, updateStack, HttpContext.RequestAborted));
        return BackTo(null);
    }

    private string? NetworkProblem(string? network) =>
        string.IsNullOrWhiteSpace(network) ? "Choose a network."
        : NetworksFixed is { } reason ? $"The networks of {DisplayName} can't be changed. {reason}"
        : null;

    private async Task ChangeNetworkAsync(string network, Func<string, string> done, Func<DockerClient, NetworkSummary, Task<NetworkChange>> change)
    {
        NetworkSummary? found = null;
        if (!await TryEngineAsync(async client => found = (await client.InspectNetworkAsync(network, HttpContext.RequestAborted)).Network) || found is null)
            return;
        AuditTrail.Target(HttpContext, $"{DisplayName}: {found.Name}");
        await TryNetworkChangeAsync(client => change(client, found), done(found.Name));
    }

    /// <summary>Queues a vulnerability scan of the container's image.</summary>
    public IActionResult OnPostScanImage()
    {
        if (Container?.Image is not { } imageId)
        {
            Flash.Error(TempData, "The container's image couldn't be read from the engine.");
            return BackTo(null);
        }
        if (scans.Enqueue(Connection, imageId))
            Flash.Success(TempData, $"Queued a scan of {DisplayName}'s image. The result appears here when it ends.");
        else
            Flash.Error(TempData, $"{DisplayName}'s image is already queued or being scanned, or too many scans are waiting.");
        return BackTo(null);
    }

    private async Task LoadScanAsync(CancellationToken cancellationToken)
    {
        if (Container?.Image is not { } imageId)
            return;
        var stored = await scans.SummariesAsync([imageId], cancellationToken);
        ImageScan = new ScanFlag(stored.GetValueOrDefault(imageId), scans.StateOf(imageId));
    }

    /// <summary>htmx refresh of the overview on engine events.</summary>
    public async Task<IActionResult> OnGetOverviewAsync(CancellationToken cancellationToken)
    {
        await LoadScanAsync(cancellationToken);
        await LoadNetworksAsync(cancellationToken);
        return Partial("_ContainerOverview", this);
    }

    public async Task<IActionResult> OnPostActionAsync(string? action, bool removeVolumes, string? tab)
    {
        if (!Enum.TryParse<ContainerAction>(action, ignoreCase: true, out var verb))
            return BadRequest();

        var ok = await TryEngineAsync(client => ContainerActions.RunAsync(client, verb, ContainerId, removeVolumes, HttpContext.RequestAborted),
            $"{ContainerActions.Done(verb)} {DisplayName}.");
        return ok && verb == ContainerAction.Remove
            ? RedirectToPage("/Engine/Containers/Index", new { endpointId = EndpointId })
            : BackTo(tab);
    }

    public async Task<IActionResult> OnPostRenameAsync(string? name, string? tab)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || !NamePattern().IsMatch(name))
        {
            Flash.Error(TempData, "Use letters, digits and . _ - only, starting with a letter or digit.");
            return BackTo(tab);
        }
        await TryEngineAsync(client => client.RenameContainerAsync(ContainerId, name, HttpContext.RequestAborted), $"Renamed {DisplayName} to {name}.");
        return BackTo(tab);
    }

    /// <summary>Compares the container's image with its registry. Nothing is pulled.</summary>
    public async Task<IActionResult> OnPostCheckUpdateAsync()
    {
        UpdateStatus? status = null;
        var ok = await TryEngineAsync(async client => status = await updates.CheckContainerAsync(Connection, client, ContainerId, HttpContext.RequestAborted));
        if (ok)
        {
            Flash.Success(TempData, status switch
            {
                null => $"{DisplayName} has no image reference to check.",
                UpToDate => $"{DisplayName} runs the image its registry serves now.",
                UpdateAvailable => $"The registry has a newer image for {DisplayName}.",
                UpdateUnknown u => $"Couldn't check {DisplayName}'s image: {u.Reason}",
            });
        }
        return BackTo(null);
    }

    /// <param name="pulled">images.js already pulled the image with live progress.</param>
    public async Task<IActionResult> OnPostRecreateAsync(bool pull, bool pulled)
    {
        if (SwarmService is not null)
        {
            Flash.Error(TempData, $"This container is a task of the swarm service {SwarmService}. Update the service instead.");
            return BackTo(null);
        }
        if (Pod is not null)
        {
            Flash.Error(TempData, $"{DisplayName} is in the pod {Pod.Pod.Name}, and a recreated container would leave it. Recreate it with podman run --pod {Pod.Pod.Name} instead.");
            return BackTo(null);
        }

        string? newId = null;
        var ok = await TryEngineAsync(async client => newId = await ContainerRecreator.RecreateAsync(client, ContainerId, pull && !pulled, HttpContext.RequestAborted,
                registries.AuthHeaderForAsync),
            pull || pulled ? $"Pulled the image and recreated {DisplayName}." : $"Recreated {DisplayName}.");
        return ok ? RedirectToPage("/Engine/Containers/Detail", new { endpointId = EndpointId, containerId = newId }) : BackTo(null);
    }

    private RedirectToPageResult BackTo(string? tab)
    {
        var page = Tabs.FirstOrDefault(t => t.Tab == tab).Page ?? "/Engine/Containers/Detail";
        return RedirectToPage(page, new { endpointId = EndpointId, containerId = ContainerId });
    }

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    private static partial Regex NamePattern();
}
