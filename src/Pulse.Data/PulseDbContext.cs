using System.Globalization;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Pulse.Core.Budgets;
using Pulse.Core.Retention;
using Pulse.Data.Entities;

namespace Pulse.Data;

/// <summary>
/// Configuration tables (tenancy, keys, prices, sessions). The high-volume telemetry
/// tables — partitioned <c>traces</c> and <c>spans</c>, <c>rollups_minute</c> —
/// are created by raw SQL in the migrations and written with binary <c>COPY</c>,
/// not through EF Core.
/// </summary>
public sealed class PulseDbContext(DbContextOptions<PulseDbContext> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<Session> Sessions => Set<Session>();

    /// <summary>ASP.NET Core data-protection key ring, shared by every API instance (decision 0015).</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    public DbSet<Organization> Organizations => Set<Organization>();

    public DbSet<User> Users => Set<User>();

    public DbSet<Membership> Memberships => Set<Membership>();

    public DbSet<Project> Projects => Set<Project>();

    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<ModelPrice> ModelPrices => Set<ModelPrice>();

    /// <summary>Hash-chained audit log, one chain per organisation (decision 0024).</summary>
    public DbSet<AuditRecord> AuditEntries => Set<AuditRecord>();

    public DbSet<AuditHead> AuditHeads => Set<AuditHead>();

    /// <summary>Spending limits, one per project at most (decision 0026).</summary>
    public DbSet<Budget> Budgets => Set<Budget>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<Organization>(entity =>
        {
            entity.Property(o => o.Name).HasMaxLength(100);
            entity.Property(o => o.CreatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasIndex(u => u.GitHubId).IsUnique();
            entity.Property(u => u.GitHubId).HasColumnName("github_id");
            entity.Property(u => u.Login).HasMaxLength(39);
            entity.Property(u => u.Name).HasMaxLength(255);
            entity.Property(u => u.Email).HasMaxLength(320);
            entity.Property(u => u.AvatarUrl).HasMaxLength(2048);
            entity.Property(u => u.CreatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<Membership>(entity =>
        {
            entity.HasKey(m => new { m.OrganizationId, m.UserId });
            entity.HasIndex(m => m.UserId);
            entity.Property(m => m.Role).HasConversion<short>();
            entity.Property(m => m.CreatedAt).HasDefaultValueSql("now()");
            entity.HasOne<Organization>().WithMany().HasForeignKey(m => m.OrganizationId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Project>(entity =>
        {
            entity.HasIndex(p => new { p.OrganizationId, p.Slug }).IsUnique();
            entity.Property(p => p.Name).HasMaxLength(100);
            entity.Property(p => p.Slug).HasMaxLength(64);
            entity.Property(p => p.RetentionDays).HasDefaultValue(RetentionPolicy.DefaultDays);
            entity.Property(p => p.CreatedAt).HasDefaultValueSql("now()");
            entity.ToTable(table => table.HasCheckConstraint(
                "ck_projects_retention_days",
                $"retention_days IN ({string.Join(", ", RetentionPolicy.AllowedDays)})"));
            entity.HasOne<Organization>().WithMany().HasForeignKey(p => p.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ApiKey>(entity =>
        {
            entity.HasIndex(k => k.Prefix).IsUnique();
            entity.HasIndex(k => k.ProjectId);
            entity.Property(k => k.Prefix).HasMaxLength(32);
            entity.Property(k => k.SecretHash).HasMaxLength(256);
            entity.Property(k => k.Name).HasMaxLength(100);
            entity.Property(k => k.CreatedAt).HasDefaultValueSql("now()");
            entity.HasOne<Project>().WithMany().HasForeignKey(k => k.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Budget>(entity =>
        {
            var range = string.Create(CultureInfo.InvariantCulture, $"BETWEEN {BudgetRules.MinUsd} AND {BudgetRules.MaxUsd}");
            entity.ToTable("budgets", table =>
            {
                table.HasCheckConstraint("ck_budgets_limits", $"(monthly_usd IS NOT NULL OR daily_usd IS NOT NULL) AND (monthly_usd IS NULL OR monthly_usd {range}) AND (daily_usd IS NULL OR daily_usd {range})");
                table.HasCheckConstraint("ck_budgets_policy", "policy IN ('warn', 'downgrade', 'block')");
                table.HasCheckConstraint("ck_budgets_downgrades", "jsonb_typeof(downgrades) = 'array'");
            });
            entity.HasKey(b => b.ProjectId);
            entity.Property(b => b.MonthlyUsd).HasPrecision(12, 2);
            entity.Property(b => b.DailyUsd).HasPrecision(12, 2);
            entity.Property(b => b.Policy).HasMaxLength(16);
            entity.Property(b => b.Downgrades).HasColumnType("jsonb");
            entity.HasOne<Project>().WithOne().HasForeignKey<Budget>(b => b.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuditRecord>(entity =>
        {
            entity.ToTable("audit_entries", table =>
            {
                table.HasCheckConstraint("ck_audit_entries_seq", "seq >= 1");
                table.HasCheckConstraint("ck_audit_entries_hashes", "hash ~ '^[0-9a-f]{64}$' AND previous_hash ~ '^[0-9a-f]{64}$'");
            });
            entity.HasKey(e => new { e.OrganizationId, e.Seq });
            entity.Property(e => e.Seq).ValueGeneratedNever();
            entity.Property(e => e.ActorLogin).HasMaxLength(39);
            entity.Property(e => e.Action).HasMaxLength(64);
            entity.Property(e => e.Subject).HasMaxLength(64);
            entity.Property(e => e.Details).HasMaxLength(4096);
            entity.Property(e => e.PreviousHash).HasMaxLength(64);
            entity.Property(e => e.Hash).HasMaxLength(64);

            // The log outlives what it describes: no foreign keys to users or projects, and an
            // organisation with a log cannot be deleted by accident.
            entity.HasOne<Organization>().WithMany().HasForeignKey(e => e.OrganizationId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AuditHead>(entity =>
        {
            entity.ToTable("audit_heads", table => table.HasCheckConstraint("ck_audit_heads", "seq >= 0 AND hash ~ '^[0-9a-f]{64}$'"));
            entity.HasKey(h => h.OrganizationId);
            entity.Property(h => h.Hash).HasMaxLength(64);
            entity.HasOne<Organization>().WithMany().HasForeignKey(h => h.OrganizationId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Session>(entity =>
        {
            entity.HasKey(s => s.TokenHash);
            entity.HasIndex(s => s.UserId);
            entity.HasIndex(s => s.ExpiresAt);
            entity.Property(s => s.TokenHash).HasMaxLength(32);
            entity.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ModelPrice>(entity =>
        {
            entity.HasKey(p => new { p.Provider, p.Model, p.ValidFrom });
            entity.Property(p => p.Provider).HasMaxLength(64);
            entity.Property(p => p.Model).HasMaxLength(128);
            entity.Property(p => p.InputPerMTok).HasColumnName("input_per_mtok").HasPrecision(12, 6);
            entity.Property(p => p.OutputPerMTok).HasColumnName("output_per_mtok").HasPrecision(12, 6);
        });
    }
}
