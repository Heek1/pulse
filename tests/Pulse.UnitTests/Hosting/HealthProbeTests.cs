using System.Net;
using Pulse.Hosting;

namespace Pulse.UnitTests.Hosting;

public sealed class HealthProbeTests
{
    private const string Target = "http://127.0.0.1:8080/readyz";

    [Theory]
    [InlineData(new[] { "--probe" }, true)]
    [InlineData(new[] { "--probe", Target }, true)]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "--urls", "http://+:8080" }, false)]
    [InlineData(new[] { "run", "--probe" }, false)]
    public void IsRequested_OnlyWhenProbeSwitchComesFirst(string[] args, bool expected) =>
        HealthProbe.IsRequested(args).ShouldBe(expected);

    [Theory]
    [InlineData("http://example.com/readyz")]
    [InlineData("http://10.0.0.5:8080/readyz")]
    [InlineData("https://127.0.0.1:8080/readyz")]
    [InlineData("file:///etc/passwd")]
    [InlineData("not a url")]
    public async Task RunAsync_RejectsAnythingButPlainHttpToLoopback(string target)
    {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var error = new StringWriter();

        var exitCode = await HealthProbe.RunAsync(["--probe", target], error, handler);

        exitCode.ShouldBe(HealthProbe.UsageError);
        handler.Requests.ShouldBe(0);
        error.ToString().ShouldContain("Usage");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task RunAsync_RejectsWrongArgumentCount(int count)
    {
        string[] args = [.. new[] { "--probe", Target, "extra" }.Take(count)];
        using var error = new StringWriter();

        var exitCode = await HealthProbe.RunAsync(args, error, new StubHandler(HttpStatusCode.OK));

        exitCode.ShouldBe(HealthProbe.UsageError);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/readyz")]
    [InlineData("http://localhost:8080/healthz")]
    [InlineData("http://[::1]:8080/readyz")]
    public async Task RunAsync_ReturnsHealthy_OnSuccessStatus(string target)
    {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var error = new StringWriter();

        var exitCode = await HealthProbe.RunAsync(["--probe", target], error, handler);

        exitCode.ShouldBe(HealthProbe.Healthy);
        handler.Requests.ShouldBe(1);
    }

    [Fact]
    public async Task RunAsync_ReturnsUnhealthy_OnServiceUnavailable()
    {
        using var error = new StringWriter();

        var exitCode = await HealthProbe.RunAsync(["--probe", Target], error, new StubHandler(HttpStatusCode.ServiceUnavailable));

        exitCode.ShouldBe(HealthProbe.Unhealthy);
    }

    [Fact]
    public async Task RunAsync_ReturnsUnhealthy_WhenTheTargetIsUnreachable()
    {
        using var error = new StringWriter();
        var handler = new StubHandler(_ => throw new HttpRequestException("Connection refused"));

        var exitCode = await HealthProbe.RunAsync(["--probe", Target], error, handler);

        exitCode.ShouldBe(HealthProbe.Unhealthy);
        error.ToString().ShouldContain("Connection refused");
    }

    [Fact]
    public void ExitCodes_AvoidTheValueDockerReserves() =>
        new[] { HealthProbe.Healthy, HealthProbe.Unhealthy, HealthProbe.UsageError }.ShouldNotContain(2);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public StubHandler(HttpStatusCode status)
            : this(_ => new HttpResponseMessage(status))
        {
        }

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(respond(request));
        }
    }
}
