using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Access;
using Sockless.Port.Audit;
using Sockless.Port.Data;

namespace Sockless.Port.Web.Tests;

public sealed partial class PasskeyTests : IDisposable
{
    private const string Page = "/account/passkeys";
    private const string Login = "/account/login";
    private const string AnnPassword = "a password for ann";

    private readonly PortFactory _factory = new();
    private readonly FakePhone _phone = new();
    private HttpClient _admin = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _phone.Dispose();
        _factory.Dispose();
    }

    private async Task<HttpClient> AnnAsync()
    {
        _admin = await _factory.CreateSignedInBrowserAsync();
        await PortFactory.CreateUserAsync(_admin, "ann", AnnPassword, EndpointRole.None);
        return await _factory.SignInAsync("ann", AnnPassword);
    }

    private async Task<T> QueryAsync<T>(Func<PortDbContext, Task<T>> query)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<PortDbContext>());
    }

    private Task<int> CountAsync() => QueryAsync(db => db.Set<IdentityUserPasskey<string>>().CountAsync(Ct));

    /// <summary>A browser says where a form comes from, and the server compares that with what the phone signed.</summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, string page, string handler, Dictionary<string, string> fields)
    {
        var token = await PortFactory.GetAntiforgeryTokenAsync(browser, page);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{page}?handler={handler}") { Content = PortFactory.Form(token, fields) };
        request.Headers.Add("Origin", "http://localhost");
        return await browser.SendAsync(request, Ct);
    }

    private static Task<string> TextAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);

    private async Task<HttpResponseMessage> AddAsync(HttpClient browser, string password = AnnPassword)
    {
        var html = await TextAsync(await SendAsync(browser, Page, "Start", new() { ["password"] = password }));
        var options = WebUtility.HtmlDecode(OptionsPattern().Match(html).Groups[1].Value);
        Assert.Contains("\"userVerification\":\"required\"", options);
        return await SendAsync(browser, Page, "Add", new() { ["credential"] = _phone.Create(options), ["name"] = "My phone" });
    }

    private async Task<HttpResponseMessage> SignInAsync(HttpClient browser, string returnUrl = "")
    {
        var options = await TextAsync(await SendAsync(browser, Login, "PasskeyOptions", []));
        return await SendAsync(browser, Login, "Passkey", new() { ["credential"] = _phone.Get(options), ["ReturnUrl"] = returnUrl });
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpClient browser)
    {
        Assert.Contains("That passkey doesn&#x27;t work here", await TextAsync(response));
        Assert.Contains(Login, (await browser.GetAsync("/account", Ct)).Headers.Location?.ToString());
    }

    [Fact]
    public async Task A_passkey_signs_in_without_the_password()
    {
        var ann = await AnnAsync();
        Assert.Equal(Page, (await AddAsync(ann)).Headers.Location?.ToString());
        Assert.Contains("My phone", await ann.GetStringAsync(Page, Ct));

        var browser = _factory.CreateBrowser();
        Assert.Equal("/account", (await SignInAsync(browser, "/account")).Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/account", Ct)).StatusCode);
        Assert.Equal("/", (await SignInAsync(_factory.CreateBrowser(), "https://example.com/")).Headers.Location?.ToString());

        var audit = await QueryAsync(db => db.AuditEntries.OrderBy(e => e.Id).ToListAsync(Ct));
        Assert.Single(audit, e => e is { Action: "Account: add passkey", Target: "My phone", Outcome: AuditOutcome.Succeeded });
        Assert.Contains(audit, e => e.Action == "Account: sign in" && e.Detail == "Passkey: My phone");
    }

    [Fact]
    public async Task Adding_and_removing_needs_the_password()
    {
        var ann = await AnnAsync();
        Assert.DoesNotContain("data-options=", await TextAsync(await SendAsync(ann, Page, "Start", new() { ["password"] = "wrong" })));
        // Without the step that asks for the password, nothing can be added.
        var made = _phone.Create("""{"user":{"id":"AAAA"},"challenge":"AAAA"}""");
        Assert.Contains("was not added", await TextAsync(await SendAsync(ann, Page, "Add", new() { ["credential"] = made })));
        Assert.Equal(0, await CountAsync());

        await AddAsync(ann);
        var id = string.Concat(IdPattern().Match(await ann.GetStringAsync(Page, Ct)).Groups.Values.Skip(1).Select(g => g.Value));
        Assert.NotEmpty(id);
        await SendAsync(ann, Page, $"Remove&id={id}", new() { ["password"] = "wrong" });
        Assert.Equal(1, await CountAsync());
        Assert.Equal(Page, (await SendAsync(ann, Page, $"Remove&id={id}", new() { ["password"] = AnnPassword })).Headers.Location?.ToString());
        Assert.Equal(0, await CountAsync());
        var other = _factory.CreateBrowser();
        await AssertRefusedAsync(await SignInAsync(other), other);
    }

    [Theory]
    [InlineData("no fingerprint")]
    [InlineData("another site")]
    [InlineData("disabled")]
    [InlineData("locked")]
    [InlineData("no password")]
    public async Task It_is_refused(string why)
    {
        await AddAsync(await AnnAsync());
        switch (why)
        {
            case "no fingerprint": _phone.Verifies = false; break;
            case "another site": _phone.Origin = "http://example.com"; break;
            case "disabled": await QueryAsync(db => db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.IsDisabled, true), Ct)); break;
            case "locked": await QueryAsync(db => db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, DateTimeOffset.UtcNow.AddMinutes(5)), Ct)); break;
            case "no password": await QueryAsync(db => db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, (string?)null), Ct)); break;
        }

        var browser = _factory.CreateBrowser();
        await AssertRefusedAsync(await SignInAsync(browser), browser);
    }

    [Fact]
    public async Task An_answer_works_only_in_the_browser_that_asked()
    {
        await AddAsync(await AnnAsync());
        var options = await TextAsync(await SendAsync(_factory.CreateBrowser(), Login, "PasskeyOptions", []));
        var browser = _factory.CreateBrowser();
        await AssertRefusedAsync(await SendAsync(browser, Login, "Passkey", new() { ["credential"] = _phone.Get(options) }), browser);
        await AssertRefusedAsync(await SendAsync(browser, Login, "Passkey", new() { ["credential"] = "nonsense" }), browser);
    }

    [Fact]
    public async Task A_new_password_from_an_administrator_removes_them()
    {
        await AddAsync(await AnnAsync());
        var id = await QueryAsync(db => db.Users.Where(u => u.UserName == "ann").Select(u => u.Id).SingleAsync(Ct));
        await SendAsync(_admin, $"/users/{id}", "Password", new() { ["Password"] = "another long password" });
        Assert.Equal(0, await CountAsync());
    }

    [Fact]
    public async Task Without_a_password_there_are_none()
    {
        var ann = await AnnAsync();
        await QueryAsync(db => db.Users.Where(u => u.UserName == "ann").ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, (string?)null), Ct));
        Assert.Equal("/account", (await ann.GetAsync(Page, Ct)).Headers.Location?.ToString());
    }

    [Fact]
    public async Task The_page_needs_a_signed_in_user()
    {
        await _factory.CreateSignedInBrowserAsync();
        Assert.Contains(Login, (await _factory.CreateBrowser().GetAsync(Page, Ct)).Headers.Location?.ToString());
    }

    [GeneratedRegex("data-options=\"([^\"]+)\"")]
    private static partial Regex OptionsPattern();

    [GeneratedRegex("id=([A-Za-z0-9_-]+)&amp;handler=Remove|handler=Remove&amp;id=([A-Za-z0-9_-]+)")]
    private static partial Regex IdPattern();
}
