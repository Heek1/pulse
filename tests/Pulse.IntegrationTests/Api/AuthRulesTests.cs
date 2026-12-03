extern alias api;

using System.Text;
using AuthEndpoints = api::Pulse.Api.Auth.AuthEndpoints;
using DashboardAuthOptions = api::Pulse.Api.Auth.DashboardAuthOptions;
using DashboardAuthOptionsValidator = api::Pulse.Api.Auth.DashboardAuthOptionsValidator;
using GitHubSignIn = api::Pulse.Api.Auth.GitHubSignIn;
using Input = api::Pulse.Api.Management.Input;
using MembershipRole = Pulse.Core.Tenancy.MembershipRole;

namespace Pulse.IntegrationTests.Api;

/// <summary>The pure rules behind sign-in: profile validation, return URLs, settings.</summary>
public sealed class AuthRulesTests
{
    [Fact]
    public void AGitHubProfile_KeepsOnlyWhatPulseNeeds()
    {
        var profile = GitHubSignIn.ParseProfile(Encoding.UTF8.GetBytes(
            """{"id":583231,"login":"octocat","name":"The Octocat","email":"octocat@github.com","avatar_url":"https://avatars.githubusercontent.com/u/583231?v=4","site_admin":false,"plan":{"name":"pro"}}"""));

        profile.ShouldNotBeNull();
        profile.Id.ShouldBe(583231);
        profile.Login.ShouldBe("octocat");
        profile.Name.ShouldBe("The Octocat");
        profile.Email.ShouldBe("octocat@github.com");
        profile.AvatarUrl.ShouldBe("https://avatars.githubusercontent.com/u/583231?v=4");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"login":"octocat"}""")]
    [InlineData("""{"id":0,"login":"octocat"}""")]
    [InlineData("""{"id":"1","login":"octocat"}""")]
    [InlineData("""{"id":1.5,"login":"octocat"}""")]
    [InlineData("""{"id":1}""")]
    [InlineData("""{"id":1,"login":""}""")]
    [InlineData("""{"id":1,"login":"-octocat"}""")]
    [InlineData("""{"id":1,"login":"octo cat"}""")]
    [InlineData("""{"id":1,"login":"a234567890123456789012345678901234567890"}""")]
    [InlineData("""{"id":1,"login":"octocat""")]
    public void UnusableProfiles_AreRejected(string json) =>
        GitHubSignIn.ParseProfile(Encoding.UTF8.GetBytes(json)).ShouldBeNull();

    [Fact]
    public void DeeplyNestedProfiles_AreRejected() =>
        GitHubSignIn.ParseProfile(Encoding.UTF8.GetBytes($$"""{"id":1,"login":"octocat","x":{{new string('[', 40)}}{{new string(']', 40)}}}"""))
            .ShouldBeNull();

    [Fact]
    public void OptionalFieldsThatLookWrong_AreDropped()
    {
        var name = "Octo\u0000\u001b[31m" + new string('x', 400);
        var json = $$"""{"id":1,"login":"octocat","name":"{{name.Replace("\u0000", "\\u0000", StringComparison.Ordinal).Replace("\u001b", "\\u001b", StringComparison.Ordinal)}}","email":"not-an-address","avatar_url":"javascript:alert(1)"}""";

        var profile = GitHubSignIn.ParseProfile(Encoding.UTF8.GetBytes(json))!;

        profile.Name!.Length.ShouldBe(255);
        profile.Name.ShouldStartWith("Octo[31m");
        profile.Email.ShouldBeNull();
        profile.AvatarUrl.ShouldBeNull();
        GitHubSignIn.ParseProfile(Encoding.UTF8.GetBytes("""{"id":1,"login":"octocat","avatar_url":"http://example.com/a.png"}"""))!
            .AvatarUrl.ShouldBeNull();
    }

    [Theory]
    [InlineData("/traces?model=gpt-4.1", "/traces?model=gpt-4.1")]
    [InlineData("/", "/")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("traces", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("/a\\b", "/")]
    [InlineData("https://evil.example/", "/")]
    [InlineData("/\r\nSet-Cookie:x=y", "/")]
    public void ReturnUrls_StayOnTheDashboard(string? requested, string expected) =>
        AuthEndpoints.LocalReturnUrl(requested).ShouldBe(expected);

    [Theory]
    [InlineData("https://pulse.example.com", null)]
    [InlineData("http://localhost:3000", null)]
    [InlineData("http://127.0.0.1:3000", null)]
    [InlineData("http://pulse.example.com", "must use https")]
    [InlineData("https://pulse.example.com/app", "must be an origin")]
    [InlineData("https://user:secret@pulse.example.com", "must be an origin")]
    [InlineData("ftp://pulse.example.com", "must be an origin")]
    public void ThePublicUrl_MustBeASecureOrigin(string url, string? error)
    {
        var options = Settings();
        options.PublicUrl = new Uri(url);

        ShouldFailWith(Validate(options), error);
    }

    [Fact]
    public void GitHubEndpoints_MustBeHttpsUnlessTheDashboardIsLocal()
    {
        var remote = Settings();
        remote.PublicUrl = new Uri("https://pulse.example.com");
        remote.GitHub.TokenEndpoint = new Uri("http://github.internal/token");
        ShouldFailWith(Validate(remote), "TokenEndpoint must be an absolute https URL");

        var local = Settings();
        local.PublicUrl = new Uri("http://localhost:3000");
        local.GitHub.TokenEndpoint = new Uri("http://fake-github:9000/token");
        Validate(local).ShouldBeNull();
    }

    [Fact]
    public void GitHubSignIn_NeedsASecretAndAPublicUrl()
    {
        var options = Settings();
        options.GitHub.ClientSecret = " ";
        options.PublicUrl = null;

        var errors = new DashboardAuthOptionsValidator().Validate(null, options).Failures!.ToList();

        errors.ShouldContain(e => e.Contains("ClientSecret is required", StringComparison.Ordinal));
        errors.ShouldContain(e => e.Contains("PublicUrl is required", StringComparison.Ordinal));
        new DashboardAuthOptionsValidator().Validate(null, new DashboardAuthOptions()).Succeeded.ShouldBeTrue(); // GitHub off
    }

    [Fact]
    public void TheAllowList_IgnoresCaseAndIsOpenWhenEmpty()
    {
        var options = new DashboardAuthOptions();
        options.IsAllowed("anyone").ShouldBeTrue();

        options.AllowedLogins = ["Octocat"];
        options.IsAllowed("octocat").ShouldBeTrue();
        options.IsAllowed("hubot").ShouldBeFalse();
    }

    private static DashboardAuthOptions Settings() => new()
    {
        PublicUrl = new Uri("https://pulse.example.com"),
        GitHub = { ClientId = "client", ClientSecret = "secret" },
    };

    private static string? Validate(DashboardAuthOptions options) =>
        new DashboardAuthOptionsValidator().Validate(null, options).Failures?.SingleOrDefault();

    private static void ShouldFailWith(string? actual, string? expected)
    {
        if (expected is null)
        {
            actual.ShouldBeNull();
        }
        else
        {
            actual.ShouldNotBeNull().ShouldContain(expected);
        }
    }

    [Theory]
    [InlineData("Checkout Service v2!", "checkout-service-v2")]
    [InlineData("  --Hello__World--  ", "hello-world")]
    [InlineData("Ünïcode Ápp", "n-code-pp")]
    [InlineData("!!!", "project")]
    public void ProjectSlugs_ComeFromNames(string name, string slug) => Input.SlugFrom(name).ShouldBe(slug);

    [Fact]
    public void ProjectSlugs_AreCutTo64Characters() => Input.SlugFrom(new string('a', 100)).ShouldBe(new string('a', 64));

    [Theory]
    [InlineData("Acme", true)]
    [InlineData("  Acme  ", true)]
    [InlineData("", false)]
    [InlineData("tab	here", false)]
    [InlineData("evil‮txt.exe", false)]
    [InlineData("zero​width", false)]
    public void Names_RejectControlAndInvisibleCharacters(string name, bool valid) => Input.TryName(name, out _).ShouldBe(valid);

    [Theory]
    [InlineData("owner", true)]
    [InlineData("member", true)]
    [InlineData("Owner", false)]
    [InlineData("admin", false)]
    [InlineData(null, false)]
    public void Roles_AreOwnerOrMember(string? role, bool valid) => Input.TryRole(role, out _).ShouldBe(valid);

    [Fact]
    public void RoleNames_AreLowercase()
    {
        Input.RoleName(MembershipRole.Owner).ShouldBe("owner");
        Input.RoleName(MembershipRole.Member).ShouldBe("member");
    }
}
