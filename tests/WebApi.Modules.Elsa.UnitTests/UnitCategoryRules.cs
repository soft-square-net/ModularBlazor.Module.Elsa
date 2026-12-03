using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

/// <summary>Whether a Section serves a post: by a category id, by the Taxonomies term of a category, or by "*".</summary>
public class UnitCategoryRules
{
    [Theory]
    [InlineData(new[] { "daily-17" }, new[] { "daily-17" }, true)] // by id
    [InlineData(new[] { "17" }, new[] { "daily-17", "17" }, true)] // by term
    [InlineData(new[] { "*" }, new[] { "anything" }, true)]
    [InlineData(new[] { "99" }, new[] { "daily-17", "17" }, false)]
    [InlineData(new[] { "sport" }, new[] { "news" }, false)]
    [InlineData(new string[0], new[] { "news" }, false)]
    public void A_Section_serves_a_post_when_it_lists_one_of_its_keys_or_all(
        string[] served, string[] keys, bool covers) =>
        UnitCategories.Covers(served, keys).ShouldBe(covers);

    [Fact]
    public void The_keys_are_the_category_ids_then_the_term_ids_as_invariant_text_without_repeats()
    {
        UnitCategories.KeysOf(["daily-17", "weekly-17"], [17, 17, 1234567])
            .ShouldBe(["daily-17", "weekly-17", "17", "1234567"]);
        UnitCategories.KeysOf(["news"], []).ShouldBe(["news"]);
    }

    [Theory]
    [InlineData(new[] { "17" }, true)]
    [InlineData(new[] { "news", "42" }, true)]
    [InlineData(new[] { "news", "*" }, false)]
    [InlineData(new[] { "-1", "1.5", " 3", "daily-17" }, false)]
    [InlineData(new string[0], false)]
    public void Only_a_Section_that_lists_a_number_names_a_term(string[] served, bool names) =>
        UnitCategories.NamesTerms(served).ShouldBe(names);
}
