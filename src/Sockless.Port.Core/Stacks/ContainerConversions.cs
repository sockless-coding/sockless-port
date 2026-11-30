using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Moves;
using Sockless.Port.Pods;

namespace Sockless.Port.Stacks;

/// <summary>A container that becomes a service of the stack.</summary>
/// <param name="Running">It runs (or is paused or restarting) now, so it's stopped while the stack takes over.</param>
public sealed record ConvertedContainer(string Id, string Name, string? Image, bool Running);

/// <summary>
/// What converting containers into a stack would do and what stands in its way, from
/// <see cref="ContainerConversions.CheckAsync"/>.
/// </summary>
/// <param name="Content">The compose file made from the containers; null when they couldn't be read.</param>
public sealed record ConversionPlan(string StackName, IReadOnlyList<ConvertedContainer> Containers, IReadOnlyList<MoveFinding> Findings, StackContent? Content)
{
    public bool CanConvert => Content is not null && Containers.Count > 0 && Findings.All(f => f.Severity != MoveSeverity.Blocker);
}

/// <summary>
/// Turns containers that aren't in a stack into a Compose stack Sockless Port manages. A compose
/// file is made from their settings (<see cref="StackAdopter.Rebuild"/> in standalone mode: same
/// names, the same volumes and networks used as they are). Converting saves it as a new stack,
/// stops the containers and renames them out of the way, and deploys the stack, whose containers
/// take their names. Then the originals are removed (their volumes are kept), or kept stopped.
/// If the deploy fails, what Compose created is taken down and the originals are named and
/// started as before; the stack keeps its files, not deployed. Runs as a stack job.
/// </summary>
public sealed class ContainerConversions(StackStore store, StackJobs jobs, ComposeCli compose, TimeProvider time, ILogger<ContainerConversions> logger)
{
    /// <summary>Containers (by ID) a conversion has taken, until it ends.</summary>
    private readonly ConcurrentDictionary<string, bool> _converting = new(StringComparer.Ordinal);

    public bool IsConverting(string containerId) => _converting.ContainsKey(containerId);

    /// <summary>
    /// The containers on the engine that could become a stack: not in a stack, a pod or a swarm
    /// service, and neither a helper nor Sockless Port itself. Sorted by name.
    /// </summary>
    public static async Task<IReadOnlyList<ContainerSummary>> CandidatesAsync(EngineConnection connection, DockerClient client, CancellationToken cancellationToken = default)
    {
        var containers = await client.ListContainersAsync(all: true, cancellationToken);
        var pods = await PodMembership.LoadAsync(client, connection.Engine, cancellationToken);
        return [.. containers
            .Where(c => IsStandalone(c.Labels) && !SelfContainer.Is(c.Id) && pods.Of(c.Id) is null)
            .OrderBy(c => c.DisplayName, StringComparer.Ordinal)];
    }

    private static bool IsStandalone(IReadOnlyDictionary<string, string>? labels) =>
        ContainerLabels.Stack(labels) is null && ContainerLabels.SwarmServiceName(labels) is null && !ContainerLabels.IsHelper(labels);

    /// <summary>A name for a stack made of <paramref name="names"/>: the first one, as far as stack names allow.</summary>
    public static string SuggestName(IReadOnlyList<string> names)
    {
        var first = names.Count > 0 ? names[0].ToLowerInvariant() : "";
        var chars = first.Select(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch is '-' or '_' ? ch : '-').ToArray();
        var name = new string(chars).Trim('-', '_');
        return StackNames.Problem(name) is null ? name : "stack";
    }

    /// <summary>Checks the containers and the name, and makes the compose file. Reads only.</summary>
    /// <param name="containerIds">The containers' IDs or names.</param>
    public async Task<ConversionPlan> CheckAsync(EngineConnection connection, string name, IReadOnlyList<string> containerIds, CancellationToken cancellationToken = default)
    {
        var findings = new MoveFindings();
        ConversionPlan Plan(IReadOnlyList<ConvertedContainer>? containers = null, StackContent? content = null) =>
            new(name, containers ?? [], findings.All, content);

        if (connection.Client is not { } client)
        {
            findings.Block($"{connection.Name} is offline, so its containers can't be read.");
            return Plan();
        }
        if (StackNames.Problem(name) is { } problem)
            findings.Block(problem);
        else if (await store.GetAsync(connection.Id, name, cancellationToken) is not null)
            findings.Block($"There's already a stack named {name}. Choose another name.");
        else if (jobs.IsBusy(connection.Id, name))
            findings.Block($"Something is already running on {name}. Wait for it to finish.");
        else if ((await client.ListContainersAsync(new Dictionary<string, string[]> { ["label"] = [$"{ContainerLabels.ComposeProject}={name}"] }, all: true,
                     cancellationToken)).Count > 0)
            findings.Block($"A Compose project named {name} already runs on {connection.Name}. Choose another name.");
        try
        {
            await compose.FindAsync(cancellationToken);
        }
        catch (ComposeUnavailableException ex)
        {
            findings.Block(ex.Message);
        }

        var ids = containerIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            findings.Block("Choose the containers that make up the stack.");
            return Plan();
        }

