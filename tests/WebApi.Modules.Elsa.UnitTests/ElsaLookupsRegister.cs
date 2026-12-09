using System.Linq.Expressions;
using Elsa.Common.Multitenancy;
using Elsa.Workflows.Management.Entities;
using soft.square.net.WebApi.Contracts.Lookups;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Lookups;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

/// <summary>
/// The declaration of <c>elsa.workflows</c>, and which of Elsa's definitions it lists for which caller. The host's
/// engine (search, paging, keys) is the platform's and is tested there; reading Elsa's store as the tenant is the
/// engine's <c>RunInTenantAsync</c>, which the integration tests cover.
/// </summary>
public sealed class ElsaLookupsRegister
{
    private readonly Recorder _lookups = new();

    public ElsaLookupsRegister() => new ElsaLookups().Register(_lookups);

    [Fact]
    public void DeclaresTheWorkflowsLookup()
    {
        var workflows = _lookups.Definitions.ShouldHaveSingleItem();
        workflows.Name.ShouldBe("workflows");
        workflows.Entity.ShouldBe(typeof(WorkflowLookupRow));
        workflows.SearchOn.ShouldBe(["Name", "DefinitionId"]);
        workflows.Filters.ShouldBe(["System", "Press"]);
        workflows.ValueLookups["System"].ShouldBeNull();
        // The press is picked, never typed.
        workflows.ValueLookups["Press"].ShouldBe("content.presses");
        workflows.Columns.ShouldBe(["Version", "System", "Press", "Live"]);
        workflows.Permission.ShouldBe("workflow.view");
        workflows.Label.ShouldBe("Workflows");
        // No DbSet: Elsa's own store, read through the engine.
        workflows.HasSource.ShouldBeTrue();
        workflows.Parent.ShouldBeNull();
    }

    [Fact]
    public void TheKeyIsTheDefinitionIdAndTheTextIsTheNameMarkedWhenNotPublished()
    {
        var workflows = _lookups.Definitions.Single();
        var live = new WorkflowLookupRow { DefinitionId = "post-review", Name = "Post review", Version = 3 };
        var gone = new WorkflowLookupRow { DefinitionId = "old", Name = "Old review", Live = false };

        workflows.Key!.Compile().DynamicInvoke(live).ShouldBe("post-review");
        workflows.Text!.Compile().DynamicInvoke(live).ShouldBe("Post review");
        workflows.CultureTexts["ar"].Compile().DynamicInvoke(live).ShouldBe("Post review");
        workflows.Text!.Compile().DynamicInvoke(gone).ShouldBe("Old review (unpublished)");
        workflows.CultureTexts["ar"].Compile().DynamicInvoke(gone).ShouldBe("Old review (غير منشور)");
        workflows.Order!.Compile().DynamicInvoke(live).ShouldBe("Post review");
    }

    [Theory]
    [InlineData("/api/elsa/lookups/workflows", true)]
    [InlineData("/api/elsa/lookups/workflows/", true)]
    [InlineData("/api/elsa/lookups/WORKFLOWS/query", true)]
    [InlineData("/api/elsa/lookups/workflows/keys", false)]
    [InlineData("/api/newsroom/bindings", false)] // another module's in-process resolve
    [InlineData(null, false)]
    public void OnlySearchAndQueryListPublishedOnly(string? path, bool listing) =>
        ElsaLookups.ListsOnlyPublished(path).ShouldBe(listing);

    private static readonly PressScope TenantWide = new(true, new HashSet<string>());
    private static readonly PressScope Daily = new(false, new HashSet<string> { "daily" });
    private static readonly PressScope Nothing = new(false, new HashSet<string>());

    [Fact]
    public void ATenantWideViewerListsEveryPublishedDefinitionOncePerDefinition()
    {
        var rows = WorkflowLookupRows.Rows(
            [Stored("b", "Beta", 2), Stored("a", "Alpha", 1, tenant: Tenant.AgnosticTenantId)],
            [], TenantWide, _ => false);

        rows.Select(r => r.DefinitionId).ShouldBe(["a", "b"]); // by name
        rows[0].System.ShouldBeTrue(); // written in code, shared by every tenant
        rows[1].System.ShouldBeFalse();
        rows[1].Version.ShouldBe(2);
        rows.ShouldAllBe(r => r.Live);
    }

    [Fact]
    public void ElsasInternalDefinitionsAreNeverListed()
    {
        var hidden = Stored("internal", "Internal", 1);
        hidden.IsSystem = true;

        WorkflowLookupRows.Rows([hidden], [hidden], TenantWide, _ => false).ShouldBeEmpty();
    }

    [Fact]
    public void ADefinitionWithoutANameShowsItsId() =>
        WorkflowLookupRows.Row(Stored("no-name", null, 1), live: true).Name.ShouldBe("no-name");

    [Fact]
    public void ResolvingKeysAlsoAnswersADefinitionWithNothingPublishedMarkedNotLive()
    {
        var rows = WorkflowLookupRows.Rows(
            [Stored("live", "Live", 1)],
            [Stored("live", "Live draft", 2), Stored("retracted", "Retracted", 4)],
            TenantWide, _ => false);

        rows.Single(r => r.DefinitionId == "live").ShouldSatisfyAllConditions(
            r => r.Live.ShouldBeTrue(), r => r.Version.ShouldBe(1), r => r.Name.ShouldBe("Live"));
        rows.Single(r => r.DefinitionId == "retracted").Live.ShouldBeFalse();
    }

