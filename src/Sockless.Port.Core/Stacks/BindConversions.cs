using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Moves;
using Sockless.Port.Templates;
using Sockless.Port.Volumes;

namespace Sockless.Port.Stacks;

/// <summary>Where a service bind-mounts a host folder.</summary>
public sealed record BindUse(string Service, string Target, bool ReadOnly);

/// <summary>A host folder the stack's containers mount, and the volume it would become.</summary>
/// <param name="Volume">The suggested name of the volume in the compose file (Compose names it <c>{stack}_{name}</c>).</param>
/// <param name="Problem">Why it can't become a volume from here; null when it can.</param>
public sealed record BindFolder(string HostPath, IReadOnlyList<BindUse> Uses, string Volume, string? Problem)
{
    public bool CanConvert => Problem is null;
}

/// <summary>A host folder chosen to become the volume <see cref="Volume"/>.</summary>
public sealed record BindChoice(string HostPath, string Volume);

/// <summary>What <see cref="BindConversions.CheckAsync"/> found.</summary>
public sealed record BindConversionPlan(string StackName, IReadOnlyList<BindFolder> Folders, IReadOnlyList<MoveFinding> Findings)
{
    public bool CanConvert => Findings.All(f => f.Severity != MoveSeverity.Blocker) && Folders.Any(f => f.CanConvert);
}

