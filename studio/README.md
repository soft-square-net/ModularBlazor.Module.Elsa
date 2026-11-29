# Elsa Studio

`ElsaStudio.Host` is Elsa Studio 3.9.0 (the official NuGet packages, MIT) as a Blazor WebAssembly app. It is in neither
the solution nor the module bundle, and CI does not build it: a deployment that wants Studio publishes it itself.

```powershell
dotnet publish studio/ElsaStudio.Host -c Release -o <folder>
```

Serve its `wwwroot` behind the gateway under `/studio/elsa/`, removing that prefix when forwarding, on the same origin as
`/api/elsa/`. The platform's Aspire app host does this when `Studio:Elsa:Address` names where it is served from.

## What a deployment must set

- **Identity service:** `Identity:ElsaStudioClient:RedirectUris` (`<gateway>/studio/elsa/authentication/login-callback`)
  and `PostLogoutRedirectUris`. Without them the `elsa-studio` client is not registered. The same two under
  `Identity:ElsaViewerClient` register `elsa-viewer`. The app host sets all four with the route.
- **Studio:** `Authentication:OpenIdConnect:Authority` in its `appsettings.<Environment>.json`.
- **Who may frame it:** `Content-Security-Policy: frame-ancestors` on the gateway route. The app host sets it from
  `Studio:Elsa:FrameAncestor`; when publishing, nothing but the gateway's own origin may frame Studio unless that is set.

## Signing in

No token is handed to a frame. Studio signs in by itself: the identity service's sign-in cookie answers without a
password, and the token is for the tenant in `?tenant=`, only if the user is a member of it. `framed-signin.js` is needed
because .NET's authentication script skips its first silent sign-in inside any frame. `SignInRedirect` keeps the
signed-out fallback inside the app's base path.

What a user may do in Studio is decided by the module's API: the workflow permissions, held for the whole tenant.

## Run viewer

`/studio/elsa/workflows/instances/<run id>/view?tenant=<tenant>&viewer=1` shows one run, without Studio's bar and menu.
The app then signs in as `elsa-viewer`, which has only the `elsa.view` scope:

- the platform accepts that token on Elsa's API only;
- the module lets it call only the routes that draw a run, none of which writes (`ElsaViewerGate`);
- every call still needs the user's workflow permission. The viewer adds no right.

It shows a run's definition, state, inputs and outputs, so it is for holders of a workflow permission. Others who may see
a run's record get the trimmed timeline instead (`GET /api/elsa/runs/{id}/timeline?record=...`).

The gate does not limit a viewer to one run, and the same user can still sign in with another client.

## Known gaps

- The silent sign-in needs the client, the gateway and the identity service on the same site.
- The start page (`/studio/elsa/`) says nothing is at that address: no dashboard module is included. Open
  `/studio/elsa/workflows/definitions`.
- Arabic: only dates follow the culture (`ar-SA` shows Hijri dates); labels stay English and the layout left to right.
  Translating Studio and laying it out right to left is separate work.
- Two Studio tabs for different tenants in one browser tab would share one token store.
