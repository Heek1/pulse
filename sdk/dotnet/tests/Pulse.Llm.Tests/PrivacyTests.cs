using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pulse.Llm.Tests;

[Collection(nameof(SdkState))]
public sealed class PrivacyTests : IDisposable
{
    // Secrets are assembled at runtime so that secret scanners do not flag this file
    // (as in the Python and TypeScript tests). None of them is real.
    private static readonly string OpenAiKey = "sk-" + "proj-abcdefghij0123456789ABCD";
    private static readonly string AwsIdWithoutDigits = "AK" + "IAABCDEFGHIJKLMNOP"; // the secret check wants a digit, so this one is kept
    private static readonly string Jwt = string.Join('.', "eyJhbGciOiJIUzI1NiJ9", "eyJzdWIiOiIxMjM0NTY3ODkwIn0", "dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U");

    private readonly PrivacyShield _shield = new(null, "test-key", null);
    private readonly FakePulse _pulse = new();
    private readonly ListLogger _logger = new();

    public PrivacyTests() => Log.Use(_logger);

    public void Dispose()
    {
        PulseSdk.Replace(new PulseClient(Config.Disabled));
        Log.Use(null);
        _pulse.Dispose();
    }

    /// <summary>Inputs and placeholders computed by the Python SDK under the key "test-key".</summary>
    public static TheoryData<string, string, string> Vectors => new()
    {
        { "Write to Jane.Doe@Example.com today", "Write to <email:hcnhbkijpj> today", "email=1" },
        { "card 4111 1111 1111 1111 please", "card <card:aakodmboic> please", "card=1" },
        { "call +44 20 7946 0958 or (555) 123-4567 or 555-123-4567", "call <phone:abkbcimlpg> or <phone:jjpkknkead> or <phone:jjpkknkead>", "phone=3" },
        { "IBAN GB82 WEST 1234 5698 7654 32 ok", "IBAN <iban:ohlkdeachm> ok", "iban=1" },
        { $"key {OpenAiKey} and {AwsIdWithoutDigits}", $"key <secret:laojclikgj> and {AwsIdWithoutDigits}", "secret=1" },
        { $"jwt {Jwt} end", "jwt <jwt:clclkejbmj> end", "jwt=1" },
        { "order 1700000000000 is a timestamp, 4111 1111 1111 1112 fails luhn", "order 1700000000000 is a timestamp, 4111 1111 1111 1112 fails luhn", "" },
        { "sk-learn-compatible-estimator-api is prose", "sk-learn-compatible-estimator-api is prose", "" },
    };

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Values_get_the_same_placeholders_as_in_the_python_sdk(string input, string expected, string counts)
    {
        var seen = new Dictionary<string, object?>();

        _shield.Mask(input, seen).ShouldBe(expected);

        Describe(seen).ShouldBe(counts);
    }

    [Fact]
    public void The_key_is_derived_from_the_api_key_as_in_the_python_sdk()
    {
        var derived = new PrivacyShield(null, null, $"pk_abcdefghij_{new string('a', 52)}");

        derived.Mask("mail jane@example.com", new Dictionary<string, object?>()).ShouldBe("mail <email:najkgkakbl>");
    }

    [Fact]
    public void A_value_gets_the_same_placeholder_whatever_its_case_or_spacing()
    {
        _shield.Mask("JANE.DOE@example.COM", new Dictionary<string, object?>()).ShouldBe("<email:hcnhbkijpj>");
        _shield.Mask("4111-1111-1111-1111", new Dictionary<string, object?>()).ShouldBe("<card:aakodmboic>");
    }

    [Fact]
    public void Private_keys_are_masked_whole()
    {
        var pem = "-----BEGIN " + "PRIVATE KEY-----\nMIIEvQIBADANBg\n-----END " + "PRIVATE KEY-----";

        _shield.Mask($"key: {pem} done", new Dictionary<string, object?>()).ShouldMatch("^key: <secret:[a-p]{10}> done$");
    }

