using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using Pulse.Api.Auth;
using Pulse.Core.Audit;
using Pulse.Data;
using Pulse.Data.Audit;

namespace Pulse.Api.Management;

/// <summary>
/// An organisation's audit log and the check of its hash chain (decision 0024).
/// Members read both: the log shows only what members can already see.
/// </summary>
internal static class AuditEndpoints
{
    public const int DefaultPageSize = 50;

    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/organizations/{organizationId:guid}/audit", ListAsync);
        v1.MapGet("/organizations/{organizationId:guid}/audit/verify", VerifyAsync);
    }

    private static async Task<IResult> ListAsync(
        Guid organizationId, HttpRequest request, ClaimsPrincipal principal, PulseDbContext db, AuditLog audit, CancellationToken cancellationToken)
    {
        var role = await TenantAccess.RoleAsync(db, principal, organizationId, cancellationToken);
        if (TenantAccess.Deny(role, ownerOnly: false) is { } denied)
        {
            return denied;
        }

        if (WholeNumber(request.Query, "before", 1, long.MaxValue, out var before) is { } invalidBefore)
        {
            return invalidBefore;
        }

        if (WholeNumber(request.Query, "limit", 1, AuditLog.MaxPage, out var limit) is { } invalidLimit)
        {
            return invalidLimit;
        }

        var size = (int)(limit ?? DefaultPageSize);
        var entries = await audit.ListAsync(organizationId, before, size, cancellationToken);
        long? nextBefore = entries.Count == size && entries[^1].Seq > 1 ? entries[^1].Seq : null;
        return TypedResults.Ok(new AuditPageView(entries.Select(AuditEntryView.From).ToList(), nextBefore));
    }

    private static async Task<IResult> VerifyAsync(
        Guid organizationId, ClaimsPrincipal principal, PulseDbContext db, AuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        var role = await TenantAccess.RoleAsync(db, principal, organizationId, cancellationToken);
        if (TenantAccess.Deny(role, ownerOnly: false) is { } denied)
        {
            return denied;
        }

        var result = await audit.VerifyAsync(organizationId, cancellationToken);
        return TypedResults.Ok(AuditCheckView.From(result, time.GetUtcNow()));
    }

    private static IResult? WholeNumber(IQueryCollection query, string name, long min, long max, out long? value)
    {
        value = null;
        if (!query.TryGetValue(name, out StringValues values) || string.IsNullOrEmpty(values[0]))
        {
            return null;
        }

        if (values.Count > 1
            || !long.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number < min
            || number > max)
        {
            return DashboardProblems.Result(DashboardProblems.ValidationFailed(name, $"One whole number from {min} to {max}."));
        }

        value = number;
        return null;
    }
}

/// <summary>Who acted: a user (with the login they had then), or <c>null</c> for the command line.</summary>
internal sealed record AuditActorView(Guid Id, string? Login);

/// <summary>One entry of the log. <c>details</c> is <c>null</c> if the stored text is no longer a JSON object.</summary>
internal sealed record AuditEntryView(
    long Seq,
    DateTimeOffset At,
    AuditActorView? Actor,
    string Action,
    Guid? ProjectId,
    string? Subject,
    IReadOnlyDictionary<string, string>? Details,
    string Hash)
{
    public static AuditEntryView From(AuditEntry entry) => new(
        entry.Seq,
        entry.OccurredAt,
        entry.ActorId is { } id ? new AuditActorView(id, entry.ActorLogin) : null,
        entry.Action,
        entry.ProjectId,
        entry.Subject,
        ReadDetails(entry.Details),
        entry.Hash);

    private static Dictionary<string, string>? ReadDetails(string details)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(details);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Entries newest first; <c>nextBefore</c> is the <c>before</c> of the next page, if there is one.</summary>
internal sealed record AuditPageView(IReadOnlyList<AuditEntryView> Items, long? NextBefore);

/// <summary>The recorded end of the chain.</summary>
internal sealed record AuditHeadView(long Seq, string Hash);

/// <summary>The first broken link, and the entry there when it still exists.</summary>
internal sealed record AuditBreakView(long Seq, string Reason, AuditEntryView? Entry);

/// <summary>The outcome of checking an organisation's chain.</summary>
internal sealed record AuditCheckView(bool Intact, long Entries, AuditHeadView? Head, AuditBreakView? Broken, DateTimeOffset CheckedAt)
{
    public static AuditCheckView From(AuditVerification result, DateTimeOffset checkedAt) => new(
        result.Intact,
        result.Entries,
        result.Head is { } head ? new AuditHeadView(head.Seq, head.Hash) : null,
        result.Broken is { } broken
            ? new AuditBreakView(
                broken.Seq,
                broken.Reason switch
                {
                    AuditBreak.Changed => "changed",
                    AuditBreak.Unlinked => "unlinked",
                    AuditBreak.Missing => "missing",
                    _ => "head",
                },
                result.BrokenEntry is { } entry ? AuditEntryView.From(entry) : null)
            : null,
        checkedAt);
}
