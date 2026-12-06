extern alias api;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Pulse.Data;
using GitHubSignIn = api::Pulse.Api.Auth.GitHubSignIn;

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>
/// The API with GitHub sign-in pointed at <see cref="FakeGitHub"/>, for tests that
/// need several signed-in users. Sign-ins run one at a time (the fake GitHub
/// answers with one profile at a time).
/// </summary>
public sealed class DashboardHost : IAsyncDisposable
{
    public const string PublicUrl = "http://localhost:3000";

    private readonly FakeGitHub _github = new();
    private readonly SemaphoreSlim _signIn = new(1, 1);
    private Uri? _baseAddress;

    private DashboardHost(
        InfrastructureFixture infrastructure,
        TestDatabase database,
        IReadOnlyDictionary<string, string?>? extraSettings,
        Action<IServiceCollection>? configureServices)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
            ["Pulse:Redis:KeyPrefix"] = $"test-{Guid.NewGuid():N}:",
            ["Pulse:Auth:PublicUrl"] = PublicUrl,
            ["Pulse:Auth:GitHub:ClientId"] = FakeGitHub.ClientId,
            ["Pulse:Auth:GitHub:ClientSecret"] = FakeGitHub.ClientSecret,
            ["Pulse:Auth:GitHub:AuthorizationEndpoint"] = FakeGitHub.AuthorizeEndpoint.AbsoluteUri,
            ["Pulse:Auth:GitHub:TokenEndpoint"] = FakeGitHub.TokenEndpoint.AbsoluteUri,
            ["Pulse:Auth:GitHub:UserInformationEndpoint"] = FakeGitHub.UserEndpoint.AbsoluteUri,
        };
        foreach (var (key, value) in extraSettings ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        App = new PulseAppFactory<api::Program>(settings, services =>
        {
            services.AddSingleton<TimeProvider>(Time);
            services.PostConfigure<OAuthOptions>(
                GitHubSignIn.SchemeName,
                options => options.Backchannel = new HttpClient(_github, disposeHandler: false));
            configureServices?.Invoke(services);
        });
    }

    public FakeTimeProvider Time { get; } = new(DataTestHost.DefaultNow);

    public PulseAppFactory<api::Program> App { get; }

    /// <summary>
    /// Starts the API on a migrated database. With <paramref name="kestrel"/> it serves
    /// over a real Kestrel socket instead of the in-memory test server, for behaviour
    /// that only a real server has (such as request size limits). <paramref name="settings"/>
    /// and <paramref name="services"/> add to and replace the host's own.
    /// </summary>
    public static async Task<DashboardHost> StartAsync(
        InfrastructureFixture infrastructure,
        TestDatabase database,
        CancellationToken cancellationToken,
        bool kestrel = false,
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? services = null)
    {
        var host = new DashboardHost(infrastructure, database, settings, services);
        if (kestrel)
        {
            host.App.UseKestrel(0);
            host.App.StartServer();
            host._baseAddress = new Uri(host.App.Services.GetRequiredService<IServer>().Features
                .GetRequiredFeature<IServerAddressesFeature>().Addresses.First());
        }

        await host.WithServicesAsync(services => services.GetRequiredService<DatabaseMigrator>().MigrateAsync(cancellationToken));
        return host;
    }

    /// <summary>A browser with no session.</summary>
    public TestBrowser Browser() =>
        new(_baseAddress is null
            ? App.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false })
            : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = _baseAddress });

    /// <summary>Signs in as a GitHub account through the real OAuth flow.</summary>
    public async Task<DashboardUser> SignInAsync(long gitHubId, string login, CancellationToken cancellationToken)
    {
        var browser = Browser();
        await _signIn.WaitAsync(cancellationToken);
        try
        {
            _github.ProfileJson = FakeGitHub.Profile(gitHubId, login, name: null);
            using var start = await browser.GetAsync("/auth/github", cancellationToken);
            start.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            var state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString();
            using var callback = await browser.GetAsync(
                $"/auth/github/callback?code={FakeGitHub.Code}&state={Uri.EscapeDataString(state)}", cancellationToken);
            callback.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        }
        finally
        {
            _signIn.Release();
        }

        using var csrf = await browser.GetAsync("/auth/csrf", cancellationToken);
        csrf.StatusCode.ShouldBe(HttpStatusCode.OK);
        var token = (await csrf.Content.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("token").GetString()!;
        return new DashboardUser(browser, token);
    }

    public async Task WithServicesAsync(Func<IServiceProvider, Task> action)
    {
        await using var scope = App.Services.CreateAsyncScope();
        await action(scope.ServiceProvider);
    }

    public async Task<T> WithDatabaseAsync<T>(Func<PulseDbContext, Task<T>> query)
    {
        await using var scope = App.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<PulseDbContext>());
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        _github.Dispose();
        _signIn.Dispose();
    }
}

/// <summary>A signed-in dashboard browser that sends changes the way the dashboard does.</summary>
public sealed class DashboardUser(TestBrowser browser, string csrfToken)
{
    public TestBrowser Browser { get; } = browser;

    public Task<HttpResponseMessage> GetAsync(string path, CancellationToken cancellationToken) =>
        Browser.GetAsync(path, cancellationToken);

    public async Task<JsonElement> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await Browser.GetAsync(path, cancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, path);
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
    }

    /// <summary>A same-origin request with the CSRF header and an optional JSON body.</summary>
    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken) =>
        Browser.SendAsync(
            method,
            path,
            request =>
            {
                request.Headers.Add("Sec-Fetch-Site", "same-origin");
                request.Headers.Add("X-CSRF-Token", csrfToken);
                if (body is not null)
                {
                    request.Content = JsonContent.Create(body);
                }
            },
            cancellationToken);

    /// <summary>Sends and expects <paramref name="status"/>; returns the JSON body, if any.</summary>
    public async Task<JsonElement> SendJsonAsync(
        HttpMethod method, string path, object? body, HttpStatusCode status, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(method, path, body, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        response.StatusCode.ShouldBe(status, $"{method} {path}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>The id of the personal organisation created at first sign-in.</summary>
    public async Task<(Guid OrganizationId, Guid ProjectId)> PersonalAsync(CancellationToken cancellationToken)
    {
        var me = await GetJsonAsync("/v1/me", cancellationToken);
        var organization = me.GetProperty("organizations").EnumerateArray().First();
        var project = organization.GetProperty("projects").EnumerateArray().First();
        return (organization.GetProperty("id").GetGuid(), project.GetProperty("id").GetGuid());
    }
}