    [Fact]
    public void Only_the_chosen_detectors_run_plus_custom_patterns()
    {
        var custom = new PrivacyShield(
            new PrivacyShieldOptions { Detect = [PrivacyDetector.Email], Patterns = new Dictionary<string, Regex> { ["order"] = new(@"ORD-\d{6}") } },
            "test-key",
            null);
        var counts = new Dictionary<string, object?>();

        var masked = custom.Mask("ORD-123456 for jane@example.com, card 4111 1111 1111 1111", counts);

        masked.ShouldMatch("^<order:[a-p]{10}> for <email:[a-p]{10}>, card 4111 1111 1111 1111$");
        Describe(counts).ShouldBe("email=1 order=1");
    }

    [Fact]
    public void The_redact_hook_runs_last_and_a_failing_one_drops_the_string()
    {
        var upper = new PrivacyShield(new PrivacyShieldOptions { Redact = text => text.ToUpperInvariant() }, "test-key", null);
        upper.Mask("Write to Jane.Doe@Example.com", new Dictionary<string, object?>()).ShouldBe("WRITE TO <EMAIL:HCNHBKIJPJ>");

        var broken = new PrivacyShield(new PrivacyShieldOptions { Redact = _ => throw new InvalidOperationException("no") }, "test-key", null);
        var counts = new Dictionary<string, object?>();
        broken.Mask("anything at all", counts).ShouldBe("<redact failed>");
        Describe(counts).ShouldBe("redact_failed=1");
        _logger.Warnings.ShouldContain("pulse: the redact hook failed; the string is dropped (InvalidOperationException: no)");
    }

