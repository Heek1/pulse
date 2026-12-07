extern alias api;

using System.Net;
using Pulse.Data.Outbound;
using PayloadTooLargeException = api::Pulse.Api.Ingest.PayloadTooLargeException;
using ReplayFailure = api::Pulse.Api.Replay.ReplayFailure;
using ReplayHttp = api::Pulse.Api.Replay.ReplayHttp;
using ResponseSizeLimit = api::Pulse.Api.Replay.ResponseSizeLimit;

namespace Pulse.IntegrationTests.Api;

/// <summary>
/// Replay's outbound client (decision 0035): the provider's name is checked at
/// connection time like a webhook's, and no more than 1 MiB of an answer is read.
/// </summary>
public sealed class ReplayHttpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheHandler_NeitherFollowsRedirects_NorUsesAProxy()
    {
        using var handler = ReplayHttp.CreateHandler();

        (handler.AllowAutoRedirect, handler.UseProxy, handler.UseCookies).ShouldBe((false, false, false));
        handler.ConnectTimeout.ShouldBe(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.7")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    public async Task AProviderNameThatResolvesInside_IsRefusedBeforeConnecting(string address)
    {
        using var handler = ReplayHttp.CreateHandler((_, _) => Task.FromResult(new[] { IPAddress.Parse(address) }));
        using var http = new HttpClient(handler);

        var exception = await Should.ThrowAsync<HttpRequestException>(() => http.GetAsync(new Uri("https://api.openai.com/v1/models"), Ct));

        exception.InnerException.ShouldBeOfType<FenceRefusedException>().Refusal.ShouldBe(FenceRefusal.BlockedAddress);
        ReplayHttp.Classify(exception).ShouldBe(ReplayFailure.Network);
    }

    [Fact]
    public async Task AnAnswerAnnouncedAsTooLarge_IsNotRead()
    {
        using var http = new HttpClient(new ResponseSizeLimit(ReplayHttp.MaxResponseBytes)
        {
            InnerHandler = new Answer(() => new ByteArrayContent(new byte[ReplayHttp.MaxResponseBytes + 1])),
        });

        var exception = await Should.ThrowAsync<HttpRequestException>(() => http.GetAsync(new Uri("https://api.openai.com/v1/chat/completions"), Ct));

        ReplayHttp.Classify(exception).ShouldBe(ReplayFailure.Unreadable);
    }

    [Fact]
    public async Task AnAnswerOfUnknownLength_StopsBeingReadAtTheLimit()
    {
        using var http = new HttpClient(new ResponseSizeLimit(1024)
        {
            InnerHandler = new Answer(() => new StreamContent(new Unseekable(new byte[4096]))),
        });
        using var response = await http.GetAsync(new Uri("https://api.openai.com/v1/chat/completions"), HttpCompletionOption.ResponseHeadersRead, Ct);
        await using var body = await response.Content.ReadAsStreamAsync(Ct);

        var exception = await Should.ThrowAsync<PayloadTooLargeException>(() => body.CopyToAsync(Stream.Null, Ct));

        ReplayHttp.Classify(exception).ShouldBe(ReplayFailure.Unreadable);
    }

    private sealed class Answer(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
    }

    /// <summary>A body whose length is not known in advance, as a chunked answer's is.</summary>
    private sealed class Unseekable(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
