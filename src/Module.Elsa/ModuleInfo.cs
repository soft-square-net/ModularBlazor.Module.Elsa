using soft.square.net.ModularBlazor.Abstractions;

// Default settings of this module: read by the WebApi's client-modules core module when the file is uploaded.
// Open to every signed-in user, because a named contact needs no permission: the Elsa API decides who is shown anything
// and answers 404 to everyone else. The API is tenant-bound, so sign in to a tenant to use it.
[assembly: ClientModule(Name = "Workflow problems", Layout = "default", RoutePrefixes = new[] { "workflow-problems" })]

// In the menu of those who manage workflows. Contacts come here from their "My work" item.
[assembly: MenuLink("problems", "Workflow problems", "workflow-problems", Icon = "triangle-alert", Order = 60,
    Permissions = new[] { "workflow.run" })]
