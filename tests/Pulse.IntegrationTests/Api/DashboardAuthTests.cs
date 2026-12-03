extern alias api;

using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Pulse.Core.Retention;
using Pulse.Data;
using Pulse.IntegrationTests.Infrastructure;
using GitHubSignIn = api::Pulse.Api.Auth.GitHubSignIn;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Dashboard sign-in end to end (decision 0015): the real OAuth handler against a
/// fake GitHub, server-side sessions with rotation and expiry, CSRF defences and
/// response headers.
/// </summary>
public sealed class DashboardAuthTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string LocalDashboard = "http://localhost:3000";
    private const string SessionCookie = "pulse-session";
    private const long OctocatId = 583231;

    private readonly FakeGitHub _github = new();
    private readonly FakeTimeProvider _time = new(DataTestHost.DefaultNow);
    private TestDatabase _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await TestDatabase.CreateAsync(infrastructure);

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        _github.Dispose();
    }

    [Fact]
    public async Task SigningIn_CreatesTheUserWithAPersonalOrganisationAndProject()
    {
        await using var app = await CreateAppAsync();
        var browser = Browser(app);

        using var start = await browser.GetAsync("/auth/github?returnUrl=%2Ftraces", Ct);
        start.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var authorize = start.Headers.Location!;
        authorize.GetLeftPart(UriPartial.Path).ShouldBe(FakeGitHub.AuthorizeEndpoint.AbsoluteUri);
        var query = QueryHelpers.ParseQuery(authorize.Query);
        query["client_id"].ToString().ShouldBe(FakeGitHub.ClientId);
        query["redirect_uri"].ToString().ShouldBe($"{LocalDashboard}/auth/github/callback");
        query["code_challenge_method"].ToString().ShouldBe("S256");
        query["scope"].ToString().ShouldBeEmpty(); // the public profile needs no scope
        browser.LastSetCookies.ShouldNotBeEmpty(); // OAuth correlation and PKCE cookies
        browser.LastSetCookies.ShouldAllBe(c => c.Contains("; secure", StringComparison.OrdinalIgnoreCase)); // even over local http

        using var callback = await CallbackAsync(browser, query["state"].ToString());
        callback.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        callback.Headers.Location!.OriginalString.ShouldBe("/traces");
        var cookie = browser.LastSetCookies.Single(c => c.StartsWith(SessionCookie + "=", StringComparison.Ordinal)).ToLowerInvariant();
        cookie.ShouldContain("httponly");
        cookie.ShouldContain("samesite=lax");
        cookie.ShouldContain("path=/");
        cookie.ShouldContain("; secure"); // Chrome, Edge and Firefox accept Secure cookies on http://localhost

        var exchange = _github.TokenRequests.ShouldHaveSingleItem();
        exchange["redirect_uri"].ShouldBe($"{LocalDashboard}/auth/github/callback");
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(exchange["code_verifier"])));
        challenge.ShouldBe(query["code_challenge"].ToString()); // PKCE

        var me = await MeAsync(browser);
        me.GetProperty("user").GetProperty("login").GetString().ShouldBe("octocat");
        me.GetProperty("user").GetProperty("avatarUrl").GetString().ShouldStartWith("https://avatars.githubusercontent.com/");
        var organization = me.GetProperty("organizations").EnumerateArray().ShouldHaveSingleItem();
        organization.GetProperty("name").GetString().ShouldBe("octocat");
        organization.GetProperty("role").GetString().ShouldBe("owner");
        var project = organization.GetProperty("projects").EnumerateArray().ShouldHaveSingleItem();
        project.GetProperty("slug").GetString().ShouldBe("default");
        project.GetProperty("retentionDays").GetInt32().ShouldBe(RetentionPolicy.DefaultDays);
    }

    [Fact]
    public async Task SigningInAgain_RefreshesTheProfileWithoutCreatingASecondOrganisation()
    {
        await using var app = await CreateAppAsync();
        using (await SignInAsync(Browser(app)))
        {
        }

        _github.ProfileJson = FakeGitHub.Profile(OctocatId, "octocat-renamed", name: "Mona");
        var browser = Browser(app);
        using (await SignInAsync(browser))
        {
        }

        var me = await MeAsync(browser);
        me.GetProperty("user").GetProperty("login").GetString().ShouldBe("octocat-renamed");
        me.GetProperty("user").GetProperty("name").GetString().ShouldBe("Mona");
        me.GetProperty("organizations").GetArrayLength().ShouldBe(1);
        (await CountAsync(app, db => db.Users)).ShouldBe(1);
        (await CountAsync(app, db => db.Organizations)).ShouldBe(1);
    }

    [Fact]
    public async Task EverySignIn_IssuesANewSessionAndRevokesThePresentedOne()
    {
        await using var app = await CreateAppAsync();
        var browser = Browser(app);
        var planted = new string('A', 43); // an attacker-chosen session id (fixation)
        browser.SetCookie(SessionCookie, planted);

        using (await SignInAsync(browser))
        {
        }

        var first = browser.Cookies[SessionCookie];
        first.ShouldNotBe(planted);

        using (await SignInAsync(browser))
        {
        }

        var second = browser.Cookies[SessionCookie];
        second.ShouldNotBe(first);
        (await MeStatusAsync(app, first)).ShouldBe(HttpStatusCode.Unauthorized);
        (await MeStatusAsync(app, second)).ShouldBe(HttpStatusCode.OK);
        (await CountAsync(app, db => db.Sessions)).ShouldBe(1);
    }

    [Fact]
    public async Task SigningOut_NeedsACsrfTokenAndEndsTheSessionAtOnce()
    {
        await using var app = await CreateAppAsync();
        var browser = Browser(app);
        using (await SignInAsync(browser))
        {
        }

        var session = browser.Cookies[SessionCookie];
        using (var refused = await SignOutAsync(browser, csrf: null))
        {
            await ShouldBeProblemAsync(refused, HttpStatusCode.Forbidden, "csrf_rejected");
        }

        (await MeStatusAsync(app, session)).ShouldBe(HttpStatusCode.OK);

        var csrf = await CsrfTokenAsync(browser);
        using (var signedOut = await SignOutAsync(browser, csrf))
        {
            signedOut.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        browser.Cookies.ShouldNotContainKey(SessionCookie);
        (await MeStatusAsync(app, session)).ShouldBe(HttpStatusCode.Unauthorized); // a copied cookie is dead too
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task RequestsFromOtherSites_AreRefusedEvenWithAValidToken(string fetchSite)
    {
        await using var app = await CreateAppAsync();
        var browser = Browser(app);
        using (await SignInAsync(browser))
        {
        }

        var csrf = await CsrfTokenAsync(browser);
        using (var refused = await SignOutAsync(browser, csrf, fetchSite))
        {
            await ShouldBeProblemAsync(refused, HttpStatusCode.Forbidden, "csrf_rejected");
        }

        using var allowed = await SignOutAsync(browser, csrf, "same-origin");
        allowed.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task ACsrfToken_OnlyWorksForTheBrowserItWasIssuedTo()
    {
        await using var app = await CreateAppAsync();
        var alice = Browser(app);
        using (await SignInAsync(alice))
        {
        }

        var alicesToken = await CsrfTokenAsync(alice);

        _github.ProfileJson = FakeGitHub.Profile(1, "mallory");
        var mallory = Browser(app);
        using (await SignInAsync(mallory))
        {
        }

        _ = await CsrfTokenAsync(mallory);
        using var refused = await SignOutAsync(mallory, alicesToken);
        await ShouldBeProblemAsync(refused, HttpStatusCode.Forbidden, "csrf_rejected");
    }

    [Fact]
    public async Task ACsrfToken_DiesWithItsSession()
    {
        await using var app = await CreateAppAsync();
        var browser = Browser(app);
        using (var anonymous = await browser.GetAsync("/auth/csrf", Ct))
        {
            await ShouldBeProblemAsync(anonymous, HttpStatusCode.Unauthorized, "not_signed_in");
        }

        using (await SignInAsync(browser))
        {
        }

        var first = await CsrfTokenAsync(browser);
        (await CsrfTokenAsync(browser)).ShouldBe(first); // stable for the session

        using (await SignInAsync(browser))
        {
        }

        var second = await CsrfTokenAsync(browser);
        second.ShouldNotBe(first);
        using (var stale = await SignOutAsync(browser, first))
        {
            await ShouldBeProblemAsync(stale, HttpStatusCode.Forbidden, "csrf_rejected");
        }

        using var signedOut = await SignOutAsync(browser, second);
        signedOut.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Sessions_ExpireAfterAWeekWithoutUseAndAMonthAfterSignIn()
    {
        await using var app = await CreateAppAsync();
        var active = Browser(app);
        var idle = Browser(app);
        using (await SignInAsync(active))
        using (await SignInAsync(idle))
        {
        }

        _time.Advance(TimeSpan.FromDays(6));
        (await MeStatusAsync(active)).ShouldBe(HttpStatusCode.OK);

        _time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        (await MeStatusAsync(idle)).ShouldBe(HttpStatusCode.Unauthorized);
        (await MeStatusAsync(active)).ShouldBe(HttpStatusCode.OK);

        for (var week = 0; week < 3; week++)
        {
            _time.Advance(TimeSpan.FromDays(6)); // used regularly: days 13, 19 and 25
            (await MeStatusAsync(active)).ShouldBe(HttpStatusCode.OK);
        }

        _time.Advance(TimeSpan.FromDays(5)); // 30 days and a minute after sign-in
        (await MeStatusAsync(active)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task EachUser_SeesOnlyTheirOwnOrganisation()
    {
        await using var app = await CreateAppAsync();
        var octocat = Browser(app);
        using (await SignInAsync(octocat))
        {
        }

        _github.ProfileJson = FakeGitHub.Profile(2, "hubot");
        var hubot = Browser(app);
        using (await SignInAsync(hubot))
        {
        }

        OrganisationNames(await MeAsync(octocat)).ShouldBe(["octocat"]);
        OrganisationNames(await MeAsync(hubot)).ShouldBe(["hubot"]);
    }

    [Fact]
    public async Task AnAllowList_KeepsEveryoneElseOut()
    {
        await using var app = await CreateAppAsync(("Pulse:Auth:AllowedLogins:0", "hubot"));
        var browser = Browser(app);

        using var callback = await SignInAsync(browser);

        callback.Headers.Location!.OriginalString.ShouldBe("/sign-in?error=not_allowed");
        browser.Cookies.ShouldNotContainKey(SessionCookie);
        (await CountAsync(app, db => db.Users)).ShouldBe(0);
    }

    [Fact]
    public async Task ACallbackStartedInAnotherBrowser_SignsNobodyIn()
    {
        await using var app = await CreateAppAsync();
        using var start = await Browser(app).GetAsync("/auth/github", Ct);
        var state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString();

        var victim = Browser(app); // login CSRF: the victim's browser has no correlation cookie for this state
        using var callback = await CallbackAsync(victim, state);

        callback.Headers.Location!.OriginalString.ShouldBe("/sign-in?error=sign_in_failed");
        victim.Cookies.ShouldNotContainKey(SessionCookie);
        _github.TokenRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CancellingAtGitHub_ReturnsToTheSignInPage()
    {
        await using var app = await CreateAppAsync();
        var browser = Browser(app);
        using var start = await browser.GetAsync("/auth/github", Ct);
        var state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString();

        using var callback = await browser.GetAsync($"/auth/github/callback?error=access_denied&state={Uri.EscapeDataString(state)}", Ct);

        callback.Headers.Location!.OriginalString.ShouldBe("/sign-in?error=access_denied");
        browser.Cookies.ShouldNotContainKey(SessionCookie);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}", "github_unavailable")]
    [InlineData(HttpStatusCode.OK, """{"id":"583231","login":"octocat"}""", "github_profile_invalid")]
    [InlineData(HttpStatusCode.OK, """{"id":583231,"login":"<script>"}""", "github_profile_invalid")]
    [InlineData(HttpStatusCode.OK, "not json", "github_profile_invalid")]
    public async Task AProfileGitHubCannotDeliver_EndsOnTheSignInPage(HttpStatusCode status, string profile, string code)
    {
        await using var app = await CreateAppAsync();
        _github.ProfileStatus = status;
        _github.ProfileJson = profile;
        var browser = Browser(app);

        using var callback = await SignInAsync(browser);

        callback.Headers.Location!.OriginalString.ShouldBe($"/sign-in?error={code}");
        browser.Cookies.ShouldNotContainKey(SessionCookie);
        (await CountAsync(app, db => db.Users)).ShouldBe(0);
    }

    [Theory]
    [InlineData("//evil.example/steal")]
    [InlineData("https://evil.example/")]
    [InlineData("/\\evil.example")]
    public async Task ReturnUrlsOutsideTheDashboard_BecomeTheHomePage(string returnUrl)
    {
        await using var app = await CreateAppAsync();

        using var callback = await SignInAsync(Browser(app), returnUrl);

        callback.Headers.Location!.OriginalString.ShouldBe("/");
    }

    [Fact]
    public async Task WithoutAGitHubApp_SignInIsReportedAsUnavailable()
    {
        await using var app = await CreateAppAsync(("Pulse:Auth:GitHub:ClientId", null), ("Pulse:Auth:GitHub:ClientSecret", null));
        var browser = Browser(app);

        using (var providers = await browser.GetAsync("/auth/providers", Ct))
        {
            (await providers.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("github").GetBoolean().ShouldBeFalse();
        }

        using (var start = await browser.GetAsync("/auth/github", Ct))
        {
            await ShouldBeProblemAsync(start, HttpStatusCode.NotFound, "github_sign_in_disabled");
        }

        using var me = await browser.GetAsync("/v1/me", Ct);
        await ShouldBeProblemAsync(me, HttpStatusCode.Unauthorized, "not_signed_in");
    }

    [Fact]
    public async Task AnHttpsDashboard_GetsSecureHostOnlyCookiesAndHsts()
    {
        await using var app = await CreateAppAsync(("Pulse:Auth:PublicUrl", "https://pulse.example.com"));
        var browser = Browser(app);

        using var start = await browser.GetAsync("/auth/github", Ct);
        var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query);
        query["redirect_uri"].ToString().ShouldBe("https://pulse.example.com/auth/github/callback");
        start.Headers.GetValues("Strict-Transport-Security").ShouldHaveSingleItem().ShouldStartWith("max-age=");
        browser.LastSetCookies.ShouldNotBeEmpty();
        browser.LastSetCookies.ShouldAllBe(c => c.Contains("secure", StringComparison.OrdinalIgnoreCase));

        using var callback = await CallbackAsync(browser, query["state"].ToString());
        var session = browser.LastSetCookies.Single(c => c.StartsWith("__Host-pulse-session=", StringComparison.Ordinal));
        session.ShouldContain("secure", Case.Insensitive);
        session.ShouldNotContain("domain=", Case.Insensitive);
        (await MeAsync(browser)).GetProperty("user").GetProperty("login").GetString().ShouldBe("octocat");
    }

    [Fact]
    public async Task ApiResponses_ForbidCachingFramingAndSniffing()
    {
        await using var app = await CreateAppAsync();

        using var response = await Browser(app).GetAsync("/v1/me", Ct);

        await ShouldBeProblemAsync(response, HttpStatusCode.Unauthorized, "not_signed_in");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        Header(response, "X-Content-Type-Options").ShouldBe("nosniff");
        Header(response, "X-Frame-Options").ShouldBe("DENY");
        Header(response, "Content-Security-Policy").ShouldBe("default-src 'none'; frame-ancestors 'none'");
        Header(response, "Referrer-Policy").ShouldBe("no-referrer");
        response.Headers.Contains("Strict-Transport-Security").ShouldBeFalse(); // a local http dashboard
    }

    [Theory]
    [InlineData("Pulse:Auth:PublicUrl", "http://pulse.example.com", "must use https")]
    [InlineData("Pulse:Auth:PublicUrl", "https://pulse.example.com/dashboard", "must be an origin")]
    [InlineData("Pulse:Auth:GitHub:ClientSecret", "", "ClientSecret is required")]
    [InlineData("Pulse:Auth:GitHub:TokenEndpoint", "http://github.example/token", "absolute https URL")]
    public async Task UnsafeSettings_StopTheApiFromStarting(string key, string value, string error)
    {
        await using var app = Factory(("Pulse:Auth:PublicUrl", "https://pulse.example.com"), (key, value));

        Should.Throw<OptionsValidationException>(() => app.CreateClient()).Message.ShouldContain(error);
    }

    private PulseAppFactory<api::Program> Factory(params (string Key, string? Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            ["Pulse:Redis:KeyPrefix"] = $"test-{Guid.NewGuid():N}:",
            ["Pulse:Auth:PublicUrl"] = LocalDashboard,
            ["Pulse:Auth:GitHub:ClientId"] = FakeGitHub.ClientId,
            ["Pulse:Auth:GitHub:ClientSecret"] = FakeGitHub.ClientSecret,
            ["Pulse:Auth:GitHub:AuthorizationEndpoint"] = FakeGitHub.AuthorizeEndpoint.AbsoluteUri,
            ["Pulse:Auth:GitHub:TokenEndpoint"] = FakeGitHub.TokenEndpoint.AbsoluteUri,
            ["Pulse:Auth:GitHub:UserInformationEndpoint"] = FakeGitHub.UserEndpoint.AbsoluteUri,
        };
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        return new PulseAppFactory<api::Program>(settings, services =>
        {
            services.AddSingleton<TimeProvider>(_time);
            services.PostConfigure<OAuthOptions>(
                GitHubSignIn.SchemeName,
                options => options.Backchannel = new HttpClient(_github, disposeHandler: false));
        });
    }

    private async Task<PulseAppFactory<api::Program>> CreateAppAsync(params (string Key, string? Value)[] overrides)
    {
        var app = Factory(overrides);
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseMigrator>().MigrateAsync(Ct);
        return app;
    }

    private static TestBrowser Browser(PulseAppFactory<api::Program> app) =>
        new(app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false }));

    private static async Task<HttpResponseMessage> SignInAsync(TestBrowser browser, string returnUrl = "/")
    {
        using var start = await browser.GetAsync($"/auth/github?returnUrl={Uri.EscapeDataString(returnUrl)}", Ct);
        start.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        return await CallbackAsync(browser, QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString());
    }

    private static Task<HttpResponseMessage> CallbackAsync(TestBrowser browser, string state) =>
        browser.GetAsync($"/auth/github/callback?code={FakeGitHub.Code}&state={Uri.EscapeDataString(state)}", Ct);

    private static async Task<JsonElement> MeAsync(TestBrowser browser)
    {
        using var response = await browser.GetAsync("/v1/me", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<HttpStatusCode> MeStatusAsync(TestBrowser browser)
    {
        using var response = await browser.GetAsync("/v1/me", Ct);
        return response.StatusCode;
    }

    private static Task<HttpStatusCode> MeStatusAsync(PulseAppFactory<api::Program> app, string sessionToken)
    {
        var browser = Browser(app);
        browser.SetCookie(SessionCookie, sessionToken);
        return MeStatusAsync(browser);
    }

    private static async Task<string> CsrfTokenAsync(TestBrowser browser)
    {
        using var response = await browser.GetAsync("/auth/csrf", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;
    }

    private static Task<HttpResponseMessage> SignOutAsync(TestBrowser browser, string? csrf, string fetchSite = "same-origin") =>
        browser.SendAsync(
            HttpMethod.Post,
            "/auth/sign-out",
            request =>
            {
                request.Headers.Add("Sec-Fetch-Site", fetchSite);
                if (csrf is not null)
                {
                    request.Headers.Add("X-CSRF-Token", csrf);
                }
            },
            Ct);

    private static async Task ShouldBeProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe(code);
    }

    private static string Header(HttpResponseMessage response, string name) => response.Headers.GetValues(name).ShouldHaveSingleItem();

    private static string?[] OrganisationNames(JsonElement me) =>
        [.. me.GetProperty("organizations").EnumerateArray().Select(o => o.GetProperty("name").GetString())];

    private static async Task<int> CountAsync<T>(PulseAppFactory<api::Program> app, Func<PulseDbContext, IQueryable<T>> table)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await table(scope.ServiceProvider.GetRequiredService<PulseDbContext>()).CountAsync(Ct);
    }
}
