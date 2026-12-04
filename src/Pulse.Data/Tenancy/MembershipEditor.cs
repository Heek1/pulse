using Microsoft.EntityFrameworkCore;
using Pulse.Core.Tenancy;
using Pulse.Data.Entities;

namespace Pulse.Data.Tenancy;

/// <summary>Outcome of a membership change.</summary>
public enum MembershipChange
{
    Done,
    NotFound,
    AlreadyMember,
    LastOwner,
    LimitReached,
}

/// <summary>
/// Adds, re-roles and removes organisation members. Every change locks the
/// organisation row first, so two owners demoting each other at the same moment
/// cannot leave an organisation without an owner.
/// </summary>
public sealed class MembershipEditor(PulseDbContext db, TimeProvider time)
{
    /// <summary>Members per organisation.</summary>
    public const int MaxMembers = 100;

    public Task<MembershipChange> AddAsync(Guid organizationId, Guid userId, MembershipRole role, CancellationToken cancellationToken) =>
        InLockAsync(organizationId, async () =>
        {
            var members = await db.Memberships.Where(m => m.OrganizationId == organizationId).Select(m => m.UserId).ToListAsync(cancellationToken);
            if (members.Contains(userId))
            {
                return MembershipChange.AlreadyMember;
            }

            if (members.Count >= MaxMembers)
            {
                return MembershipChange.LimitReached;
            }

            db.Memberships.Add(new Membership
            {
                OrganizationId = organizationId,
                UserId = userId,
                Role = role,
                CreatedAt = time.GetUtcNow(),
            });
            await db.SaveChangesAsync(cancellationToken);
            return MembershipChange.Done;
        }, cancellationToken);

    public Task<MembershipChange> ChangeRoleAsync(Guid organizationId, Guid userId, MembershipRole role, CancellationToken cancellationToken) =>
        InLockAsync(organizationId, async () =>
        {
            var membership = await FindAsync(organizationId, userId, cancellationToken);
            if (membership is null)
            {
                return MembershipChange.NotFound;
            }

            if (membership.Role == role)
            {
                return MembershipChange.Done;
            }

            if (membership.Role == MembershipRole.Owner && await IsLastOwnerAsync(organizationId, cancellationToken))
            {
                return MembershipChange.LastOwner;
            }

            membership.Role = role;
            await db.SaveChangesAsync(cancellationToken);
            return MembershipChange.Done;
        }, cancellationToken);

    public Task<MembershipChange> RemoveAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        InLockAsync(organizationId, async () =>
        {
            var membership = await FindAsync(organizationId, userId, cancellationToken);
            if (membership is null)
            {
                return MembershipChange.NotFound;
            }

            if (membership.Role == MembershipRole.Owner && await IsLastOwnerAsync(organizationId, cancellationToken))
            {
                return MembershipChange.LastOwner;
            }

            db.Memberships.Remove(membership);
            await db.SaveChangesAsync(cancellationToken);
            return MembershipChange.Done;
        }, cancellationToken);

    private Task<Membership?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        db.Memberships.SingleOrDefaultAsync(m => m.OrganizationId == organizationId && m.UserId == userId, cancellationToken);

    private async Task<bool> IsLastOwnerAsync(Guid organizationId, CancellationToken cancellationToken) =>
        await db.Memberships.CountAsync(m => m.OrganizationId == organizationId && m.Role == MembershipRole.Owner, cancellationToken) <= 1;

    private async Task<MembershipChange> InLockAsync(Guid organizationId, Func<Task<MembershipChange>> change, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var locked = await db.Organizations.FromSql($"SELECT * FROM organizations WHERE id = {organizationId} FOR UPDATE")
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return MembershipChange.NotFound;
        }

        var result = await change();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
