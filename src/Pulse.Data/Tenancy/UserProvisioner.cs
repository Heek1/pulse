using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pulse.Core.Retention;
using Pulse.Core.Tenancy;
using Pulse.Data.Audit;
using Pulse.Data.Entities;

namespace Pulse.Data.Tenancy;

/// <summary>The GitHub account a user signed in with (public profile only).</summary>
public sealed record GitHubProfile(long Id, string Login, string? Name, string? Email, string? AvatarUrl);

/// <summary>
/// Maps a GitHub sign-in to a Pulse user (decision 0015). The GitHub id is the
/// identity; login, name, e-mail and avatar are refreshed at every sign-in. A
/// new user gets a personal organisation, as its owner, with one project; both
/// are the first entries of the organisation's audit log.
/// </summary>
public sealed class UserProvisioner(PulseDbContext db, TimeProvider time, AuditLog audit)
{
    public const string FirstProjectName = "Default";

    public const string FirstProjectSlug = "default";

    /// <summary>Returns the Pulse user id for <paramref name="profile"/>, creating the user if needed.</summary>
    public async Task<Guid> SignInAsync(GitHubProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);

        for (var attempt = 1; ; attempt++)
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.GitHubId == profile.Id, cancellationToken);
            if (user is not null)
            {
                user.Login = profile.Login;
                user.Name = profile.Name;
                user.Email = profile.Email;
                user.AvatarUrl = profile.AvatarUrl;
                await db.SaveChangesAsync(cancellationToken);
                return user.Id;
            }

            try
            {
                return await audit.InTransactionAsync(() => ProvisionAsync(profile, cancellationToken), cancellationToken);
            }
            catch (DbUpdateException exception) when (
                attempt == 1 && exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // The same account signed in twice at once and the other request won: use its user.
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task<Guid> ProvisionAsync(GitHubProfile profile, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var user = new User
        {
            Id = Guid.CreateVersion7(),
            GitHubId = profile.Id,
            Login = profile.Login,
            Name = profile.Name,
            Email = profile.Email,
            AvatarUrl = profile.AvatarUrl,
            CreatedAt = now,
        };
        var organization = new Organization { Id = Guid.CreateVersion7(), Name = profile.Login, CreatedAt = now };

        db.Users.Add(user);
        db.Organizations.Add(organization);
        db.Memberships.Add(new Membership
        {
            OrganizationId = organization.Id,
            UserId = user.Id,
            Role = MembershipRole.Owner,
            CreatedAt = now,
        });
        var project = new Project
        {
            Id = Guid.CreateVersion7(),
            OrganizationId = organization.Id,
            Name = FirstProjectName,
            Slug = FirstProjectSlug,
            RetentionDays = RetentionPolicy.DefaultDays,
            CreatedAt = now,
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync(cancellationToken);

        var actor = AuditActor.User(user.Id);
        await audit.AppendAsync(organization.Id, actor, AuditEvents.OrganizationCreated(organization), cancellationToken);
        await audit.AppendAsync(organization.Id, actor, AuditEvents.ProjectCreated(project), cancellationToken);
        return user.Id;
    }
}
