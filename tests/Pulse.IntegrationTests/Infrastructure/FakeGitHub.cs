using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>
/// GitHub's OAuth token endpoint and <c>/user</c> API, served from memory behind
/// the API's OAuth backchannel. The browser half of the flow (the authorize page)
/// is simulated by the test calling the callback with <see cref="Code"/>.
/// </summary>
public sealed class FakeGitHub : HttpMessageHandler
{
    public const string ClientId = "fake-client-id";

    public const string ClientSecret = "fake-client-secret-for-tests";

    public const string Code = "code-from-github";

    public const string AccessToken = "token-from-github";

    public static readonly Uri AuthorizeEndpoint = new("https://github.test/login/oauth/authorize");

    public static readonly Uri TokenEndpoint = new("https://github.test/login/oauth/access_token");

    public static readonly Uri UserEndpoint = new("https://api.github.test/user");

    private readonly List<IReadOnlyDictionary<string, string>> _tokenRequests = [];

    /// <summary>What <c>/user</c> returns.</summary>
    public string ProfileJson { get; set; } = Profile(583231, "octocat");

    public HttpStatusCode ProfileStatus { get; set; } = HttpStatusCode.OK;

    /// <summary>Form fields of every token exchange, in order.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> TokenRequests
    {
        get
        {
            lock (_tokenRequests)
            {
                return [.. _tokenRequests];
            }
        }
    }

    public static string Profile(long id, string login, string? name = "The Octocat") => JsonSerializer.Serialize(new
    {
        id,
        login,
        name,
        email = (string?)null,
        avatar_url = $"https://avatars.githubusercontent.com/u/{id}?v=4",
        site_admin = false,
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post && request.RequestUri == TokenEndpoint)
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken))
                .ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.Ordinal);
            lock (_tokenRequests)
            {
                _tokenRequests.Add(form);
            }

            var valid = form.GetValueOrDefault("code") == Code
                && form.GetValueOrDefault("client_id") == ClientId
                && form.GetValueOrDefault("client_secret") == ClientSecret
                && !string.IsNullOrEmpty(form.GetValueOrDefault("code_verifier"));
            return valid
                ? Json(HttpStatusCode.OK, $$"""{"access_token":"{{AccessToken}}","token_type":"bearer","scope":""}""")
                : Json(HttpStatusCode.OK, """{"error":"bad_verification_code"}""");
        }

        if (request.Method == HttpMethod.Get && request.RequestUri == UserEndpoint)
        {
            var authorized = request.Headers.Authorization is { Scheme: "Bearer", Parameter: AccessToken }
                && request.Headers.UserAgent.Count > 0;
            return authorized ? Json(ProfileStatus, ProfileJson) : Json(HttpStatusCode.Unauthorized, """{"message":"Bad credentials"}""");
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };
}
