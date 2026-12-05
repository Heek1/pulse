using System.Data;
using Microsoft.EntityFrameworkCore;
using Pulse.Core.Audit;
using Pulse.Data.Entities;

namespace Pulse.Data.Audit;

/// <summary>Who made a change: a signed-in user, or the command line (<c>null</c>).</summary>
public sealed record AuditActor(Guid? UserId)
{
    /// <summary>The <c>create-key</c> command and other local tools.</summary>
    public static AuditActor CommandLine { get; } = new((Guid?)null);

    public static AuditActor User(Guid userId) => new(userId);
}

/// <summary>What happened: an action from <see cref="AuditActions"/>, what it concerned, and details.</summary>
public sealed record AuditEvent(
    string Action, Guid? ProjectId = null, string? Subject = null, IReadOnlyDictionary<string, string>? Details = null);

/// <summary>
/// The outcome of checking a chain: how many entries are intact, the recorded
/// head, and the first broken link with the entry at it, if there is one.
/// </summary>
public sealed record AuditVerification(long Entries, AuditHead? Head, AuditBrokenLink? Broken, AuditEntry? BrokenEntry)
{
    public bool Intact => Broken is null;
}

/// <summary>
/// The hash-chained audit log (docs/decisions/0024). Entries are appended in the
/// transaction of the change they record, under a lock on the organisation's
/// head, so a chain never has gaps or forks.
/// </summary>
public sealed class AuditLog(PulseDbContext db, TimeProvider time)
{
    /// <summary>Entries one page of the log holds at most.</summary>
    public const int MaxPage = 100;

    /// <summary>A check reads the whole chain; it gives up after this long.</summary>
    public static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(30);

    private static readonly IReadOnlyDictionary<string, string> NoDetails = new Dictionary<string, string>();

    /// <summary>Runs a change and the entries it appends in one transaction, or in the current one.</summary>
    public async Task<T> InTransactionAsync<T>(Func<Task<T>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (db.Database.CurrentTransaction is not null)
        {
            return await change();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await change();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>Appends an entry to the organisation's chain, in the current transaction.</summary>
    public async Task<AuditEntry> AppendAsync(Guid organizationId, AuditActor actor, AuditEvent change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(change);
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An audit entry is written in the transaction of the change it records.");
        }

        var genesis = AuditChain.Genesis;
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO audit_heads (organization_id, seq, hash) VALUES ({organizationId}, 0, {genesis}) ON CONFLICT (organization_id) DO NOTHING",
            cancellationToken);
        var head = await db.AuditHeads
            .FromSql($"SELECT * FROM audit_heads WHERE organization_id = {organizationId} FOR UPDATE")
            .SingleAsync(cancellationToken);

        var login = actor.UserId is { } userId
            ? await db.Users.Where(u => u.Id == userId).Select(u => u.Login).SingleOrDefaultAsync(cancellationToken)
            : null;
        var entry = AuditChain.Next(
            organizationId,
            head.Seq + 1,
            time.GetUtcNow(),
            actor.UserId,
            login,
            change.Action,
            change.ProjectId,
            change.Subject,
            AuditChain.Details(change.Details ?? NoDetails),
            head.Hash);

        db.AuditEntries.Add(ToRecord(entry));
        head.Seq = entry.Seq;
        head.Hash = entry.Hash;
        await db.SaveChangesAsync(cancellationToken);
        return entry;
    }

    /// <summary>Appends an entry about a project to its organisation's chain.</summary>
    public async Task<AuditEntry> AppendForProjectAsync(Guid projectId, AuditActor actor, AuditEvent change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var organizationId = await db.Projects.Where(p => p.Id == projectId).Select(p => p.OrganizationId).SingleAsync(cancellationToken);
        return await AppendAsync(organizationId, actor, change with { ProjectId = projectId }, cancellationToken);
    }

    /// <summary>The organisation's entries, newest first, before sequence number <paramref name="before"/>.</summary>
    public async Task<IReadOnlyList<AuditEntry>> ListAsync(Guid organizationId, long? before, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxPage);
        var records = await db.AuditEntries.AsNoTracking()
            .Where(e => e.OrganizationId == organizationId && (before == null || e.Seq < before))
            .OrderByDescending(e => e.Seq)
            .Take(limit)
            .ToListAsync(cancellationToken);
        return records.Select(ToEntry).ToList();
    }

    /// <summary>
    /// Recomputes every hash of the organisation's chain in order and compares the
    /// end with the recorded head. Head and entries are read from one snapshot, so
    /// a change appended during the check does not look like a broken chain.
    /// </summary>
    public async Task<AuditVerification> VerifyAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var timeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(VerifyTimeout);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            var head = await db.AuditHeads.AsNoTracking().SingleOrDefaultAsync(h => h.OrganizationId == organizationId, cancellationToken);

            var verifier = new AuditVerifier();
            AuditEntry? last = null;
            AuditEntry? broken = null;
            var entries = db.AuditEntries.AsNoTracking()
                .Where(e => e.OrganizationId == organizationId)
                .OrderBy(e => e.Seq)
                .AsAsyncEnumerable();
            await foreach (var record in entries.WithCancellation(cancellationToken))
            {
                var entry = ToEntry(record);
                if (!verifier.Check(entry))
                {
                    broken = verifier.Broken!.Reason == AuditBreak.Missing ? null : entry;
                    break;
                }

                last = entry;
            }

            var link = verifier.Finish(head?.Seq, head?.Hash);
            if (link is { Reason: AuditBreak.Head })
            {
                broken = last;
            }

            await transaction.CommitAsync(cancellationToken);
            return new AuditVerification(verifier.Entries, head, link, broken);
        }
        finally
        {
            db.Database.SetCommandTimeout(timeout);
        }
    }

    private static AuditRecord ToRecord(AuditEntry entry) => new()
    {
        OrganizationId = entry.OrganizationId,
        Seq = entry.Seq,
        OccurredAt = entry.OccurredAt,
        ActorId = entry.ActorId,
        ActorLogin = entry.ActorLogin,
        Action = entry.Action,
        ProjectId = entry.ProjectId,
        Subject = entry.Subject,
        Details = entry.Details,
        PreviousHash = entry.PreviousHash,
        Hash = entry.Hash,
    };

    private static AuditEntry ToEntry(AuditRecord record) => new(
        record.OrganizationId,
        record.Seq,
        record.OccurredAt,
        record.ActorId,
        record.ActorLogin,
        record.Action,
        record.ProjectId,
        record.Subject,
        record.Details,
        record.PreviousHash,
        record.Hash);
}
