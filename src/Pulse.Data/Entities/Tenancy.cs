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
