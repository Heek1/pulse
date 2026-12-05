using System.Globalization;
using Pulse.Core.Audit;
using Pulse.Data.Entities;

namespace Pulse.Data.Audit;

/// <summary>Audit events for organisations and projects, with the same details wherever they happen.</summary>
public static class AuditEvents
{
    public static AuditEvent OrganizationCreated(Organization organization)
    {
        ArgumentNullException.ThrowIfNull(organization);
        return new AuditEvent(AuditActions.OrganizationCreated, Details: new Dictionary<string, string> { ["name"] = organization.Name });
    }

    public static AuditEvent OrganizationRenamed(string previousName, string name) =>
        new(AuditActions.OrganizationRenamed, Details: new Dictionary<string, string> { ["name"] = name, ["previousName"] = previousName });

    public static AuditEvent ProjectCreated(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new AuditEvent(
            AuditActions.ProjectCreated,
            project.Id,
            Details: new Dictionary<string, string>
            {
                ["name"] = project.Name,
                ["slug"] = project.Slug,
                ["retentionDays"] = project.RetentionDays.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>A project's changed settings: only the values that changed, as they are now.</summary>
    public static AuditEvent ProjectUpdated(Guid projectId, IReadOnlyDictionary<string, string> changes) =>
        new(AuditActions.ProjectUpdated, projectId, Details: changes);
}