    [Fact]
    public void APresssViewerListsItsPressAndTheShippedDefaultsOnly()
    {
        var rows = WorkflowLookupRows.Rows(
        [
            Stored("daily-flow", "Daily", 1, press: "daily"),
            Stored("weekly-flow", "Weekly", 1, press: "weekly"),
            Stored("shipped", "Shipped", 1),
            Stored("tenant-own", "Tenant's own", 1)
        ], [], Daily, id => id == "shipped");

        rows.Select(r => r.DefinitionId).OrderBy(x => x).ShouldBe(["daily-flow", "shipped"]);
        rows.Single(r => r.DefinitionId == "daily-flow").Press.ShouldBe("daily");
        rows.Single(r => r.DefinitionId == "shipped").Press.ShouldBe(PressLabel.System);
    }

    [Fact]
    public void APresssRightListsNothingUnlessThePressFilterIsOn()
    {
        WorkflowLookupRows.Restriction(TenantWide, pressFilter: false).ShouldBe(TenantWide);
        WorkflowLookupRows.Restriction(TenantWide, pressFilter: true).ShouldBe(TenantWide);
        // Off, Elsa's API takes the right for the whole tenant, and so does the lookup.
        WorkflowLookupRows.Restriction(Daily, pressFilter: false).ShouldBeNull();
        WorkflowLookupRows.Restriction(Daily, pressFilter: true).ShouldBe(Daily);
        WorkflowLookupRows.Restriction(Nothing, pressFilter: true).ShouldBeNull();
    }

    private static WorkflowDefinition Stored(string id, string? name, int version, string tenant = "tenant-a",
        string? press = null)
    {
        var definition = new WorkflowDefinition
        {
            Id = $"{id}:v{version}",
            DefinitionId = id,
            Name = name,
            Version = version,
            TenantId = tenant,
            CustomProperties = new Dictionary<string, object>()
        };
        if (press is not null) definition.CustomProperties[PressLabel.Property] = press;
        return definition;
    }

    public sealed class Definition(string name, Type entity)
    {
        public string Name { get; } = name;
        public Type Entity { get; } = entity;
        public LambdaExpression? Key { get; set; }
        public LambdaExpression? Text { get; set; }
        public LambdaExpression? Order { get; set; }
        public Dictionary<string, LambdaExpression> CultureTexts { get; } = [];
        public Dictionary<string, string?> ValueLookups { get; } = [];
        public bool HasSource { get; set; }
        public string[] SearchOn { get; set; } = [];
        public string? Parent { get; set; }
        public List<string> Filters { get; } = [];
        public string[] Columns { get; set; } = [];
        public string? Permission { get; set; }
        public string? Label { get; set; }
    }

    /// <summary>Records the builder calls (the host's builder is internal to the platform).</summary>
    private sealed class Recorder : ILookupBuilder
    {
        public List<Definition> Definitions { get; } = [];

        public ILookupDefinitionBuilder<T> For<T>(string name) where T : class
        {
            var definition = new Definition(name, typeof(T));
            Definitions.Add(definition);
            return new Builder<T>(definition);
        }
    }

    private sealed class Builder<T>(Definition d) : ILookupDefinitionBuilder<T> where T : class
    {
        public ILookupDefinitionBuilder<T> Key<TKey>(Expression<Func<T, TKey>> key) { d.Key = key; return this; }
        public ILookupDefinitionBuilder<T> Text(Expression<Func<T, string>> text) { d.Text = text; return this; }
        public ILookupDefinitionBuilder<T> Text(string culture, Expression<Func<T, string>> text) { d.CultureTexts[culture] = text; return this; }
        public ILookupDefinitionBuilder<T> TextField(string property) => this;
        public ILookupDefinitionBuilder<T> Render(Func<LookupItem, string> render) => this;
        public ILookupDefinitionBuilder<T> SearchOn(params string[] properties) { d.SearchOn = properties; return this; }
        public ILookupDefinitionBuilder<T> Where(Expression<Func<T, bool>> predicate) => this;
        public ILookupDefinitionBuilder<T> OrderBy<TValue>(Expression<Func<T, TValue>> order, bool descending = false) { d.Order = order; return this; }
        public ILookupDefinitionBuilder<T> ParentField(string property) { d.Parent = property; return this; }
        public ILookupDefinitionBuilder<T> Hierarchy(string parentProperty, string? leafProperty = null) => this;
        public ILookupDefinitionBuilder<T> FilterOn(string property, string? label = null, string? valueLookup = null) { d.Filters.Add(property); d.ValueLookups[property] = valueLookup; return this; }
        public ILookupDefinitionBuilder<T> Columns(params string[] properties) { d.Columns = properties; return this; }
        public ILookupDefinitionBuilder<T> Permission(string permission) { d.Permission = permission; return this; }
        public ILookupDefinitionBuilder<T> Label(string label, string? description = null) { d.Label = label; return this; }
        public ILookupDefinitionBuilder<T> Source(Func<IServiceProvider, IQueryable<T>> source) { d.HasSource = true; return this; }
        public ILookupDefinitionBuilder<T> FieldLabel(string property, string culture, string label) => this;
        public ILookupDefinitionBuilder<T> ColumnDisplay(string property, string display) => this;
    }
}
