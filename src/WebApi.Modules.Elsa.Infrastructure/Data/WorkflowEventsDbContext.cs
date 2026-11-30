using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;

/// <summary>
/// The module's integration outbox and inbox, and the decision tasks its workflows ask people, in each tenant's
/// database. Elsa's own tables are in the engine's database (<c>ConnectionStrings:elsa</c>), so the inbox cannot make
/// what the handler does in Elsa happen once. The handler is idempotent instead.
/// </summary>
public sealed class WorkflowEventsDbContext(DbContextOptions<WorkflowEventsDbContext> options, ITenantContext tenant)
    : TenantDbContext(options, tenant)
{
    protected override string Schema => "elsa_events";

    protected override bool UsesIntegrationEvents => true;

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RunBindingRow>(run =>
        {
            run.ToTable("workflow_runs");
            run.HasKey(r => r.InstanceId);
            run.Property(r => r.InstanceId).HasMaxLength(128).ValueGeneratedNever();
            run.Property(r => r.RootInstanceId).HasMaxLength(128).IsRequired();
            run.Property(r => r.PressId).HasMaxLength(128).IsRequired();
            run.Property(r => r.DefinitionId).HasMaxLength(128).IsRequired();
            run.HasIndex(r => r.ProjectId);
        });
        modelBuilder.Entity<DecisionViewRow>(view =>
        {
            view.ToTable("decision_views");
            view.HasKey(v => new { v.TaskId, v.UserId });
            view.Property(v => v.TaskId).HasMaxLength(64);
            view.Property(v => v.UserId).HasMaxLength(128);
        });
        modelBuilder.Entity<DecisionTaskRow>(task =>
        {
            task.ToTable("decision_tasks");
            task.HasKey(t => t.Id);
            task.Property(t => t.Id).HasMaxLength(64).ValueGeneratedNever();
            task.Property(t => t.WorkflowInstanceId).HasMaxLength(128).IsRequired();
            task.Property(t => t.WorkflowDefinitionId).HasMaxLength(128).IsRequired();
            task.Property(t => t.ActivityInstanceId).HasMaxLength(128).IsRequired();
            task.Property(t => t.Question).IsRequired();
            task.Property(t => t.AssigneeUserId).HasMaxLength(128);
            task.Property(t => t.AssigneeUnitId).HasMaxLength(128);
            task.Property(t => t.AssigneePermission).HasMaxLength(200);
            task.Property(t => t.State).HasConversion<string>().HasMaxLength(16);
            task.Property(t => t.Choice).HasMaxLength(40);
            task.Property(t => t.AnsweredBy).HasMaxLength(128);
            task.Property(t => t.AnsweredByActor).HasMaxLength(128);
            task.Property(t => t.Version).IsConcurrencyToken(); // one answer wins
            task.HasIndex(t => new { t.State, t.ClosedAt });
        });
    }
}

internal sealed class WorkflowEventsDesignTimeFactory : IDesignTimeDbContextFactory<WorkflowEventsDbContext>
{
    public WorkflowEventsDbContext CreateDbContext(string[] args) =>
        new(TenantDbDesignTime.Options<WorkflowEventsDbContext>(args), TenantDbDesignTime.Tenant);
}
