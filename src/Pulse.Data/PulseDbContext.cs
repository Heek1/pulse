using System.Globalization;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Pulse.Core.Alerts;
using Pulse.Core.Budgets;
using Pulse.Core.Feedback;
using Pulse.Core.Replay;
using Pulse.Core.Retention;
using Pulse.Data.Entities;
using AlertLimits = Pulse.Core.Alerts.AlertRules;
using DeadLetterRules = Pulse.Core.Ingest.DeadLetters;
using EvalLimits = Pulse.Core.Evals.EvalRules;
using JudgeRules = Pulse.Core.Evals.JudgeRules;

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

    /// <summary>Alert rules, their events and the webhook outbox (decision 0028).</summary>
    public DbSet<AlertRule> AlertRules => Set<AlertRule>();

    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();

    public DbSet<AlertDelivery> AlertDeliveries => Set<AlertDelivery>();

    /// <summary>Each project's own provider keys for Replay, encrypted (decision 0035).</summary>
    public DbSet<ProviderKey> ProviderKeys => Set<ProviderKey>();

    /// <summary>Deleted projects whose telemetry is still being removed (decision 0037).</summary>
    public DbSet<DeletedProject> DeletedProjects => Set<DeletedProject>();

    /// <summary>Stream entries the workers could not store, per project (decision 0041).</summary>
    public DbSet<DeadLetter> DeadLetters => Set<DeadLetter>();

    public DbSet<DeadLetterOverflow> DeadLetterOverflows => Set<DeadLetterOverflow>();

    /// <summary>What people thought of traces (decision 0051).</summary>
    public DbSet<TraceFeedback> TraceFeedback => Set<TraceFeedback>();

    /// <summary>Checks a project runs on its model calls' replies (decision 0044).</summary>
    public DbSet<Evaluator> Evaluators => Set<Evaluator>();

    /// <summary>Sampled calls waiting for their judge (decision 0044).</summary>
    public DbSet<EvalQueueItem> EvalQueue => Set<EvalQueueItem>();

    /// <summary>What each judge spent per day (decision 0044).</summary>
    public DbSet<EvaluatorUsage> EvaluatorUsage => Set<EvaluatorUsage>();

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

        ConfigureAlerts(modelBuilder);

        // No foreign key: the project row is gone by the time this one is read.
        modelBuilder.Entity<DeletedProject>(entity =>
        {
            entity.ToTable("deleted_projects");
            entity.HasKey(d => d.ProjectId);
            entity.Property(d => d.ProjectId).ValueGeneratedNever();
        });

        modelBuilder.Entity<DeadLetter>(entity =>
        {
            entity.ToTable("dead_letters", table =>
                table.HasCheckConstraint("ck_dead_letters_counts", "failures >= 0 AND spans >= 0 AND traces >= 0"));
            entity.Property(d => d.Id).ValueGeneratedNever();
            entity.HasIndex(d => d.EntryId).IsUnique();
            // The list reads a project's newest first; the maintenance pass deletes by expiry.
            entity.HasIndex(d => new { d.ProjectId, d.Id }).IsDescending(false, true);
            entity.HasIndex(d => d.ExpiresAt);
            entity.Property(d => d.EntryId).HasMaxLength(DeadLetterRules.MaxEntryIdLength);
            entity.Property(d => d.Error).HasMaxLength(DeadLetterRules.MaxErrorLength);
            entity.HasOne<Project>().WithMany().HasForeignKey(d => d.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Evaluator>(entity =>
        {
            var rules = string.Join(", ", EvalLimits.Names.Select(r => $"'{r}'"));
            var providers = string.Join(", ", ReplayProviders.All.Select(p => $"'{p}'"));
            entity.ToTable("evaluators", table =>
            {
                table.HasCheckConstraint("ck_evaluators_kind", $"kind IN ('rule', '{JudgeRules.Kind}')");
                table.HasCheckConstraint("ck_evaluators_rule", $"rule IS NULL OR rule IN ({rules})");
                table.HasCheckConstraint("ck_evaluators_rule_set", "kind <> 'rule' OR rule IS NOT NULL");
                table.HasCheckConstraint(
                    "ck_evaluators_judge_set",
                    $"kind <> '{JudgeRules.Kind}' OR (criterion IS NOT NULL AND judge_provider IS NOT NULL AND judge_model IS NOT NULL " +
                    "AND sample_percent IS NOT NULL AND daily_limit IS NOT NULL)");
                table.HasCheckConstraint("ck_evaluators_judge_provider", $"judge_provider IS NULL OR judge_provider IN ({providers})");
                table.HasCheckConstraint(
                    "ck_evaluators_sample_percent", $"sample_percent IS NULL OR sample_percent BETWEEN 1 AND {JudgeRules.MaxSamplePercent}");
                table.HasCheckConstraint("ck_evaluators_daily_limit", $"daily_limit IS NULL OR daily_limit BETWEEN 1 AND {JudgeRules.MaxDailyLimit}");
            });
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.HasIndex(e => new { e.ProjectId, e.CreatedAt });
            entity.Property(e => e.Name).HasMaxLength(EvalLimits.MaxNameLength);
            entity.Property(e => e.Kind).HasMaxLength(8);
            entity.Property(e => e.Rule).HasMaxLength(16);
            entity.Property(e => e.Value).HasMaxLength(EvalLimits.MaxPatternLength);
            entity.Property(e => e.SpanName).HasMaxLength(EvalLimits.MaxSpanNameLength);
            entity.Property(e => e.Model).HasMaxLength(BudgetRules.MaxModelLength);
            entity.Property(e => e.Criterion).HasMaxLength(JudgeRules.MaxCriterionLength);
            entity.Property(e => e.JudgeProvider).HasMaxLength(16);
            entity.Property(e => e.JudgeModel).HasMaxLength(BudgetRules.MaxModelLength);
            entity.Property(e => e.LastError).HasMaxLength(32);
            entity.HasOne<Project>().WithMany().HasForeignKey(e => e.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EvalQueueItem>(entity =>
        {
            entity.ToTable("eval_queue");
            // A call is queued once per judge: storing its batch again inserts nothing.
            entity.HasKey(q => new { q.EvaluatorId, q.TraceId, q.SpanId });
            entity.HasIndex(q => q.NextAttemptAt);
            entity.HasOne<Evaluator>().WithMany().HasForeignKey(q => q.EvaluatorId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EvaluatorUsage>(entity =>
        {
            entity.ToTable("evaluator_usage");
            entity.HasKey(u => new { u.EvaluatorId, u.Day });
            entity.Property(u => u.CostUsd).HasPrecision(18, 8);
            entity.HasOne<Evaluator>().WithMany().HasForeignKey(u => u.EvaluatorId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeadLetterOverflow>(entity =>
        {
            entity.ToTable("dead_letter_overflow", table => table.HasCheckConstraint("ck_dead_letter_overflow_count", "count > 0"));
            entity.HasKey(o => o.ProjectId);
            entity.Property(o => o.ProjectId).ValueGeneratedNever();
            entity.HasOne<Project>().WithOne().HasForeignKey<DeadLetterOverflow>(o => o.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TraceFeedback>(entity =>
        {
            entity.ToTable("trace_feedback", table => table.HasCheckConstraint("ck_trace_feedback_rating", "rating IN (0, 1)"));
            entity.HasKey(f => new { f.ProjectId, f.TraceId });
            // Reports read a project's storage days; the maintenance pass deletes by retention class and day.
            entity.HasIndex(f => new { f.ProjectId, f.Day });
            entity.HasIndex(f => new { f.RetentionDays, f.Day });
            entity.Property(f => f.Rating).HasConversion<short>();
            entity.Property(f => f.Comment).HasMaxLength(FeedbackRules.MaxCommentLength);
            entity.HasOne<Project>().WithMany().HasForeignKey(f => f.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProviderKey>(entity =>
        {
            var providers = string.Join(", ", ReplayProviders.All.Select(p => $"'{p}'"));
            entity.ToTable("provider_keys", table => table.HasCheckConstraint("ck_provider_keys_provider", $"provider IN ({providers})"));
            entity.HasKey(k => new { k.ProjectId, k.Provider });
            entity.Property(k => k.Provider).HasMaxLength(16);
            entity.Property(k => k.KeyProtected).HasMaxLength(2048);
            entity.Property(k => k.Hint).HasMaxLength(ProviderKeyRules.HintLength);
            entity.HasOne<Project>().WithMany().HasForeignKey(k => k.ProjectId).OnDelete(DeleteBehavior.Cascade);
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
            entity.Property(p => p.CacheReadPerMTok).HasColumnName("cache_read_per_mtok").HasPrecision(12, 6);
            entity.Property(p => p.CacheWritePerMTok).HasColumnName("cache_write_per_mtok").HasPrecision(12, 6);
            entity.Property(p => p.CacheWriteLongPerMTok).HasColumnName("cache_write_long_per_mtok").HasPrecision(12, 6);
        });
    }

    private static void ConfigureAlerts(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AlertRule>(entity =>
        {
            entity.ToTable("alert_rules", table =>
            {
                table.HasCheckConstraint("ck_alert_rules_metric", "metric IN ('error_rate', 'cost', 'p95_latency', 'calls')");
                table.HasCheckConstraint("ck_alert_rules_comparison", "comparison IN ('above', 'below')");
                table.HasCheckConstraint("ck_alert_rules_state", "state IN ('ok', 'firing')");
                table.HasCheckConstraint(
                    "ck_alert_rules_window",
                    string.Create(CultureInfo.InvariantCulture, $"window_minutes BETWEEN {AlertLimits.MinWindowMinutes} AND {AlertLimits.MaxWindowMinutes}"));
                table.HasCheckConstraint("ck_alert_rules_threshold", "threshold >= 0 AND threshold <= 100000000");
                table.HasCheckConstraint("ck_alert_rules_webhook_url", "webhook_url LIKE 'https://%'");
            });
            entity.HasIndex(r => r.ProjectId);
            entity.Property(r => r.Name).HasMaxLength(AlertLimits.MaxNameLength);
            entity.Property(r => r.Metric).HasMaxLength(16);
            entity.Property(r => r.Comparison).HasMaxLength(8);
            entity.Property(r => r.State).HasMaxLength(8);
            entity.Property(r => r.WebhookUrl).HasMaxLength(WebhookAddressPolicy.MaxUrlLength);
            entity.Property(r => r.SecretProtected).HasMaxLength(1024);
            entity.HasOne<Project>().WithMany().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AlertEvent>(entity =>
        {
            entity.ToTable("alert_events", table =>
                table.HasCheckConstraint("ck_alert_events_resolved", "(resolved_value IS NULL OR resolved_at IS NOT NULL) AND (resolved_at IS NULL OR resolved_at >= fired_at)"));
            entity.HasIndex(e => new { e.ProjectId, e.FiredAt });
            // At most one open event per rule: the evaluator's transitions can never open a second.
            entity.HasIndex(e => e.RuleId).IsUnique().HasFilter("resolved_at IS NULL").HasDatabaseName("ux_alert_events_open");
            entity.HasOne<AlertRule>().WithMany().HasForeignKey(e => e.RuleId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AlertDelivery>(entity =>
        {
            entity.ToTable("alert_deliveries", table =>
            {
                table.HasCheckConstraint("ck_alert_deliveries_kind", "kind IN ('firing', 'resolved', 'test')");
                table.HasCheckConstraint("ck_alert_deliveries_status", "status IN ('pending', 'delivered', 'failed')");
                table.HasCheckConstraint("ck_alert_deliveries_due", "(status = 'pending') = (next_attempt_at IS NOT NULL)");
                table.HasCheckConstraint("ck_alert_deliveries_attempts", "attempts >= 0");
            });
            // The delivery loop reads due rows; the dashboard reads a rule's latest.
            entity.HasIndex(d => d.NextAttemptAt).HasFilter("status = 'pending'").HasDatabaseName("ix_alert_deliveries_due");
            entity.HasIndex(d => new { d.RuleId, d.CreatedAt });
            entity.Property(d => d.Kind).HasMaxLength(8);
            entity.Property(d => d.Status).HasMaxLength(16);
            entity.Property(d => d.LastError).HasMaxLength(32);
            entity.HasOne<AlertRule>().WithMany().HasForeignKey(d => d.RuleId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AlertEvent>().WithMany().HasForeignKey(d => d.EventId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
