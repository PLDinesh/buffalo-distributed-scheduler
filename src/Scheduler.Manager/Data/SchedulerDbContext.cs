using Microsoft.EntityFrameworkCore;
using Scheduler.Manager.Data.Entities;

namespace Scheduler.Manager.Data;

public sealed class SchedulerDbContext(DbContextOptions<SchedulerDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<Calendar> Calendars => Set<Calendar>();
    public DbSet<CalendarHoliday> CalendarHolidays => Set<CalendarHoliday>();
    public DbSet<Workflow> Workflows => Set<Workflow>();
    public DbSet<WorkflowStep> WorkflowSteps => Set<WorkflowStep>();
    public DbSet<StepDependency> StepDependencies => Set<StepDependency>();
    public DbSet<WorkflowSchedule> WorkflowSchedules => Set<WorkflowSchedule>();
    public DbSet<WorkflowRun> WorkflowRuns => Set<WorkflowRun>();
    public DbSet<StepRun> StepRuns => Set<StepRun>();
    public DbSet<StepLogChunk> StepLogChunks => Set<StepLogChunk>();
    public DbSet<Connection> Connections => Set<Connection>();
    public DbSet<SecretEntry> Secrets => Set<SecretEntry>();
    public DbSet<PgpKey> PgpKeys => Set<PgpKey>();
    public DbSet<RuleSet> RuleSets => Set<RuleSet>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<ProcessedReceipt> ProcessedReceipts => Set<ProcessedReceipt>();
    public DbSet<AgentEnvironment> AgentEnvironments => Set<AgentEnvironment>();
    public DbSet<AlertRule> AlertRules => Set<AlertRule>();
    public DbSet<AlertInstance> AlertInstances => Set<AlertInstance>();
    public DbSet<ExecutionQueue> ExecutionQueues => Set<ExecutionQueue>();
    public DbSet<ResourceLock> ResourceLocks => Set<ResourceLock>();
    public DbSet<ResourceAllocation> ResourceAllocations => Set<ResourceAllocation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Username).IsUnique();
            e.Property(x => x.Username).HasMaxLength(128).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(256);
            e.Property(x => x.Email).HasMaxLength(256);
            e.Property(x => x.AuthProvider).HasMaxLength(64);
        });

        modelBuilder.Entity<Role>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
        });

        modelBuilder.Entity<UserRole>(e =>
        {
            e.HasKey(x => new { x.UserId, x.RoleId });
            e.HasOne(x => x.User).WithMany(u => u.UserRoles).HasForeignKey(x => x.UserId);
            e.HasOne(x => x.Role).WithMany(r => r.UserRoles).HasForeignKey(x => x.RoleId);
        });

        modelBuilder.Entity<Agent>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<Calendar>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Code).HasMaxLength(64).IsRequired();
            e.Property(x => x.TimeZoneId).HasMaxLength(128);
        });

        modelBuilder.Entity<CalendarHoliday>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.CalendarId, x.HolidayDate }).IsUnique();
            e.HasOne(x => x.Calendar).WithMany(c => c.Holidays).HasForeignKey(x => x.CalendarId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Workflow>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Key, x.Version }).IsUnique();
            e.Property(x => x.Key).HasMaxLength(128).IsRequired();
            e.Property(x => x.Name).HasMaxLength(256).IsRequired();
        });

        modelBuilder.Entity<WorkflowStep>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.WorkflowId, x.StepKey }).IsUnique();
            e.Property(x => x.StepKey).HasMaxLength(128).IsRequired();
            e.HasOne(x => x.Workflow).WithMany(w => w.Steps).HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StepDependency>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne(x => x.Workflow).WithMany(w => w.Dependencies).HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Step).WithMany().HasForeignKey(x => x.StepId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.DependsOnStep).WithMany().HasForeignKey(x => x.DependsOnStepId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowSchedule>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne(x => x.Workflow).WithMany(w => w.Schedules).HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowRun>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.WorkflowId, x.QueuedAtUtc });
        });

        modelBuilder.Entity<StepRun>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.WorkflowRunId, x.StepKey, x.Attempt }).IsUnique();
            e.HasOne(x => x.WorkflowRun).WithMany(r => r.StepRuns).HasForeignKey(x => x.WorkflowRunId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StepLogChunk>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.StepRunId, x.ChunkIndex }).IsUnique();
        });

        modelBuilder.Entity<Connection>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<SecretEntry>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Key).IsUnique();
        });

        modelBuilder.Entity<PgpKey>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<RuleSet>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<AuditLog>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.TimestampUtc);
        });

        modelBuilder.Entity<ProcessedReceipt>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.Property(x => x.IdempotencyKey).HasMaxLength(256).IsRequired();
        });

        modelBuilder.Entity<AgentEnvironment>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.AgentId, x.Name }).IsUnique();
            e.Property(x => x.AgentName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(280).IsRequired();
        });

        modelBuilder.Entity<AlertRule>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.EventType).HasMaxLength(64).IsRequired();
            e.Property(x => x.ChannelType).HasMaxLength(32).IsRequired();
        });

        modelBuilder.Entity<AlertInstance>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Status, x.CreatedAtUtc });
            e.HasIndex(x => new { x.EventType, x.WorkflowRunId, x.StepRunId, x.AgentId });
            e.Property(x => x.EventType).HasMaxLength(64).IsRequired();
            e.Property(x => x.Severity).HasMaxLength(32).IsRequired();
            e.Property(x => x.Status).HasMaxLength(32).IsRequired();
        });

        modelBuilder.Entity<ExecutionQueue>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.State).HasMaxLength(32).IsRequired();
            e.Property(x => x.DispatchStrategy).HasMaxLength(32).IsRequired();
        });

        modelBuilder.Entity<ResourceLock>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<ResourceAllocation>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.StepRunId);
            e.HasOne(x => x.ResourceLock).WithMany().HasForeignKey(x => x.ResourceLockId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
