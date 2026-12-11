using Sockless.Port.Containers;
using Sockless.Port.Docker.Models;
using Sockless.Port.Stacks;
using YamlDotNet.RepresentationModel;

namespace Sockless.Port.Core.Tests;

public sealed class ComposeMountsTests
{
    private const string Portainer = """
        # Nginx Proxy Manager
        services:
          app:
            image: jc21/nginx-proxy-manager:latest
            restart: unless-stopped
            ports:
              - 80:80
            volumes:
              - ./data:/data   # its database
              - "./letsencrypt:/etc/letsencrypt:ro"
              - certs:/certs
              - /srv/shared:/shared
              - ${LOGS:-./logs}:/logs
              - type: bind
                source: ../config
                target: /config
        volumes:
          certs: {}
        """;

    private static string? Mounted(string service, string target) => (service, target) switch
    {
        ("app", "/data") => "/data/compose/12/data",
        _ => null,
    };

    [Fact]
    public void Relative_binds_name_the_folder_the_containers_mount_else_the_folder_compose_ran_in()
    {
        var (compose, pinned) = ComposeMounts.PinRelativeBinds(Portainer, Mounted, "/data/compose/12");

        Assert.Contains("      - /data/compose/12/data:/data   # its database\n", compose, StringComparison.Ordinal);
        Assert.Contains("      - /data/compose/12/letsencrypt:/etc/letsencrypt:ro\n", compose, StringComparison.Ordinal);
        Assert.Contains("        source: /data/compose/config\n", compose, StringComparison.Ordinal);
        // Named volumes, absolute paths and variables are left alone.
        Assert.Contains("      - certs:/certs\n", compose, StringComparison.Ordinal);
        Assert.Contains("      - /srv/shared:/shared\n", compose, StringComparison.Ordinal);
        Assert.Contains("      - ${LOGS:-./logs}:/logs\n", compose, StringComparison.Ordinal);
        Assert.StartsWith("# Nginx Proxy Manager\n", compose, StringComparison.Ordinal);

        Assert.Equal(
            [
                new PinnedBind("app", "/data", "./data", "/data/compose/12/data"),
                new PinnedBind("app", "/etc/letsencrypt", "./letsencrypt", "/data/compose/12/letsencrypt"),
                new PinnedBind("app", "/config", "../config", "/data/compose/config"),
            ],
            pinned);
        Assert.NotNull(ComposeMounts.Root(compose));
    }

