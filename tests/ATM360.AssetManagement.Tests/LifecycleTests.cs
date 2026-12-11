using System.Text.RegularExpressions;

namespace Atm360.AssetManagement.Tests;

public class LifecycleTests
{
    [Fact]
    public void Happy_path_is_allowed_end_to_end()
    {
        AssetState[] path = [AssetState.Ordered, AssetState.Received, AssetState.InStock, AssetState.Provisioning, AssetState.Active, AssetState.Decommissioning, AssetState.Decommissioned, AssetState.Disposed];
        for (var i = 0; i < path.Length - 1; i++)
        {
            Assert.True(AssetLifecycle.CanMove(path[i], path[i + 1]), $"{path[i]} -> {path[i + 1]}");
        }
    }

    [Theory]
    [InlineData(AssetState.Disposed)]
    [InlineData(AssetState.Cancelled)]
    public void Ended_states_never_reopen(AssetState ended)
    {
        Assert.Empty(AssetLifecycle.NextStates(ended));
        Assert.True(AssetLifecycle.IsEnded(ended));
    }

    [Fact]
    public void Every_state_has_an_entry_and_no_state_moves_to_itself()
    {
        foreach (var s in Enum.GetValues<AssetState>())
        {
            Assert.DoesNotContain(s, AssetLifecycle.NextStates(s));
        }
    }

    [Fact]
    public void Cannot_skip_stock_or_jump_back_to_ordered()
    {
        Assert.False(AssetLifecycle.CanMove(AssetState.Ordered, AssetState.Active));
        Assert.False(AssetLifecycle.CanMove(AssetState.Received, AssetState.Provisioning));
        Assert.False(AssetLifecycle.CanMove(AssetState.Active, AssetState.Ordered));
        Assert.False(AssetLifecycle.CanMove(AssetState.Decommissioned, AssetState.Active));
    }

    /// <summary>The same moves are hard-coded in fleet.usp_ChangeAssetState. This keeps the two in step.</summary>
    [Fact]
    public void Move_table_matches_the_stored_procedure()
    {
        var sql = File.ReadAllText(Path.Combine(Repo.Root(), "db", "21_AssetRepository.sql"));
        var block = Regex.Match(sql, @"FROM \(VALUES\s*(?<pairs>[\s\S]*?)\)\s*a \(F, T\)");
        Assert.True(block.Success, "Could not find the move list in 21_AssetRepository.sql.");
        var fromSql = Regex.Matches(block.Groups["pairs"].Value, @"\((\d+),(\d+)\)").Select(m => (From: (AssetState)int.Parse(m.Groups[1].Value), To: (AssetState)int.Parse(m.Groups[2].Value))).OrderBy(p => p.From).ThenBy(p => p.To).ToList();
        var fromCode = AssetLifecycle.AllMoves().OrderBy(p => p.From).ThenBy(p => p.To).ToList();
        Assert.Equal(fromCode, fromSql);
    }

    [Fact]
    public void Lookup_values_in_the_script_match_the_enums()
    {
        var sql = File.ReadAllText(Path.Combine(Repo.Root(), "db", "21_AssetRepository.sql"));
        foreach (var s in Enum.GetValues<AssetState>())
        {
            Assert.Contains($"({(int)s},'{s}')", sql);
        }

        foreach (var o in Enum.GetValues<OwnershipType>())
        {
            Assert.Contains($"({(int)o},'{o}')", sql);
        }
    }
}
