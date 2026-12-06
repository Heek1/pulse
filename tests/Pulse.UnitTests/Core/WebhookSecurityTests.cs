using System.Net;
using System.Text;
using Pulse.Core.Alerts;

namespace Pulse.UnitTests.Core;

public sealed class WebhookSignatureTests
{
    private const string Secret = "pulse_whsec_test";
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"type":"alert.test"}""");
    private static readonly DateTimeOffset SentAt = DateTimeOffset.FromUnixTimeSeconds(1_733_500_000);

    [Fact]
    public void TheSignature_IsHmacSha256OfTheTimestampAndTheBody()
    {
        // Computed independently: python -c "import hmac,hashlib; print(hmac.new(b'pulse_whsec_test',
        //   b'1733500000.{\"type\":\"alert.test\"}', hashlib.sha256).hexdigest())"
        WebhookSignature.Sign(Secret, 1_733_500_000, Body)
            .ShouldBe("t=1733500000,v1=a04be9901f823561fff73fb8f0ed09d255f5755a60312884147b0c9a2063df0c");
    }

    [Fact]
    public void AReceiver_AcceptsTheSignature_WithinFiveMinutes()
    {
        var header = WebhookSignature.Sign(Secret, SentAt.ToUnixTimeSeconds(), Body);

        WebhookSignature.Verify(header, Secret, Body, SentAt).ShouldBeTrue();
        WebhookSignature.Verify(header, Secret, Body, SentAt.AddMinutes(5)).ShouldBeTrue();
        WebhookSignature.Verify(header, Secret, Body, SentAt.AddMinutes(5).AddSeconds(1)).ShouldBeFalse();
        WebhookSignature.Verify(header, Secret, Body, SentAt.AddMinutes(-6)).ShouldBeFalse();
    }

    [Fact]
    public void AReceiver_RefusesAChangedBody_AnotherSecret_OrAMovedTimestamp()
    {
        var header = WebhookSignature.Sign(Secret, SentAt.ToUnixTimeSeconds(), Body);

        WebhookSignature.Verify(header, Secret, Encoding.UTF8.GetBytes("""{"type":"alert.firing"}"""), SentAt).ShouldBeFalse();
        WebhookSignature.Verify(header, "pulse_whsec_other", Body, SentAt).ShouldBeFalse();
        var moved = header.Replace("t=1733500000", "t=1733500001", StringComparison.Ordinal);
        WebhookSignature.Verify(moved, Secret, Body, SentAt).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v1=a04be9901f823561fff73fb8f0ed09d255f5755a60312884147b0c9a2063df0c")]
    [InlineData("t=1733500000")]
    [InlineData("t=1733500000,v1=zz")]
    [InlineData("t=-5,v1=a04be9901f823561fff73fb8f0ed09d255f5755a60312884147b0c9a2063df0c")]
    public void MalformedHeaders_AreRefused(string? header) =>
        WebhookSignature.Verify(header, Secret, Body, SentAt).ShouldBeFalse();

    [Fact]
    public void AnyMatchingV1_IsEnough_SoASecretCanBeRotatedWithBothSignatures()
    {
        var header = "t=1733500000,v1=" + new string('0', 64) + ",v1=a04be9901f823561fff73fb8f0ed09d255f5755a60312884147b0c9a2063df0c";

        WebhookSignature.Verify(header, Secret, Body, SentAt).ShouldBeTrue();
    }

    [Fact]
    public void NewSecrets_AreLongRandomAndRecognisable()
    {
        var a = WebhookSignature.NewSecret();
        var b = WebhookSignature.NewSecret();

        a.ShouldStartWith(WebhookSignature.SecretPrefix);
        a.Length.ShouldBe(WebhookSignature.SecretPrefix.Length + 43);
        a.ShouldNotBe(b);
        a[WebhookSignature.SecretPrefix.Length..].ShouldAllBe(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');
    }
}

public sealed class WebhookAddressPolicyTests
{
    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("140.82.112.3")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2a00:1450:4001:82a::200e")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b::808:808")]
    public void PublicAddresses_AreAllowed(string address) =>
        WebhookAddressPolicy.Default.IsAllowed(IPAddress.Parse(address)).ShouldBeTrue();

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.5")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]
    [InlineData("169.254.169.254")] // cloud metadata
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.0.0.170")]
    [InlineData("192.0.2.1")]
    [InlineData("192.168.1.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.51.100.7")]
    [InlineData("203.0.113.9")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")] // IPv4-mapped loopback
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::a00:5")] // NAT64 of 10.0.0.5
    [InlineData("::127.0.0.1")] // IPv4-compatible, deprecated
    [InlineData("fc00::1")]
    [InlineData("fd00:ec2::254")] // AWS metadata over IPv6
    [InlineData("fe80::1")]
    [InlineData("fe80::1%3")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2001::1")] // Teredo
    [InlineData("2002:a00:5::1")] // 6to4 of 10.0.0.5
    [InlineData("3fff::1")]
    [InlineData("100::1")]
    public void InternalAndReservedAddresses_AreRefused(string address) =>
        WebhookAddressPolicy.Default.IsAllowed(IPAddress.Parse(address)).ShouldBeFalse();

    [Fact]
    public void AnOperator_CanAllowTheirOwnNetworks_AndOnlyThose()
    {
        var policy = WebhookAddressPolicy.FromNetworks(["10.20.0.0/16", " fd12:3456::/32 ", ""]);

        policy.IsAllowed(IPAddress.Parse("10.20.1.2")).ShouldBeTrue();
        policy.IsAllowed(IPAddress.Parse("::ffff:10.20.1.2")).ShouldBeTrue();
        policy.IsAllowed(IPAddress.Parse("fd12:3456::9")).ShouldBeTrue();
        policy.IsAllowed(IPAddress.Parse("10.21.0.1")).ShouldBeFalse();
        policy.IsAllowed(IPAddress.Parse("127.0.0.1")).ShouldBeFalse();
        policy.IsAllowed(IPAddress.Parse("169.254.169.254")).ShouldBeFalse();
        policy.IsAllowed(IPAddress.Parse("8.8.8.8")).ShouldBeTrue();
    }

    [Theory]
    [InlineData("10.20.0.0")]
    [InlineData("10.20.0.0/33")]
    [InlineData("intranet")]
    public void AllowedNetworks_MustBeCidrBlocks(string network) =>
        Should.Throw<FormatException>(() => WebhookAddressPolicy.FromNetworks([network]));

    [Theory]
    [InlineData("https://hooks.example.com/pulse")]
    [InlineData("https://hooks.example.com:8443/pulse?team=core")]
    [InlineData("https://8.8.8.8/hook")]
    [InlineData("https://[2606:4700:4700::1111]/hook")]
    public void PublicHttpsUrls_AreAccepted(string url)
    {
        WebhookAddressPolicy.Default.UrlProblem(url, out var parsed).ShouldBeNull();
        parsed.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(null, "A webhook URL is required.")]
    [InlineData(" ", "A webhook URL is required.")]
    [InlineData("hooks.example.com/pulse", "Not a URL, such as https://hooks.example.com/pulse.")]
    [InlineData("http://hooks.example.com/pulse", "Webhooks are sent over https:// only.")]
    [InlineData("ftp://hooks.example.com/pulse", "Webhooks are sent over https:// only.")]
    [InlineData("file:///etc/passwd", "Not a URL, such as https://hooks.example.com/pulse.")]
    [InlineData("https://user:pass@hooks.example.com/pulse", "No user name or password in the URL; receivers check the signature instead.")]
    [InlineData("https://hooks.example.com/pulse#x", "No #fragment: it is never sent.")]
    [InlineData("https://127.0.0.1/hook", "That address is private, local or reserved; webhooks go to public addresses only.")]
    [InlineData("https://169.254.169.254/latest/meta-data", "That address is private, local or reserved; webhooks go to public addresses only.")]
    [InlineData("https://[::1]/hook", "That address is private, local or reserved; webhooks go to public addresses only.")]
    [InlineData("https://[::ffff:10.0.0.1]/hook", "That address is private, local or reserved; webhooks go to public addresses only.")]
    [InlineData("https://0x7f000001/hook", "That address is private, local or reserved; webhooks go to public addresses only.")]
    [InlineData("https://localhost/hook", "That name is local to this machine; webhooks go to public addresses only.")]
    [InlineData("https://api.localhost/hook", "That name is local to this machine; webhooks go to public addresses only.")]
    public void OtherUrls_AreRefusedWithTheReason(string? url, string problem)
    {
        WebhookAddressPolicy.Default.UrlProblem(url, out var parsed).ShouldBe(problem);
        parsed.ShouldBeNull();
    }

    [Fact]
    public void LongUrls_AreRefused() =>
        WebhookAddressPolicy.Default.UrlProblem("https://hooks.example.com/" + new string('a', 2048), out _).ShouldBe("At most 2048 characters.");
}
