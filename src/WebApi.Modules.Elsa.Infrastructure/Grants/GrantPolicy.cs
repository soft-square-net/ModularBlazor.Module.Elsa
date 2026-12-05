using Microsoft.Extensions.Configuration;
using soft.square.net.WebApi.Contracts.Security;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;

/// <summary>
/// Which permissions a workflow may grant: those the module setting <see cref="Setting"/> lists, never one that could
/// move rights or act for someone else.
/// </summary>
internal sealed class GrantPolicy(IConfiguration settings)
{
    /// <summary>Permission names, separated by commas.</summary>
    public const string Setting = "Elsa:Grants:Permissions";

    public const string Default = "content.richtext.basic,content.richtext.full";

    public IReadOnlyList<string> Listed =>
        (settings[Setting] ?? Default).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Why no workflow may grant it, judged by the name and the setting alone; null when they allow it.</summary>
    public string? Refusal(string permission)
    {
        if (!Listed.Contains(permission, StringComparer.Ordinal))
            return $"'{permission}' is not a permission workflows may grant ({Setting}).";
        return IsNeverGranted(permission) ? $"'{permission}' can never be granted by a workflow." : null;
    }

    /// <summary>As <see cref="Refusal(string)"/>, and by what the permission's module declared about it.</summary>
    public string? Refusal(string permission, IReadOnlyList<ModulePermissionSet>? catalog)
    {
        if (Refusal(permission) is { } refused) return refused;
        if (catalog?.SelectMany(m => m.Permissions).FirstOrDefault(p => p.Name == permission) is not { } declared)
            return $"'{permission}' is not a permission of an installed module.";
        return declared.BlockedWhileActing ? $"'{permission}' can never be granted by a workflow." : null;
    }

    private static bool IsNeverGranted(string permission) =>
        permission.Contains('*') || PlatformPermissions.IsPlatform(permission) ||
        permission.StartsWith("workflow.", StringComparison.OrdinalIgnoreCase) ||
        permission.StartsWith("impersonation.", StringComparison.OrdinalIgnoreCase);
}
