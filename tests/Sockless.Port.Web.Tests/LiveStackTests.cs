using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Docker;
using Sockless.Port.Engines;
using Sockless.Port.Images;
using Sockless.Port.Stacks;

namespace Sockless.Port.Web.Tests;

/// <summary>
/// Stacks end to end through the forms against a real engine: create and deploy, edit, review and
/// redeploy, take down, remove. Skipped unless <c>SOCKLESS_PORT_TEST_ENGINE</c> is set and Compose is installed.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class LiveStackTests : IAsyncLifetime
{
    private const string Image = "busybox:1.37";
    private static readonly string? Address = Environment.GetEnvironmentVariable("SOCKLESS_PORT_TEST_ENGINE");
    private readonly string _name = $"sp-web-{Guid.NewGuid():n}"[..15];
    private PortFactory _factory = null!;
    private HttpClient _browser = null!;

    private DockerClient Client => _factory.LocalEndpoint.Client!;

    /// <summary>A network the stack didn't make.</summary>
    private string Outside => $"{_name}-outside";

    private static string Compose(string greeting) =>
        $"services:\n  app:\n    image: {Image}\n    command: [\"sleep\", \"600\"]\n    network_mode: bridge\n    environment:\n      GREETING: \"{greeting}\"\n";

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Address), "Set SOCKLESS_PORT_TEST_ENGINE to run live engine tests.");
        _factory = new PortFactory(Address!);
        var (tool, problem) = await _factory.Services.GetRequiredService<ComposeCli>().StatusAsync(TestContext.Current.CancellationToken);
        Assert.SkipWhen(tool is null, $"Compose isn't available: {problem}");
        _browser = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<EndpointOnline>();
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is null)
            return;
        try
        {
            var compose = _factory.Services.GetRequiredService<ComposeCli>();
            await compose.RunAsync(new ComposeRequest(_name, ["down", "--volumes", "--remove-orphans"], _factory.LocalEndpoint.Address));
        }
        catch (Exception ex) when (ex is ComposeUnavailableException or IOException or NullReferenceException)
        {
        }
        try
        {
            await Client.RemoveNetworkAsync(Outside);
        }
        catch (Exception ex) when (ex is DockerApiException or NullReferenceException)
        {
            // Only the network test makes it.
        }
        _factory.Dispose();
    }

    private async Task<HttpResponseMessage> PostAsync(string formPage, string action, Dictionary<string, string> fields)
    {
        var csrf = await PortFactory.GetAntiforgeryTokenAsync(_browser, formPage);
        return await _browser.PostAsync(action, PortFactory.Form(csrf, fields), TestContext.Current.CancellationToken);
    }

    /// <summary>Waits for the stack's current job to end and returns its whole log.</summary>
    private async Task<StackJobView> JobEndAsync()
    {
        var job = _factory.Services.GetRequiredService<StackJobs>().Latest(1, _name);
        Assert.NotNull(job);
        await foreach (var _ in job.WatchAsync(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken))
        {
        }
        var view = job.View();
        Assert.True(view.Status is StackJobSucceeded, $"{view.Status}\n{string.Join('\n', view.Log)}");
        return view;
    }

    private async Task<string?> GreetingAsync()
    {
        var containers = await Client.ListContainersAsync(
            new Dictionary<string, string[]> { ["label"] = [$"com.docker.compose.project={_name}"] }, all: true, TestContext.Current.CancellationToken);
        if (containers is not [var only])
            return null;
        var (inspect, _) = await Client.InspectContainerAsync(only.Id, TestContext.Current.CancellationToken);
        return inspect.Config?.Env?.FirstOrDefault(e => e.StartsWith("GREETING=", StringComparison.Ordinal))?["GREETING=".Length..];
    }

    [Fact]
    public async Task Another_program_sees_updates_and_restarts_the_stack_through_the_API()
    {
        var ct = TestContext.Current.CancellationToken;
        await PostAsync("/endpoints/1/stacks/create", "/endpoints/1/stacks/create", new() { ["Input.Name"] = _name, ["Input.Compose"] = Compose("hello"), ["deploy"] = "true" });
        await JobEndAsync();
        var stack = await _factory.Services.GetRequiredService<StackStore>().GetAsync(1, _name, ct);
        var token = await _factory.Services.GetRequiredService<StackTokens>().CreateAsync(stack!.Id, "program", canOperate: true, "admin", ct);

        using var program = _factory.CreateBrowser();
        program.DefaultRequestHeaders.Authorization = new("Bearer", token);
        async Task<System.Text.Json.JsonElement> StatusAsync() => System.Text.Json.JsonDocument.Parse(await program.GetStringAsync("/api/stack", ct)).RootElement;

        var status = await StatusAsync();
        Assert.Equal("running", status.GetProperty("state").GetString());
        var service = Assert.Single(status.GetProperty("services").EnumerateArray());
        Assert.Equal(("app", 1, 1), (service.GetProperty("name").GetString(), service.GetProperty("running").GetInt32(), service.GetProperty("containers").GetInt32()));
        // As the engine names it: Podman says docker.io/library/busybox:1.37.
        Assert.Contains(service.GetProperty("image").GetString(), (string[])[Image, $"docker.io/library/{Image}"]);

        foreach (var operation in (string[])["restart", "update"])
        {
            using var started = await program.PostAsync($"/api/stack/{operation}", null, ct);
            Assert.True(started.StatusCode == HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(ct));
            await JobEndAsync();
            var job = (await StatusAsync()).GetProperty("lastJob");
            Assert.Equal((operation, "succeeded"), (job.GetProperty("operation").GetString(), job.GetProperty("status").GetString()));
        }
        Assert.Equal("hello", await GreetingAsync());
    }

    private async Task<(string Id, IReadOnlyDictionary<string, Sockless.Port.Docker.Models.EndpointSettings> Networks)> NetworksAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var only = Assert.Single(await Client.ListContainersAsync(
            new Dictionary<string, string[]> { ["label"] = [$"com.docker.compose.project={_name}"] }, all: true, ct));
        return (only.Id, (await Client.InspectContainerAsync(only.Id, ct)).Container.NetworkSettings!.Networks!);
    }

    [Fact]
    public async Task Network_changes_of_a_container_reach_its_stacks_file_and_last_through_a_deploy()
    {
        var ct = TestContext.Current.CancellationToken;
        var files = _factory.Services.GetRequiredService<StackStore>().Files;
        async Task<string> FollowAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            return WebUtility.HtmlDecode(await _browser.GetStringAsync(response.Headers.Location!.OriginalString, ct));
        }
        async Task DeployAsync()
        {
            Assert.Equal(HttpStatusCode.Redirect, (await PostAsync($"/endpoints/1/stacks/{_name}", $"/endpoints/1/stacks/{_name}?handler=Run", new() { ["operation"] = "deploy" })).StatusCode);
            await JobEndAsync();
        }

        var outside = (await Client.CreateNetworkAsync(new Sockless.Port.Docker.Models.NetworkCreateRequest { Name = Outside, Driver = "bridge" }, ct)).Id;
        await PostAsync("/endpoints/1/stacks/create", "/endpoints/1/stacks/create", new()
        {
            ["Input.Name"] = _name,
            ["Input.Compose"] = $"services:\n  app:\n    image: {Image} # kept\n    command: [\"sleep\", \"600\"]\n    stop_grace_period: 1s\n",
            ["deploy"] = "true",
        });
        await JobEndAsync();

        // From the container's page: connected at once, and in the file.
        var (container, before) = await NetworksAsync();
        Assert.Equal([$"{_name}_default"], before.Keys);
        var page = $"/endpoints/1/containers/{container}";
        var html = await _browser.GetStringAsync(page, ct);
        Assert.Contains("Connect to a network", html);
        Assert.Contains("name=\"updateStack\"", html);
        var connected = await FollowAsync(await PostAsync(page, $"{page}?handler=ConnectNetwork",
            new() { ["network"] = outside, ["aliases"] = "greeter", ["updateStack"] = "true" }));
        Assert.Contains($"Connected {_name}-app-1 to {Outside}. Changed app in the compose file of {_name} too.", connected);
        var live = await NetworksAsync();
        Assert.Equal(container, live.Id);
        Assert.Contains("greeter", live.Networks[Outside].Aliases!);
        Assert.Contains("app", live.Networks[Outside].Aliases!);

        // The deployed file gives the same networks.
        await DeployAsync();
        var deployed = (await NetworksAsync()).Networks;
        Assert.Equal([Outside, $"{_name}_default"], deployed.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("greeter", deployed[Outside].Aliases!);

        // From the network's page: the default network goes, also after a deploy.
        container = (await NetworksAsync()).Id;
        var network = $"/endpoints/1/networks/{_name}_default";
        var disconnected = await FollowAsync(await PostAsync(network, $"{network}?handler=Disconnect", new() { ["container"] = container, ["updateStack"] = "true" }));
        Assert.Contains($"Disconnected {_name}-app-1 from {_name}_default. Changed app in the compose file", disconnected);
        await DeployAsync();
        Assert.Equal([Outside], (await NetworksAsync()).Networks.Keys);
        var file = (await files.ReadAsync(1, _name, ct))!.Compose;
        Assert.Contains("# kept", file);
        Assert.DoesNotContain("default", file);

        // Without the option the file stays, and the page says what happens to the change.
        container = (await NetworksAsync()).Id;
        page = $"/endpoints/1/containers/{container}";
        Assert.Contains($"Disconnected {_name}-app-1 from {Outside}.", await FollowAsync(await PostAsync(page, $"{page}?handler=DisconnectNetwork", new() { ["network"] = outside })));
        Assert.Equal(file, (await files.ReadAsync(1, _name, ct))!.Compose);
        Assert.Empty((await NetworksAsync()).Networks);
    }

    [Fact]
    public async Task A_stacks_network_gets_its_subnet_from_the_ranges_and_can_be_moved_to_another()
    {
        var ct = TestContext.Current.CancellationToken;
        var second = Random.Shared.Next(100, 190);
        async Task DeployAsync()
        {
            Assert.Equal(HttpStatusCode.Redirect, (await PostAsync($"/endpoints/1/stacks/{_name}", $"/endpoints/1/stacks/{_name}?handler=Run", new() { ["operation"] = "deploy" })).StatusCode);
            await JobEndAsync();
        }
        async Task<(string Id, string? Subnet)> NetworkAsync()
        {
            var network = (await Client.InspectNetworkAsync($"{_name}_default", ct)).Network;
            Assert.Single(network.Containers!);
            return (network.Id, Assert.Single(network.Ipam!.Config!).Subnet);
        }

        await PostAsync("/endpoints/1/settings", "/endpoints/1/settings?handler=Networks", new() { ["Ranges"] = $"10.{second}.0.0/16", ["Size"] = "26" });
        await PostAsync("/endpoints/1/stacks/create", "/endpoints/1/stacks/create", new()
        {
            ["Input.Name"] = _name,
            ["Input.Compose"] = $"services:\n  app:\n    image: {Image}\n    command: [\"sleep\", \"600\"]\n    stop_grace_period: 0s\n",
            ["deploy"] = "true",
        });
        Assert.Contains((await JobEndAsync()).Log, l => l.StartsWith($"The network {_name}_default gets 10.{second}.0.0/26", StringComparison.Ordinal));
        var first = await NetworkAsync();
        Assert.Equal($"10.{second}.0.0/26", first.Subnet);
        var container = (await NetworksAsync()).Id;

        // Deploying again keeps the network and the container, also when the ranges are gone.
        await DeployAsync();
        Assert.Equal(first, await NetworkAsync());
        await PostAsync("/endpoints/1/settings", "/endpoints/1/settings?handler=Networks", new() { ["Ranges"] = "", ["Size"] = "24" });
        await DeployAsync();
        Assert.Equal(first, await NetworkAsync());
        Assert.Equal(container, (await NetworksAsync()).Id);

        // Moved to another subnet, in the file too: the next deploy keeps the addresses.
        var edit = $"/endpoints/1/networks/{_name}_default/edit";
        var moved = await PostAsync(edit, edit, new() { ["Input.Subnet"] = $"10.{second}.9.0/24", ["UpdateStack"] = "true" });
        Assert.Equal(HttpStatusCode.Redirect, moved.StatusCode);
        Assert.Contains("Wrote the addresses into the compose file", WebUtility.HtmlDecode(await _browser.GetStringAsync(moved.Headers.Location!.OriginalString, ct)));
        Assert.Equal($"10.{second}.9.0/24", (await NetworkAsync()).Subnet);
        Assert.Equal(container, (await NetworksAsync()).Id);
        Assert.Contains("app", (await NetworksAsync()).Networks[$"{_name}_default"].Aliases!);
        Assert.Contains($"- subnet: 10.{second}.9.0/24\n", (await _factory.Services.GetRequiredService<StackStore>().Files.ReadAsync(1, _name, ct))!.Compose);
        await DeployAsync();
        Assert.Equal($"10.{second}.9.0/24", (await NetworkAsync()).Subnet);
    }

    [Fact]
    public async Task A_stack_is_deployed_reviewed_redeployed_and_removed_through_the_pages()
    {
        var ct = TestContext.Current.CancellationToken;
        var detailUrl = $"/endpoints/1/stacks/{_name}";

        var created = await PostAsync("/endpoints/1/stacks/create", "/endpoints/1/stacks/create", new()
        {
            ["Input.Name"] = _name, ["Input.Compose"] = Compose("hello"), ["deploy"] = "true",
        });
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        await JobEndAsync();
        Assert.Equal("hello", await GreetingAsync());

        var detail = await _browser.GetStringAsync(detailUrl, ct);
        Assert.Contains($"Deployed {_name}.", detail);
        Assert.Contains($"{_name}-app-1", detail);
        Assert.Contains("Running 1/1", detail);
        Assert.Contains($">{_name}</a>", await _browser.GetStringAsync("/endpoints/1/stacks", ct));

        // Update check of the stack's containers (Podman before 6.2 can't, and offers none).
        if (ImageUpdates.CanCheck(_factory.LocalEndpoint))
        {
            Assert.Contains("been checked since Sockless Port started", detail);
            var check = await PostAsync(detailUrl, $"{detailUrl}?handler=CheckUpdates", []);
            Assert.Equal(HttpStatusCode.Redirect, check.StatusCode);
            Assert.Contains("Checked 1 container:", await _browser.GetStringAsync(check.Headers.Location!.OriginalString, ct));

            // As if the registry had moved on: the stack and its list row say so.
            var container = Assert.Single(await Client.ListContainersAsync(
                new Dictionary<string, string[]> { ["label"] = [$"com.docker.compose.project={_name}"] }, all: true, ct));
            await _factory.Services.GetRequiredService<ImageUpdates>().CheckAsync(_factory.LocalEndpoint, Client, container.ImageId!,
                ["busybox@sha256:" + new string('0', 64)], Image, ct);
            var outdated = await _browser.GetStringAsync($"{detailUrl}?handler=Overview", ct);
            Assert.Contains("The registry has a newer image for the service", outdated);
            Assert.Contains(">Update available<", outdated);
            Assert.Contains(">Update available<", await _browser.GetStringAsync($"/endpoints/1/stacks?q={_name}", ct));
        }
        else
        {
            Assert.Contains("Podman 6.2 and later can", detail);
            Assert.DoesNotContain("handler=CheckUpdates", detail);
        }

        // Scanning the stack's images queues its one image, and the table links to its scan.
        Assert.Contains("handler=ScanImages", detail);
        var scan = await PostAsync(detailUrl, $"{detailUrl}?handler=ScanImages", []);
        Assert.Equal(HttpStatusCode.Redirect, scan.StatusCode);
        Assert.Contains("Queued 1 scan.", await _browser.GetStringAsync(scan.Headers.Location!.OriginalString, ct));
        Assert.Contains("/vulnerabilities\"", await _browser.GetStringAsync($"{detailUrl}?handler=Overview", ct));

        // Edit, review the diff, deploy what was reviewed.
        var review = await PostAsync($"{detailUrl}/editor", $"{detailUrl}/editor?handler=Review", new()
        {
            ["Input.Compose"] = Compose("bonjour"), ["Input.Env"] = "",
        });
        var reviewHtml = await review.Content.ReadAsStringAsync(ct);
        Assert.Contains("1 added, 1 removed", reviewHtml);
        Assert.Contains("GREETING: &quot;bonjour&quot;", reviewHtml);
        var reviewed = ReviewedField().Match(reviewHtml).Groups[1].Value;

        var deploy = await PostAsync($"{detailUrl}/editor", $"{detailUrl}/editor?handler=Deploy", new()
        {
            ["Input.Compose"] = Compose("bonjour"), ["Input.Env"] = "", ["Reviewed"] = reviewed,
        });
        Assert.Equal(HttpStatusCode.Redirect, deploy.StatusCode);
        await JobEndAsync();
        Assert.Equal("bonjour", await GreetingAsync());
        Assert.DoesNotContain("differ from what was deployed", await _browser.GetStringAsync(detailUrl, ct));

        // Stop and take down through the action forms.
        var stop = await PostAsync(detailUrl, $"{detailUrl}?handler=Run", new() { ["operation"] = "stop" });
        Assert.Equal(HttpStatusCode.Redirect, stop.StatusCode);
        await JobEndAsync();
        Assert.Contains("Stopped", await _browser.GetStringAsync($"{detailUrl}?handler=Overview", ct));

        await PostAsync(detailUrl, $"{detailUrl}?handler=Run", new() { ["operation"] = "down" });
        await JobEndAsync();
        Assert.Null(await GreetingAsync());

        // Removed: the page still shows how the removal went, then the stack is gone from the list.
        await PostAsync(detailUrl, $"{detailUrl}?handler=Run", new() { ["operation"] = "remove" });
        await JobEndAsync();
        var gone = await _browser.GetStringAsync(detailUrl, ct);
        Assert.Contains($"{_name} is gone", gone);
        Assert.DoesNotContain($">{_name}</a>", await _browser.GetStringAsync("/endpoints/1/stacks", ct));
    }

    [Fact]
    public async Task A_project_started_elsewhere_is_listed_as_external_and_can_be_adopted()
    {
        var ct = TestContext.Current.CancellationToken;
        var compose = _factory.Services.GetRequiredService<ComposeCli>();
        var elsewhere = Directory.CreateTempSubdirectory("sp-web-elsewhere").FullName;
        try
        {
            File.WriteAllText(Path.Combine(elsewhere, "compose.yaml"), Compose("outside"));
            var up = await compose.RunAsync(new ComposeRequest(_name, ["up", "--detach"], _factory.LocalEndpoint.Address, elsewhere), cancellationToken: ct);
            Assert.True(up.Succeeded, string.Join('\n', up.Output));

            var list = await _browser.GetStringAsync($"/endpoints/1/stacks?q={_name}", ct);
            Assert.Contains("External", list);
            Assert.Contains($"href=\"/endpoints/1/stacks/create?adopt={_name}\"", list);
            Assert.Contains("deployed outside Sockless Port", await _browser.GetStringAsync($"/endpoints/1/stacks/{_name}", ct));

            var adoptForm = await _browser.GetStringAsync($"/endpoints/1/stacks/create?adopt={_name}", ct);
            Assert.Contains("GREETING: &quot;outside&quot;", adoptForm);

            var adopted = await PostAsync($"/endpoints/1/stacks/create?adopt={_name}", $"/endpoints/1/stacks/create?adopt={_name}", new()
            {
                ["Input.Compose"] = Compose("outside"), ["Input.Env"] = "", ["deploy"] = "false",
            });
            Assert.Equal(HttpStatusCode.Redirect, adopted.StatusCode);
            var detail = await _browser.GetStringAsync($"/endpoints/1/stacks/{_name}", ct);
            Assert.Contains($"Adopted {_name}.", detail);
            Assert.Contains("Adopted", detail);
            Assert.Equal("outside", await GreetingAsync());
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [GeneratedRegex("name=\"Reviewed\" value=\"([0-9a-f]+)\"")]
    private static partial Regex ReviewedField();

    /// <summary>Sockless Gate from its form: every container works with files that are only in the compose file.</summary>
    [Fact]
    public async Task Sockless_gate_deploys_from_its_form_onto_existing_networks()
    {
        var ct = TestContext.Current.CancellationToken;
        var page = "/endpoints/1/templates/sockless-gate";
        await Client.CreateNetworkAsync(new() { Name = Outside, Driver = "bridge", Ipam = new() { Config = [new() { Subnet = "10.213.7.0/24" }] } }, ct);
        Assert.Contains(Outside, await _browser.GetStringAsync(page, ct));

        var saved = await PostAsync(page, page, new()
        {
            ["Name"] = _name, ["Form.Hostname"] = "gate.example.com", ["Form.LanRanges"] = "10.0.0.0/8",
            ["Form.EdgeNetwork"] = Outside, ["Form.EdgeAddress"] = "10.213.7.26", ["Form.Ports"] = "None",
        });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await _factory.Services.GetRequiredService<StackJobs>().StartAsync(_factory.LocalEndpoint, _name, StackOperation.Deploy);
        await JobEndAsync();

        var containers = await Client.ListContainersAsync(
            new Dictionary<string, string[]> { ["label"] = [$"com.docker.compose.project={_name}"] }, all: true, ct);
        string Id(string service) => containers.Single(c => c.Labels!["com.docker.compose.service"] == service).Id;
        var (traefik, _) = await Client.InspectContainerAsync(Id("traefik"), ct);
        Assert.Equal("10.213.7.26", traefik.NetworkSettings!.Networks![Outside].IpAddress);

        // Traefik read the file behind the link, and Gate answers through it.
        var answer = "";
        for (var i = 0; i < 180 && !answer.Contains("<html", StringComparison.OrdinalIgnoreCase); i++)
        {
            await Task.Delay(1000, ct);
            answer = await ExecAsync(Id("traefik"), "wget -qO- -T 5 --no-check-certificate --header 'Host: gate.example.com' https://10.213.7.26:8444/setup 2>&1");
        }
        Assert.Contains("Sockless Gate", answer);
        // The port for sites doesn't lead to it.
        Assert.Contains("404", await ExecAsync(Id("traefik"), "wget -O- -T 5 --no-check-certificate --header 'Host: gate.example.com' https://10.213.7.26/setup 2>&1"));
        // It also takes Gate's routes, which needs the key they share.
        var middlewares = await ExecAsync(Id("traefik"), "wget -qO- --header 'Host: traefik' http://127.0.0.1:8081/api/http/middlewares");
        Assert.Contains("lan-only@file", middlewares);
        Assert.DoesNotContain("\"disabled\"", middlewares);
        Assert.Contains("10.0.0.0/8", middlewares);
        // CrowdSec has the rules and the parser that came as configs.
        Assert.Contains("gate-refused", await ExecAsync(Id("crowdsec"), "ls /etc/crowdsec/parsers/s02-enrich"));
        Assert.Contains("name: strict-nextcloud", await ExecAsync(Id("crowdsec"), "cat /etc/crowdsec/acquis.yaml"));
    }

    /// <summary>Sockless Nexus from its form: it reaches its database, and answers on the proxy's network under the name the form gives.</summary>
    [Fact]
    public async Task Sockless_nexus_deploys_from_its_form_onto_the_proxys_network()
    {
        var ct = TestContext.Current.CancellationToken;
        var page = "/endpoints/1/templates/sockless-nexus";
        await Client.CreateNetworkAsync(new() { Name = Outside, Driver = "bridge" }, ct);
        Assert.Contains(Outside, await _browser.GetStringAsync(page, ct));

        var saved = await PostAsync(page, page, new()
        {
            ["Name"] = _name, ["Form.Hostname"] = "nexus.example.com", ["Form.ProxyNetwork"] = Outside, ["Form.Port"] = "",
        });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await _factory.Services.GetRequiredService<StackJobs>().StartAsync(_factory.LocalEndpoint, _name, StackOperation.Deploy);
        await JobEndAsync();

        var containers = await Client.ListContainersAsync(
            new Dictionary<string, string[]> { ["label"] = [$"com.docker.compose.project={_name}"] }, all: true, ct);
        var nexus = containers.Single(c => c.Labels!["com.docker.compose.service"] == "nexus").Id;
        var (inspected, _) = await Client.InspectContainerAsync(nexus, ct);
        Assert.Equal($"/{_name}-nexus-1", $"/{inspected.Name!.TrimStart('/')}");
        Assert.True(inspected.NetworkSettings!.Networks!.ContainsKey(Outside));

        // Its health check answers once the database is ready.
        var healthy = false;
        for (var i = 0; i < 120 && !healthy; i++)
        {
            await Task.Delay(1000, ct);
            healthy = (await Client.RunExecAsync(nexus, ["dotnet", "Sockless.Nexus.dll", "healthcheck"], cancellationToken: ct)).ExitCode == 0;
        }
        Assert.True(healthy);
    }

    private async Task<string> ExecAsync(string container, string script) =>
        (await Client.RunExecAsync(container, ["sh", "-c", script], cancellationToken: TestContext.Current.CancellationToken)).Stdout;
}
