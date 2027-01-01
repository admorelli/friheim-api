using Friheim.Api;
using Xunit;

public class GuildRankingsCoreTests
{
    private static GuildRankingsCore.GuildItem Item(
        long id, long score, int rank = 0) =>
        new(rank, id, "Guild" + id, "Master" + id, 10, 5, score);

    [Fact]
    public void CategoriesAreExactlyTheApprovedFour()
    {
        Assert.Equal(new[] { "woe", "bg", "mvp", "founding" },
            GuildRankingsCore.Categories.Select(c => c.Id).ToArray());
        Assert.True(GuildRankingsCore.IsKnownCategoryFilter(null));
        Assert.True(GuildRankingsCore.IsKnownCategoryFilter(" WoE "));
        Assert.False(GuildRankingsCore.IsKnownCategoryFilter("zeny"));
        Assert.Equal("bg",
            GuildRankingsCore.FindCategory("BG")!.Id);
    }

    [Fact]
    public void LimitClamps()
    {
        Assert.Equal(20, GuildRankingsCore.ClampLimit(null));
        Assert.Equal(1, GuildRankingsCore.ClampLimit(0));
        Assert.Equal(50, GuildRankingsCore.ClampLimit(10_000));
    }

    [Fact]
    public void CompetitionRankingSharesTiesAndSkips()
    {
        var ranked = GuildRankingsCore.AssignRanks(new[]
        {
            Item(1, 3), Item(2, 2), Item(3, 2), Item(4, 1),
        });
        Assert.Equal(new[] { 1, 2, 2, 4 },
            ranked.Select(r => r.Rank).ToArray());
        Assert.Empty(GuildRankingsCore.AssignRanks(
            Array.Empty<GuildRankingsCore.GuildItem>()));
    }

    [Fact]
    public void FoundingBadgeIsCosmeticAndBounded()
    {
        var first = GuildRankingsCore.WithFoundingBadge(Item(1, 0, 1));
        Assert.True(first.Founding);
        Assert.Equal("Founding guild", first.Badge);
        var tenth = GuildRankingsCore.WithFoundingBadge(Item(10, 0, 10));
        Assert.True(tenth.Founding);
        var eleventh = GuildRankingsCore.WithFoundingBadge(Item(11, 0, 11));
        Assert.False(eleventh.Founding);
        Assert.Null(eleventh.Badge);
    }

    [Theory]
    [InlineData("storm", "Midgard Pure", "storm")]
    [InlineData(null, "Midgard Swift", "swift")]
    [InlineData("", "Midgard Pure", "pure")]
    [InlineData("bad id!", null, "pure")]
    public void RealmIdNormalization(
        string? configured, string? name, string expected) =>
        Assert.Equal(expected,
            GuildRankingsCore.NormalizeRealmId(configured, name));

    [Fact]
    public void CacheKeyCoversInputs()
    {
        var a = GuildRankingsCore.CacheKey("pure", null, 20);
        Assert.NotEqual(a, GuildRankingsCore.CacheKey("swift", null, 20));
        Assert.NotEqual(a, GuildRankingsCore.CacheKey("pure", "woe", 20));
        Assert.NotEqual(a, GuildRankingsCore.CacheKey("pure", null, 10));
    }
}
