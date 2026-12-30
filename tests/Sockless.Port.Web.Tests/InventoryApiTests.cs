using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Access;
using Sockless.Port.Audit;
using Sockless.Port.Containers;
using Sockless.Port.Data;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Vulnerabilities;
using Sockless.Port.Web.Infrastructure;

namespace Sockless.Port.Web.Tests;

/// <summary>The inventory for other programs and the tokens it takes, with no engine.</summary>
public sealed partial class InventoryApiTests : IDisposable
{
    private const string Page = "/settings/programs";

    private readonly PortFactory _factory = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    private async Task<HttpResponseMessage> CallAsync(string? token, string path = InventoryApi.Path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _factory.CreateBrowser().SendAsync(request, Ct);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string handler, Dictionary<string, string> fields) =>
        await browser.PostAsync($"{Page}?handler={handler}", PortFactory.Form(await PortFactory.GetAntiforgeryTokenAsync(browser, Page), fields), Ct);

    private async Task<IReadOnlyList<AuditEntry>> AuditAsync() => (await _factory.Services.GetRequiredService<AuditLog>().QueryAsync(new AuditQuery(), Ct)).Entries;

    [Fact]
    public async Task A_token_is_shown_once_and_reads_every_endpoint_until_removed()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<EndpointOffline>();
        var created = await PostAsync(browser, "Create", new() { ["Name"] = "Sockless Nexus" });
        Assert.Contains("no-store", created.Headers.CacheControl?.ToString());
        var token = TokenPattern().Match(await created.Content.ReadAsStringAsync(Ct)).Value;
        Assert.Equal(68, token.Length);
        Assert.DoesNotContain(token, await browser.GetStringAsync(Page, Ct));

