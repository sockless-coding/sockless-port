using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sockless.Port.Audit;
using Sockless.Port.Backup;
using Sockless.Port.Data;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Engine;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Maintenance;
using Sockless.Port.Registries;
using Sockless.Port.Volumes;

namespace Sockless.Port.Core.Tests;

/// <summary>Volume snapshots, backups and restores against a real engine. Skipped unless <c>SOCKLESS_PORT_TEST_ENGINE</c> is set.</summary>
[Trait("Category", "Integration")]
public sealed class VolumeCopyIntegrationTests : IAsyncLifetime
{
    private const string Image = "busybox:1.37";
    private const string Passphrase = "correct horse battery staple";
    private static readonly string? Address = Environment.GetEnvironmentVariable("SOCKLESS_PORT_TEST_ENGINE");

    /// <summary>What the files look like: contents, then owner and mode of the file that has its own.</summary>
    private const string Describe = "cat /v/hello.txt /v/conf/deep/x.ini; stat -c %u:%g:%a /v/conf/app.yml; ls -A /v";

    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "sockless-port-tests", $"volume-copy-it-{Guid.NewGuid():n}");
    private readonly SqliteConnection _db = new("Data Source=:memory:");
    private readonly string _volume = $"sp-test-copy-{Guid.NewGuid():n}"[..26];
    private readonly List<string> _containers = [];
    private ServiceProvider _services = null!;
    private DockerClient _client = null!;
    private EngineConnection _connection = null!;
    private VolumeJobs _jobs = null!;
    private VolumeBackups _backups = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Address), "Set SOCKLESS_PORT_TEST_ENGINE to run engine integration tests.");
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_dataPath);
        await _db.OpenAsync(ct);
        _services = new ServiceCollection().AddDbContext<PortDbContext>(o => o.UseSqlite(_db)).BuildServiceProvider();
        await using (var scope = _services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
            await db.Database.MigrateAsync(ct);
            db.Endpoints.Add(new EngineEndpoint { Name = "test", Address = Address!, Kind = EndpointKind.Local });
            await db.SaveChangesAsync(ct);
        }

        var address = DockerAddress.Parse(Address!);
        _client = await DockerClient.ConnectAsync(address, cancellationToken: ct);
        _connection = new EngineConnection(1, "test", address, EndpointKind.Local);
        _connection.SetOnline(_client, EngineDescriptor.Detect(_client.ServerVersion, await _client.GetInfoAsync(ct), _client.ApiVersion), DateTimeOffset.UtcNow);

        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        var options = Options.Create(new PortOptions { DataPath = _dataPath, HelperImage = Image });
        var protection = new EphemeralDataProtectionProvider();
        var log = new MaintenanceLog(scopes, NullLogger<MaintenanceLog>.Instance);
        var audit = new AuditLog(scopes, TimeProvider.System, NullLogger<AuditLog>.Instance);
        var scheduled = new ScheduledBackups(new DataBackup(options, scopes, TimeProvider.System, NullLogger<DataBackup>.Instance), scopes, protection, options, log,
            audit, TimeProvider.System, NullLogger<ScheduledBackups>.Instance);
        Assert.Empty(await scheduled.SaveAsync(0, 7, "", encrypt: true, passphrase: Passphrase, ct));
        var browser = new VolumeBrowser(options, new RegistryCredentials(scopes, protection, TimeProvider.System, NullLogger<RegistryCredentials>.Instance),
            TimeProvider.System, NullLogger<VolumeBrowser>.Instance);
        _backups = new VolumeBackups(scheduled, browser, TimeProvider.System);
        _jobs = new VolumeJobs(new VolumeSnapshots(browser, TimeProvider.System), _backups, new VolumeSchedules(scopes, TimeProvider.System), log, audit,
            TimeProvider.System, NullLogger<VolumeJobs>.Instance);

        if (!await _client.ImageExistsAsync(Image, ct))
        {
            await foreach (var _ in _client.PullImageAsync(Image, cancellationToken: ct)) { }
        }
        await _client.CreateVolumeAsync(new VolumeCreateRequest { Name = _volume }, ct);
        await RunAsync(_volume, "mkdir -p /v/conf/deep && echo hello > /v/hello.txt && echo deep > /v/conf/deep/x.ini && echo .hidden > /v/.dot" +
                                " && printf 'a: 1\\n' > /v/conf/app.yml && chown 65534:65534 /v/conf/app.yml && chmod 640 /v/conf/app.yml && ln -s hello.txt /v/link");
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is null)
            return;
        foreach (var id in _containers)
        {
            try { await _client.RemoveContainerAsync(id, force: true); } catch (DockerApiException) { }
        }
        foreach (var volume in await _client.ListVolumesAsync())
        {
            if (volume.Name.StartsWith(_volume, StringComparison.Ordinal))
            {
                try { await _client.RemoveVolumeAsync(volume.Name, force: true); } catch (DockerApiException) { }
            }
        }
        _jobs.Dispose();
        _client.Dispose();
        await _services.DisposeAsync();
        await _db.DisposeAsync();
        try { Directory.Delete(_dataPath, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task A_snapshot_restores_the_files_as_they_were_and_keeps_what_it_replaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = await RunAsync(_volume, Describe);
        Assert.Equal("hello\ndeep\n65534:65534:640\n.dot\nconf\nhello.txt\nlink\n", original);

        var taken = await Guard(() => _jobs.SnapshotAsync(_ => { }, _connection, _volume, true, SnapshotReason.Manual, null, ct));
        Assert.True(taken.Succeeded, taken.Error);
        var snapshot = Assert.Single(VolumeSnapshots.Of(await _client.ListVolumesAsync(ct), _volume));
        Assert.Equal(original, await RunAsync(snapshot.Name, Describe));

        // Change the volume, then put the snapshot back.
        await RunAsync(_volume, "rm /v/hello.txt && echo junk > /v/junk.txt && chmod 600 /v/conf/app.yml");
        var restored = await Guard(() => _jobs.RestoreAsync(_ => { }, _connection, _volume, new RestoreFromSnapshot(snapshot.Name), new ReplaceContents(SnapshotFirst: true),
            true, ct));
        Assert.True(restored.Succeeded, restored.Error);
        Assert.Equal(original, await RunAsync(_volume, Describe));

        // What was replaced is in a snapshot of its own.
        var before = VolumeSnapshots.Of(await _client.ListVolumesAsync(ct), _volume).Single(s => s.Reason == SnapshotReason.BeforeRestore);
        Assert.Equal("junk\n", await RunAsync(before.Name, "cat /v/junk.txt"));

        // A prune of every unused volume keeps snapshots (limited to this test's snapshots, as tests run in parallel).
        var pruned = await _client.PruneVolumesAsync(includeNamed: true, label: $"{VolumeSnapshots.OfLabel}={_volume}", ct, withoutLabel: VolumeSnapshots.OfLabel);
        Assert.Empty(pruned.VolumesDeleted ?? []);
        Assert.Equal(2, VolumeSnapshots.Of(await _client.ListVolumesAsync(ct), _volume).Count);
    }

    [Fact]
    public async Task A_backup_stops_the_containers_using_it_and_restores_into_a_new_volume()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = await RunAsync(_volume, Describe);
        var user = await _client.CreateContainerAsync($"{_volume}-user", new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sleep", "600"),
            ["HostConfig"] = new JsonObject { ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "volume", ["Source"] = _volume, ["Target"] = "/v" }) },
        }, ct);
        _containers.Add(user.Id);
        await _client.StartContainerAsync(user.Id, ct);
        var startedBefore = (await _client.InspectContainerAsync(user.Id, ct)).Container.State!.StartedAt;

        List<string> lines = [];
        var backup = await Guard(() => _jobs.BackupAsync(lines.Add, _connection, _volume, stopContainers: true, keep: null, ct));
        Assert.True(backup.Succeeded, backup.Error);
        Assert.Contains("stopped while copying, and started again", backup.Summary);
        var state = (await _client.InspectContainerAsync(user.Id, ct)).Container.State!;
        Assert.True(state.Running);
        Assert.NotEqual(startedBefore, state.StartedAt);

        var file = Assert.Single(await _backups.ListAsync(1, _volume, ct));
        Assert.True(file.Encrypted);
        var copy = $"{_volume}-restored";
        var restored = await Guard(() => _jobs.RestoreAsync(_ => { }, _connection, _volume, new RestoreFromBackup(file.Name), new IntoNewVolume(_connection, copy),
            true, ct));
        Assert.True(restored.Succeeded, restored.Error);
        Assert.Equal(original, await RunAsync(copy, Describe));
        Assert.Equal("hello.txt\n", await RunAsync(copy, "readlink /v/link"));
    }

    [Fact]
    public async Task A_containers_volumes_restore_together_from_a_set()
    {
        var ct = TestContext.Current.CancellationToken;
        var second = $"{_volume}-two";
        await _client.CreateVolumeAsync(new VolumeCreateRequest { Name = second }, ct);
        await RunAsync(second, "echo two > /v/two.txt && chown 65534:65534 /v/two.txt");
        var name = $"{_volume}-app";
        var app = await _client.CreateContainerAsync(name, new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sleep", "600"),
            ["HostConfig"] = new JsonObject
            {
                ["Mounts"] = new JsonArray(
                    new JsonObject { ["Type"] = "volume", ["Source"] = _volume, ["Target"] = "/a" },
                    new JsonObject { ["Type"] = "volume", ["Source"] = second, ["Target"] = "/b" }),
            },
        }, ct);
        _containers.Add(app.Id);
        await _client.StartContainerAsync(app.Id, ct);
        var group = new VolumeGroup(VolumeGroupKind.Container, name);
        var volumes = VolumeSets.OfContainer((await _client.InspectContainerAsync(app.Id, ct)).Container);
        Assert.Equal([_volume, second], volumes.Order(StringComparer.Ordinal));

        foreach (var snapshot in new[] { true, false })
        {
            var taken = await Guard(() => _jobs.GroupCopyAsync(_ => { }, _connection, group, volumes, snapshot, stopContainers: true, ct));
            Assert.True(taken.Succeeded, taken.Error);
            Assert.True((await _client.InspectContainerAsync(app.Id, ct)).Container.State!.Running);
        }
        var sets = await new VolumeSets(_backups).ListAsync(_client, 1, group, ct);
        Assert.Equal([VolumeSetKind.Snapshots, VolumeSetKind.Backups], sets.Select(s => s.Kind).Order());
        Assert.All(sets, s => Assert.Equal(2, s.Items.Count));

        // Change the first, remove the second (and the container), and put the backups back.
        await RunAsync(_volume, "rm /v/hello.txt");
        await _client.RemoveContainerAsync(app.Id, force: true, cancellationToken: ct);
        await _client.RemoveVolumeAsync(second, cancellationToken: ct);
        var backups = sets.Single(s => s.Kind == VolumeSetKind.Backups);
        var restored = await Guard(() => _jobs.GroupRestoreAsync(_ => { }, _connection, group, backups, snapshotFirst: true, stopContainers: true, ct));
        Assert.True(restored.Succeeded, restored.Error);
        Assert.Equal("hello\n", await RunAsync(_volume, "cat /v/hello.txt"));
        Assert.Equal("two\n65534\n", await RunAsync(second, "cat /v/two.txt; stat -c %u /v/two.txt"));
        // What the first held before is a set of its own.
        Assert.Contains(await new VolumeSets(_backups).ListAsync(_client, 1, group, ct), s => s.BeforeRestore);
    }

    private Task<VolumeJobResult> Guard(Func<Task<VolumeJobResult>> run) => VolumeJobs.GuardAsync(run, _connection, TestContext.Current.CancellationToken);

    /// <summary>Runs <paramref name="script"/> in a container with <paramref name="volume"/> at <c>/v</c> and returns what it printed.</summary>
    private async Task<string> RunAsync(string volume, string script)
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _client.CreateContainerAsync(null, new JsonObject
        {
            ["Image"] = Image,
            ["Cmd"] = new JsonArray("sleep", "120"),
            ["HostConfig"] = new JsonObject { ["Mounts"] = new JsonArray(new JsonObject { ["Type"] = "volume", ["Source"] = volume, ["Target"] = "/v" }) },
        }, ct);
        try
        {
            await _client.StartContainerAsync(created.Id, ct);
            var result = await _client.RunExecAsync(created.Id, ["sh", "-c", script], cancellationToken: ct, user: "0");
            Assert.True(result.ExitCode == 0, $"{script} failed: {result.Stderr}");
            return result.Stdout;
        }
        finally
        {
            await _client.RemoveContainerAsync(created.Id, force: true, cancellationToken: CancellationToken.None);
        }
    }
}
