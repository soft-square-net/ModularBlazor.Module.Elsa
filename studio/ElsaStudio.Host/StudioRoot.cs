using System.Globalization;
using Elsa.Studio.Shell;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;

namespace soft.square.net.ElsaStudio.Host;

/// <summary>
/// Elsa Studio's app inside MudBlazor's right-to-left provider. Elsa Studio has no right-to-left setting of its own; the
/// provider's cascading value reaches its layout, menus, popovers and dialogs. The direction is the current language's.
/// </summary>
public sealed class StudioRoot : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<MudRTLProvider>(0);
        builder.AddComponentParameter(1, nameof(MudRTLProvider.RightToLeft), CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft);
        builder.AddComponentParameter(2, nameof(MudRTLProvider.ChildContent), (RenderFragment)(inner =>
        {
            inner.OpenComponent<App>(0);
            inner.CloseComponent();
            inner.OpenComponent<AuthorNotice>(1);
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    }
}
