using soft.square.net.Module.ElsaStudio.Panels;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.ModularBlazor.Abstractions.Shell;

[assembly: ClientModule(Name = "ElsaStudio", Layout = "default", RoutePrefixes = new[] { "elsa-studio" })]

// A document tab of the Content Designer's studio. Only people who may design workflows are offered it; what the frame
// may then do is decided by the workflow API.
[assembly: DockPanel("elsa-studio", "Workflow designer", typeof(ElsaStudioPanel), ForStudio = "contentdesigner",
    Document = true, Icon = "workflow", Order = 90, Permissions = new[] { "workflow.design" })]
