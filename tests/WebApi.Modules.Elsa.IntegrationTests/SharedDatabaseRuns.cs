using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>One database for all tenants (<c>Elsa:PerTenantDatabases</c> off).</summary>
[Collection(EngineTests.Collection)]
public sealed class SharedDatabaseRuns(PostgresServer postgres)
{
    /// <summary>
    /// A known limitation, kept here so that it is not forgotten: Elsa's own unique index on a definition's id and
    /// version has no tenant column, and every tenant ships the same ids. Whoever lifts it turns this test around.
    /// </summary>
    [Fact]
    public async Task Only_the_first_tenant_can_import_the_shipped_workflows()
    {
        await using var replica = await Replica.StartAsync(
            await postgres.NewDatabaseAsync(TestContext.Current.CancellationToken), new FakePlatform(),
            new RecordingMessenger());

        Task<IReadOnlyList<ShippedImport>> ImportAsync(string tenant) => replica.InTenantAsync(tenant,
            (services, ct) => services.GetRequiredService<ShippedWorkflowImporter>().ImportAsync(ct));

        (await ImportAsync(Tenants.A)).ShouldAllBe(r => r.Outcome == ShippedImportOutcome.Imported);

        var refused = await Should.ThrowAsync<DbUpdateException>(() => ImportAsync(Tenants.B));
        var postgresError = refused.InnerException.ShouldBeOfType<PostgresException>();
        postgresError.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        postgresError.ConstraintName.ShouldBe("IX_WorkflowDefinition_DefinitionId_Version");
    }
}
