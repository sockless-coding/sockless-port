using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Access;
using Sockless.Port.Audit;
using Sockless.Port.Engines;
using Sockless.Port.Stacks;

namespace Sockless.Port.Web.Tests;

/// <summary>The API for other programs and the tokens it takes, with no engine.</summary>
public sealed partial class StackApiTests : IDisposable
{
    private readonly PortFactory _factory = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    private Task<StackDefinition> CreateStackAsync(string name, StackKind kind = StackKind.Compose) =>
        _factory.Services.GetRequiredService<StackStore>().CreateAsync(1, name, new StackContent("services:\n  web:\n    image: nginx\n", ""), adopted: false, kind, Ct);

    private async Task<HttpResponseMessage> CallAsync(HttpMethod method, string path, string? token)
    {
        // Another program has no session and no antiforgery token.
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _factory.CreateBrowser().SendAsync(request, Ct);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string stack, string handler, Dictionary<string, string> fields)
    {
        var page = $"/endpoints/1/stacks/{stack}/api";
        return await browser.PostAsync($"{page}?handler={handler}", PortFactory.Form(await PortFactory.GetAntiforgeryTokenAsync(browser, page), fields), Ct);
    }

    private Task<AuditPage> AuditAsync() => _factory.Services.GetRequiredService<AuditLog>().QueryAsync(new AuditQuery(), Ct);

    [Fact]
    public async Task A_token_is_shown_once_and_works_for_its_own_stack_until_removed()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<EndpointOffline>();
        var gate = await CreateStackAsync("gate");
        await CreateStackAsync("other");

        var created = await PostAsync(browser, "gate", "Create", new() { ["Name"] = "Sockless Gate", ["MayOperate"] = "true" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Contains("no-store", created.Headers.CacheControl?.ToString());
        var token = TokenPattern().Match(await created.Content.ReadAsStringAsync(Ct)).Value;
        Assert.Equal(68, token.Length);
        Assert.DoesNotContain(token, await browser.GetStringAsync("/endpoints/1/stacks/gate/api", Ct));

        var answer = await CallAsync(HttpMethod.Get, "/api/stack", token);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var status = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal("gate", status.GetProperty("name").GetString());
        Assert.Equal("unknown", status.GetProperty("state").GetString());
        Assert.Equal("The engine is offline.", status.GetProperty("problem").GetString());
        Assert.True(status.GetProperty("canOperate").GetBoolean());

        var tokens = _factory.Services.GetRequiredService<StackTokens>();
        var stored = Assert.Single(await tokens.ListAsync(gate.Id, Ct));
        Assert.NotNull(stored.LastUsedAt);
        Assert.DoesNotContain(token, stored.Hash);

        await PostAsync(browser, "gate", "Remove", new() { ["tokenId"] = stored.Id.ToString() });
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, "/api/stack", token)).StatusCode);

        var audit = await AuditAsync();
        Assert.Contains(audit.Entries, e => e.Action == "Stacks: create API token" && e.Target == "gate: Sockless Gate");
        Assert.Contains(audit.Entries, e => e.Action == "Stacks: remove API token" && e.Target == "gate: Sockless Gate");
        Assert.DoesNotContain(audit.Entries, e => $"{e.Target} {e.Detail}".Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_a_valid_token_nothing_is_answered_and_it_is_audited()
    {
        await _factory.CreateSignedInBrowserAsync();
        await CreateStackAsync("gate");
        foreach (var token in (string?[])[null, "", "spt_", $"spt_{new string('0', 64)}", $"xyz_{new string('0', 64)}"])
        {
            foreach (var (method, path) in ((HttpMethod, string)[])[(HttpMethod.Get, "/api/stack"), (HttpMethod.Post, "/api/stack/update"), (HttpMethod.Post, "/api/stack/restart")])
            {
                var answer = await CallAsync(method, path, token);
                Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
                Assert.Equal("application/json", answer.Content.Headers.ContentType?.MediaType);
                Assert.DoesNotContain("gate", await answer.Content.ReadAsStringAsync(Ct));
            }
        }
        Assert.Contains((await AuditAsync()).Entries, e => e.Action == "Stacks: API" && e.Outcome == AuditOutcome.Denied);
    }

    [Fact]
    public async Task Only_a_token_that_may_operate_starts_something()
    {
        await _factory.CreateSignedInBrowserAsync();
        await _factory.WaitForStateAsync<EndpointOffline>();
        var stack = await CreateStackAsync("gate");
        var tokens = _factory.Services.GetRequiredService<StackTokens>();
        var reader = await tokens.CreateAsync(stack.Id, "reader", canOperate: false, "admin", Ct);
        var changer = await tokens.CreateAsync(stack.Id, "changer", canOperate: true, "admin", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, (await CallAsync(HttpMethod.Post, "/api/stack/update", reader)).StatusCode);
        var refused = await CallAsync(HttpMethod.Post, "/api/stack/update", changer);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("The engine is offline", await refused.Content.ReadAsStringAsync(Ct));
        Assert.NotEqual(HttpStatusCode.Accepted, (await CallAsync(HttpMethod.Post, "/api/stack/down", changer)).StatusCode);

        var audit = await AuditAsync();
        Assert.Contains(audit.Entries, e => e is { Action: "Stacks: update", UserName: "token reader", Outcome: AuditOutcome.Denied, Target: "gate" });
        Assert.Contains(audit.Entries, e => e is { Action: "Stacks: update", UserName: "token changer", Outcome: AuditOutcome.Failed, Target: "gate" });
    }

    [Fact]
    public async Task Names_are_needed_and_unique_and_tokens_go_with_their_stack()
    {
        var browser = await _factory.CreateSignedInBrowserAsync();
        var stack = await CreateStackAsync("gate");
        Assert.Contains("Enter a name", await (await PostAsync(browser, "gate", "Create", new() { ["Name"] = " " })).Content.ReadAsStringAsync(Ct));
        await PostAsync(browser, "gate", "Create", new() { ["Name"] = "one" });
        Assert.Contains("already has a token named", await (await PostAsync(browser, "gate", "Create", new() { ["Name"] = "ONE" })).Content.ReadAsStringAsync(Ct));

        var tokens = _factory.Services.GetRequiredService<StackTokens>();
        var token = await tokens.CreateAsync(stack.Id, "two", canOperate: false, "admin", Ct);
        await _factory.Services.GetRequiredService<StackStore>().DeleteAsync(1, "gate", Ct);
        Assert.Null(await tokens.FindAsync(token, Ct));
    }

    [Fact]
    public async Task Viewers_cannot_see_or_make_tokens()
    {
        var admin = await _factory.CreateSignedInBrowserAsync();
        await CreateStackAsync("gate");
        await PortFactory.CreateUserAsync(admin, "vera", "correct horse battery", EndpointRole.Viewer);
        var viewer = await _factory.SignInAsync("vera", "correct horse battery");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/endpoints/1/stacks/gate/api", Ct)).StatusCode);
        Assert.DoesNotContain("/endpoints/1/stacks/gate/api", await viewer.GetStringAsync("/endpoints/1/stacks/gate", Ct));
    }

    [GeneratedRegex("spt_[0-9a-f]{64}")]
    private static partial Regex TokenPattern();
}
