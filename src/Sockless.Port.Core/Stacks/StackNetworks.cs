using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;

namespace Sockless.Port.Stacks;

/// <summary>The stack a container belongs to, and whether its compose file can follow the container's networks.</summary>
/// <param name="Problem">Why Sockless Port can't change the file; null when it can.</param>
public sealed record StackNetworkLink(string Stack, string Service, string? Problem)
{
    public bool CanUpdate => Problem is null;
}

/// <summary>A network change was made on the engine.</summary>
/// <param name="Note">What happened to the stack's compose file, when that was asked for.</param>
/// <param name="FileProblem">The container changed, but its stack's file couldn't be saved.</param>
public sealed record NetworkChange(string? Note, string? FileProblem = null);

/// <summary>
/// Connects containers to networks and disconnects them, and on request makes the same change to the
/// compose file of the container's stack. The new file is made and checked before the engine is asked:
/// a file that can't follow refuses the whole change. The file is saved, not deployed: the container has
/// the change already, and a deploy recreates it.
/// </summary>
public sealed class StackNetworks(StackStore store, StackJobs jobs, StackValidator validator)
{
    /// <summary>The Compose stack behind a container's labels; null when it's in none.</summary>
    public async Task<StackNetworkLink?> LinkAsync(int endpointId, IReadOnlyDictionary<string, string>? labels, CancellationToken cancellationToken = default)
    {
        if (labels?.GetValueOrDefault(ContainerLabels.ComposeProject) is not { Length: > 0 } stack
            || labels.GetValueOrDefault(ContainerLabels.ComposeService) is not { Length: > 0 } service)
            return null;
        return new StackNetworkLink(stack, service, await ProblemAsync(endpointId, stack, cancellationToken));
    }

    /// <summary>Why the stack's compose file can't be changed here; null when it can.</summary>
    internal async Task<string?> ProblemAsync(int endpointId, string stack, CancellationToken cancellationToken)
    {
        if (StackNames.Problem(stack) is not null
            || await store.GetAsync(endpointId, stack, cancellationToken) is not { Kind: StackKind.Compose } definition
            || !store.Files.Exists(endpointId, stack))
            return $"Sockless Port doesn't manage the stack {stack}: adopt it to change its file here.";
        if (await store.GetRepositoryAsync(definition.Id, cancellationToken) is not null)
            return $"{stack} comes from a git repository: change its networks there.";
        return null;
    }

    /// <param name="labels">The container's labels.</param>
    /// <param name="updateStack">Also change the compose file of the container's stack. A stack whose file isn't Sockless Port's to change is named in the note.</param>
    /// <exception cref="ComposeEditException">The stack's file can't follow. Nothing was changed.</exception>
    public Task<NetworkChange> ConnectAsync(EngineConnection connection, DockerClient client, string containerId, IReadOnlyDictionary<string, string>? labels,
        NetworkSummary network, NetworkConnectOptions options, bool updateStack, CancellationToken cancellationToken = default) =>
        ChangeAsync(connection, labels, updateStack,
            (compose, link) => ComposeNetworks.Connect(compose, link.Stack, link.Service, network, options),
            link =>
            {
                // Compose gives every container its service's name on each network, so this is what a deploy of the changed file makes.
                var live = link is null || network.IsPredefined
                    ? options
                    : options with { Aliases = [.. (options.Aliases ?? []).Append(link.Service).Distinct(StringComparer.Ordinal)] };
                return client.ConnectNetworkAsync(network.Id, containerId, live, cancellationToken);
            }, cancellationToken);

    /// <inheritdoc cref="ConnectAsync"/>
    public Task<NetworkChange> DisconnectAsync(EngineConnection connection, DockerClient client, string containerId, IReadOnlyDictionary<string, string>? labels,
        NetworkSummary network, bool force, bool updateStack, CancellationToken cancellationToken = default) =>
        ChangeAsync(connection, labels, updateStack,
            (compose, link) => ComposeNetworks.Disconnect(compose, link.Stack, link.Service, network),
            _ => client.DisconnectNetworkAsync(network.Id, containerId, force, cancellationToken), cancellationToken);

