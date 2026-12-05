using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Pulse.Core.Retention;
using Pulse.Data.Audit;
using Pulse.Data.Entities;

namespace Pulse.Data.Tenancy;

/// <summary>
/// Creates a project (and the local organisation that owns it) when it does not
/// exist yet. Used by the <c>create-key</c> command for local development and the
/// demo; the dashboard creates projects for signed-in users. What it creates is
/// recorded in the organisation's audit log as done from the command line.
/// </summary>
public sealed partial class ProjectProvisioner(PulseDbContext db, TimeProvider time, AuditLog audit)
{
    /// <summary>Organisation that owns projects created from the command line.</summary>
    public const string LocalOrganization = "Local";

    /// <summary>Returns the id of the project with this slug in the local organisation, creating both if needed.</summary>
    public Task<Guid> EnsureProjectAsync(string slug, CancellationToken cancellationToken)
    {
        if (!IsValidSlug(slug))
        {
            throw new ArgumentException("A project slug is 1-64 lowercase letters, digits or dashes.", nameof(slug));
        }

        return audit.InTransactionAsync(() => EnsureAsync(slug, cancellationToken), cancellationToken);
    }

    private async Task<Guid> EnsureAsync(string slug, CancellationToken cancellationToken)
    {
        var createdOrganization = false;
        var organization = await db.Organizations.FirstOrDefaultAsync(o => o.Name == LocalOrganization, cancellationToken);
        if (organization is null)
        {
            organization = new Organization { Id = Guid.CreateVersion7(), Name = LocalOrganization, CreatedAt = time.GetUtcNow() };
            db.Organizations.Add(organization);
            createdOrganization = true;
        }

        var project = await db.Projects.FirstOrDefaultAsync(p => p.OrganizationId == organization.Id && p.Slug == slug, cancellationToken);
        var createdProject = project is null;
        if (project is null)
        {
            project = new Project
            {
                Id = Guid.CreateVersion7(),
                OrganizationId = organization.Id,
                Name = slug,
                Slug = slug,
                RetentionDays = RetentionPolicy.DefaultDays,
                CreatedAt = time.GetUtcNow(),
            };
            db.Projects.Add(project);
        }

        await db.SaveChangesAsync(cancellationToken);
        if (createdOrganization)
        {
            await audit.AppendAsync(organization.Id, AuditActor.CommandLine, AuditEvents.OrganizationCreated(organization), cancellationToken);
        }

        if (createdProject)
        {
            await audit.AppendAsync(organization.Id, AuditActor.CommandLine, AuditEvents.ProjectCreated(project), cancellationToken);
        }

        return project.Id;
    }

    public static bool IsValidSlug(string? slug) => slug is not null && SlugPattern().IsMatch(slug);

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();
}
