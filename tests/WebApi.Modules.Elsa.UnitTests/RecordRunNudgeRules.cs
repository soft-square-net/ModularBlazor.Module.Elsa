using System.Text.Json;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

/// <summary>A run of a Content post tells the post's studio, on the post's live topic and with no data, that it moved.</summary>
public class RecordRunNudgeRules
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Messenger : ILiveMessenger
    {
        public List<(string Tenant, string Topic, string Type, JsonElement? Payload)> Sent { get; } = [];

        public Task ToUserAsync(string tenantId, string userId, string type, JsonElement payload, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ToUnitAsync(string tenantId, string unitPath, string type, JsonElement payload, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ToTopicAsync(string tenantId, string topic, string type, JsonElement? payload, CancellationToken ct)
        {
            Sent.Add((tenantId, topic, type, payload));
            return Task.CompletedTask;
        }
    }

    private static RecordRunRow Run(string module, string type, string id) =>
        new() { InstanceId = "i1", TenantId = "t", Module = module, RecordType = type, RecordId = id };

    [Theory]
    [InlineData("content", "post", "42", "content:post:42")]
    [InlineData("content", "post", "0", null)]
    [InlineData("content", "post", "-3", null)]
    [InlineData("content", "post", "4x", null)]
    [InlineData("content", "content", "42", null)]
    [InlineData("newsroom", "post", "42", null)]
    public void Only_a_content_post_has_a_topic(string module, string type, string id, string? topic) =>
        RecordTopics.TopicOf(Run(module, type, id)).ShouldBe(topic);

    [Fact]
    public async Task A_saved_run_of_a_post_nudges_the_post_with_no_data()
    {
        var messenger = new Messenger();
        await NudgeRecordOfSavedRuns.NudgeAsync("t", "i1", new RecordTopics(),
            _ => Task.FromResult<RecordRunRow?>(Run("content", "post", "42")), messenger, Ct);

        messenger.Sent.ShouldHaveSingleItem().ShouldBe(("t", "content:post:42", NudgeRecordOfSavedRuns.RunChanged, (JsonElement?)null));
    }

    [Fact]
    public async Task A_run_without_a_record_or_without_a_messenger_sends_nothing()
    {
        var messenger = new Messenger();
        await NudgeRecordOfSavedRuns.NudgeAsync("t", "i1", new RecordTopics(), _ => Task.FromResult<RecordRunRow?>(null), messenger, Ct);
        await NudgeRecordOfSavedRuns.NudgeAsync("t", "i2", new RecordTopics(),
            _ => throw new InvalidOperationException("not asked without a messenger"), messenger: null, Ct);

        messenger.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_record_of_a_run_is_read_once_per_tenant()
    {
        var topics = new RecordTopics();
        var reads = 0;
        Task<string?> Read(CancellationToken _) { reads++; return Task.FromResult<string?>(null); }

        await topics.OfAsync("t", "i1", Read, Ct);
        await topics.OfAsync("t", "i1", Read, Ct); // none is remembered too
        reads.ShouldBe(1);
        await topics.OfAsync("other", "i1", Read, Ct);
        reads.ShouldBe(2);
    }

    [Fact]
    public async Task The_memory_starts_again_when_full()
    {
        var topics = new RecordTopics();
        for (var i = 0; i < RecordTopics.Capacity; i++)
            await topics.OfAsync("t", i.ToString(System.Globalization.CultureInfo.InvariantCulture), _ => Task.FromResult<string?>(null), Ct);
        topics.Count.ShouldBe(RecordTopics.Capacity);

        await topics.OfAsync("t", "one more", _ => Task.FromResult<string?>("content:post:1"), Ct);
        topics.Count.ShouldBe(1);
    }
}
