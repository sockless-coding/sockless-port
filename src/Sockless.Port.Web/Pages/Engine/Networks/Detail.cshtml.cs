using Microsoft.AspNetCore.Mvc;
using Sockless.Port.Containers;
using Sockless.Port.Engines;
using Sockless.Port.Stacks;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Engine.Networks;

/// <summary>A network's overview, and the handlers for connecting, disconnecting and removing.</summary>
public sealed class DetailModel(EngineConnections connections, StackNetworks networks) : NetworkPageModel(connections)
{
    /// <summary>The network's tabs: route suffix → (page, label).</summary>
    public static readonly IReadOnlyList<(string Tab, string Page, string Label)> Tabs =
    [
        ("", "/Engine/Networks/Detail", "Overview"),
        ("inspect", "/Engine/Networks/Inspect", "Inspect"),
    ];

    /// <summary>Attached container's ID → its stack, when Sockless Port can change that stack's compose file.</summary>
    public IReadOnlyDictionary<string, StackNetworkLink> Stacks { get; private set; } = new Dictionary<string, StackNetworkLink>();

    /// <summary>Some container that can be connected is in such a stack.</summary>
    public bool OthersInStacks { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken) => await LoadStacksAsync(cancellationToken);

    /// <summary>htmx refresh of the overview on engine events.</summary>
    public async Task<IActionResult> OnGetOverviewAsync(CancellationToken cancellationToken)
    {
        await LoadStacksAsync(cancellationToken);
        return Partial("_NetworkOverview", this);
    }

    private async Task LoadStacksAsync(CancellationToken cancellationToken)
    {
        if (!CanWrite)
            return;
        var links = new Dictionary<string, StackNetworkLink>(StringComparer.Ordinal);
        foreach (var container in Attached)
        {
            if (await networks.LinkAsync(EndpointId, container.Labels, cancellationToken) is { CanUpdate: true } link)
                links[container.Id] = link;
        }
        Stacks = links;
        foreach (var container in Others.DistinctBy(c => ContainerLabels.Stack(c.Labels)))
        {
            if (await networks.LinkAsync(EndpointId, container.Labels, cancellationToken) is { CanUpdate: true })
            {
                OthersInStacks = true;
                break;
            }
        }
    }

    /// <param name="aliases">Extra names, separated by spaces or commas.</param>
    /// <param name="address">A fixed IPv4 or IPv6 address, or empty.</param>
    /// <param name="updateStack">Also add the network to the compose file of the container's stack.</param>
    public async Task<IActionResult> OnPostConnectAsync(string? container, string? aliases, string? address, bool updateStack)
    {
        var target = Others.FirstOrDefault(c => c.Id == container);
        if (Network is null || target is null)
        {
            Flash.Error(TempData, "Choose a container that isn't attached yet.");
            return Back();
        }

        var (options, error) = NetworkForms.Parse(aliases, address);
        if (options is null)
        {
            Flash.Error(TempData, error!);
            return Back();
        }
        AuditTrail.Target(HttpContext, $"{Network.Name}: {target.DisplayName}");
        await TryNetworkChangeAsync(
            client => networks.ConnectAsync(Connection, client, target.Id, target.Labels, Network, options, updateStack, HttpContext.RequestAborted),
            $"Connected {target.DisplayName} to {Network.Name}.{(target.State is "running" ? "" : " It joins when it starts.")}");
        return Back();
    }

    /// <param name="updateStack">Also take the network out of the compose file of the container's stack.</param>
    public async Task<IActionResult> OnPostDisconnectAsync(string? container, bool force, bool updateStack)
    {
        var target = Attached.FirstOrDefault(c => c.Id == container);
        if (Network is null || target is null)
        {
            Flash.Error(TempData, "That container isn't attached any more.");
            return Back();
        }
        AuditTrail.Target(HttpContext, $"{Network.Name}: {target.DisplayName}");
        await TryNetworkChangeAsync(
            client => networks.DisconnectAsync(Connection, client, target.Id, target.Labels, Network, force, updateStack, HttpContext.RequestAborted),
            $"Disconnected {target.DisplayName} from {Network.Name}.");
        return Back();
    }

    public async Task<IActionResult> OnPostRemoveAsync(string? tab)
    {
        var ok = await TryEngineAsync(client => client.RemoveNetworkAsync(NetworkId, HttpContext.RequestAborted), $"Removed the network {DisplayName}.");
        if (ok)
            return RedirectToPage("/Engine/Networks/Index", new { endpointId = EndpointId });
        var page = Tabs.FirstOrDefault(t => t.Tab == tab).Page ?? "/Engine/Networks/Detail";
        return RedirectToPage(page, new { endpointId = EndpointId, networkId = NetworkId });
    }

    private RedirectToPageResult Back() => RedirectToPage("/Engine/Networks/Detail", new { endpointId = EndpointId, networkId = NetworkId });
}