        var pods = await PodMembership.LoadAsync(client, connection.Engine, cancellationToken);
        var containers = new List<ConvertedContainer>();
        var sources = new List<StackAdopter.ServiceSource>();
        foreach (var id in ids)
        {
            ContainerInspect container;
            string json;
            try
            {
                (container, json) = await client.InspectContainerAsync(id, cancellationToken);
            }
            catch (DockerApiException ex) when (ex.IsNotFound)
            {
                findings.Block($"There's no container {id} on {connection.Name} any more.");
                continue;
            }
            if (containers.Any(c => c.Id == container.Id))
                continue;
            var raw = JsonNode.Parse(json) as JsonObject;
            var label = container.DisplayName;
            CheckContainer(container, raw, label, pods, findings);

            ImageConfig? image = null;
            try
            {
                image = (await client.InspectImageAsync(container.Image ?? container.Config?.Image ?? "", cancellationToken)).Image.Config;
            }
            catch (DockerApiException ex) when (ex.IsNotFound)
            {
                findings.Note($"The image of {label} is gone, so everything {label} sets is in the file, including what the image would set.");
            }
            containers.Add(new ConvertedContainer(container.Id, label, container.Config?.Image,
                container.State is { Running: true } or { Restarting: true } or { Paused: true }));
            sources.Add(new StackAdopter.ServiceSource(label, container, raw, image));
        }

