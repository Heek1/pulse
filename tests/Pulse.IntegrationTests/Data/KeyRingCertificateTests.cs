using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Data;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

/// <summary>
/// With the operator's certificate, the key ring reaches PostgreSQL encrypted: a copy of the
/// database alone opens nothing it protects (decision 0039).
/// </summary>
public sealed class KeyRingCertificateTests(InfrastructureFixture infrastructure) : IDisposable
{
    private const string Purpose = "Pulse.Tests.KeyRing";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    // Made at run time: test files never hold a password.
    private readonly string _password = "test-" + Guid.NewGuid().ToString("N");
    private readonly string _directory = Directory.CreateTempSubdirectory("pulse-key-ring-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task WithoutACertificate_KeysAreStoredAsBefore()
    {
        await using var host = await DataTestHost.CreateAsync(infrastructure, Ct, services => services.AddPulseDataProtection());
        Protect(host.Services, "sk-test-provider-key");

        (await StoredKeysAsync(host)).ShouldAllBe(xml => xml.Contains("<value>"));
    }

    [Fact]
    public async Task WithACertificate_KeysAreStoredEncrypted_AndOnlyItOpensThem()
    {
        using var certificate = Rsa("CN=Pulse key ring", Now.AddDays(-1));
        var file = Write("ring.pfx", certificate);
        await using var host = await HostAsync(file);
        var secret = Protect(host.Services, "sk-test-provider-key");

        var stored = await StoredKeysAsync(host);
        stored.ShouldNotBeEmpty();
        stored.ShouldAllBe(xml => xml.Contains("encryptedSecret") && !xml.Contains("<value>"));

        await using (var another = Instance(host, file))
        {
            Unprotect(another, secret).ShouldBe("sk-test-provider-key");
        }

        await using (var copyOfTheDatabase = Instance(host, certificateFile: null))
        {
            Should.Throw<CryptographicException>(() => Unprotect(copyOfTheDatabase, secret));
        }
    }

    [Fact]
    public async Task ABundle_EncryptsWithItsNewest_AndOpensKeysOfEveryOne()
    {
        using var older = Rsa("CN=Pulse key ring 2025", Now.AddYears(-1));
        using var newer = Rsa("CN=Pulse key ring 2026", Now.AddDays(-1));
        var olderOnly = Write("older.pfx", older);
        var newerOnly = Write("newer.pfx", newer);
        var bundle = Write("bundle.pfx", newer, older);

        // Before the rotation: a key made under the older certificate alone still opens.
        await using var before = await HostAsync(olderOnly);
        var oldSecret = Protect(before.Services, "made before the rotation");
        await using (var rotated = Instance(before, bundle))
        {
            Unprotect(rotated, oldSecret).ShouldBe("made before the rotation");
        }

        // After it: new keys are encrypted for the newer certificate only.
        await using var after = await HostAsync(bundle);
        var newSecret = Protect(after.Services, "made after the rotation");
        await using (var newerAlone = Instance(after, newerOnly))
        {
            Unprotect(newerAlone, newSecret).ShouldBe("made after the rotation");
        }

        await using (var olderAlone = Instance(after, olderOnly))
        {
            Should.Throw<CryptographicException>(() => Unprotect(olderAlone, newSecret));
        }
    }

    private Task<DataTestHost> HostAsync(string certificateFile) =>
        DataTestHost.CreateAsync(infrastructure, Ct, services =>
        {
            services.AddPulseDataProtection();
            services.AddPulseKeyRingCertificate(Certificate(certificateFile));
        });

    /// <summary>Another API or worker on the same database, with its own empty key cache.</summary>
    private ServiceProvider Instance(DataTestHost host, string? certificateFile)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = host.Database.ConnectionString,
            ["ConnectionStrings:Redis"] = infrastructure.RedisConnectionString,
        }).Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddMetrics()
            .AddSingleton<IConfiguration>(configuration)
            .AddPulseData("pulse-test");
        services.AddPulseDataProtection();
        if (certificateFile is not null)
        {
            services.AddPulseKeyRingCertificate(Certificate(certificateFile));
        }

        return services.BuildServiceProvider();
    }

    private static string Protect(IServiceProvider services, string value) =>
        services.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose).Protect(value);

    private static string Unprotect(IServiceProvider services, string value) =>
        services.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose).Unprotect(value);

    private static async Task<List<string>> StoredKeysAsync(DataTestHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        return await db.DataProtectionKeys.Select(k => k.Xml!).ToListAsync(Ct);
    }

    private IConfiguration Certificate(string file) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [KeyRingCertificates.CertificateSetting] = file,
            [KeyRingCertificates.PasswordSetting] = _password,
        }).Build();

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
}
