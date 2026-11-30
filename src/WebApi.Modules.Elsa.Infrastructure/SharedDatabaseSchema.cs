using Npgsql;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Workflows;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure;

/// <summary>
/// The one change the module makes to Elsa's own schema, in the database all tenants share. Elsa makes a definition's
/// id and version unique across the whole table, so only one tenant could have a workflow that ships with the module.
/// The index gets the tenant, under its own name, so that an Elsa migration that drops it by name still finds it.
/// <para>
/// It looks at the index each time the engine starts, not once: an Elsa upgrade may put its own index back. Check this
/// at every Elsa upgrade. Not for a tenant's own database, which holds one tenant.
/// </para>
/// </summary>
internal static class SharedDatabaseSchema
{
    public const string DefinitionIndex = "IX_WorkflowDefinition_DefinitionId_Version";

    public static async Task WidenDefinitionIndexAsync(string connectionString, string schema, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // One replica at a time; the lock ends with the transaction.
        await using (var turn = new NpgsqlCommand(
                         "SELECT pg_advisory_xact_lock(hashtext('softsquare.elsa.schema'))", connection, transaction))
            await turn.ExecuteNonQueryAsync(ct);

        await using (var current = new NpgsqlCommand(
                         "SELECT indexdef FROM pg_indexes WHERE schemaname = @schema AND indexname = @index",
                         connection, transaction))
        {
            current.Parameters.AddWithValue("schema", schema);
            current.Parameters.AddWithValue("index", DefinitionIndex);
            if (await current.ExecuteScalarAsync(ct) is string definition &&
                definition.Contains("TenantId", StringComparison.Ordinal))
                return;
        }

        // COALESCE: PostgreSQL would otherwise let rows without a tenant repeat. The definition id stays first, for
        // Elsa's lookups by it.
        var quoted = Quote(schema);
        await using (var widen = new NpgsqlCommand(
                         $"""
                          DROP INDEX IF EXISTS {quoted}.{Quote(DefinitionIndex)};
                          CREATE UNIQUE INDEX {Quote(DefinitionIndex)} ON {quoted}."WorkflowDefinitions"
                              ("DefinitionId", "Version", (COALESCE("TenantId", '')));
                          """, connection, transaction))
            await widen.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// What a tenant could leave behind before <see cref="SharedWorkflowGuard"/>: a shared row that Elsa's populator did
    /// not write (not made by the code materializer, or without the row id the module gives a code workflow's version;
    /// every tenant runs a published one), and a newsroom workflow's row id in one tenant's hands (the others no longer
    /// have that version). Only reads: removing them is the operator's to decide.
    /// </summary>
    public static async Task<List<string>> SharedRowsNotFromCodeAsync(string connectionString, string schema,
        CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var query = new NpgsqlCommand(
            $"""
             SELECT "DefinitionId", "Version", "Id" FROM {Quote(schema)}."WorkflowDefinitions"
             WHERE ("TenantId" = '*'
                     AND ("MaterializerName" <> 'CLR' OR "Id" <> "DefinitionId" || ':v' || "Version"))
                 OR ("TenantId" IS DISTINCT FROM '*' AND "Id" ~ @codeRowId)
             ORDER BY "DefinitionId", "Version"
             """, connection);
        query.Parameters.AddWithValue("codeRowId", $"^({DefaultWorkflows.Post}|{DefaultWorkflows.Content}):v[0-9]+$");
        await using var reader = await query.ExecuteReaderAsync(ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct))
            rows.Add($"'{reader.GetString(0)}' version {reader.GetInt32(1)} (row '{reader.GetString(2)}')");
        return rows;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
