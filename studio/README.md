# Trial: Elsa Studio in a Studio document tab

Two projects, in neither the solution nor the module bundle. Nothing here runs unless a host deploys it.

- `ElsaStudio.Host`: Elsa Studio 3.9.0 (official NuGet packages, MIT) as a Blazor WebAssembly app. Serve it behind the
  gateway under `/studio/elsa/` (remove the prefix when forwarding), on the same origin as `/api/elsa/`.
- `Module.ElsaStudio`: a client module that adds the "Workflow designer" document tab to the ContentDesigner studio
  (permission `workflow.design`). The tab frames the app for the signed-in tenant.

## What a host must set

- Identity service: `Identity:ElsaStudioClient:RedirectUris` (`<gateway>/studio/elsa/authentication/login-callback`)
  and `PostLogoutRedirectUris`. Without them the `elsa-studio` client is not registered.
- Studio: `Authentication:OpenIdConnect:Authority` in its `appsettings.<Environment>.json`.

No token is handed to the frame. Studio signs in by itself: the identity service's sign-in cookie answers without a
password, and the token is for the tenant in `?tenant=`, only if the user is a member of it.

`framed-signin.js` is needed because .NET's authentication script skips its first silent sign-in inside any frame.

## Known gaps

- The silent sign-in needs the client, the gateway and the identity service on the same site.
- If silent sign-in fails, Elsa Studio goes to `/authentication/login` at the site root, outside its own base path.
- Arabic: only dates follow the culture (`ar-SA` shows Hijri dates); labels stay English and the layout left to right.
- Two Studio tabs for different tenants in one browser tab would share one token store.
- No frame headers are set. A deployment should allow framing by the client's origin only
  (`Content-Security-Policy: frame-ancestors`).
