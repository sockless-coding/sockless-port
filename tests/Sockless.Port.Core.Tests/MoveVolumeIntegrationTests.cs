using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sockless.Port.Data;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Moves;
using Sockless.Port.Registries;
using Sockless.Port.Volumes;

namespace Sockless.Port.Core.Tests;

/// <summary>
/// A move's volume copy between two real engines. Skipped unless both <c>SOCKLESS_PORT_TEST_ENGINE</c>
/// (the source) and <c>SOCKLESS_PORT_TEST_TARGET_ENGINE</c> are set.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MoveVolumeIntegrationTests : IAsyncLifetime
{
    private const string Image = "busybox:1.37";
    private static readonly string? Source = Environment.GetEnvironmentVariable("SOCKLESS_PORT_TEST_ENGINE");
    private static readonly string? Target = Environment.GetEnvironmentVariable("SOCKLESS_PORT_TEST_TARGET_ENGINE");
    private readonly SqliteConnection _db = new("Data Source=:memory:");
    private readonly string _volume = $"sp-test-move-{Guid.NewGuid():n}"[..26];
    private ServiceProvider _services = null!;
    private EngineConnection _source = null!;
    private EngineConnection _target = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Source) || string.IsNullOrEmpty(Target),
            "Set SOCKLESS_PORT_TEST_ENGINE and SOCKLESS_PORT_TEST_TARGET_ENGINE to run the move integration tests.");
        var ct = TestContext.Current.CancellationToken;
        await _db.OpenAsync(ct);
        _services = new ServiceCollection().AddDbContext<PortDbContext>(o => o.UseSqlite(_db)).BuildServiceProvider();
        await using (var scope = _services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<PortDbContext>().Database.MigrateAsync(ct);
        _source = await ConnectAsync(1, "source", Source!);
        _target = await ConnectAsync(2, "target", Target!);
        foreach (var client in new[] { _source.Client!, _target.Client! })
        {
            if (!await client.ImageExistsAsync(Image, ct))
            {
                await foreach (var _ in client.PullImageAsync(Image, cancellationToken: ct)) { }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in new[] { _source, _target })
        {
            if (connection?.Client is not { } client)
                continue;
            try { await client.RemoveVolumeAsync(_volume, force: true); } catch (DockerApiException) { }
            client.Dispose();
        }
        if (_services is not null)
            await _services.DisposeAsync();
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task A_moved_volume_keeps_its_files_owners_and_modes()
    {
        var ct = TestContext.Current.CancellationToken;
        await _source.Client!.CreateVolumeAsync(new VolumeCreateRequest { Name = _volume }, ct);
        const string Describe = "cat /v/a/b.txt; stat -c %u:%g:%a /v/a/b.txt /v/a; readlink /v/link";
        await RunAsync(_source.Client, "mkdir -p /v/a && echo moved > /v/a/b.txt && chown -R 65534:65534 /v/a && chmod 640 /v/a/b.txt && chmod 750 /v/a" +
                                       " && ln -s a/b.txt /v/link");
        var original = await RunAsync(_source.Client, Describe);

        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        var protection = new EphemeralDataProtectionProvider();
        var registries = new RegistryCredentials(scopes, protection, TimeProvider.System, NullLogger<RegistryCredentials>.Instance);
        var browser = new VolumeBrowser(Options.Create(new PortOptions { HelperImage = Image }), registries, TimeProvider.System, NullLogger<VolumeBrowser>.Instance);
        await new MoveTransfers(browser, registries).CopyVolumeAsync(_ => { }, _source, _target, _volume, ct);

        Assert.Equal("moved\n65534:65534:640\n65534:65534:750\na/b.txt\n", original);
        Assert.Equal(original, await RunAsync(_target.Client!, Describe));
    }

    private static async Task<EngineConnection> ConnectAsync(int id, string name, string address)
    {
        var parsed = DockerAddress.Parse(address);
        var client = await DockerClient.ConnectAsync(parsed, cancellationToken: TestContext.Current.CancellationToken);
        var connection = new EngineConnection(id, name, parsed, EndpointKind.Local);
        connection.SetOnline(client, EngineDescriptor.Detect(client.ServerVersion, await client.GetInfoAsync(TestContext.Current.CancellationToken), client.ApiVersion),
            DateTimeOffset.UtcNow);
        return connection;
    }

    private async Task<string> RunAsync(DockerClient client, string script)
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await client.CreateContainerAsync(null, new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sleep", "120"),
            ["HostConfig"] = new JsonObject { ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "volume", ["Source"] = _volume, ["Target"] = "/v" }) },
        }, ct);
        try
        {
            await client.StartContainerAsync(created.Id, ct);
            var result = await client.RunExecAsync(created.Id, ["sh", "-c", script], cancellationToken: ct, user: "0");
            Assert.True(result.ExitCode == 0, $"{script} failed: {result.Stderr}");
            return result.Stdout;
        }
        finally
        {
            await client.RemoveContainerAsync(created.Id, force: true, cancellationToken: CancellationToken.None);
        }
    }
}
