using Microsoft.Extensions.Logging.Abstractions;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Engines;
using Sockless.Port.Stacks;

namespace Sockless.Port.Core.Tests;

/// <summary>
/// Converting standalone containers into a stack against a real engine. Skipped unless
/// <c>SOCKLESS_PORT_TEST_ENGINE</c> is set and Compose is installed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ContainerConversionIntegrationTests : IAsyncLifetime
{
    private const string Image = "busybox:1.37";
    private static readonly string? Address = Environment.GetEnvironmentVariable("SOCKLESS_PORT_TEST_ENGINE");
    private readonly string _stack = $"sp-conv-{Guid.NewGuid():n}"[..16];
    private readonly string _container = $"sp-conv-c-{Guid.NewGuid():n}"[..20];
    private readonly string _volume = $"sp-conv-v-{Guid.NewGuid():n}"[..20];
    private StackHarness _harness = null!;
    private DockerClient _client = null!;
    private EngineConnection _connection = null!;
    private ContainerConversions _conversions = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Address), "Set SOCKLESS_PORT_TEST_ENGINE to run engine integration tests.");
        _harness = await StackHarness.CreateAsync();
        await _harness.RequireComposeAsync();

        var address = DockerAddress.Parse(Address!);
        _client = await DockerClient.ConnectAsync(address, cancellationToken: Ct);
        _connection = new EngineConnection(1, "test", address, EndpointKind.Local);
        _connection.SetOnline(_client, EngineDescriptor.Detect(_client.ServerVersion, await _client.GetInfoAsync(Ct), _client.ApiVersion), DateTimeOffset.UtcNow);
        _conversions = new ContainerConversions(_harness.Store, _harness.Jobs, _harness.Compose, TimeProvider.System, NullLogger<ContainerConversions>.Instance);
        if (!await _client.ImageExistsAsync(Image, Ct))
        {
            await foreach (var _ in _client.PullImageAsync(Image, cancellationToken: Ct)) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is null)
        {
            if (_harness is not null)
                await _harness.DisposeAsync();
            return;
        }
        try
        {
            await _harness.Compose.RunAsync(new ComposeRequest(_stack, ["down", "--remove-orphans"], _connection.Address));
        }
        catch (Exception ex) when (ex is ComposeUnavailableException or IOException)
        {
        }
        foreach (var container in await _client.ListContainersAsync(all: true))
        {
            if (container.Names?.Any(n => n.TrimStart('/').StartsWith(_container, StringComparison.Ordinal)) == true)
            {
                try { await _client.RemoveContainerAsync(container.Id, force: true, removeVolumes: true); } catch (DockerApiException) { }
            }
        }
        try { await _client.RemoveVolumeAsync(_volume, force: true); } catch (DockerApiException) { }
        _client.Dispose();
        await _harness.DisposeAsync();
    }

    private static async Task<StackJobView> EndOfAsync(StackJob job)
    {
        await foreach (var _ in job.WatchAsync(TimeSpan.FromMilliseconds(50), Ct))
        {
        }
        return job.View();
    }

    /// <summary>A running container with a named volume holding a file, and an anonymous one.</summary>
    private async Task<string> StartStandaloneAsync()
    {
        var (body, errors) = ContainerSpecBuilder.Build(new ContainerSpec
        {
            Image = Image,
            Command = "sleep 600",
            Environment = "MARK=kept",
            Volumes = $"{_volume}:/data\n/scratch",
            RestartPolicy = "unless-stopped",
        });
        Assert.Empty(errors);
        var id = (await _client.CreateContainerAsync(_container, body!, Ct)).Id;
        await _client.StartContainerAsync(id, Ct);
        var write = await _client.RunExecAsync(id, ["sh", "-c", "echo volume > /data/mark && echo anonymous > /scratch/mark"], cancellationToken: Ct);
        Assert.Equal(0, write.ExitCode);
        return id;
    }

    private async Task<IReadOnlyList<Docker.Models.ContainerSummary>> ProjectAsync() =>
        await _client.ListContainersAsync(new Dictionary<string, string[]> { ["label"] = [$"{ContainerLabels.ComposeProject}={_stack}"] }, all: true, Ct);

    [Fact]
    public async Task A_standalone_container_becomes_a_stack_with_its_name_and_data()
    {
        var original = await StartStandaloneAsync();
        Assert.Contains(await ContainerConversions.CandidatesAsync(_connection, _client, Ct), c => c.Id == original);

        var plan = await _conversions.CheckAsync(_connection, _stack, [original], Ct);
        Assert.True(plan.CanConvert, string.Join('\n', plan.Findings.Select(f => f.Message)));
        Assert.Contains(plan.Findings, f => f.Message.Contains("anonymous volume at /scratch", StringComparison.Ordinal));
        var check = await _harness.Validator.CheckAsync(_stack, plan.Content!, "/x", cancellationToken: Ct);
        Assert.True(check.Valid, string.Join('\n', check.Errors.Select(e => e.Message)) + "\n" + plan.Content!.Compose);

        var (job, _) = await _conversions.StartAsync(_connection, _stack, [original], plan.Content!, keepOriginals: false, Ct);
        var outcome = await EndOfAsync(job);

        Assert.True(outcome.Status is StackJobSucceeded, string.Join('\n', outcome.Log));
        Assert.Equal(StackOperation.Convert, job.Operation);
        Assert.NotNull((await _harness.Store.GetAsync(1, _stack, Ct))!.DeployedAt);
        var gone = await Assert.ThrowsAsync<DockerApiException>(() => _client.InspectContainerAsync(original, Ct));
        Assert.True(gone.IsNotFound);

        var replacement = Assert.Single(await ProjectAsync());
        Assert.Equal(_container, replacement.DisplayName);
        var (inspect, _) = await _client.InspectContainerAsync(replacement.Id, Ct);
        Assert.True(inspect.State!.Running);
        Assert.Contains("MARK=kept", inspect.Config!.Env!);
        Assert.Equal("unless-stopped", inspect.HostConfig!.RestartPolicy!.Name);
        var read = await _client.RunExecAsync(replacement.Id, ["cat", "/data/mark", "/scratch/mark"], cancellationToken: Ct);
        Assert.Equal("volume\nanonymous\n", read.Stdout);
        Assert.False(_conversions.IsConverting(original));
    }

    [Fact]
    public async Task A_failed_deploy_puts_the_container_back_and_keeps_the_files()
    {
        var original = await StartStandaloneAsync();
        var plan = await _conversions.CheckAsync(_connection, _stack, [original], Ct);
        Assert.True(plan.CanConvert, string.Join('\n', plan.Findings.Select(f => f.Message)));
        // An image no registry has: Compose fails after the container was set aside.
        var broken = new StackContent(plan.Content!.Compose.Replace($"image: \"{Image}\"", "image: \"sockless-port-test/missing:never\"", StringComparison.Ordinal)
            .Replace("image: \"docker.io/library/busybox:1.37\"", "image: \"sockless-port-test/missing:never\"", StringComparison.Ordinal), "");
        Assert.Contains("missing:never", broken.Compose, StringComparison.Ordinal);

        var (job, _) = await _conversions.StartAsync(_connection, _stack, [original], broken, keepOriginals: false, Ct);
        var outcome = await EndOfAsync(job);

        var failed = Assert.IsType<StackJobFailed>(outcome.Status);
        Assert.Contains("The containers are as they were.", failed.Error, StringComparison.Ordinal);
        var (inspect, _) = await _client.InspectContainerAsync(original, Ct);
        Assert.Equal(_container, inspect.DisplayName);
        Assert.True(inspect.State!.Running, string.Join('\n', outcome.Log));
        Assert.Empty(await ProjectAsync());
        var stack = await _harness.Store.GetAsync(1, _stack, Ct);
        Assert.NotNull(stack);
        Assert.Null(stack.DeployedAt);
    }

    [Fact]
    public async Task A_container_started_with_rm_or_a_taken_name_is_refused()
    {
        var (body, _) = ContainerSpecBuilder.Build(new ContainerSpec { Image = Image, Command = "sleep 600" });
        (body!["HostConfig"] ??= new System.Text.Json.Nodes.JsonObject())["AutoRemove"] = true;
        var id = (await _client.CreateContainerAsync(_container, body, Ct)).Id;
        await _harness.Store.CreateAsync(1, _stack, new StackContent("services: {}\n", ""), adopted: false, StackKind.Compose, Ct);

        var plan = await _conversions.CheckAsync(_connection, _stack, [id], Ct);

        Assert.False(plan.CanConvert);
        Assert.Contains(plan.Findings, f => f.Message.Contains("--rm", StringComparison.Ordinal));
        Assert.Contains(plan.Findings, f => f.Message.Contains($"already a stack named {_stack}", StringComparison.Ordinal));
        await Assert.ThrowsAsync<StackJobRejectedException>(() => _conversions.StartAsync(_connection, _stack, [id], new StackContent("services: {}\n", ""), false, Ct));
    }
}
