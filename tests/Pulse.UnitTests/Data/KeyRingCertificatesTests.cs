using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Pulse.Data;

namespace Pulse.UnitTests.Data;

public sealed class KeyRingCertificatesTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    // Made at run time: test files never hold a password.
    private readonly string _password = "test-" + Guid.NewGuid().ToString("N");
    private readonly string _directory = Directory.CreateTempSubdirectory("pulse-key-ring-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void NothingConfigured_LeavesTheKeyRingAsItIs(string? path) =>
        KeyRingCertificates.Load(Configuration(path, password: null)).ShouldBeNull();

    [Fact]
    public void OneCertificate_IsTheCurrentOne()
    {
        using var certificate = Rsa("CN=Pulse key ring", Now.AddDays(-1));
        var path = Write("one.pfx", certificate);

        var loaded = KeyRingCertificates.Load(Configuration(path, _password)).ShouldNotBeNull();

        loaded.Current.Thumbprint.ShouldBe(certificate.Thumbprint);
        loaded.Current.HasPrivateKey.ShouldBeTrue();
        loaded.All.ShouldHaveSingleItem();
    }

    [Fact]
    public void ABundle_EncryptsWithTheNewest_AndKeepsEveryOneForDecrypting()
    {
        using var older = Rsa("CN=Pulse key ring 2025", Now.AddYears(-1));
        using var newer = Rsa("CN=Pulse key ring 2026", Now.AddDays(-1));
        var path = Write("bundle.pfx", newer, older);

        var loaded = KeyRingCertificates.Load(Configuration(path, _password)).ShouldNotBeNull();

        loaded.Current.Thumbprint.ShouldBe(newer.Thumbprint);
        loaded.All.Select(c => c.Thumbprint).ShouldBe([newer.Thumbprint, older.Thumbprint], ignoreOrder: true);
    }

    [Fact]
    public void AMissingFile_StopsStartUp_NamingTheSetting()
    {
        var path = Path.Combine(_directory, "missing.pfx");

        var error = Should.Throw<InvalidOperationException>(() => KeyRingCertificates.Load(Configuration(path, _password)));

        error.Message.ShouldContain(KeyRingCertificates.CertificateSetting);
        error.Message.ShouldContain(path);
    }

    [Fact]
    public void AWrongPassword_StopsStartUp_WithoutShowingAnyPassword()
    {
        using var certificate = Rsa("CN=Pulse key ring", Now.AddDays(-1));
        var path = Write("locked.pfx", certificate);
        var wrong = "wrong-" + Guid.NewGuid().ToString("N");

        var error = Should.Throw<InvalidOperationException>(() => KeyRingCertificates.Load(Configuration(path, wrong)));

        error.Message.ShouldContain(KeyRingCertificates.PasswordSetting);
        error.Message.ShouldNotContain(wrong);
        error.Message.ShouldNotContain(_password);
    }

    [Fact]
    public void ACertificateWithoutItsPrivateKey_CannotDecrypt_AndIsRefused()
    {
        using var certificate = Rsa("CN=Pulse key ring", Now.AddDays(-1));
        using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
        var path = Write("public.pfx", publicOnly);

        var error = Should.Throw<InvalidOperationException>(() => KeyRingCertificates.Load(Configuration(path, _password)));

        error.Message.ShouldContain("no RSA certificate with its private key");
    }

    [Fact]
    public void AnEcdsaCertificate_IsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=Pulse key ring", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(Now.AddDays(-1), Now.AddYears(1));
        var path = Write("ecdsa.pfx", certificate);

        var error = Should.Throw<InvalidOperationException>(() => KeyRingCertificates.Load(Configuration(path, _password)));

        error.Message.ShouldContain("no RSA certificate with its private key");
    }

    private static X509Certificate2 Rsa(string subject, DateTimeOffset notBefore)
    {
        using var key = RSA.Create(2048);
        return new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(notBefore, notBefore.AddYears(2));
    }

    private string Write(string name, params X509Certificate2[] certificates)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, new X509Certificate2Collection(certificates).Export(X509ContentType.Pfx, _password)!);
        return path;
    }

    private static IConfiguration Configuration(string? path, string? password) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [KeyRingCertificates.CertificateSetting] = path,
            [KeyRingCertificates.PasswordSetting] = password,
        }).Build();
}