        if (sources.Count == 0)
            return Plan(containers);
        return Plan(containers, new StackContent(StackAdopter.Rebuild(name, sources, standalone: true), ""));
    }

    /// <summary>What stands in the way of one container, or changes when Compose recreates it.</summary>
    private void CheckContainer(ContainerInspect container, JsonObject? raw, string name, PodMembership pods, MoveFindings findings)
    {
        var labels = container.Config?.Labels;
        if (ContainerLabels.IsHelper(labels))
            findings.Block($"{name} is a helper Sockless Port started for itself.");
        if (SelfContainer.Is(container.Id))
            findings.Block($"Sockless Port runs in {name}, so it can't replace it.");
        if (ContainerLabels.SwarmServiceName(labels) is { } service)
            findings.Block($"{name} is a task of the swarm service {service}: the swarm manages it.");
        else if (ContainerLabels.Stack(labels) is { } stack)
            findings.Block($"{name} belongs to the stack {stack} already.");
        if (pods.Of(container.Id) is { } pod)
            findings.Block($"{name} is in the pod {pod.Pod.Name}, and a container Compose makes would leave the pod.");
        if (IsConverting(container.Id))
            findings.Block($"{name} is being converted already. Wait for it to finish.");
        if (container.HostConfig?.AutoRemove == true)
            findings.Block($"{name} was started with --rm, so stopping it removes it: there'd be nothing to fall back on if the stack doesn't start.");
        if (container.HostConfig?.NetworkMode is { } mode && mode.StartsWith("container:", StringComparison.Ordinal))
            findings.Block($"{name} shares the network of another container ({mode["container:".Length..]}), which the file can't name yet.");

        var hostConfig = raw?["HostConfig"];
        if (hostConfig?["Links"] is JsonArray { Count: > 0 })
            findings.Warn($"{name} uses legacy links (--link), which the file doesn't keep. Put the containers on a shared network instead.");
        if (hostConfig?["VolumesFrom"] is JsonArray { Count: > 0 })
            findings.Warn($"{name} mounts the volumes of another container (--volumes-from), which the file doesn't keep. Add those volumes to it by hand.");
        if (hostConfig?["Devices"] is JsonArray { Count: > 0 })
            findings.Warn($"{name} has devices, which the file doesn't keep. Add them under devices: by hand.");

        var networks = container.NetworkSettings?.Networks?.Keys.ToList() ?? [];
        if (networks.Any(StackAdopter.IsDefaultBridge) && networks.Any(n => !StackAdopter.IsDefaultBridge(n)))
            findings.Warn($"{name} is on the default bridge network and on others. Compose can't join both, so it joins only the others.");
        if (raw?["NetworkSettings"]?["Networks"] is JsonObject attached)
        {
            foreach (var (network, settings) in attached)
            {
                if (settings?["IPAMConfig"] is JsonObject { Count: > 0 })
                    findings.Warn($"{name} has a fixed address on {network}, which the file doesn't keep. Add it under networks: by hand if it matters.");
            }
        }

        foreach (var mount in container.Mounts ?? [])
        {
            if (mount is { Type: "volume", Name: { } volume } && StackAdopter.IsAnonymous(volume))
            {
                findings.Warn($"{name} keeps its anonymous volume at {mount.Destination}, named by its ID in the file. A prune removes it while the stack is down: "
                    + "give its data a named volume when you can.");
            }
        }
    }

    /// <summary>
    /// Checks again, saves <paramref name="content"/> as the stack <paramref name="name"/>, and
    /// starts the conversion as its job.
    /// </summary>
    /// <param name="keepOriginals">Keep the original containers, stopped and renamed, rather than removing them once the stack runs.</param>
    /// <exception cref="StackJobRejectedException">A check failed (the first blocker says why), the name was taken meanwhile, or the stack is busy.</exception>
    public async Task<(StackJob Job, ConversionPlan Plan)> StartAsync(EngineConnection connection, string name, IReadOnlyList<string> containerIds, StackContent content,
        bool keepOriginals, CancellationToken cancellationToken = default)
    {
        var plan = await CheckAsync(connection, name, containerIds, cancellationToken);
        if (plan.Findings.FirstOrDefault(f => f.Severity == MoveSeverity.Blocker) is { } blocker)
            throw new StackJobRejectedException(blocker.Message);
        if (!plan.CanConvert)
            throw new StackJobRejectedException("Choose the containers that make up the stack.");

        var taken = new List<string>();
        try
        {
            foreach (var container in plan.Containers)
            {
                if (!_converting.TryAdd(container.Id, true))
                    throw new StackJobRejectedException($"{container.Name} is being converted already. Wait for it to finish.");
                taken.Add(container.Id);
            }
            try
            {
                await store.CreateAsync(connection.Id, name, content, adopted: false, StackKind.Compose, cancellationToken);
            }
            catch (StackRejectedException ex)
            {
                throw new StackJobRejectedException(ex.Message);
            }
            try
            {
                var job = jobs.StartConvert(connection, name, async job =>
                {
                    try
                    {
                        return await RunAsync(job, connection, plan, keepOriginals);
                    }
                    finally
                    {
                        Release(taken);
                    }
                });
                return (job, plan);
            }
            catch (StackJobRejectedException)
            {
                await store.DeleteAsync(connection.Id, name, CancellationToken.None);
                throw;
            }
        }
        catch
        {
            Release(taken);
            throw;
        }
    }

    private void Release(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            _converting.TryRemove(id, out _);
    }

    /// <summary>A container set aside for the stack, and what was done to it.</summary>
    private sealed class SetAside(ConvertedContainer container)
    {
        public ConvertedContainer Container { get; } = container;
        public bool Stopped { get; set; }
        public string? RenamedTo { get; set; }
    }

    private async Task<StackJobStatus> RunAsync(StackJob job, EngineConnection connection, ConversionPlan plan, bool keepOriginals)
    {
        var name = plan.StackName;
        var token = job.Token;
        if (connection.Client is not { } client)
            return new StackJobFailed($"{connection.Name} is offline, so nothing was changed. The stack's files are saved, not deployed.", []);

        var stamp = time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var aside = new List<SetAside>();
        var deploying = false;
        try
        {
            foreach (var container in plan.Containers)
            {
                var entry = new SetAside(container);
                aside.Add(entry);
                if (container.Running)
                {
                    job.AppendLine($"Stopping {container.Name}.");
                    await client.StopContainerAsync(container.Id, cancellationToken: token);
                    entry.Stopped = true;
                }
                var temporary = $"{container.Name}-replaced-{stamp}";
                job.AppendLine($"Renaming {container.Name} to {temporary}, so the stack's container can take its name.");
                await client.RenameContainerAsync(container.Id, temporary, token);
                entry.RenamedTo = temporary;
            }

            job.AppendLine($"Deploying {name}.");
            deploying = true;
            if (await jobs.RunWithinAsync(job, connection, StackKind.Compose, StackOperation.Deploy) is StackJobFailed failed)
                return await PutBackAsync(job, connection, client, name, aside, takeDown: true, failed.Error, failed.Hints);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await PutBackAsync(job, connection, client, name, aside, takeDown: deploying, "Cancelled.");
            throw;
        }
        catch (Exception ex) when (MoveTransfers.IsEngineFailure(ex, token))
        {
            return await PutBackAsync(job, connection, client, name, aside, takeDown: deploying, $"Couldn't set the containers aside: {EngineErrors.Sentence(ex.Message)}");
        }

        var names = string.Join(", ", plan.Containers.Select(c => c.Name));
        if (keepOriginals)
        {
            return new StackJobSucceeded($"Converted {names} into {name}. The original containers are kept, stopped, as "
                + $"{string.Join(", ", aside.Select(a => a.RenamedTo))}: remove them once the stack works.");
        }

        var left = new List<string>();
        foreach (var entry in aside)
        {
            job.AppendLine($"Removing the original {entry.Container.Name} ({entry.RenamedTo}). Its volumes are kept.");
            try
            {
                await client.RemoveContainerAsync(entry.Container.Id, force: false, removeVolumes: false, CancellationToken.None);
            }
            catch (Exception ex) when (MoveTransfers.IsEngineFailure(ex, CancellationToken.None))
            {
                job.AppendLine($"Couldn't remove {entry.RenamedTo}: {EngineErrors.Sentence(ex.Message)}");
                left.Add(entry.RenamedTo!);
            }
        }
        return left.Count == 0
            ? new StackJobSucceeded($"Converted {names} into {name}. The original containers are removed; their volumes are kept.")
            : new StackJobFailed($"{name} runs now, but {string.Join(", ", left)} couldn't be removed. Remove {(left.Count == 1 ? "it" : "them")} by hand.", []);
    }

    /// <summary>
    /// Something failed: takes down what Compose created (volumes and networks are the
    /// containers' own, so they stay), then names and starts the originals as before.
    /// Never throws: what couldn't be put back is in the outcome.
    /// </summary>
    private async Task<StackJobStatus> PutBackAsync(StackJob job, EngineConnection connection, DockerClient client, string name, List<SetAside> aside, bool takeDown,
        string error, IReadOnlyList<string>? hints = null)
    {
        var problems = new List<string>();
        if (takeDown)
        {
            job.AppendLine($"Taking down what Compose created for {name}.");
            try
            {
                var result = await compose.RunAsync(new ComposeRequest(name, ["down", "--remove-orphans"], connection.Address, store.Files.Directory(connection.Id, name)),
                    job.AppendLine, CancellationToken.None);
                if (!result.Succeeded)
                    problems.Add($"taking {name} down failed");
            }
            catch (Exception ex) when (ex is IOException or ComposeUnavailableException or System.ComponentModel.Win32Exception)
            {
                logger.LogWarning(ex, "Couldn't take {Stack} down on endpoint {Endpoint} after a failed conversion", name, connection.Id);
                problems.Add($"taking {name} down failed ({EngineErrors.Sentence(ex.Message)})");
            }
        }

        foreach (var entry in aside)
        {
            var container = entry.Container;
            try
            {
                if (entry.RenamedTo is not null)
                {
                    job.AppendLine($"Renaming {entry.RenamedTo} back to {container.Name}.");
                    await client.RenameContainerAsync(container.Id, container.Name, CancellationToken.None);
                }
                if (entry.Stopped)
                {
                    job.AppendLine($"Starting {container.Name} again.");
                    await client.StartContainerAsync(container.Id, CancellationToken.None);
                }
            }
            catch (Exception ex) when (MoveTransfers.IsEngineFailure(ex, CancellationToken.None))
            {
                logger.LogWarning(ex, "Couldn't put {Container} back on endpoint {Endpoint} after a failed conversion", container.Name, connection.Id);
                job.AppendLine($"Couldn't put {container.Name} back: {EngineErrors.Sentence(ex.Message)}");
                problems.Add($"{container.Name} couldn't be put back{(entry.RenamedTo is null ? "" : $" (it's {entry.RenamedTo} now)")}");
            }
        }

        var after = problems.Count == 0
            ? aside.Count == 0 ? "Nothing was changed." : "The containers are as they were."
            : $"Check the containers: {string.Join("; ", problems)}.";
        return new StackJobFailed($"{error} {after} The stack's files are kept, not deployed: fix them and deploy, or remove the stack.", hints ?? []);
    }
}