        // An engine that can't be read is in the answer and says so: it isn't one without containers.
        var answer = await CallAsync(token);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("no-store", answer.Headers.CacheControl?.ToString());
        var endpoint = Assert.Single(JsonDocument.Parse(await answer.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("endpoints").EnumerateArray());
        Assert.Equal(("local", JsonValueKind.Null, 0), (endpoint.GetProperty("name").GetString(), endpoint.GetProperty("address").ValueKind, endpoint.GetProperty("containers").GetArrayLength()));
        Assert.StartsWith("Offline: ", endpoint.GetProperty("problem").GetString());

        // It opens nothing else.
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(token, "/api/stack")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await CallAsync(token, "/overview")).StatusCode);

        var stored = Assert.Single(await _factory.Services.GetRequiredService<InventoryTokens>().ListAsync(Ct));
        Assert.NotNull(stored.LastUsedAt);
        Assert.DoesNotContain(token, stored.Hash);
        await PostAsync(browser, "Remove", new() { ["tokenId"] = stored.Id.ToString() });
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(token)).StatusCode);

        var audit = await AuditAsync();
        Assert.Contains(audit, e => e is { Action: "Settings: create inventory token", Target: "Sockless Nexus" });
        Assert.Contains(audit, e => e is { Action: "Settings: remove inventory token", Target: "Sockless Nexus" });
        Assert.DoesNotContain(audit, e => $"{e.Target} {e.Detail}".Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Scans_are_listed_with_what_can_be_fixed_and_was_not_accepted()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        var token = TokenPattern().Match(await (await PostAsync(browser, "Create", new() { ["Name"] = "Nexus" })).Content.ReadAsStringAsync(Ct)).Value;
        const string imageId = "sha256:0000000000000000000000000000000000000000000000000000000000000001";
        static ImageFinding Finding(string id, Severity severity, string? fixedIn) => new() { VulnerabilityId = id, Package = "openssl", InstalledVersion = "3.0.1", FixedVersion = fixedIn, Severity = severity };
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
            db.ImageScans.Add(new ImageScan
            {
                ImageId = imageId, ImageName = "example/shop:2", ScannedAt = DateTimeOffset.UtcNow, ScannerVersion = "0", Os = "debian 12", Critical = 1, High = 2, Low = 1, Fixable = 3,
                Findings = [Finding("CVE-2026-0001", Severity.High, "3.0.2"), Finding("CVE-2026-0002", Severity.Critical, "3.0.3"), Finding("CVE-2026-0003", Severity.Low, null), Finding("CVE-2026-0004", Severity.High, "3.0.4")],
            });
            await db.SaveChangesAsync(Ct);
        }
        await _factory.Services.GetRequiredService<AcceptedRisks>().AcceptAsync(new(imageId, null, new RiskKey("CVE-2026-0004", "openssl", null), false, 0, "Not used"), "admin", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(null, InventoryApi.ImagesPath)).StatusCode);
        var answer = await CallAsync(token, InventoryApi.ImagesPath);
        Assert.Contains("no-store", answer.Headers.CacheControl?.ToString());
        var image = Assert.Single(JsonDocument.Parse(await answer.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("scans").EnumerateArray());
        Assert.Equal((imageId, "example/shop:2", 1, 1, 1, 2, 1), (image.GetProperty("id").GetString(), image.GetProperty("name").GetString(), image.GetProperty("critical").GetInt32(),
            image.GetProperty("high").GetInt32(), image.GetProperty("low").GetInt32(), image.GetProperty("fixable").GetInt32(), image.GetProperty("accepted").GetInt32()));
        Assert.Equal(["CVE-2026-0002 Critical 3.0.3", "CVE-2026-0001 High 3.0.2"], image.GetProperty("findings").EnumerateArray().Select(f => $"{f.GetProperty("id")} {f.GetProperty("severity")} {f.GetProperty("fixed")}"));
    }

    [Fact]
    public async Task Without_a_valid_token_nothing_is_answered_and_it_is_audited()
    {
        await _factory.CreateSignedInBrowserAsync();
        foreach (var token in (string?[])[null, "", "spi_", $"spi_{new string('0', 64)}", $"spt_{new string('0', 64)}"])
        {
            var answer = await CallAsync(token);
            Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
            Assert.DoesNotContain("local", await answer.Content.ReadAsStringAsync(Ct));
        }
        Assert.Contains(await AuditAsync(), e => e.Action == "Settings: inventory API" && e.Outcome == AuditOutcome.Denied);
    }

    [Fact]
    public async Task Names_are_needed_and_unique()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        Assert.Contains("Enter a name", await (await PostAsync(browser, "Create", new() { ["Name"] = " " })).Content.ReadAsStringAsync(Ct));
        await PostAsync(browser, "Create", new() { ["Name"] = "Nexus" });
        Assert.Contains("already is a token named nexus", await (await PostAsync(browser, "Create", new() { ["Name"] = "nexus" })).Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Calls_are_limited_per_address()
    {
        await _factory.CreateSignedInBrowserAsync();
        for (var i = 0; i < InventoryApi.PerMinute; i++)
            await CallAsync(null);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await CallAsync(null)).StatusCode);
    }

    [Fact]
    public void Containers_are_described_without_what_can_hold_a_secret()
    {
        var vpn = new ContainerSummary { Id = new string('a', 64), Names = ["/vpn"], State = "running" };
        var described = InventoryApi.Describe(
        [
            new ContainerSummary
            {
                Id = new string('b', 64), Names = ["/shop-web-1"], Image = "example/shop:2", ImageId = "sha256:e", State = "running", Status = "Up 2 hours (unhealthy)", Command = "serve --key made-up",
                Labels = new Dictionary<string, string> { [ContainerLabels.ComposeProject] = "shop", [ContainerLabels.ComposeService] = "web", ["app.key"] = "made-up" },
                Ports = [new() { Ip = "0.0.0.0", PublicPort = 8080, PrivatePort = 80, Type = "tcp" }, new() { Ip = "::", PublicPort = 8080, PrivatePort = 80, Type = "tcp" }, new() { Ip = "127.0.0.1", PublicPort = 9000, PrivatePort = 9000, Type = "tcp" }, new() { PrivatePort = 443, Type = "tcp" }],
                NetworkSettings = new() { Networks = new Dictionary<string, EndpointSettings> { ["shop_default"] = new() { NetworkId = "n1", IpAddress = "192.0.2.20", MacAddress = "02:00:00:00:00:01" }, ["apps"] = new() { IpAddress = "", MacAddress = "" }, ["gone"] = new() } },
                HostConfig = new() { NetworkMode = "shop_default" },
            },
            new ContainerSummary { Id = new string('c', 64), Names = ["/torrents"], State = "exited", HostConfig = new() { NetworkMode = $"container:{vpn.Id}" } },
            vpn,
            new ContainerSummary { Id = new string('d', 64), Names = ["/helper"], Labels = new Dictionary<string, string> { [ContainerLabels.Helper] = "volume-browser" } },
        ], [new() { Id = "n0", Name = "shop_default", Driver = "bridge" }, new() { Id = "n1", Name = "shop_default", Driver = "macvlan" }, new() { Id = "n2", Name = "apps", Driver = "bridge" }]);

        Assert.Equal(["shop-web-1", "torrents", "vpn"], described.Select(c => c.Name));
        var web = described[0];
        Assert.Equal(("shop", "web", "running", true), (web.Stack, web.Service, web.State, web.Unhealthy));
        Assert.Equal([new(null, 8080, 80, "tcp"), new("127.0.0.1", 9000, 9000, "tcp")], web.Ports);
        Assert.Equal([new("apps", null, null, "bridge"), new("gone", null), new("shop_default", "192.0.2.20", "02:00:00:00:00:01", "macvlan")], web.Networks);
        Assert.Equal("container:vpn", described[1].NetworkMode);
        Assert.Equal(["sha256:e", null, null], described.Select(c => c.ImageId));
        Assert.DoesNotContain("made-up", JsonSerializer.Serialize(described));
    }

    [GeneratedRegex("spi_[0-9a-f]{64}")]
    private static partial Regex TokenPattern();
}
