using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;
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
            task.Property(t => t.ActivityId).HasMaxLength(128);
            task.Property(t => t.Question).IsRequired();
            task.Property(t => t.AssigneeUserId).HasMaxLength(128);
            task.Property(t => t.AssigneeUnitId).HasMaxLength(128);
            task.Property(t => t.AssigneePermission).HasMaxLength(200);
            task.Property(t => t.ApproversAction).HasMaxLength(64);
            task.Property(t => t.State).HasConversion<string>().HasMaxLength(16);
            task.Property(t => t.Choice).HasMaxLength(40);
            task.Property(t => t.AnsweredBy).HasMaxLength(128);
            task.Property(t => t.AnsweredByActor).HasMaxLength(128);
            task.Property(t => t.Version).IsConcurrencyToken(); // one answer wins
            task.HasIndex(t => new { t.State, t.ClosedAt });
        });
        // Runs for other modules' records. Newsroom runs stay in workflow_runs.
        modelBuilder.Entity<RecordRunRow>(run =>
        {
            run.ToTable("workflow_record_runs");
            run.HasKey(r => r.InstanceId);
            run.Property(r => r.InstanceId).HasMaxLength(128).ValueGeneratedNever();
            run.Property(r => r.Domain).HasMaxLength(64).IsRequired();
            run.Property(r => r.Module).HasMaxLength(64).IsRequired();
            run.Property(r => r.RecordType).HasMaxLength(64).IsRequired();
            run.Property(r => r.RecordId).HasMaxLength(128).IsRequired();
            run.Property(r => r.Area).HasMaxLength(200).IsRequired();
            run.Property(r => r.DefinitionId).HasMaxLength(128).IsRequired();
            run.Property(r => r.EventKey).HasMaxLength(64).IsRequired();
            run.Property(r => r.Occurrence).HasMaxLength(200).IsRequired();
            run.Ignore(r => r.Record);
            run.HasIndex(r => new { r.Module, r.RecordType, r.RecordId });
        });
        modelBuilder.Entity<RunSignalRow>(signal =>
        {
            signal.ToTable("workflow_signals");
            signal.HasKey(s => new { s.InstanceId, s.Module, s.Occurrence });
            signal.Property(s => s.InstanceId).HasMaxLength(128);
            signal.Property(s => s.Module).HasMaxLength(64);
            signal.Property(s => s.Occurrence).HasMaxLength(200);
            signal.Property(s => s.EventKey).HasMaxLength(64).IsRequired();
            signal.Property(s => s.ConsumedBy).HasMaxLength(128).IsConcurrencyToken(); // one step takes it
        });
        modelBuilder.Entity<RunCommandRow>(command =>
        {
            command.ToTable("workflow_commands");
            command.HasKey(c => c.CommandId);
            command.Property(c => c.CommandId).HasMaxLength(128).ValueGeneratedNever();
            command.Property(c => c.InstanceId).HasMaxLength(128).IsRequired();
            command.Property(c => c.Module).HasMaxLength(64).IsRequired();
            command.Property(c => c.ActionKey).HasMaxLength(64).IsRequired();
            command.Property(c => c.Envelope).IsRequired();
        });
        modelBuilder.Entity<ProviderDeclarationRow>(declaration =>
        {
            declaration.ToTable("workflow_provider_declarations");
            declaration.HasKey(d => new { d.TenantId, d.Module, d.Kind, d.Key, d.Version });
            declaration.Property(d => d.TenantId).HasMaxLength(128);
            declaration.Property(d => d.Module).HasMaxLength(64);
            declaration.Property(d => d.Kind).HasMaxLength(16);
            declaration.Property(d => d.Key).HasMaxLength(64);
            declaration.Property(d => d.Domain).HasMaxLength(64).IsRequired();
            declaration.Property(d => d.Declaration).IsRequired();
        });
    }
}

internal sealed class WorkflowEventsDesignTimeFactory : IDesignTimeDbContextFactory<WorkflowEventsDbContext>
{
    public WorkflowEventsDbContext CreateDbContext(string[] args) =>
        new(TenantDbDesignTime.Options<WorkflowEventsDbContext>(args), TenantDbDesignTime.Tenant);
}
