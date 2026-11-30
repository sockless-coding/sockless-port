using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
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
using static Sockless.Port.Core.Tests.ResourceMonitorTests;

namespace Sockless.Port.Core.Tests;

/// <summary>Volume snapshots, backups, restores and their schedules, against an engine kept in memory.</summary>
public sealed class VolumeCopyTests : IAsyncLifetime
{
    private const string Passphrase = "correct horse battery staple";

    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "sockless-port-tests", $"volume-copies-{Guid.NewGuid():n}");
    private readonly SqliteConnection _db = new("Data Source=:memory:");
    private readonly ShiftedTime _time = new();
    private readonly EphemeralDataProtectionProvider _protection = new();
    private ServiceProvider _services = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dataPath);
        await _db.OpenAsync();
        _services = new ServiceCollection().AddDbContext<PortDbContext>(o => o.UseSqlite(_db)).BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        await db.Database.MigrateAsync();
        db.Endpoints.Add(new EngineEndpoint { Name = "local", Address = "unix:///fake.sock", Kind = EndpointKind.Local });
        db.Endpoints.Add(new EngineEndpoint { Name = "nas", Address = "unix:///other.sock", Kind = EndpointKind.Local });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _db.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataPath, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    // ---------------------------------------------------------------- snapshots

    [Fact]
    public void Snapshots_are_named_and_labelled_and_only_scheduled_ones_are_rotated()
    {
        var at = new DateTimeOffset(2026, 11, 30, 12, 0, 5, TimeSpan.Zero);
        Assert.Equal("data-snapshot-20261130-120005", VolumeSnapshots.NameFor("data", at));

        VolumeSummary Snapshot(string name, string of, int minutes, SnapshotReason reason) => new()
        {
            Name = name,
            Labels = new Dictionary<string, string>
            {
                [VolumeSnapshots.OfLabel] = of,
                [VolumeSnapshots.AtLabel] = at.AddMinutes(minutes).UtcDateTime.ToString("O"),
                [VolumeSnapshots.ReasonLabel] = VolumeSnapshots.ReasonText(reason),
            },
        };
        VolumeSummary[] volumes =
        [
            new() { Name = "data" },
            Snapshot("s1", "data", 1, SnapshotReason.Schedule),
            Snapshot("s2", "data", 2, SnapshotReason.Manual),
            Snapshot("s3", "data", 3, SnapshotReason.Schedule),
            Snapshot("s4", "data", 4, SnapshotReason.BeforeRestore),
            Snapshot("s5", "data", 5, SnapshotReason.Schedule),
            Snapshot("other", "logs", 6, SnapshotReason.Schedule),
        ];

        var snapshots = VolumeSnapshots.Of(volumes, "data");
        Assert.Equal(["s5", "s4", "s3", "s2", "s1"], snapshots.Select(s => s.Name));
        Assert.Equal(new VolumeSnapshot("s4", "data", at.AddMinutes(4), SnapshotReason.BeforeRestore), snapshots[1]);
        Assert.Null(VolumeSnapshots.Read(volumes[0]));
        // Keeping 2 removes only the oldest scheduled one: manual and before-restore snapshots stay.
        Assert.Equal(["s1"], VolumeSnapshots.BeyondKeep(snapshots, 2).Select(s => s.Name));
        Assert.Equal(["find", "/to", "-mindepth", "1", "-maxdepth", "1", "-exec", "rm", "-rf", "--", "{}", "+"], VolumeSnapshots.EmptyCommand("/to"));
    }

    [Fact]
    public async Task A_snapshot_is_copied_on_the_host_by_a_helper_that_mounts_both_volumes()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = await FakeDockerAsync(1, "local");
        var jobs = Jobs();

        var result = await jobs.SnapshotAsync(_ => { }, engine.Connection, "data", stopContainers: true, SnapshotReason.Manual, keep: null, ct);

        Assert.True(result.Succeeded, result.Error);
        var created = Assert.Single(engine.Created, c => c.Volume.StartsWith("data-snapshot-", StringComparison.Ordinal));
        Assert.Equal("local", created.Driver);
        Assert.Equal("data", created.Labels![VolumeSnapshots.OfLabel]);
        Assert.Equal("manual", created.Labels[VolumeSnapshots.ReasonLabel]);
        var helper = Assert.Single(engine.Helpers);
        Assert.Equal("none", helper["HostConfig"]!["NetworkMode"]!.GetValue<string>());
        Assert.Equal("volume-copy", helper["Labels"]![Containers.ContainerLabels.Helper]!.GetValue<string>());
        var mounts = helper["HostConfig"]!["Mounts"]!.AsArray().Select(m => (m!["Source"]!.GetValue<string>(), m["Target"]!.GetValue<string>(), m["ReadOnly"]!.GetValue<bool>()));
        Assert.Equal([("data", "/from", true), (created.Volume, "/to", false)], mounts);
        Assert.Equal(["cp -a /from/. /to/"], engine.Execs);
        // The helper is removed when the copy ends.
        Assert.Contains($"DELETE /v1.51/containers/{engine.LastHelperId} force=true", engine.Requests);
        Assert.Contains("Took the snapshot data-snapshot-", result.Summary);
    }

    [Fact]
    public async Task Running_users_are_stopped_and_started_again_and_a_failing_copy_leaves_no_snapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = await FakeDockerAsync(1, "local", execExitCode: 1);
        engine.Users = """[{"Id":"web1","Names":["/web"],"State":"running","Mounts":[{"Type":"volume","Name":"data","Destination":"/srv"}]},""" +
                       """{"Id":"old1","Names":["/old"],"State":"exited","Mounts":[{"Type":"volume","Name":"data","Destination":"/srv"}]},""" +
                       """{"Id":"task1","Names":["/svc.1"],"State":"running","Labels":{"com.docker.swarm.task.id":"t"},"Mounts":[{"Type":"volume","Name":"data","Destination":"/srv"}]}]""";
        List<string> lines = [];

        var result = await VolumeJobs.GuardAsync(() => Jobs().SnapshotAsync(lines.Add, engine.Connection, "data", stopContainers: true, SnapshotReason.Manual, keep: null, ct),
            engine.Connection, ct);

        Assert.False(result.Succeeded);
        Assert.Contains("exit code 1", result.Error);
        Assert.Contains(engine.Requests, r => r.StartsWith("POST /v1.51/containers/web1/stop", StringComparison.Ordinal));
        Assert.Contains(engine.Requests, r => r.StartsWith("POST /v1.51/containers/web1/start", StringComparison.Ordinal));
        // Stopped ones stay stopped; swarm would replace a stopped task.
        Assert.DoesNotContain(engine.Requests, r => r.Contains("old1", StringComparison.Ordinal) || r.Contains("task1", StringComparison.Ordinal));
        var snapshot = engine.Created.Single().Volume;
        Assert.Contains($"DELETE /v1.51/volumes/{snapshot} force=true", engine.Requests);
        Assert.Contains("Starting web again…", lines);
    }

    // ---------------------------------------------------------------- backups

    [Fact]
    public async Task Backups_are_written_encrypted_and_only_scheduled_ones_are_rotated()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Empty(await Backups().SaveAsync(0, 7, "", encrypt: true, passphrase: Passphrase, ct));
        var engine = await FakeDockerAsync(1, "local");
        var jobs = Jobs();

        var manual = await jobs.BackupAsync(_ => { }, engine.Connection, "data", stopContainers: false, keep: null, ct);
        Assert.True(manual.Succeeded, manual.Error);
        for (var i = 0; i < 3; i++)
        {
            _time.Shift(TimeSpan.FromMinutes(1));
            var scheduled = await jobs.BackupAsync(_ => { }, engine.Connection, "data", stopContainers: false, keep: 2, ct);
            Assert.True(scheduled.Succeeded, scheduled.Error);
        }

        var files = await VolumeBackups().ListAsync(1, "data", ct);
        Assert.Equal([false, true, true], files.Select(f => f.Scheduled).OrderBy(s => s));
        Assert.All(files, f => Assert.True(f.Encrypted));
        Assert.All(files, f => Assert.EndsWith(".tar.gz.enc", f.Name, StringComparison.Ordinal));
        Assert.Equal(Path.Combine(_dataPath, "backups", "volumes", "1", "data"), await VolumeBackups().FolderAsync(1, "data", ct));

        // It reads back as the volume's archive.
        await using var file = (await VolumeBackups().OpenAsync(1, "data", files[0].Name, ct))!;
        await using var plain = await BackupCipher.OpenReadAsync(file, Passphrase, ct);
        await using var gzip = new GZipStream(plain, CompressionMode.Decompress);
        var read = new MemoryStream();
        await gzip.CopyToAsync(read, ct);
        Assert.Equal(VolumeArchive(), read.ToArray());

        // The reader is read-only, with no network, and removed after.
        Assert.All(engine.Helpers, h =>
        {
            Assert.Equal("none", h["HostConfig"]!["NetworkMode"]!.GetValue<string>());
            Assert.True(h["HostConfig"]!["Mounts"]![0]!["ReadOnly"]!.GetValue<bool>());
        });
        Assert.Equal(4, engine.Requests.Count(r => r.StartsWith("DELETE /v1.51/containers/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_backup_restores_into_a_new_volume_on_another_endpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = await FakeDockerAsync(1, "local");
        var target = await FakeDockerAsync(2, "nas");
        var jobs = Jobs();
        Assert.True((await jobs.BackupAsync(_ => { }, source.Connection, "data", false, null, ct)).Succeeded);
        var file = (await VolumeBackups().ListAsync(1, "data", ct)).Single().Name;

        var result = await jobs.RestoreAsync(_ => { }, source.Connection, "data", new RestoreFromBackup(file), new IntoNewVolume(target.Connection, "data-copy"),
            stopContainers: true, ct);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Restored the backup " + file + " into the new volume data-copy on nas.", result.Summary);
        Assert.Equal("data-copy", target.Created.Single().Volume);
        var helper = target.Helpers.Single();
        Assert.Equal("data-copy", helper["HostConfig"]!["Mounts"]![0]!["Source"]!.GetValue<string>());
        Assert.False(helper["HostConfig"]!["Mounts"]![0]!["ReadOnly"]!.GetValue<bool>());
        Assert.Equal(VolumeArchive(), target.Uploaded);
        // A new volume isn't emptied: nothing's in it.
        Assert.Empty(target.Execs);
    }

    [Fact]
    public async Task Replacing_from_a_backup_takes_a_snapshot_first_and_empties_the_volume()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = await FakeDockerAsync(1, "local");
        var jobs = Jobs();
        Assert.True((await jobs.BackupAsync(_ => { }, engine.Connection, "data", false, null, ct)).Succeeded);
        var file = (await VolumeBackups().ListAsync(1, "data", ct)).Single().Name;

        var result = await jobs.RestoreAsync(_ => { }, engine.Connection, "data", new RestoreFromBackup(file), new ReplaceContents(SnapshotFirst: true), true, ct);

        Assert.True(result.Succeeded, result.Error);
        var before = engine.Created.Single();
        Assert.Equal("before-restore", before.Labels![VolumeSnapshots.ReasonLabel]);
        Assert.Contains($"Its contents before are in the snapshot {before.Volume}.", result.Summary);
        Assert.Equal(["tar -C / -cf - volume", "cp -a /from/. /to/", "find /volume -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +"], engine.Execs);
        Assert.Equal(VolumeArchive(), engine.Uploaded);
    }

    [Fact]
    public async Task Damaged_or_foreign_backups_are_refused_before_anything_changes()
    {
        var ct = TestContext.Current.CancellationToken;

        async Task<string?> VerifyAsync(byte[] file, string? passphrase = null)
        {
            try
            {
                await Sockless.Port.Volumes.VolumeBackups.VerifyAsync(new MemoryStream(file), passphrase, ct);
                return null;
            }
            catch (BackupRejectedException ex)
            {
                return ex.Message;
            }
        }

        Assert.Null(await VerifyAsync(Gzip(VolumeArchive())));
        Assert.Contains("outside the volume", await VerifyAsync(Gzip(Tar(("etc/passwd", TarEntryType.RegularFile, null)))));
        Assert.Contains("outside the volume", await VerifyAsync(Gzip(Tar(("volume/../etc/passwd", TarEntryType.RegularFile, null)))));
        Assert.Contains("outside the volume", await VerifyAsync(Gzip(Tar(("volume/x", TarEntryType.HardLink, "etc/shadow")))));
        Assert.Contains("empty", await VerifyAsync(Gzip(new byte[1024])));
        var whole = Gzip(VolumeArchive());
        var cut = whole[..(whole.Length / 2)];
        Assert.Contains("damaged or cut short", await VerifyAsync(cut));
        var encrypted = new MemoryStream();
        await using (var cipher = BackupCipher.Encrypt(encrypted, Passphrase, leaveOpen: true, iterations: 100_000))
            await cipher.WriteAsync(whole, ct);
        Assert.Null(await VerifyAsync(encrypted.ToArray(), Passphrase));
        Assert.Contains("passphrase is wrong", await VerifyAsync(encrypted.ToArray(), "another long passphrase"));

        // Restoring a damaged backup into a new volume removes the volume again, and nothing is unpacked.
        var engine = await FakeDockerAsync(1, "local");
        var folder = await VolumeBackups().FolderAsync(1, "data", ct);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "20261130-120000.tar.gz"), cut, ct);
        var result = await VolumeJobs.GuardAsync(() => Jobs().RestoreAsync(_ => { }, engine.Connection, "data", new RestoreFromBackup("20261130-120000.tar.gz"),
            new IntoNewVolume(engine.Connection, "data-copy"), true, ct), engine.Connection, ct);
        Assert.Contains("damaged or cut short", result.Error);
        Assert.Contains("DELETE /v1.51/volumes/data-copy force=true", engine.Requests);
        Assert.Null(engine.Uploaded);
        Assert.Empty(engine.Helpers);
    }

    // ---------------------------------------------------------------- jobs and schedules

    [Fact]
    public async Task Jobs_refuse_offline_endpoints_busy_volumes_and_targets_they_cant_use()
    {
        var jobs = Jobs();
        var offline = new EngineConnection(3, "away", new UnixSocketAddress("/fake.sock"), EndpointKind.Local);
        Assert.Contains("offline", Assert.Throws<VolumeJobRejectedException>(() => jobs.StartBackup(offline, "data", false, "ann")).Message);

        var engine = await FakeDockerAsync(1, "local");
        var other = await FakeDockerAsync(2, "nas");
        Assert.Contains("restores there", Assert.Throws<VolumeJobRejectedException>(() =>
            jobs.StartRestore(engine.Connection, "data", new RestoreFromSnapshot("s"), new IntoNewVolume(other.Connection, "x1"), false, "ann")).Message);
        Assert.Contains("Name the new volume", Assert.Throws<VolumeJobRejectedException>(() =>
            jobs.StartRestore(engine.Connection, "data", new RestoreFromBackup("f"), new IntoNewVolume(other.Connection, "-bad"), false, "ann")).Message);
        Assert.False(jobs.IsBusy(1, "data"));

        // While one runs, the volume (and a restore's target) is busy.
        engine.Gate.Reset();
        jobs.StartBackup(engine.Connection, "data", false, "ann");
        Assert.True(jobs.IsBusy(1, "data"));
        Assert.Contains("busy", Assert.Throws<VolumeJobRejectedException>(() => jobs.StartSnapshot(engine.Connection, "data", false, "ann")).Message);
        Assert.Contains("busy", Assert.Throws<VolumeJobRejectedException>(() =>
            jobs.StartRestore(other.Connection, "logs", new RestoreFromBackup("f"), new IntoNewVolume(engine.Connection, "data"), false, "ann")).Message);
        Assert.False(jobs.IsBusy(2, "logs"));
        engine.Gate.Set();
        for (var i = 0; i < 100 && jobs.IsBusy(1, "data"); i++)
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(jobs.IsBusy(1, "data"));
    }

    [Fact]
    public async Task Volume_schedules_are_checked_saved_and_run_when_due()
    {
        var ct = TestContext.Current.CancellationToken;
        var schedules = new VolumeSchedules(Scopes, _time);
        Assert.Equal(["SnapshotIntervalHours", "SnapshotKeep", "BackupKeep"],
            (await schedules.SaveAsync(1, "data", 12, 0, 24, 400, true, ct)).Select(e => e.Field));
        Assert.Empty(await schedules.SaveAsync(1, "data", 24, 3, 168, 2, false, ct));
        Assert.Equal((24, 3, 168, 2, false), await schedules.GetAsync(1, "data", ct) is { } s
            ? (s.SnapshotIntervalHours, s.SnapshotKeep, s.BackupIntervalHours, s.BackupKeep, s.StopContainers) : default);
        // Both off removes it.
        Assert.Empty(await schedules.SaveAsync(1, "data", 0, 3, 0, 2, false, ct));
        Assert.Null(await schedules.GetAsync(1, "data", ct));
        Assert.Empty(await schedules.SaveAsync(1, "data", 0, 3, 24, 2, false, ct));

        var engine = await FakeDockerAsync(1, "local");
        var connections = new EngineConnections();
        connections.Add(engine.Connection);
        var maintenance = new MaintenanceSchedule(Backups(), new PruneSchedules(Scopes, _time), Runner(), Log(), connections, _time,
            NullLogger<MaintenanceSchedule>.Instance, schedules, Jobs(schedules));

        await maintenance.RunDueAsync(ct);
        await maintenance.RunDueAsync(ct);
        Assert.Single(await VolumeBackups().ListAsync(1, "data", ct));
        _time.Shift(TimeSpan.FromHours(24));
        await maintenance.RunDueAsync(ct);
        Assert.Equal(2, (await VolumeBackups().ListAsync(1, "data", ct)).Count);
        Assert.Empty(engine.Created);

        var runs = await ReadDbAsync(db => db.MaintenanceRuns.OrderBy(r => r.Id).ToListAsync(ct));
        Assert.All(runs, r => Assert.Equal((MaintenanceTask.VolumeBackup, "data", MaintenanceOutcome.Succeeded, "schedule"), (r.Task, r.Subject, r.Outcome, r.By)));
        Assert.Equal(2, runs.Count);
        var audit = await ReadDbAsync(db => db.AuditEntries.ToListAsync(ct));
        Assert.All(audit, a => Assert.Equal(("Volumes: backup", "data", "local"), (a.Action, a.Target, a.EndpointName)));
        var latest = (await Log().LatestBySubjectAsync(MaintenanceTask.VolumeBackup, ct))[(1, "data")];
        Assert.Equal(runs[1].Id, latest.Latest.Id);
        Assert.Equal(runs[1].Id, latest.LastSucceeded!.Id);

        // The volume was removed: its schedule goes, and the run says so.
        engine.VolumeExists = false;
        _time.Shift(TimeSpan.FromHours(24));
        await maintenance.RunDueAsync(ct);
        Assert.Null(await schedules.GetAsync(1, "data", ct));
        var last = await ReadDbAsync(db => db.MaintenanceRuns.OrderBy(r => r.Id).LastAsync(ct));
        Assert.Equal(MaintenanceOutcome.Failed, last.Outcome);
        Assert.Contains("its schedule was removed", last.Summary);
    }

    [Fact]
    public void A_schedule_is_due_its_interval_after_the_last_success_and_an_hour_after_a_failure()
    {
        var now = DateTimeOffset.UtcNow;
        MaintenanceRun Run(int hoursAgo, MaintenanceOutcome outcome) => new() { StartedAt = now.AddHours(-hoursAgo), Outcome = outcome, By = "schedule", Summary = "" };
        var worked = Run(5, MaintenanceOutcome.Succeeded);
        Assert.Null(VolumeSchedules.Next(0, null, null, now));
        Assert.Equal(now, VolumeSchedules.Next(24, null, null, now));
        Assert.Equal(now.AddHours(19), VolumeSchedules.Next(24, worked, worked, now));
        // Failed 30 hours after the last success: tried again an hour after the failure, not every tick.
        var failed = Run(0, MaintenanceOutcome.Failed);
        Assert.Equal(now.AddHours(1), VolumeSchedules.Next(24, failed, Run(30, MaintenanceOutcome.Succeeded), now));
    }

    // ---------------------------------------------------------------- stacks and containers

    [Fact]
    public void A_stacks_volumes_are_those_its_containers_mount_and_those_compose_made_for_it()
    {
        ContainerSummary Container(string name, params (string Type, string Name)[] mounts) => new()
        {
            Id = name,
            Names = [$"/{name}"],
            Mounts = [.. mounts.Select(m => new MountPoint { Type = m.Type, Name = m.Name, Source = $"/host/{m.Name}" })],
        };
        VolumeSummary Volume(string name, string? project = null, string? snapshotOf = null) => new()
        {
            Name = name,
            Labels = new Dictionary<string, string>
            {
                [Containers.ContainerLabels.ComposeProject] = project ?? "",
                [VolumeSnapshots.OfLabel] = snapshotOf ?? "",
            },
        };

        var volumes = VolumeSets.OfStack("web", [Container("web-app-1", ("volume", "web_data"), ("bind", "conf")), Container("web-db-1", ("volume", "shared"))],
            [Volume("web_data", "web"), Volume("web_cache", "web"), Volume("shared"), Volume("other", "blog"), Volume("web_data-snapshot-1", "web", "web_data")]);

        // web_cache isn't mounted (the stack is down, say) but Compose made it; snapshots never count.
        Assert.Equal(["shared", "web_cache", "web_data"], volumes);
        Assert.Equal("stack-web", new VolumeGroup(VolumeGroupKind.Stack, "web").Key);
        Assert.Equal("20261130-120005@stack-web.tar.gz.enc", Sockless.Port.Volumes.VolumeBackups.FileName(new DateTimeOffset(2026, 11, 30, 12, 0, 5, TimeSpan.Zero), false, true, "stack-web"));
    }

    [Fact]
    public async Task A_containers_volumes_are_backed_up_together_and_restored_as_a_set()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = await FakeDockerAsync(1, "local");
        engine.Users = """[{"Id":"web1","Names":["/web"],"State":"running","Mounts":[{"Type":"volume","Name":"data","Destination":"/srv"},{"Type":"volume","Name":"logs","Destination":"/logs"}]}]""";
        var jobs = Jobs();
        var group = new VolumeGroup(VolumeGroupKind.Container, "web");

        var copied = await jobs.GroupCopyAsync(_ => { }, engine.Connection, group, ["data", "logs"], snapshot: false, stopContainers: true, ct);

        Assert.True(copied.Succeeded, copied.Error);
        Assert.Contains("Backed up data, logs", copied.Summary);
        // Stopped once for both volumes, and started again.
        Assert.Single(engine.Requests, r => r.StartsWith("POST /v1.51/containers/web1/stop", StringComparison.Ordinal));
        Assert.Single(engine.Requests, r => r.StartsWith("POST /v1.51/containers/web1/start", StringComparison.Ordinal));
        var set = Assert.Single(await new VolumeSets(VolumeBackups()).ListAsync(null, 1, group, ct));
        Assert.Equal(VolumeSetKind.Backups, set.Kind);
        Assert.Equal(["data", "logs"], set.Items.Select(i => i.Volume));
        Assert.All(set.Items, i => Assert.EndsWith("@container-web.tar.gz", i.Copy, StringComparison.Ordinal));
        // Each is also an ordinary backup of its volume.
        Assert.Equal("container-web", Assert.Single(await VolumeBackups().ListAsync(1, "logs", ct)).Group);

        // logs was removed: it's created again; data is snapshotted first, as a set of its own.
        engine.Execs.Clear();
        var restored = await jobs.GroupRestoreAsync(_ => { }, engine.Connection, group, set, snapshotFirst: true, stopContainers: true, ct);

        Assert.True(restored.Succeeded, restored.Error);
        Assert.Contains("logs had been removed and was created again", restored.Summary);
        var before = Assert.Single(engine.Created, c => c.Volume.StartsWith("data-snapshot-", StringComparison.Ordinal));
        Assert.Equal(("before-restore", "container-web"), (before.Labels![VolumeSnapshots.ReasonLabel], before.Labels[VolumeSnapshots.GroupLabel]));
        Assert.Contains(engine.Created, c => c.Volume == "logs");
        Assert.Equal(2, engine.Execs.Count(e => e.StartsWith("find /volume", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_set_with_a_damaged_backup_restores_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = await FakeDockerAsync(1, "local");
        var jobs = Jobs();
        var group = new VolumeGroup(VolumeGroupKind.Stack, "web");
        Assert.True((await jobs.GroupCopyAsync(_ => { }, engine.Connection, group, ["data", "logs"], false, false, ct)).Succeeded);
        var set = Assert.Single(await new VolumeSets(VolumeBackups()).ListAsync(null, 1, group, ct));
        var logs = set.Items.Single(i => i.Volume == "logs");
        var path = Path.Combine(await VolumeBackups().FolderAsync(1, "logs", ct), logs.Copy);
        var bytes = await File.ReadAllBytesAsync(path, ct);
        await File.WriteAllBytesAsync(path, bytes[..(bytes.Length / 2)], ct);
        engine.Requests.Clear();
        engine.Execs.Clear();

        var result = await VolumeJobs.GuardAsync(() => jobs.GroupRestoreAsync(_ => { }, engine.Connection, group, set, true, true, ct), engine.Connection, ct);

        Assert.Contains("damaged or cut short", result.Error);
        Assert.Empty(engine.Created);
        Assert.Empty(engine.Execs);
        Assert.Null(engine.Uploaded);

        // The set is deleted as a whole.
        Assert.True((await jobs.DeleteSetAsync(engine.Connection, set, ct)).Succeeded);
        Assert.Empty(await new VolumeSets(VolumeBackups()).ListAsync(null, 1, group, ct));
    }

    // ---------------------------------------------------------------- harness

    private IServiceScopeFactory Scopes => _services.GetRequiredService<IServiceScopeFactory>();

    private IOptions<PortOptions> Options => Microsoft.Extensions.Options.Options.Create(new PortOptions { DataPath = _dataPath });

    private MaintenanceLog Log() => new(Scopes, NullLogger<MaintenanceLog>.Instance);

    private AuditLog Audit() => new(Scopes, _time, NullLogger<AuditLog>.Instance);

    private ScheduledBackups Backups() =>
        new(new DataBackup(Options, Scopes, _time, NullLogger<DataBackup>.Instance), Scopes, _protection, Options, Log(), Audit(), _time,
            NullLogger<ScheduledBackups>.Instance);

    private VolumeBrowser Browser() =>
        new(Options, new RegistryCredentials(Scopes, _protection, _time, NullLogger<RegistryCredentials>.Instance), _time, NullLogger<VolumeBrowser>.Instance);

    private VolumeBackups VolumeBackups() => new(Backups(), Browser(), _time);

    private PruneRunner Runner() => new(Browser(), Log(), Audit(), _time, NullLogger<PruneRunner>.Instance);

    private VolumeJobs Jobs(VolumeSchedules? schedules = null)
    {
        var browser = Browser();
        return new VolumeJobs(new VolumeSnapshots(browser, _time), new VolumeBackups(Backups(), browser, _time), schedules ?? new VolumeSchedules(Scopes, _time),
            Log(), Audit(), _time, NullLogger<VolumeJobs>.Instance);
    }

    private async Task<T> ReadDbAsync<T>(Func<PortDbContext, Task<T>> read)
    {
        await using var scope = _services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<PortDbContext>());
    }

    /// <summary>What the helper's archive of <c>/volume</c> holds: a folder and a file.</summary>
    private static byte[] VolumeArchive() => Tar(("volume/", TarEntryType.Directory, null), ("volume/hello.txt", TarEntryType.RegularFile, null));

    private static byte[] Tar(params (string Name, TarEntryType Type, string? Link)[] entries)
    {
        var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var (name, type, link) in entries)
            {
                var entry = new UstarTarEntry(type, name) { ModificationTime = new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero) };
                if (link is not null)
                    entry.LinkName = link;
                if (type == TarEntryType.RegularFile)
                    entry.DataStream = new MemoryStream("hello\n"u8.ToArray());
                writer.WriteEntry(entry);
            }
        }
        return output.ToArray();
    }

    private static byte[] Gzip(byte[] data)
    {
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(data);
        return output.ToArray();
    }

    private static async Task<FakeDocker> FakeDockerAsync(int id, string name, int execExitCode = 0)
    {
        var fake = new FakeDocker(execExitCode);
        var address = new UnixSocketAddress($"/fake-{id}.sock");
        var client = await DockerClient.ConnectAsync(new FakeEngine(fake.Respond), new Uri("http://docker/"), address, null, TestContext.Current.CancellationToken);
        fake.Connection = new EngineConnection(id, name, address, EndpointKind.Local);
        fake.Connection.SetOnline(client, new EngineDescriptor(EngineKind.Docker, "29.0.0", client.ApiVersion, "linux", "amd64", EngineCapabilities.None),
            DateTimeOffset.UtcNow);
        return fake;
    }

    /// <summary>
    /// An engine with one volume, <c>data</c>, that answers what snapshots, backups and restores
    /// ask: volumes, helpers, execs and archives. Requests are listed as "METHOD path query".
    /// </summary>
    private sealed class FakeDocker(int execExitCode)
    {
        private readonly Dictionary<string, string> _execs = [];
        private int _helpers;

        public EngineConnection Connection { get; set; } = null!;
        public List<string> Requests { get; } = [];
        public List<(string Volume, string? Driver, IReadOnlyDictionary<string, string>? Labels)> Created { get; } = [];
        public List<JsonNode> Helpers { get; } = [];
        public List<string> Execs { get; } = [];
        public byte[]? Uploaded { get; private set; }
        public string Users { get; set; } = "[]";
        public bool VolumeExists { get; set; } = true;
        public string LastHelperId => $"helper{_helpers}";

        /// <summary>Inspecting <c>data</c> waits for this, so a test can hold a job.</summary>
        public ManualResetEventSlim Gate { get; } = new(true);

        public HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var parts = query.AllKeys.OfType<string>().Where(k => k != "filters").Select(k => $"{k}={query[k]}");
            lock (Requests)
                Requests.Add($"{request.Method} {path} {string.Join(" ", parts)}".TrimEnd());
            if (path == "/version")
                return Json("""{"ApiVersion":"1.51"}""");
            path = path["/v1.51".Length..];

            switch (request.Method.Method, path)
            {
                case ("GET", "/volumes/data"):
                    Gate.Wait(TimeSpan.FromSeconds(10));
                    return VolumeExists ? Json("""{"Name":"data","Driver":"local"}""") : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = Message("no such volume") };
                case ("GET", "/volumes"):
                    return Json("""{"Volumes":[{"Name":"data","Driver":"local"}]}""");
                case ("POST", "/volumes/create"):
                {
                    var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
                    var labels = body["Labels"]?.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
                    Created.Add((body["Name"]!.GetValue<string>(), body["Driver"]?.GetValue<string>(), labels));
                    return Json($$"""{"Name":"{{body["Name"]}}"}""");
                }
                case ("DELETE", _) when path.StartsWith("/volumes/", StringComparison.Ordinal):
                case ("DELETE", _) when path.StartsWith("/containers/", StringComparison.Ordinal):
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case ("GET", "/containers/json"):
                    return Json(query["filters"] is null ? Users : "[]");
                case ("GET", _) when path.StartsWith("/images/", StringComparison.Ordinal):
                    return Json("{}");
                case ("POST", "/containers/create"):
                    Helpers.Add(JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!);
                    return Json($$"""{"Id":"helper{{++_helpers}}"}""");
                case ("POST", _) when path.StartsWith("/containers/", StringComparison.Ordinal)
                                      && (path.EndsWith("/start", StringComparison.Ordinal) || path.EndsWith("/stop", StringComparison.Ordinal)):
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case ("POST", _) when path.EndsWith("/exec", StringComparison.Ordinal):
                {
                    var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
                    var command = string.Join(" ", body["Cmd"]!.AsArray().Select(a => a!.GetValue<string>()));
                    Execs.Add(command);
                    var id = $"exec{Execs.Count}";
                    _execs[id] = command;
                    return Json($$"""{"Id":"{{id}}"}""");
                }
                case ("POST", _) when path.StartsWith("/exec/", StringComparison.Ordinal) && path.EndsWith("/start", StringComparison.Ordinal):
                    // A read of the volume prints its tar, in stdout frames of at most 100 bytes.
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(_execs[path.Split('/')[2]].StartsWith("tar ", StringComparison.Ordinal) ? Frames(VolumeArchive()) : []),
                    };
                case ("GET", _) when path.StartsWith("/exec/", StringComparison.Ordinal):
                    return Json($$"""{"Running":false,"ExitCode":{{execExitCode}}}""");
                case ("GET", _) when path.EndsWith("/archive", StringComparison.Ordinal):
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(VolumeArchive()) };
                case ("PUT", _) when path.EndsWith("/archive", StringComparison.Ordinal):
                    Uploaded = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    return new HttpResponseMessage(HttpStatusCode.OK);
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = Message($"unexpected {request.Method} {path}") };
            }
        }

        private static byte[] Frames(byte[] data)
        {
            var output = new MemoryStream();
            // Some standard error in between, which isn't part of the output.
            output.Write([2, 0, 0, 0, 0, 0, 0, 4]);
            output.Write("warn"u8);
            foreach (var chunk in data.Chunk(100))
            {
                output.Write([1, 0, 0, 0, 0, 0, 0, (byte)chunk.Length]);
                output.Write(chunk);
            }
            return output.ToArray();
        }

        private static StringContent Message(string message) => new($$"""{"message":"{{message}}"}""", Encoding.UTF8, "application/json");
    }
}
