using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Pulse.Core.Audit;

/// <summary>The administrative actions the audit log records (docs/decisions/0024).</summary>
public static class AuditActions
{
    public const string OrganizationCreated = "organization.created";
    public const string OrganizationRenamed = "organization.renamed";
    public const string MemberAdded = "member.added";
    public const string MemberRoleChanged = "member.role_changed";
    public const string MemberRemoved = "member.removed";
    public const string ProjectCreated = "project.created";
    public const string ProjectUpdated = "project.updated";

    /// <summary>A project and all of its data deleted by an owner (decision 0037).</summary>
    public const string ProjectDeleted = "project.deleted";
    public const string KeyCreated = "key.created";
    public const string KeyRevoked = "key.revoked";
    public const string BudgetUpdated = "budget.updated";
    public const string BudgetRemoved = "budget.removed";
    public const string AlertCreated = "alert.created";
    public const string AlertUpdated = "alert.updated";
    public const string AlertRemoved = "alert.removed";
    public const string AlertSecretRotated = "alert.secret_rotated";

    /// <summary>Traces taken out of Pulse through the export (decision 0031).</summary>
    public const string DataExported = "data.exported";

    /// <summary>A project's own key for an LLM provider, set or replaced (decision 0035); never the key itself.</summary>
    public const string ProviderKeySet = "provider_key.set";
    public const string ProviderKeyRemoved = "provider_key.removed";

    /// <summary>A recorded call re-run on a project's own key (decision 0035); never the prompt or the output.</summary>
    public const string ReplayRun = "replay.run";

    /// <summary>Dead letters sent back to the ingest stream by an owner (decision 0041), with how many.</summary>
    public const string DeadLettersRetried = "dead_letters.retried";

    /// <summary>Dead letters deleted by an owner (decision 0041), with how many.</summary>
    public const string DeadLettersDeleted = "dead_letters.deleted";

    /// <summary>An evaluator added, changed or removed by an owner (decision 0044): its rule and filters, never a span's content.</summary>
    public const string EvaluatorCreated = "evaluator.created";
    public const string EvaluatorUpdated = "evaluator.updated";
    public const string EvaluatorRemoved = "evaluator.removed";

    /// <summary>Recent calls checked with an evaluator on an owner's request (decision 0044), with how many.</summary>
    public const string EvaluatorCheckedRecent = "evaluator.checked_recent";
}

/// <summary>
/// One entry of an organisation's audit chain. <see cref="Details"/> is a JSON
/// object of strings, kept as the exact text that was hashed. Hashes are
/// lowercase hex SHA-256.
/// </summary>
public sealed record AuditEntry(
    Guid OrganizationId,
    long Seq,
    DateTimeOffset OccurredAt,
    Guid? ActorId,
    string? ActorLogin,
    string Action,
    Guid? ProjectId,
    string? Subject,
    string Details,
    string PreviousHash,
    string Hash);

/// <summary>
/// The hash chain of the audit log (docs/decisions/0024). Each entry's hash
/// covers its fields and the previous entry's hash, so changing, removing or
/// reordering an entry breaks every link after it.
/// </summary>
public static class AuditChain
{
    /// <summary>Tag of the hashed encoding; a new encoding gets a new tag.</summary>
    public const string Version = "pulse.audit.v1";

    /// <summary>The previous hash of an organisation's first entry: 32 zero bytes.</summary>
    public static readonly string Genesis = new('0', 64);

    private static readonly byte[] Missing = [0xFF, 0xFF, 0xFF, 0xFF];

    /// <summary>A time as PostgreSQL stores it: UTC, whole microseconds.</summary>
    public static DateTimeOffset Truncate(DateTimeOffset at) => new(at.UtcTicks - (at.UtcTicks % 10), TimeSpan.Zero);

    /// <summary>The next entry of a chain whose last hash is <paramref name="previousHash"/>.</summary>
    public static AuditEntry Next(
        Guid organizationId,
        long seq,
        DateTimeOffset occurredAt,
        Guid? actorId,
        string? actorLogin,
        string action,
        Guid? projectId,
        string? subject,
        string details,
        string previousHash)
    {
        var entry = new AuditEntry(
            organizationId, seq, Truncate(occurredAt), actorId, actorLogin, action, projectId, subject, details, previousHash, Hash: string.Empty);
        return entry with { Hash = HashOf(entry) };
    }