    [Fact]
    public void Without_a_folder_only_what_the_containers_mount_is_pinned()
    {
        var (compose, pinned) = ComposeMounts.PinRelativeBinds(Portainer, Mounted, workingDirectory: null);
        Assert.Equal(["/data"], pinned.Select(p => p.Target));
        Assert.Contains("      - \"./letsencrypt:/etc/letsencrypt:ro\"\n", compose, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_without_relative_binds_is_unchanged()
    {
        const string compose = "services:\n  web:\n    image: nginx\n    volumes:\n      - /srv/web:/usr/share/nginx/html\n";
        var (same, pinned) = ComposeMounts.PinRelativeBinds(compose, Mounted, "/x");
        Assert.Equal(compose, same);
        Assert.Empty(pinned);
        Assert.Equal("not: [yaml", ComposeMounts.PinRelativeBinds("not: [yaml", Mounted, "/x").Compose);
    }

    [Fact]
    public void Binds_become_volumes_of_the_stack_declared_beside_the_others()
    {
        var pinned = ComposeMounts.PinRelativeBinds(Portainer, Mounted, "/data/compose/12").Compose;
        var result = ComposeMounts.ToVolumes(pinned,
        [
            new BindToVolume("app", "/data", "data"),
            new BindToVolume("app", "/etc/letsencrypt", "letsencrypt"),
            new BindToVolume("app", "/config", "config"),
        ]);

        Assert.Contains("      - data:/data   # its database\n", result, StringComparison.Ordinal);
        Assert.Contains("      - letsencrypt:/etc/letsencrypt:ro\n", result, StringComparison.Ordinal);
        Assert.Contains("      - type: volume\n        source: config\n        target: /config\n", result, StringComparison.Ordinal);
        Assert.EndsWith("\nvolumes:\n  data: {}\n  letsencrypt: {}\n  config: {}\n  certs: {}", result, StringComparison.Ordinal);
        Assert.Equal(["certs", "config", "data", "letsencrypt"], ComposeMounts.DeclaredVolumes(result).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_file_without_top_level_volumes_gets_them()
    {
        const string compose = "services:\n  db:\n    image: postgres\n    volumes:\n      - /srv/db:/var/lib/postgresql/data:rw,z\nnetworks:\n  default: {}";
        var result = ComposeMounts.ToVolumes(compose, [new BindToVolume("db", "/var/lib/postgresql/data", "db")]);
        Assert.Equal("services:\n  db:\n    image: postgres\n    volumes:\n      - db:/var/lib/postgresql/data\nnetworks:\n  default: {}\nvolumes:\n  db: {}\n", result);
    }

    [Theory]
    [InlineData("volumes: {}\n", "volumes: {db: {}}\n")]
    [InlineData("volumes: {other: {}}\n", "volumes: {other: {}, db: {}}\n")]
    [InlineData("volumes:\n", "volumes:\n  db: {}\n")]
    [InlineData("volumes:\n    other:\n      driver: local\n", "volumes:\n    db: {}\n    other:\n      driver: local\n")]
    public void Top_level_volumes_are_added_to_however_they_are_written(string volumes, string expected)
    {
        var compose = "services:\n  db:\n    image: postgres\n    volumes:\n      - /srv/db:/data\n" + volumes;
        var result = ComposeMounts.ToVolumes(compose, [new BindToVolume("db", "/data", "db")]);
        Assert.Equal("services:\n  db:\n    image: postgres\n    volumes:\n      - db:/data\n" + expected, result);
        Assert.NotNull(ComposeMounts.Root(result));
    }

    [Fact]
    public void Mounts_that_cant_be_changed_say_why()
    {
        const string compose = """
            services:
              web:
                image: nginx
                volumes:
                  - ${HTML}:/html
                  - type: bind
                    source: /srv/conf
                    target: /conf
                    bind:
                      create_host_path: true
                  - data:/data
            volumes:
              data: {}
            """;
        Assert.Contains("variable", ComposeMounts.Problem(compose, "web", "/srv"), StringComparison.Ordinal);
        Assert.Contains("bind: options", ComposeMounts.Problem(compose, "web", "/conf"), StringComparison.Ordinal);
        Assert.Contains("any more", ComposeMounts.Problem(compose, "web", "/data"), StringComparison.Ordinal);
        Assert.Null(ComposeMounts.Problem(compose, "web", "/html"));
        Assert.Throws<ComposeEditException>(() => ComposeMounts.ToVolumes(compose, [new BindToVolume("web", "/html", "data")]));
    }

    [Theory]
    [InlineData("/data/compose/12/data", "data")]
    [InlineData("/srv/My Photos/", "my-photos")]
    [InlineData("/", "data")]
    [InlineData("/opt/.cache", "cache")]
    public void Volume_names_come_from_the_folder(string path, string name) => Assert.Equal(name, ComposeMounts.SuggestName(path));

    [Theory]
    [InlineData("data", "data")]
    [InlineData("/srv/a b:/x", "\"/srv/a b:/x\"")]
    [InlineData("true", "\"true\"")]
    [InlineData("1data", "\"1data\"")]
    public void Values_are_quoted_only_when_yaml_would_misread_them(string value, string rendered) => Assert.Equal(rendered, ComposeMounts.Render(value));

    [Fact]
    public void Edited_files_parse_with_the_mounts_in_place()
    {
        var result = ComposeMounts.ToVolumes("services:\n  web:\n    image: nginx\n    volumes: [\"/srv/html:/html:ro\"]\n", [new BindToVolume("web", "/html", "html")]);
        var root = ComposeMounts.Root(result)!;
        var web = (YamlMappingNode)((YamlMappingNode)root.Children[new YamlScalarNode("services")]).Children[new YamlScalarNode("web")];
        Assert.Equal("html:/html:ro", ((YamlScalarNode)((YamlSequenceNode)web.Children[new YamlScalarNode("volumes")]).Children[0]).Value);
    }
}

public sealed class BindConversionTests
{
    private static ContainerSummary Container(string service, params MountPoint[] mounts) => new()
    {
        Id = Guid.NewGuid().ToString("n"),
        Names = [$"/npm-{service}-1"],
        Labels = new Dictionary<string, string> { [ContainerLabels.ComposeProject] = "npm", [ContainerLabels.ComposeService] = service },
        Mounts = mounts,
    };

    private static MountPoint Bind(string source, string target, bool readWrite = true) => new() { Type = "bind", Source = source, Destination = target, ReadWrite = readWrite };

    [Fact]
    public void Folders_are_grouped_by_host_path_with_a_free_name_each()
    {
        const string compose = """
            services:
              app:
                image: npm
                volumes:
                  - /data/compose/12/data:/data
                  - /var/run/docker.sock:/var/run/docker.sock:ro
                  - /etc/localtime:/etc/localtime:ro
              backup:
                image: restic
                volumes:
                  - /data/compose/12/data:/source:ro
                  - /mnt/other/data:/more
            volumes:
              data-2: {}
            """;
        var folders = BindConversions.Folders(compose, "npm",
        [
            Container("app", Bind("/data/compose/12/data", "/data"), Bind("/var/run/docker.sock", "/var/run/docker.sock", false), Bind("/etc/localtime", "/etc/localtime", false),
                new MountPoint { Type = "volume", Name = "npm_x", Destination = "/x" }),
            Container("backup", Bind("/data/compose/12/data", "/source", false), Bind("/mnt/other/data", "/more")),
        ], existingVolumes: new HashSet<string>(["npm_data"], StringComparer.Ordinal));

        Assert.Equal(["/data/compose/12/data", "/etc/localtime", "/mnt/other/data", "/var/run/docker.sock"], folders.Select(f => f.HostPath));
        var data = folders[0];
        Assert.Equal([new BindUse("app", "/data", false), new BindUse("backup", "/source", true)], data.Uses);
        Assert.Null(data.Problem);
        Assert.Equal("data-3", data.Volume); // npm_data exists on the engine, data-2 is in the file
        Assert.Equal("data-4", folders[2].Volume);
        Assert.NotNull(folders[1].Problem);
        Assert.NotNull(folders[3].Problem);
    }

    [Theory]
    [InlineData("/var/run/docker.sock", true)]
    [InlineData("/run/user/1000/podman/podman.sock", true)]
    [InlineData("/etc/letsencrypt", true)]
    [InlineData("/home", true)]
    [InlineData("/", true)]
    [InlineData("/home/me/app/data", false)]
    [InlineData("/data/compose/12/data", false)]
    [InlineData("/var/lib/docker/volumes/x/_data", true)]
    public void Host_system_paths_stay_bind_mounts(string path, bool refused) => Assert.Equal(refused, BindConversions.HostProblem(path) is not null);
}

public sealed class AdoptPinTests
{
    [Fact]
    public async Task An_adopted_file_mounts_the_folders_the_containers_used()
    {
        var folder = Directory.CreateTempSubdirectory("sp-adopt-").FullName;
        try
        {
            var file = Path.Combine(folder, "compose.yaml");
            await File.WriteAllTextAsync(file, "services:\n  app:\n    image: npm\n    volumes:\n      - ./data:/data\n", TestContext.Current.CancellationToken);
            var labels = new Dictionary<string, string>
            {
                [ContainerLabels.ComposeProject] = "npm",
                [ContainerLabels.ComposeService] = "app",
                [StackInventory.ConfigFilesLabel] = file,
                [StackInventory.WorkingDirLabel] = folder,
            };
            var project = new ComposeProject("npm",
                [new ContainerSummary { Id = new string('a', 64), Names = ["/npm-app-1"], Labels = labels, Mounts = [new MountPoint { Type = "bind", Source = "/srv/npm/data", Destination = "/data" }] }]);

            var adopted = await StackAdopter.AdoptAsync(null!, project, [], TestContext.Current.CancellationToken);

            Assert.Equal(file, adopted.Source);
            Assert.Contains("      - /srv/npm/data:/data\n", adopted.Content.Compose, StringComparison.Ordinal);
            Assert.Equal([new PinnedBind("app", "/data", "./data", "/srv/npm/data")], adopted.Pinned);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
