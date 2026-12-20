using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using Sockless.Port.Agents;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Engines;
using Sockless.Port.Networks;
using Sockless.Port.Settings;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Pages.Endpoints;

/// <summary>An endpoint's settings: name, the agent's install command, updates and certificate, re-enrolment and removal.</summary>
public sealed class SettingsModel(EngineConnections connections, EndpointRegistry registry, AgentRenewals renewals, AgentUpdates updates,
    PortSettings settings, IOptions<PortOptions> options, TimeProvider time)
    : PageModel
{
    public EngineConnection Connection { get; private set; } = null!;

    /// <summary>Which install command to show.</summary>
    [BindProperty(SupportsGet = true)]
    public AgentInstallVariant Variant { get; set; }

    [BindProperty]
    public string Name { get; set; } = "";

    /// <summary>The address for a new enrolment (an edge agent: the server's address it dials); empty keeps the current one.</summary>
    [BindProperty]
    public string? Address { get; set; }

    /// <summary>The address ranges new networks get their subnets from, one per line; empty to let the engine choose.</summary>
    [BindProperty]
    public string? Ranges { get; set; }

    /// <summary>The prefix length of those subnets.</summary>
    [BindProperty]
    public int Size { get; set; } = NetworkPool.DefaultSize;

    /// <summary>The sizes offered, with the one in use.</summary>
    public static IEnumerable<int> Sizes(int current) => Enumerable.Range(20, NetworkPool.SmallestSize - 20 + 1).Append(current).Distinct().Order();

    /// <summary>The saved ranges as Docker's own setting; null without any, or on Podman, which has smaller ones already.</summary>
    public string? DaemonJson => Connection.NetworkPool is { } pool && Connection.Engine?.Has(EngineCapabilities.Pods) != true
        ? $$"""
            {
              "default-address-pools": [
            {{string.Join(",\n", pool.Ranges.Select(r => $$"""    { "base": "{{r}}", "size": {{pool.Size}} }"""))}}
              ]
            }
            """
        : null;

    public DateTimeOffset Now => time.GetUtcNow();

    public string Image => AgentCommands.DefaultImage(options.Value.AgentImage);

    public bool IsUpdating => updates.IsUpdating(Connection.Id);

    public AgentUpdateResult? LastUpdate => updates.LastResult(Connection.Id);

    /// <summary>Why the agent can't be updated from here now, or null.</summary>
    public string? UpdateProblem => updates.Problem(Connection);

    public bool AutoUpdate => settings.Current.AgentAutoUpdate;

    public TcpAddress? AgentAddress => Connection.Address as TcpAddress;

    /// <summary>The install command while the enrolment can still be used.</summary>
    public AgentCommand? InstallCommand => Connection.Enrolment is { } enrolment && enrolment.ExpiresAt > Now
        ? Connection.Edge is { } edge ? AgentCommands.InstallEdge(Variant, enrolment.Token, edge.ServerUrl, Image)
        : AgentAddress is { } address ? AgentCommands.Install(Variant, enrolment.Token, address.Port, Image)
        : null
        : null;

    public AgentCommand? UpdateCommand =>
        Connection.Edge is { } edge ? AgentCommands.UpdateEdge(Variant, edge.ServerUrl, Image)
        : AgentAddress is { } address ? AgentCommands.Update(Variant, address.Port, Image)
        : null;

    /// <summary>The address as typed into the form: host, plus the port when it isn't the default; for an edge agent, the server's address.</summary>
    public string AddressText => Connection.Edge is { } edge ? edge.ServerUrl
        : AgentAddress is { } a
            ? (a.Host.Contains(':', StringComparison.Ordinal) ? $"[{a.Host}]" : a.Host) + (a.Port == Docker.Agent.AgentProtocol.DefaultPort ? "" : $":{a.Port}")
            : "";

    /// <summary>When the hourly check renews the agent's certificate.</summary>
    public DateTimeOffset? RenewsAt => Connection.Agent?.CertificateNotAfter is { } notAfter ? notAfter - AgentRenewals.RenewBefore : null;

    public IActionResult OnGet(int endpointId)
    {
        if (!Load(endpointId))
            return NotFound();
        EndpointSelection.Remember(Response, endpointId);
        return Page();
    }

    /// <summary>The live part: state, install command and agent details, refreshed on state changes.</summary>
    public IActionResult OnGetLive(int endpointId) => Load(endpointId) ? Partial("_EndpointLive", this) : NotFound();

    public async Task<IActionResult> OnPostRenameAsync(int endpointId, CancellationToken cancellationToken)
    {
        if (!Load(endpointId))
            return NotFound();
        var errors = await registry.RenameAsync(endpointId, Name ?? "", cancellationToken);
        if (errors.Count > 0)
        {
            foreach (var error in errors)
                ModelState.AddModelError(error.Field, error.Message);
            return Page();
        }
        Flash.Success(TempData, $"Renamed the endpoint to {Name!.Trim()}.");
        return RedirectToPage(new { endpointId });
    }

    /// <summary>Where the endpoint's new networks get their subnets.</summary>
    public async Task<IActionResult> OnPostNetworksAsync(int endpointId, CancellationToken cancellationToken)
    {
        var (ranges, size) = (Ranges, Size);
        if (!Load(endpointId))
            return NotFound();
        AuditTrail.Action(HttpContext, "Endpoints: addresses of new networks");
        var (pool, errors) = NetworkPool.Parse(ranges, size);
        AuditTrail.Target(HttpContext, pool is null ? Connection.Name : $"{Connection.Name}: /{pool.Size} from {string.Join(", ", pool.Ranges)}");
        if (errors.Count > 0)
        {
            foreach (var error in errors)
                ModelState.AddModelError(error.Field, error.Message);
            (Ranges, Size) = (ranges, size);
            return Page();
        }
        await registry.SetNetworkPoolAsync(endpointId, pool, cancellationToken);
        Flash.Success(TempData, pool is null
            ? $"The engine chooses the addresses of new networks on {Connection.Name}."
            : $"New networks on {Connection.Name} get a /{pool.Size} from {string.Join(", ", pool.Ranges)}.");
        return RedirectToPage(new { endpointId });
    }

    public async Task<IActionResult> OnPostReenrolAsync(int endpointId, CancellationToken cancellationToken)
    {
        if (!Load(endpointId))
            return NotFound();
        if (!Connection.IsAgent)
            return BadRequest();
        var errors = await registry.ReenrolAsync(endpointId, Address, cancellationToken);
        if (errors.Count > 0)
        {
            foreach (var error in errors)
                ModelState.AddModelError(error.Field, error.Message);
            return Page();
        }
        Flash.Success(TempData, $"Created a new install command for {Connection.Name}. The previous certificate no longer works.");
        return RedirectToPage(new { endpointId, variant = Variant });
    }

    public async Task<IActionResult> OnPostRenewAsync(int endpointId, CancellationToken cancellationToken)
    {
        if (!Load(endpointId))
            return NotFound();
        if (!Connection.IsAgent)
            return BadRequest();
        AuditTrail.Action(HttpContext, "Endpoints: renew agent certificate");
        if (await renewals.RenewAsync(endpointId, cancellationToken) is { } error)
            Flash.Error(TempData, error);
        else
            Flash.Success(TempData, Connection.Agent?.CertificateNotAfter is { } notAfter
                ? $"Renewed the certificate of {Connection.Name}'s agent. It's valid until {Format.Timestamp(notAfter)}."
                : $"Renewed the certificate of {Connection.Name}'s agent.");
        return RedirectToPage(new { endpointId, variant = Variant });
    }

    public IActionResult OnPostUpdate(int endpointId)
    {
        if (!Load(endpointId))
            return NotFound();
        if (!Connection.IsAgent)
            return BadRequest();
        AuditTrail.Action(HttpContext, "Endpoints: update agent");
        AuditTrail.Target(HttpContext, $"{Connection.Agent?.Info?.Version ?? "unknown"} to {updates.TargetVersion ?? updates.Image}");
        var access = HttpContext.Access();
        var trigger = new AgentUpdateTrigger(access?.UserName ?? User.Identity?.Name ?? "anonymous", access?.UserId, HttpContext.Connection.RemoteIpAddress?.ToString());
        if (updates.Start(endpointId, trigger) is { } error)
            Flash.Error(TempData, error);
        else
            Flash.Success(TempData, $"Updating the agent on {Connection.Name}. The endpoint goes offline for a moment while the agent is replaced; this page shows when it's back.");
        return RedirectToPage(new { endpointId, variant = Variant });
    }

    public async Task<IActionResult> OnPostRemoveAsync(int endpointId, CancellationToken cancellationToken)
    {
        if (!Load(endpointId))
            return NotFound();
        if (Connection.IsLocal)
            return BadRequest();
        var name = await registry.RemoveAsync(endpointId, cancellationToken);
        if (name is null)
            return NotFound();
        Flash.Success(TempData, $"Removed {name}. Its agent keeps running on the host until you remove it there.");
        return RedirectToPage("/Endpoints/Index");
    }

    private bool Load(int endpointId)
    {
        if (connections.Get(endpointId) is not { } connection)
            return false;
        Connection = connection;
        // What the posted form didn't have, from what's saved.
        var posted = Request.HasFormContentType ? Request.Form : null;
        if (posted?.ContainsKey(nameof(Name)) != true)
            Name = connection.Name;
        if (posted?.ContainsKey(nameof(Ranges)) != true)
            (Ranges, Size) = (connection.NetworkPool?.RangesText, connection.NetworkPool?.Size ?? NetworkPool.DefaultSize);
        return true;
    }
}