    [Fact]
    public void A_pattern_that_fails_drops_the_string()
    {
        var slow = new PrivacyShield(
            new PrivacyShieldOptions { Patterns = new Dictionary<string, Regex> { ["slow"] = new("(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(1)) } },
            "test-key",
            null);
        var counts = new Dictionary<string, object?>();

        slow.Mask(new string('a', 5000) + "!", counts).ShouldBe("<privacy failed>");
        Describe(counts).ShouldBe("failed=1");
        _logger.Warnings.ShouldContain(warning => warning.StartsWith("pulse: Privacy Shield could not check a string; it is dropped (RegexMatchTimeoutException", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_string_in_a_json_value_is_masked_and_keys_are_left_alone()
    {
        const string Email = "Jane.Doe@Example.com";
        var counts = new Dictionary<string, object?>();
        var value = new JsonObject { [Email] = new JsonArray(Email, 1, null, new JsonObject { ["deep"] = $"to {Email}" }) };

        var masked = _shield.MaskTree(value, counts)!;

        masked.ToJsonString(Wire.Compact).ShouldBe("""{"Jane.Doe@Example.com":["<email:hcnhbkijpj>",1,null,{"deep":"to <email:hcnhbkijpj>"}]}""");
        Describe(counts).ShouldBe("email=2");
        value[Email]![0]!.GetValue<string>().ShouldBe(Email);
    }

    [Fact]
    public void Unknown_detectors_and_bad_pattern_names_are_refused_at_start_up()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PrivacyShield(new PrivacyShieldOptions { Detect = [(PrivacyDetector)42] }, null, null));
        Should.Throw<ArgumentException>(() => Config.Resolve(
            new PulseOptions { PrivacyShield = new PrivacyShieldOptions { Patterns = new Dictionary<string, Regex> { ["Bad Name"] = new("x") } } },
            _ => null));
    }

    [Fact]
    public void Privacy_is_on_by_default_and_read_from_the_environment()
    {
        Config.Resolve(null, _ => null).Privacy.ShouldBeTrue();
        var config = Config.Resolve(null, name => name switch { "PULSE_PRIVACY" => "false", "PULSE_PRIVACY_KEY" => " key ", _ => null });
        config.Privacy.ShouldBeFalse();
        config.PrivacyKey.ShouldBe(" key ");
    }

    [Fact]
    public void Card_numbers_are_checked_with_luhn()
    {
        PrivacyShield.Luhn("4111111111111111").ShouldBeTrue();
        PrivacyShield.Luhn("4111111111111112").ShouldBeFalse();
    }

    [Fact]
    public async Task Everything_recorded_is_masked_before_it_is_sent()
    {
        PulseSdk.Replace(TestClients.Create(_pulse, options => options.PrivacyKey = "test-key"));
        const string Email = "Jane.Doe@Example.com";
        var trace = new PulseTraceOptions
        {
            Name = "refund",
            UserRef = Email,
            SessionRef = "chat-7",
            Tags = [Email],
            Metadata = new Dictionary<string, object?> { ["contact"] = Email },
        };

        await PulseSdk.TraceAsync(trace, _ => PulseSdk.SpanAsync("draft", PulseSpanKind.Llm, span =>
        {
            span.SetInput(new { prompt = $"Refund {Email}, card 4111 1111 1111 1111" });
            span.SetOutput($"Done for {Email}");
            span.SetAttribute("note", "card 4111-1111-1111-1111");
            span.RecordError($"could not reach {Email}");
            return Task.CompletedTask;
        }));

        await PulseSdk.FlushAsync();
        var root = _pulse.Spans.Single(span => span["name"]!.GetValue<string>() == "refund");
        var draft = _pulse.Spans.Single(span => span["name"]!.GetValue<string>() == "draft");
        root["trace"]!.ToJsonString(Wire.Compact).ShouldBe("""{"name":"refund","userRef":"<email:hcnhbkijpj>","sessionRef":"chat-7","tags":["<email:hcnhbkijpj>"],"metadata":{"contact":"<email:hcnhbkijpj>"}}""");
        root["attributes"]!["pulse.privacy.email"]!.GetValue<long>().ShouldBe(3);
        draft["input"]!.ToJsonString(Wire.Compact).ShouldBe("""{"prompt":"Refund <email:hcnhbkijpj>, card <card:aakodmboic>"}""");
        draft["output"]!.GetValue<string>().ShouldBe("Done for <email:hcnhbkijpj>");
        draft["errorMessage"]!.GetValue<string>().ShouldBe("could not reach <email:hcnhbkijpj>");
        var attributes = draft["attributes"]!.AsObject();
        attributes["note"]!.GetValue<string>().ShouldBe("card <card:aakodmboic>");
        attributes["pulse.privacy.email"]!.GetValue<long>().ShouldBe(3);
        attributes["pulse.privacy.card"]!.GetValue<long>().ShouldBe(2);
        System.Text.Encoding.UTF8.GetString(_pulse.Requests.Single().Json).ShouldNotContain("Example.com");
    }

    [Fact]
    public async Task The_preview_of_large_content_is_masked_too()
    {
        PulseSdk.Replace(TestClients.Create(_pulse, options => options.PrivacyKey = "test-key"));

        await PulseSdk.SpanAsync("big", span =>
        {
            span.SetInput("Write to Jane.Doe@Example.com " + new string('x', 40_000));
            return Task.CompletedTask;
        });

        await PulseSdk.FlushAsync();
        var input = _pulse.Spans.Single()["input"]!;
        input["pulseTruncated"]!.GetValue<bool>().ShouldBeTrue();
        input["preview"]!.GetValue<string>().ShouldStartWith("\"Write to <email:hcnhbkijpj> xxx");
    }

    [Fact]
    public async Task Privacy_can_be_turned_off()
    {
        PulseSdk.Replace(TestClients.Create(_pulse, options => options.Privacy = false));

        await PulseSdk.SpanAsync("raw", span =>
        {
            span.SetOutput("Write to Jane.Doe@Example.com");
            return Task.CompletedTask;
        });

        await PulseSdk.FlushAsync();
        var sent = _pulse.Spans.Single();
        sent["output"]!.GetValue<string>().ShouldBe("Write to Jane.Doe@Example.com");
        sent.ContainsKey("attributes").ShouldBeFalse();
    }

    /// <summary>The counts as "kind=n" pairs in name order, without the "pulse.privacy." prefix.</summary>
    private static string Describe(Dictionary<string, object?> counts) =>
        string.Join(' ', counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key.Replace("pulse.privacy.", "", StringComparison.Ordinal)}={pair.Value}"));
}