    /// <summary>
    /// The hash of an entry: SHA-256 over each field as a 4-byte big-endian length
    /// and its UTF-8 bytes (a missing value is the length <c>0xFFFFFFFF</c> alone).
    /// </summary>
    public static string HashOf(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, Version);
        Append(hash, entry.OrganizationId.ToString("D", CultureInfo.InvariantCulture));
        Append(hash, entry.Seq.ToString(CultureInfo.InvariantCulture));
        Append(hash, FormatTime(entry.OccurredAt));
        Append(hash, entry.ActorId?.ToString("D", CultureInfo.InvariantCulture));
        Append(hash, entry.ActorLogin);
        Append(hash, entry.Action);
        Append(hash, entry.ProjectId?.ToString("D", CultureInfo.InvariantCulture));
        Append(hash, entry.Subject);
        Append(hash, entry.Details);
        Append(hash, entry.PreviousHash);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Details as a JSON object, keys in ordinal order.</summary>
    public static string Details(IEnumerable<KeyValuePair<string, string>> details)
    {
        ArgumentNullException.ThrowIfNull(details);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in details.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The time as hashed: <c>yyyy-MM-ddTHH:mm:ss.ffffffZ</c>.</summary>
    public static string FormatTime(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'ffffff'Z'", CultureInfo.InvariantCulture);

    private static void Append(IncrementalHash hash, string? value)
    {
        if (value is null)
        {
            hash.AppendData(Missing);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}

/// <summary>Why a chain is broken.</summary>
public enum AuditBreak
{
    /// <summary>The entry's content no longer matches its hash.</summary>
    Changed,

    /// <summary>The entry does not point to the entry before it.</summary>
    Unlinked,

    /// <summary>An entry is missing: a gap in the sequence, or the newest entries.</summary>
    Missing,

    /// <summary>The recorded end of the chain does not match its last entry.</summary>
    Head,
}

/// <summary>The first broken link of a chain: the entry's sequence number and why.</summary>
public sealed record AuditBrokenLink(long Seq, AuditBreak Reason);

/// <summary>
/// Checks a chain one entry at a time, in sequence order, so a long chain can be
/// streamed. Stops at the first broken link.
/// </summary>
public sealed class AuditVerifier
{
    private string _last = AuditChain.Genesis;

    /// <summary>Entries checked and found intact.</summary>
    public long Entries { get; private set; }

    /// <summary>The first broken link, once one is found.</summary>
    public AuditBrokenLink? Broken { get; private set; }

    /// <summary>Checks the next entry; <c>false</c> once the chain is broken.</summary>
    public bool Check(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Broken is not null)
        {
            return false;
        }

        var expected = Entries + 1;
        if (entry.Seq != expected)
        {
            Broken = new AuditBrokenLink(expected, AuditBreak.Missing);
        }
        else if (!string.Equals(entry.PreviousHash, _last, StringComparison.Ordinal))
        {
            Broken = new AuditBrokenLink(entry.Seq, AuditBreak.Unlinked);
        }
        else if (!string.Equals(AuditChain.HashOf(entry), entry.Hash, StringComparison.Ordinal))
        {
            Broken = new AuditBrokenLink(entry.Seq, AuditBreak.Changed);
        }
        else
        {
            _last = entry.Hash;
            Entries = entry.Seq;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Ends the check against the recorded head (<c>null</c> when none was
    /// recorded) and returns the first broken link, or <c>null</c> when intact.
    /// </summary>
    public AuditBrokenLink? Finish(long? headSeq, string? headHash)
    {
        if (Broken is not null)
        {
            return Broken;
        }

        var seq = headSeq ?? 0;
        if (seq > Entries)
        {
            Broken = new AuditBrokenLink(Entries + 1, AuditBreak.Missing);
        }
        else if (seq != Entries || !string.Equals(headHash ?? AuditChain.Genesis, _last, StringComparison.Ordinal))
        {
            Broken = new AuditBrokenLink(Entries, AuditBreak.Head);
        }

        return Broken;
    }
}
