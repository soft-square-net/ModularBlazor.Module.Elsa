using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;

namespace soft.square.net.ElsaStudio.Host;

/// <summary>
/// What a workflow's author has to know: the names they give its steps are shown, in the post's run timeline, to everyone
/// who may see the post. Shown on the workflow definition pages until closed. Its two texts are this host's own, not Elsa
/// Studio's, so they are not in the catalog of the packages' texts.
/// </summary>
public sealed class AuthorNotice : ComponentBase, IDisposable
{
    private bool _closed;

    [Inject] private NavigationManager Navigation { get; set; } = default!;

    /// <summary>The notice and its close button's name for a page, or null where no workflow is written.</summary>
    /// <param name="path">The page's address relative to Studio's base.</param>
    public static (string Text, string Close)? For(string path, bool arabic)
    {
        var page = path.Split('?', '#')[0].Trim('/');
        var authoring = page.Equals("workflows/definitions", StringComparison.OrdinalIgnoreCase) ||
                        page.StartsWith("workflows/definitions/", StringComparison.OrdinalIgnoreCase);
        if (!authoring) return null;
        return arabic
            ? ("كل من يستطيع رؤية منشور يمكنه قراءة الأسماء التي تعطيها لخطوات سير العمل الخاص به.", "إغلاق")
            : ("Everyone who may see a post can read the names you give its workflow's steps.", "Close");
    }

    protected override void OnInitialized() => Navigation.LocationChanged += OnLocationChanged;

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e) => _ = InvokeAsync(StateHasChanged);

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        if (_closed) return;
        var notice = For(Navigation.ToBaseRelativePath(Navigation.Uri), CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft);
        if (notice is not var (text, close)) return;

        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", "author-notice");
        builder.AddAttribute(2, "role", "note");
        builder.OpenElement(3, "span");
        builder.AddContent(4, text);
        builder.CloseElement();
        builder.OpenElement(5, "button");
        builder.AddAttribute(6, "type", "button");
        builder.AddAttribute(7, "aria-label", close);
        builder.AddAttribute(8, "title", close);
        builder.AddAttribute(9, "onclick", EventCallback.Factory.Create(this, () => _closed = true));
        builder.AddContent(10, "×");
        builder.CloseElement();
        builder.CloseElement();
    }

    public void Dispose() => Navigation.LocationChanged -= OnLocationChanged;
}
