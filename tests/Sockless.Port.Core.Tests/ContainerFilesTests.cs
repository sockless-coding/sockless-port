using Sockless.Port.Containers;
using Sockless.Port.Docker.Models;

namespace Sockless.Port.Core.Tests;

public sealed class ContainerFilesTests
{
    private static readonly MountPoint Data = new() { Type = "volume", Name = "data", Destination = "/data", ReadWrite = true };
    private static readonly MountPoint Config = new() { Type = "bind", Source = "/srv/conf", Destination = "/data/conf", ReadWrite = false };

    [Theory]
    [InlineData("/", null)]
    [InlineData("/etc/hosts", null)]
    [InlineData("/data", "/data")]
    [InlineData("/data/x.txt", "/data")]
    [InlineData("/database", null)]
    [InlineData("/data/conf", "/data/conf")]
    [InlineData("/data/conf/app.yml", "/data/conf")]
    [InlineData("/data/configs", "/data")]
    public void The_deepest_mount_holds_a_path(string path, string? expected)
    {
        Assert.Equal(expected, ContainerFiles.MountAt([Data, Config], path)?.Destination);
    }

    [Fact]
    public void Writable_follows_the_mount_then_the_root_filesystem()
    {
        var container = new ContainerInspect { Id = "c", Mounts = [Data, Config], HostConfig = new HostConfig() };
        var readOnlyRoot = container with { HostConfig = new HostConfig { ReadonlyRootfs = true } };

        Assert.True(ContainerFiles.IsWritable(container, "/etc/app.conf"));
        Assert.True(ContainerFiles.IsWritable(container, "/data/x"));
        Assert.False(ContainerFiles.IsWritable(container, "/data/conf/app.yml"));
        Assert.False(ContainerFiles.IsWritable(readOnlyRoot, "/etc/app.conf"));
        Assert.True(ContainerFiles.IsWritable(readOnlyRoot, "/data/x"));
        Assert.True(ContainerFiles.IsWritable(new ContainerInspect { Id = "c" }, "/etc"));
    }
}
