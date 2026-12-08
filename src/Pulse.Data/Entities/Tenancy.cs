using Pulse.Core.Tenancy;

namespace Pulse.Data.Entities;

/// <summary>A team: owns projects and has members.</summary>
public sealed class Organization
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A person who signs in to the dashboard with GitHub.</summary>
public sealed class User
{
    public Guid Id { get; set; }

    /// <summary>Stable GitHub account id; logins can be renamed, ids cannot.</summary>
    public long GitHubId { get; set; }

    public required string Login { get; set; }

    public string? Name { get; set; }

    public string? Email { get; set; }

    public string? AvatarUrl { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A user's membership of an organisation.</summary>
public sealed class Membership
{
    public Guid OrganizationId { get; set; }

    public Guid UserId { get; set; }

    public MembershipRole Role { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>An application whose traces Pulse collects; the unit of tenant isolation.</summary>
public sealed class Project
{
    public Guid Id { get; set; }

    public Guid OrganizationId { get; set; }

    public required string Name { get; set; }

    /// <summary>URL-safe name, unique within the organisation.</summary>
    public required string Slug { get; set; }

    /// <summary>One of <see cref="Core.Retention.RetentionPolicy.AllowedDays"/>.</summary>
    public short RetentionDays { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// An ingest key (<c>pk_&lt;prefix&gt;_&lt;secret&gt;</c>). Only the prefix and an
/// Argon2id hash of the secret are stored; the full key is shown once.
/// </summary>
public sealed class ApiKey
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    /// <summary>Public lookup part of the key; unique across all projects.</summary>
    public required string Prefix { get; set; }

    /// <summary>Argon2id hash of the secret part, in PHC string format.</summary>
    public required string SecretHash { get; set; }

    public required string Name { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>
/// One entry of an organisation's hash-chained audit log (docs/decisions/0024).
/// Rows are append-only: a trigger refuses updates and deletes.
/// </summary>
public sealed class AuditRecord
{
    public Guid OrganizationId { get; set; }

    /// <summary>Position in the organisation's chain, from 1, without gaps.</summary>
    public long Seq { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    /// <summary>The user who acted, or <c>null</c> for the command line.</summary>
    public Guid? ActorId { get; set; }

    /// <summary>The actor's login when they acted.</summary>
    public string? ActorLogin { get; set; }

    public required string Action { get; set; }

    public Guid? ProjectId { get; set; }

    /// <summary>What the action was about within the project or organisation: a key or user id.</summary>
    public string? Subject { get; set; }

    /// <summary>A JSON object of strings, exactly as hashed.</summary>
    public required string Details { get; set; }

    public required string PreviousHash { get; set; }

    public required string Hash { get; set; }
}

/// <summary>The latest entry of an organisation's audit chain, locked by each append.</summary>
public sealed class AuditHead
{
    public Guid OrganizationId { get; set; }

    /// <summary>0 before the first entry.</summary>
    public long Seq { get; set; }

    public required string Hash { get; set; }
}

/// <summary>
/// A deleted project whose telemetry the workers are still removing
/// (docs/decisions/0037). The row goes once nothing of the project is left.
/// </summary>
public sealed class DeletedProject
{
    public Guid ProjectId { get; set; }

    public Guid OrganizationId { get; set; }

    public DateTimeOffset DeletedAt { get; set; }
}
