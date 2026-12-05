using Pulse.Core.Audit;

namespace Pulse.UnitTests.Core;

/// <summary>The audit log's hash chain (docs/decisions/0024).</summary>
public sealed class AuditChainTests
{
    private static readonly Guid Organization = Guid.Parse("0195f5a4-6b1c-7a00-8000-000000000001");
    private static readonly DateTimeOffset At = new(2026, 12, 6, 10, 15, 30, TimeSpan.Zero);

    // Computed with an independent implementation of the encoding in decision 0024, so a
    // change to the hashed form (field order, separators, encodings) fails here first.
    [Fact]
    public void Hashes_MatchTheDocumentedEncoding()
    {
        var first = AuditChain.Next(
            Organization,
            1,
            new DateTimeOffset(2026, 12, 6, 10, 15, 30, TimeSpan.Zero).AddTicks(1_234_567),
            Guid.Parse("0195f5a4-6b1c-7a00-8000-00000000000a"),
            "octocat",
            AuditActions.KeyCreated,
            Guid.Parse("0195f5a4-6b1c-7a00-8000-0000000000b0"),
            "0195f5a4-6b1c-7a00-8000-0000000000c0",
            """{"name":"production","prefix":"abc123"}""",
            AuditChain.Genesis);
        first.OccurredAt.ShouldBe(new DateTimeOffset(2026, 12, 6, 10, 15, 30, TimeSpan.Zero).AddTicks(1_234_560)); // whole microseconds
        first.Hash.ShouldBe("654a3a67fd575b06b6fb08f3047367faa4269362e6ce24fe19b03805431f1fdf");

        var second = AuditChain.Next(
            Organization,
            2,
            new DateTimeOffset(2026, 12, 6, 10, 16, 0, TimeSpan.Zero),
            actorId: null,
            actorLogin: null,
            AuditActions.ProjectCreated,
            projectId: null,
            subject: null,
            """{"name":"Café"}""",
            first.Hash);
        second.Hash.ShouldBe("ae1e2c06dc2cc918975f712120b45aa4c28c52571563656b23a1f658c1450437");
    }

    [Fact]
    public void Details_AreAJsonObjectInKeyOrder()
    {
        AuditChain.Details(new Dictionary<string, string> { ["slug"] = "web", ["name"] = "Web \"app\"" })
            .ShouldBe("{\"name\":\"Web \\u0022app\\u0022\",\"slug\":\"web\"}"); // quotes in values are escaped
        AuditChain.Details([]).ShouldBe("{}");
    }

    [Fact]
    public void AnUntouchedChain_IsIntact()
    {
        var chain = Chain(3);
        var verifier = new AuditVerifier();

        foreach (var entry in chain)
        {
            verifier.Check(entry).ShouldBeTrue();
        }

        verifier.Finish(3, chain[^1].Hash).ShouldBeNull();
        verifier.Entries.ShouldBe(3);
    }

    [Fact]
    public void AnEmptyChain_IsIntact_WithOrWithoutAHead()
    {
        new AuditVerifier().Finish(null, null).ShouldBeNull();
        new AuditVerifier().Finish(0, AuditChain.Genesis).ShouldBeNull();
    }

    [Fact]
    public void AChangedEntry_IsFound()
    {
        var chain = Chain(3);
        chain[1] = chain[1] with { Details = """{"name":"production"}""" };

        Verify(chain, head: chain[^1]).ShouldBe(new AuditBrokenLink(2, AuditBreak.Changed));
    }

    [Fact]
    public void AnEntryRewrittenWithANewHash_BreaksTheNextLink()
    {
        var chain = Chain(3);
        var rewritten = chain[1] with { ActorLogin = "mallory" };
        chain[1] = rewritten with { Hash = AuditChain.HashOf(rewritten) };

        Verify(chain, head: chain[^1]).ShouldBe(new AuditBrokenLink(3, AuditBreak.Unlinked));
    }

    [Fact]
    public void ARemovedEntry_IsMissing()
    {
        var chain = Chain(3);
        var head = chain[^1];
        chain.RemoveAt(1);

        Verify(chain, head).ShouldBe(new AuditBrokenLink(2, AuditBreak.Missing));
    }

    [Fact]
    public void RemovedNewestEntries_AreMissing_AgainstTheHead()
    {
        var chain = Chain(3);
        var head = chain[^1];
        chain.RemoveAt(2);

        Verify(chain, head).ShouldBe(new AuditBrokenLink(3, AuditBreak.Missing));
    }

    [Fact]
    public void AHeadThatDoesNotMatchTheLastEntry_IsBroken()
    {
        var chain = Chain(3);

        Verify(chain, chain[1]).ShouldBe(new AuditBrokenLink(3, AuditBreak.Head)); // head left behind
        var verifier = new AuditVerifier();
        foreach (var entry in chain)
        {
            verifier.Check(entry).ShouldBeTrue();
        }

        verifier.Finish(3, AuditChain.Genesis).ShouldBe(new AuditBrokenLink(3, AuditBreak.Head)); // head hash replaced
        Verify(chain, head: null).ShouldBe(new AuditBrokenLink(3, AuditBreak.Head)); // head gone
    }

    [Fact]
    public void AChainThatDoesNotStartFromGenesis_IsUnlinked()
    {
        var entry = AuditChain.Next(Organization, 1, At, null, null, AuditActions.OrganizationCreated, null, null, "{}", new string('f', 64));

        Verify([entry], entry).ShouldBe(new AuditBrokenLink(1, AuditBreak.Unlinked));
    }

    private static List<AuditEntry> Chain(int length)
    {
        var chain = new List<AuditEntry>();
        var previous = AuditChain.Genesis;
        for (var seq = 1; seq <= length; seq++)
        {
            var entry = AuditChain.Next(
                Organization,
                seq,
                At.AddMinutes(seq),
                Guid.CreateVersion7(),
                "octocat",
                AuditActions.KeyCreated,
                Guid.CreateVersion7(),
                Guid.CreateVersion7().ToString(),
                AuditChain.Details(new Dictionary<string, string> { ["name"] = $"key {seq}" }),
                previous);
            chain.Add(entry);
            previous = entry.Hash;
        }

        return chain;
    }

    private static AuditBrokenLink? Verify(IEnumerable<AuditEntry> chain, AuditEntry? head)
    {
        var verifier = new AuditVerifier();
        foreach (var entry in chain)
        {
            if (!verifier.Check(entry))
            {
                break;
            }
        }

        return verifier.Finish(head?.Seq, head?.Hash);
    }
}
