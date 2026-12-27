namespace soft.square.net.Module.Elsa;

/// <summary>Where the workflow preview reads a definition from.</summary>
public static class WorkflowJson
{
    /// <summary>
    /// The latest version of a workflow as Elsa's own API serves it (the address Elsa Studio uses, behind the module's
    /// press filter and permission check): relative to the gateway, so the signed-in user's token and tenant apply.
    /// </summary>
    public static string Address(string definitionId) =>
        $"api/elsa/elsa/api/workflow-definitions/by-definition-id/{Uri.EscapeDataString(definitionId)}?versionOptions=Latest";

    /// <summary>The name saved pictures get: the workflow's name with only letters, digits and dashes.</summary>
    public static string FileName(string name)
    {
        var chars = name.Trim().Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray();
        var text = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? "workflow" : text;
    }
}
