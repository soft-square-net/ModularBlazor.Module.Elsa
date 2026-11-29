using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;

namespace soft.square.net.ElsaStudio.Host;

/// <summary>
/// Sends a user who is not signed in to the sign-in page <b>of this app</b>: relative to its base path
/// (<c>/studio/elsa/authentication/login</c>), not the site's root.
/// </summary>
public sealed class SignInRedirect : ComponentBase
{
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    protected override void OnInitialized() => Navigation.NavigateToLogin("authentication/login");
}
