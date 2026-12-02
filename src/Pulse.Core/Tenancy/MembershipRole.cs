namespace Pulse.Core.Tenancy;

/// <summary>A user's role in an organisation.</summary>
public enum MembershipRole
{
    /// <summary>Reads traces and dashboards of every project in the organisation.</summary>
    Member = 0,

    /// <summary>Also manages keys, members, budgets, settings and replay.</summary>
    Owner = 1,
}
