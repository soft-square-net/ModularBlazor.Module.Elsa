using soft.square.net.WebApi.Contracts.Security;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

/// <summary>Where a caller holds one permission: tenant-wide, or only for some presses.</summary>
internal sealed record PressScope(bool Tenant, IReadOnlySet<string> Presses)
{
    private const string PressPrefix = "press:";

    /// <summary>Grants of other scope kinds (a category, a section) give nothing here.</summary>
    public static PressScope From(IEnumerable<string> scopes)
    {
        var all = scopes.ToList();
        return new(all.Contains(AccessScope.Tenant, StringComparer.OrdinalIgnoreCase),
            all.Where(s => s.StartsWith(PressPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(s => s[PressPrefix.Length..]).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// May read a definition of this label. Of the <c>system</c> ones, a press's right reaches only those shipped with the
    /// module: the others, among them every definition without a label, are the tenant's own.
    /// </summary>
    public bool CanRead(string label, bool shippedDefault) =>
        Tenant || (label == PressLabel.System ? shippedDefault && Presses.Count > 0 : Presses.Contains(label));

    /// <summary>May change or run something of this label: a system default is for tenant-wide holders only.</summary>
    public bool CanChange(string label) => Tenant || (label != PressLabel.System && Presses.Contains(label));
}

/// <summary>
/// The caller's press scopes for the three workflow permissions. The host's grants decide them; the permission middleware
/// puts them on the request, and the filter inside Elsa refuses a request that carries none.
/// </summary>
internal sealed record PressAccess(PressScope View, PressScope Design, PressScope Run)
{
    public static readonly object Item = new();

    public static async Task<PressAccess> OfAsync(IAccessScopes access, CancellationToken ct) => new(
        PressScope.From(await access.ScopesAsync("workflow.view", ct)),
        PressScope.From(await access.ScopesAsync("workflow.design", ct)),
        PressScope.From(await access.ScopesAsync("workflow.run", ct)));
}

/// <summary>
/// Whose a workflow definition is: a press id, or <see cref="System"/>. Every version carries it; a definition keeps the
/// label it was made with.
/// </summary>
internal static class PressLabel
{
    public const string Property = "softsquare.press";
    public const string System = "system";
}
