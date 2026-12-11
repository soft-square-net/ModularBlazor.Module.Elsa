using soft.square.net.ModularBlazor.Abstractions;

// Default settings of this module: read by the WebApi's client-modules core module when the file is uploaded.
// Open to every signed-in user, because a named contact needs no permission: the Elsa API decides who is shown anything
// and answers 404 to everyone else. The API is tenant-bound, so sign in to a tenant to use it.
[assembly: ClientModule(Name = "Workflow problems", Layout = "default", RoutePrefixes = new[] { "workflow-problems", "workflows" })]

// The workflows menu: the lists of what the engine holds and does. Each link follows the right its API asks for.
[assembly: MenuGroup("workflows", "Workflows", Order = 59)]
[assembly: MenuLink("workflows-list", "Workflows", "workflows", Parent = "workflows", Icon = "workflow", Order = 1,
    Permissions = new[] { "workflow.view" })]
[assembly: MenuLink("workflows-runs", "Workflow runs", "workflows/runs", Parent = "workflows", Icon = "play", Order = 2,
    Permissions = new[] { "workflow.view" })]
[assembly: MenuLink("workflows-decisions", "Pending decisions", "workflows/decisions", Parent = "workflows", Icon = "circle-help",
    Order = 3, Permissions = new[] { "workflow.run" })]
[assembly: MenuLink("workflows-providers", "Workflow providers", "workflows/providers", Parent = "workflows", Icon = "plug",
    Order = 4, Permissions = new[] { "workflow.run" })]

// In the menu of those who manage workflows. Contacts come here from their "My work" item.
[assembly: MenuLink("problems", "Workflow problems", "workflow-problems", Parent = "workflows", Icon = "triangle-alert", Order = 3,
    Permissions = new[] { "workflow.run" })]