    private async Task<NetworkChange> ChangeAsync(EngineConnection connection, IReadOnlyDictionary<string, string>? labels, bool updateStack,
        Func<string, StackNetworkLink, string> edit, Func<StackNetworkLink?, Task> apply, CancellationToken cancellationToken)
    {
        var link = updateStack ? await LinkAsync(connection.Id, labels, cancellationToken) : null;
        if (link is null)
        {
            await apply(null);
            return new NetworkChange(null);
        }
        if (link.Problem is { } problem)
        {
            await apply(link);
            return new NetworkChange($"The stack's file wasn't changed. {problem}");
        }

        var (stack, service, _) = link;
        return await ChangeFileAsync(connection, stack, compose => edit(compose, link),
            async () =>
            {
                await apply(link);
                return true;
            },
            $"Changed {service} in the compose file of {stack} too. Deploy {stack} to apply the file to every container of {service}.", cancellationToken);
    }

    /// <summary>
    /// Changes the stack's file together with the engine: the new file is made and checked, then
    /// <paramref name="apply"/> asks the engine, and the file is saved if that says it succeeded.
    /// </summary>
    /// <param name="done">The note when the file was saved.</param>
    /// <exception cref="ComposeEditException">The file can't follow. Nothing was changed.</exception>
    internal async Task<NetworkChange> ChangeFileAsync(EngineConnection connection, string stack, Func<string, string> edit, Func<Task<bool>> apply, string done,
        CancellationToken cancellationToken)
    {
        if (await ProblemAsync(connection.Id, stack, cancellationToken) is { } problem)
            throw new ComposeEditException(problem);
        if (jobs.IsBusy(connection.Id, stack))
            throw new ComposeEditException($"Something is running on {stack}. Wait for it to finish.");
        var original = await store.Files.ReadAsync(connection.Id, stack, cancellationToken)
                       ?? throw new ComposeEditException($"The files of {stack} are missing.");
        var compose = edit(original.Compose);
        if (compose == original.Compose)
        {
            await apply();
            return new NetworkChange($"The compose file of {stack} said so already.");
        }
        var content = original with { Compose = compose };
        await CheckAsync(connection, stack, content, cancellationToken);

        if (!await apply())
            return new NetworkChange(null);

        // The engine has the change from here on, so a closed browser doesn't stop the file from following.
        try
        {
            if (jobs.IsBusy(connection.Id, stack) || await store.Files.ReadAsync(connection.Id, stack, CancellationToken.None) != original)
                return new NetworkChange(null, $"The compose file of {stack} wasn't changed: something else changed or deployed the stack meanwhile. Add the change to it by hand.");
            if (!await store.SaveAsync(connection.Id, stack, content, CancellationToken.None))
                return new NetworkChange(null, $"The compose file of {stack} wasn't changed: the stack was removed meanwhile.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new NetworkChange(null, $"The compose file of {stack} couldn't be saved: {EngineErrors.Sentence(ex.Message)}");
        }
        return new NetworkChange(done);
    }

    private async Task CheckAsync(EngineConnection connection, string stack, StackContent content, CancellationToken cancellationToken)
    {
        try
        {
            var check = await validator.CheckAsync(stack, content, store.Files.Directory(connection.Id, stack), StackKind.Compose,
                connection.Engine?.Has(EngineCapabilities.Rootless) == true, cancellationToken);
            if (check.Errors.FirstOrDefault() is { } error)
                throw new ComposeEditException($"Compose rejected the changed file of {stack}: {error.Message}");
        }
        catch (ComposeUnavailableException)
        {
            // The edit was read back and compared already; Compose checks the file again when it's deployed.
        }
    }
}