/// <summary>
/// Turns host folders a Compose stack bind-mounts (<c>/data/compose/12/data:/data</c>) into volumes of
/// the stack. The job creates each volume (labelled as Compose's own, so the stack owns it), checks in a
/// helper that the host path is a folder, stops the stack, copies the folder into the volume on the
/// engine's host (<c>cp -a</c>, owners and modes kept), changes the compose file to mount the volume,
/// and deploys. The host folders are left as they are. If the copy or the deploy fails, the file is put
/// back, the stack deployed as before and the new volumes removed. Runs as a stack job.
/// </summary>
public sealed class BindConversions(StackStore store, StackJobs jobs, ComposeCli compose, StackValidator validator, VolumeBrowser browser,
    ILogger<BindConversions> logger)
{
    /// <summary>Folders under these are the host's own, or the engine's: they stay bind mounts.</summary>
    private static readonly string[] SystemTrees = ["/proc", "/sys", "/dev", "/etc", "/usr", "/lib", "/lib64", "/bin", "/sbin", "/boot", "/run", "/var/run",
        "/var/lib/docker", "/var/lib/containers"];

    /// <summary>Checks the stack and lists the host folders its containers mount, with a volume name for each. Reads only.</summary>
    public async Task<BindConversionPlan> CheckAsync(EngineConnection connection, string stackName, CancellationToken cancellationToken = default)
    {
        var findings = new MoveFindings();
        BindConversionPlan Plan(IReadOnlyList<BindFolder>? folders = null) => new(stackName, folders ?? [], findings.All);

        if (connection.Client is not { } client)
        {
            findings.Block($"{connection.Name} is offline, so the stack's containers can't be read.");
            return Plan();
        }
        var definition = await store.GetAsync(connection.Id, stackName, cancellationToken);
        if (definition is null || !store.Files.Exists(connection.Id, stackName))
        {
            findings.Block($"Sockless Port doesn't manage a stack named {stackName}. Adopt it first.");
            return Plan();
        }
        if (definition.Kind == StackKind.Swarm)
        {
            findings.Block("A swarm stack's tasks run on any node, so their host folders aren't copied from here.");
            return Plan();
        }
        if (await store.GetRepositoryAsync(definition.Id, cancellationToken) is not null)
            findings.Block($"{stackName} comes from a git repository: change its compose file there (create the volumes, copy the data, then mount them).");
        if (jobs.IsBusy(connection.Id, stackName))
            findings.Block($"Something is already running on {stackName}. Wait for it to finish.");
        try
        {
            await compose.FindAsync(cancellationToken);
        }
        catch (ComposeUnavailableException ex)
        {
            findings.Block(ex.Message);
        }

        var saved = await store.Files.ReadAsync(connection.Id, stackName, cancellationToken);
        var deployed = await store.Files.ReadDeployedAsync(connection.Id, stackName, cancellationToken);
        if (saved is null)
        {
            findings.Block($"The files of {stackName} are missing.");
            return Plan();
        }
        if (deployed is not null && saved != deployed)
            findings.Block($"{stackName} has changes that aren't deployed. Deploy them (or undo them) first, so only the mounts change.");

        var containers = (await client.ListContainersAsync(
                new Dictionary<string, string[]> { ["label"] = [$"{ContainerLabels.ComposeProject}={stackName}"] }, all: true, cancellationToken))
            .Where(c => !ContainerLabels.IsHelper(c.Labels))
            .ToList();
        if (containers.Count == 0)
        {
            findings.Block($"{stackName} isn't deployed, so which host folders it mounts isn't known. Deploy it first.");
            return Plan();
        }
        if (containers.Any(c => SelfContainer.Is(c.Id)))
            findings.Block($"Sockless Port itself runs in {stackName}, so it can't stop it to copy the folders.");

        var folders = Folders(saved.Compose, stackName, containers, await ExistingVolumesAsync(client, cancellationToken));
        if (folders.Count == 0)
            findings.Note($"The containers of {stackName} don't mount any host folders.");
        else if (folders.Any(f => f.CanConvert))
            findings.Note($"{stackName} is stopped while the folders are copied, then deployed with the volumes. The folders on the host are left as they are.");
        return Plan(folders);
    }

    /// <summary>The host folders <paramref name="containers"/> bind-mount, grouped by path, with what keeps each a bind mount.</summary>
    internal static IReadOnlyList<BindFolder> Folders(string compose, string stackName, IEnumerable<ContainerSummary> containers, IReadOnlySet<string> existingVolumes)
    {
        var uses = new SortedDictionary<string, List<BindUse>>(StringComparer.Ordinal);
        foreach (var container in containers)
        {
            if (container.Labels?.GetValueOrDefault(ContainerLabels.ComposeService) is not { } service)
                continue;
            foreach (var mount in container.Mounts ?? [])
            {
                if (mount is not { Type: "bind", Source: { Length: > 0 } source, Destination: { Length: > 0 } target })
                    continue;
                var list = uses.TryGetValue(source, out var found) ? found : uses[source] = [];
                if (!list.Any(u => u.Service == service && u.Target == target))
                    list.Add(new BindUse(service, target, !mount.ReadWrite));
            }
        }

        var declared = ComposeMounts.DeclaredVolumes(compose);
        var names = new HashSet<string>(declared, StringComparer.Ordinal);
        var folders = new List<BindFolder>();
        foreach (var (path, list) in uses)
        {
            var problem = HostProblem(path) ?? list.Select(u => ComposeMounts.Problem(compose, u.Service, u.Target)).FirstOrDefault(p => p is not null);
            var name = ComposeMounts.SuggestName(path);
            var unique = name;
            for (var i = 2; names.Contains(unique) || existingVolumes.Contains($"{stackName}_{unique}"); i++)
                unique = $"{name}-{i}";
            if (problem is null)
                names.Add(unique);
            folders.Add(new BindFolder(path, [.. list.OrderBy(u => u.Service, StringComparer.Ordinal).ThenBy(u => u.Target, StringComparer.Ordinal)], unique, problem));
        }
        return folders;
    }

    /// <summary>Why a host path stays a bind mount whatever the file says: the engine's socket, the host's own folders.</summary>
    internal static string? HostProblem(string path)
    {
        var trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        if (trimmed.EndsWith(".sock", StringComparison.Ordinal))
            return "A socket of the host: it stays a bind mount.";
        if (TemplateRisks.SystemFolders.Contains(trimmed, StringComparer.Ordinal) || SystemTrees.Any(t => trimmed.StartsWith(t + "/", StringComparison.Ordinal)))
            return "A folder or file of the host system: it stays a bind mount.";
        return null;
    }

    private static async Task<IReadOnlySet<string>> ExistingVolumesAsync(DockerClient client, CancellationToken cancellationToken) =>
        (await client.ListVolumesAsync(cancellationToken)).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Checks again, makes the new compose file and has Compose check it, then starts the job.
    /// </summary>
    /// <returns>The job, the folders chosen and the volumes they become (the full names on the engine).</returns>
    /// <exception cref="StackJobRejectedException">A check failed, nothing (or something that can't be) was chosen, a name is wrong or taken, or Compose rejected the file.</exception>
    public async Task<(StackJob Job, IReadOnlyList<(BindFolder Folder, string Volume)> Chosen)> StartAsync(EngineConnection connection, string stackName,
        IReadOnlyList<BindChoice> choices, CancellationToken cancellationToken = default)
    {
        var plan = await CheckAsync(connection, stackName, cancellationToken);
        if (plan.Findings.FirstOrDefault(f => f.Severity == MoveSeverity.Blocker) is { } blocker)
            throw new StackJobRejectedException(blocker.Message);
        var client = connection.Client!;

        var chosen = new List<(BindFolder Folder, string Volume)>();
        foreach (var choice in choices)
        {
            var folder = plan.Folders.FirstOrDefault(f => f.HostPath == choice.HostPath)
                         ?? throw new StackJobRejectedException($"The containers of {stackName} don't mount {choice.HostPath} any more.");
            if (folder.Problem is { } problem)
                throw new StackJobRejectedException($"{choice.HostPath}: {problem}");
            var volume = choice.Volume.Trim();
            if (!ComposeMounts.IsVolumeName(volume))
                throw new StackJobRejectedException($"{(volume.Length == 0 ? "A volume needs a name" : $"{volume} can't name a volume")}: use letters, digits, _, . and -, starting with a letter or digit.");
            if (chosen.Any(c => c.Volume == volume))
                throw new StackJobRejectedException($"Two folders would become the volume {volume}. Give each its own name.");
            chosen.Add((folder, volume));
        }
        if (chosen.Count == 0)
            throw new StackJobRejectedException("Choose the folders that become volumes.");

        var existing = await ExistingVolumesAsync(client, cancellationToken);
        if (chosen.FirstOrDefault(c => existing.Contains($"{stackName}_{c.Volume}")) is { Volume: { } taken })
            throw new StackJobRejectedException($"A volume named {stackName}_{taken} exists already on {connection.Name}. Choose another name.");

        var original = await store.Files.ReadAsync(connection.Id, stackName, cancellationToken)
                       ?? throw new StackJobRejectedException($"The files of {stackName} are missing.");
        string changed;
        try
        {
            changed = ComposeMounts.ToVolumes(original.Compose, [.. chosen.SelectMany(c => c.Folder.Uses.Select(u => new BindToVolume(u.Service, u.Target, c.Volume)))]);
        }
        catch (ComposeEditException ex)
        {
            throw new StackJobRejectedException(ex.Message);
        }
        var content = original with { Compose = changed };
        ComposeCheck check;
        try
        {
            check = await validator.CheckAsync(stackName, content, store.Files.Directory(connection.Id, stackName), StackKind.Compose,
                connection.Engine?.Has(EngineCapabilities.Rootless) == true, cancellationToken);
        }
        catch (ComposeUnavailableException ex)
        {
            throw new StackJobRejectedException(ex.Message);
        }
        if (check.Errors.FirstOrDefault() is { } error)
            throw new StackJobRejectedException($"Compose rejected the changed file: {error.Message}");

        var job = jobs.StartBindConversion(connection, stackName, job => RunAsync(job, connection, original, content, chosen));
        return (job, chosen);
    }

    /// <summary>A volume made for a folder, and the helper that copies into it.</summary>
    private sealed class Made(string hostPath, string volume)
    {
        public string HostPath { get; } = hostPath;
        public string Volume { get; } = volume;
        public string? Helper { get; set; }
    }

    private async Task<StackJobStatus> RunAsync(StackJob job, EngineConnection connection, StackContent original, StackContent content,
        IReadOnlyList<(BindFolder Folder, string Volume)> chosen)
    {
        var name = job.StackName;
        var token = job.Token;
        if (connection.Client is not { } client)
            return new StackJobFailed($"{connection.Name} is offline, so nothing was changed.", []);

        var made = new List<Made>();
        var stopped = false;
        var saved = false;
        try
        {
            // Before anything stops: each volume, and a helper that shows the path is a folder.
            foreach (var (folder, key) in chosen)
            {
                var volume = $"{name}_{key}";
                job.AppendLine($"Creating the volume {volume} for {folder.HostPath}.");
                await client.CreateVolumeAsync(new VolumeCreateRequest
                {
                    Name = volume,
                    Driver = "local",
                    // Compose's own labels, so it takes the volume as the stack's (no warning, and a down with volumes removes it).
                    Labels = new Dictionary<string, string> { [ContainerLabels.ComposeProject] = name, [ComposeVolumeLabel] = key },
                }, token);
                var entry = new Made(folder.HostPath, volume);
                made.Add(entry);
                entry.Helper = await browser.StartBindCopyHelperAsync(client, folder.HostPath, volume, token);
                var test = await client.RunExecAsync(entry.Helper, ["find", VolumeBrowser.FromPath, "-maxdepth", "0", "-type", "d"], maxOutputBytes: 4096,
                    cancellationToken: token, user: "0");
                if (test.ExitCode != 0 || test.Stdout.Trim() != VolumeBrowser.FromPath)
                    return await PutBackAsync(job, connection, client, original, made, stopped, saved,
                        $"{folder.HostPath} isn't a folder on {connection.Name}'s host (a file, or it can't be read), so it can't become a volume.");
            }

            job.AppendLine($"Stopping {name}, so nothing writes to the folders while they're copied.");
            stopped = true;
            if (await jobs.RunWithinAsync(job, connection, StackKind.Compose, StackOperation.Stop) is StackJobFailed stopFailed)
                return await PutBackAsync(job, connection, client, original, made, stopped, saved, stopFailed.Error, stopFailed.Hints);

            foreach (var entry in made)
            {
                job.AppendLine($"Copying {entry.HostPath} into {entry.Volume}.");
                await VolumeSnapshots.RunAsync(client, entry.Helper!, ["cp", "-a", $"{VolumeBrowser.FromPath}/.", $"{VolumeBrowser.ToPath}/"],
                    $"Copying {entry.HostPath} into {entry.Volume}", token);
                await browser.RemoveCopyHelperAsync(client, entry.Helper!);
                entry.Helper = null;
            }

            job.AppendLine("Mounting the volumes in the compose file.");
            await store.SaveAsync(connection.Id, name, content, token);
            saved = true;
            job.AppendLine($"Deploying {name}.");
            if (await jobs.RunWithinAsync(job, connection, StackKind.Compose, StackOperation.Deploy) is StackJobFailed failed)
                return await PutBackAsync(job, connection, client, original, made, stopped, saved, failed.Error, failed.Hints);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await PutBackAsync(job, connection, client, original, made, stopped, saved, "Cancelled.");
            throw;
        }
        catch (VolumeBrowseException ex)
        {
            return await PutBackAsync(job, connection, client, original, made, stopped, saved, ex.Message);
        }
        catch (Exception ex) when (MoveTransfers.IsEngineFailure(ex, token))
        {
            return await PutBackAsync(job, connection, client, original, made, stopped, saved, EngineErrors.Sentence(ex.Message));
        }

        var list = string.Join(", ", made.Select(m => $"{m.HostPath} into {m.Volume}"));
        return new StackJobSucceeded($"Copied {list}, and deployed {name} with the volumes. The folders on the host are kept: remove them once you've checked the stack.");
    }

    /// <summary>Compose's label naming a volume by its key in the file.</summary>
    internal const string ComposeVolumeLabel = "com.docker.compose.volume";

    /// <summary>
    /// Something failed: puts the file back and deploys it again (when it was changed), else starts
    /// the stack again (when it was stopped), then removes the helpers and the new volumes. The host
    /// folders were only read. Never throws: what couldn't be put back is in the outcome.
    /// </summary>
    private async Task<StackJobStatus> PutBackAsync(StackJob job, EngineConnection connection, DockerClient client, StackContent original, List<Made> made,
        bool stopped, bool saved, string error, IReadOnlyList<string>? hints = null)
    {
        var name = job.StackName;
        var problems = new List<string>();
        foreach (var entry in made.Where(m => m.Helper is not null))
        {
            await browser.RemoveCopyHelperAsync(client, entry.Helper!);
            entry.Helper = null;
        }

        try
        {
            // Compose directly, not through the job: when it was cancelled, its token is too.
            var directory = store.Files.Directory(connection.Id, name);
            if (saved)
            {
                job.AppendLine($"Putting the compose file of {name} back, and deploying it as it was.");
                await store.SaveAsync(connection.Id, name, original, CancellationToken.None);
                var result = await compose.RunAsync(new ComposeRequest(name, ["up", "--detach", "--remove-orphans"], connection.Address, directory),
                    job.AppendLine, CancellationToken.None);
                if (!result.Succeeded)
                    problems.Add($"deploying {name} as it was failed");
            }
            else if (stopped)
            {
                job.AppendLine($"Starting {name} again.");
                var result = await compose.RunAsync(new ComposeRequest(name, ["start"], connection.Address, directory), job.AppendLine, CancellationToken.None);
                if (!result.Succeeded)
                    problems.Add($"starting {name} again failed");
            }
        }
        catch (Exception ex) when (ex is IOException or ComposeUnavailableException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning(ex, "Couldn't put {Stack} back on endpoint {Endpoint} after a failed bind conversion", name, connection.Id);
            problems.Add($"putting {name} back failed ({EngineErrors.Sentence(ex.Message)})");
        }

        // Only once the stack's containers mount the folders again: a volume in use can't be removed.
        if (problems.Count == 0)
        {
            foreach (var entry in made)
            {
                try
                {
                    await client.RemoveVolumeAsync(entry.Volume, cancellationToken: CancellationToken.None);
                }
                catch (Exception ex) when (MoveTransfers.IsEngineFailure(ex, CancellationToken.None))
                {
                    job.AppendLine($"Couldn't remove {entry.Volume}: {EngineErrors.Sentence(ex.Message)}");
                    problems.Add($"{entry.Volume} couldn't be removed");
                }
            }
        }
        else if (made.Count > 0)
        {
            problems.Add($"the new volumes ({string.Join(", ", made.Select(m => m.Volume))}) are kept");
        }

        var after = problems.Count == 0
            ? made.Count == 0 && !stopped ? "Nothing was changed." : "The stack mounts the folders as before, and the new volumes are removed."
            : $"Check the stack: {string.Join("; ", problems)}.";
        return new StackJobFailed($"{error} {after}", hints ?? []);
    }
}
