using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Engines;
using Sockless.Port.Stacks;
using Sockless.Port.Volumes;

namespace Sockless.Port.Core.Tests;

/// <summary>
/// Turning a stack's bind mounts into volumes against a real engine. Skipped unless
/// <c>SOCKLESS_PORT_TEST_ENGINE</c> is set and Compose is installed. The host folders are made
/// under <c>/tmp</c> of the engine's host (Compose creates them), and left there.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BindConversionIntegrationTests : IAsyncLifetime
{
    private const string Image = "busybox:1.37";
    private static readonly string? Address = Environment.GetEnvironmentVariable("SOCKLESS_PORT_TEST_ENGINE");
    private readonly string _stack = $"sp-bind-{Guid.NewGuid():n}"[..16];
    private StackHarness _harness = null!;
    private DockerClient _client = null!;
    private EngineConnection _connection = null!;
    private BindConversions _conversions = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Folder => $"/tmp/{_stack}";

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Address), "Set SOCKLESS_PORT_TEST_ENGINE to run engine integration tests.");
        _harness = await StackHarness.CreateAsync();
        await _harness.RequireComposeAsync();

        var address = DockerAddress.Parse(Address!);
        _client = await DockerClient.ConnectAsync(address, cancellationToken: Ct);
        _connection = new EngineConnection(1, "test", address, EndpointKind.Local);
        _connection.SetOnline(_client, EngineDescriptor.Detect(_client.ServerVersion, await _client.GetInfoAsync(Ct), _client.ApiVersion), DateTimeOffset.UtcNow);
        var browser = new VolumeBrowser(Options.Create(new PortOptions { DataPath = _harness.DataPath, HelperImage = Image }), _harness.Registries,
            TimeProvider.System, NullLogger<VolumeBrowser>.Instance);
        _conversions = new BindConversions(_harness.Store, _harness.Jobs, _harness.Compose, _harness.Validator, browser, NullLogger<BindConversions>.Instance);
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
            await _harness.Compose.RunAsync(new ComposeRequest(_stack, ["down", "--remove-orphans", "--volumes"], _connection.Address));
        }
        catch (Exception ex) when (ex is ComposeUnavailableException or IOException)
        {
        }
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

    /// <summary>The stack deployed with two services sharing a host folder, one read-only, and a file in it owned by 1234.</summary>
    private async Task<string> DeployAsync()
    {
        var compose = $"""
            # Kept: a comment
            services:
              app:
                image: {Image}
                command: ["sleep", "600"]
                volumes:
                  - {Folder}/data:/data
              reader:
                image: {Image}
                command: ["sleep", "600"]
                volumes:
                  - {Folder}/data:/source:ro
            """;
        await _harness.Store.CreateAsync(1, _stack, new StackContent(compose + "\n", ""), adopted: false, StackKind.Compose, Ct);
        var deploy = await EndOfAsync(await _harness.Jobs.StartAsync(_connection, _stack, StackOperation.Deploy));
        Assert.True(deploy.Status is StackJobSucceeded, string.Join('\n', deploy.Log));

        var app = await ContainerAsync("app");
        var write = await _client.RunExecAsync(app, ["sh", "-c", "mkdir -p /data/sub && echo kept > /data/sub/mark && chown -R 1234:1234 /data/sub"],
            cancellationToken: Ct, user: "0");
        Assert.Equal(0, write.ExitCode);
        return app;
    }

    private async Task<string> ContainerAsync(string service) =>
        (await _client.ListContainersAsync(new Dictionary<string, string[]>
        {
            ["label"] = [$"{ContainerLabels.ComposeProject}={_stack}", $"{ContainerLabels.ComposeService}={service}"],
        }, all: true, Ct)).Single().Id;

    [Fact]
    public async Task A_host_folder_becomes_a_volume_of_the_stack_with_its_files_and_owners()
    {
        await DeployAsync();

        var plan = await _conversions.CheckAsync(_connection, _stack, Ct);
        Assert.True(plan.CanConvert, string.Join('\n', plan.Findings.Select(f => f.Message)));
        var folder = Assert.Single(plan.Folders);
        Assert.Equal($"{Folder}/data", folder.HostPath);
        Assert.Equal("data", folder.Volume);
        Assert.Equal(2, folder.Uses.Count);

        var (job, _) = await _conversions.StartAsync(_connection, _stack, [new BindChoice(folder.HostPath, "data")], Ct);
        var outcome = await EndOfAsync(job);

        Assert.True(outcome.Status is StackJobSucceeded, string.Join('\n', outcome.Log));
        var saved = (await _harness.Store.Files.ReadAsync(1, _stack, Ct))!.Compose;
        Assert.StartsWith("# Kept: a comment\n", saved, StringComparison.Ordinal);
        Assert.Contains("      - data:/data\n", saved, StringComparison.Ordinal);
        Assert.Contains("      - data:/source:ro\n", saved, StringComparison.Ordinal);
        Assert.Equal(saved, (await _harness.Store.Files.ReadDeployedAsync(1, _stack, Ct))!.Compose);

        var (volume, _) = await _client.InspectVolumeAsync($"{_stack}_data", Ct);
        Assert.Equal(_stack, volume.Labels![ContainerLabels.ComposeProject]);
        var (app, _) = await _client.InspectContainerAsync(await ContainerAsync("app"), Ct);
        Assert.True(app.State!.Running);
        Assert.Contains(app.Mounts!, m => m.Type == "volume" && m.Name == $"{_stack}_data" && m.Destination == "/data");
        var read = await _client.RunExecAsync(app.Id, ["sh", "-c", "cat /data/sub/mark && stat -c %u:%g /data/sub/mark"], cancellationToken: Ct);
        Assert.Equal("kept\n1234:1234\n", read.Stdout);
        var reader = await ContainerAsync("reader");
        Assert.Equal("kept\n", (await _client.RunExecAsync(reader, ["cat", "/source/sub/mark"], cancellationToken: Ct)).Stdout);
    }

    [Fact]
    public async Task A_taken_name_or_a_system_folder_is_refused_before_anything_changes()
    {
        await DeployAsync();
        await _client.CreateVolumeAsync(new Docker.Models.VolumeCreateRequest { Name = $"{_stack}_taken" }, Ct);
        try
        {
            var taken = await Assert.ThrowsAsync<StackJobRejectedException>(() =>
                _conversions.StartAsync(_connection, _stack, [new BindChoice($"{Folder}/data", "taken")], Ct));
            Assert.Contains("exists already", taken.Message, StringComparison.Ordinal);
            await Assert.ThrowsAsync<StackJobRejectedException>(() => _conversions.StartAsync(_connection, _stack, [new BindChoice("/etc", "etc")], Ct));
            Assert.Contains("      - " + Folder + "/data:/data\n", (await _harness.Store.Files.ReadAsync(1, _stack, Ct))!.Compose, StringComparison.Ordinal);
        }
        finally
        {
            await _client.RemoveVolumeAsync($"{_stack}_taken", force: true, cancellationToken: Ct);
        }
    }
}
