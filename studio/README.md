# Elsa Studio

`ElsaStudio.Host` is Elsa Studio 3.9.0 (the official NuGet packages, MIT) as a Blazor WebAssembly app. It is in neither
the solution nor the module bundle; CI only builds and tests it. A deployment that wants Studio publishes it itself.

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

## Arabic and right to left

Add the language to the frame's address, next to the tenant: `/studio/elsa/?tenant=acme&culture=ar` (`ar` or `en`; the
viewer takes it too). Studio keeps it across the sign-in redirect. Served from the same origin as the platform's client,
it also reads the client's saved choice (`mb.culture`). When neither says anything, Studio keeps the culture saved in this
browser (`BlazorCulture`), and the default stays English. A language the platform names wins over the saved one. As hosted
here, Studio shows no language picker, so whoever builds the frame's address has to add `culture`.

- **Texts.** Elsa Studio 3.9.0's packages carry no translation. Their pages ask `ILocalizationProvider` for each text,
  and `Localization/ar.json` is this host's answer (`ArabicLocalizationProvider`). MudBlazor's own texts come from
  `MudBlazor.Translations`, which Studio's localization module already adds.
- **Layout.** `StudioRoot` puts Studio in MudBlazor's `MudRTLProvider`; `language.js` sets `<html dir lang>` before the app
  starts. `rtl.css` keeps the diagram's geometry and code left to right.
- **Dates.** Arabic is the culture `ar`, as in the platform's client: Gregorian. `ar-SA` would show Hijri dates.
- **Still English.** Text the packages write without asking the localizer, text they build at run time before asking, and
  what the server sends (activity names, categories, property names and descriptions). Fixing the first two means
  changing Elsa Studio itself.

On an Elsa Studio upgrade, run the tests: they read every text the packages ask the localizer for and fail on a new one
without a translation, or on a translation no longer used.

```powershell
dotnet test studio/ElsaStudio.Host.Tests
```

## What authors are told

The names given to a workflow's steps appear in a post's run timeline, which everyone who may see the post can read. On
the workflow definition pages the host says so, in English or Arabic, until the note is closed (`AuthorNotice`). Studio's
display texts are not in the timeline.

## Run viewer

`/studio/elsa/workflows/instances/<run id>/view?tenant=<tenant>&viewer=1` shows one run, without Studio's bar and menu.
The app then signs in as `elsa-viewer`, which has only the `elsa.view` scope:

- the platform accepts that token on Elsa's API and on one request besides it, Content's yes-or-no run check
  (`GET /api/content/run-records/{type}/{id}/runs/{runId}`), which the
  [press filter](../docs/content-workflows.md#a-press-and-a-posts-run) asks with it;
- the module lets it call only the routes that draw a run, none of which writes (`ElsaViewerGate`);
- every call still needs the user's workflow permission. The viewer adds no right.

It shows a run's definition, state, inputs and outputs, so it is for holders of a workflow permission. Others who may see
a run's record get the trimmed timeline instead (`GET /api/elsa/runs/{id}/timeline?record=...`). ContentDesigner's
**Workflow** panel opens this page in a window, and shows its button only where the timeline answers `diagram: true`.
Hiding that button restricts nothing.

The gate does not limit a viewer to one run, and the same user can still sign in with another client.

## Known gaps

- The silent sign-in needs the client, the gateway and the identity service on the same site.
- The start page (`/studio/elsa/`) says nothing is at that address: no dashboard module is included. Open
  `/studio/elsa/workflows/definitions`.
- Arabic has gaps that come from the packages: see "Arabic and right to left".
- Two Studio tabs for different tenants in one browser tab would share one token store.
