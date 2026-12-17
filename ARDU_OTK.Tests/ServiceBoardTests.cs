using ARDU_OTK.Shared.Network;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Tests;

public sealed class ServiceBoardTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(" 3a0029000e51333437363834 ", "3A0029000E51333437363834")]
    [InlineData("0x1F", "1F")]
    [InlineData("", null)]
    [InlineData("12G4", null)]
    [InlineData("0123456789012345678901234567890123456789", null)]
    public void Uid_is_normalized_like_station_shows_it(string input, string? expected) =>
        Assert.Equal(expected, ServiceBoardRecord.NormalizeUid(input));

    [Fact]
    public void Signed_edition_is_acceptable_only_in_its_network()
    {
        var key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;
        var board = new ServiceBoardRecord("ABC123", "замена GPS", true, At, "node-1", string.Empty).Sign(key);

        Assert.True(board.IsAcceptable(key));
        Assert.False(board.IsAcceptable(PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!));
        Assert.False((board with { IsActive = false }).IsAcceptable(key));
        Assert.False((board with { BoardUid = "abc123" }).IsAcceptable(key));

        var back = ServiceBoardRecord.FromJson(board.ToJson());
        Assert.Equal(board, back);
    }

    [Fact]
    public void Later_edition_wins_regardless_of_order()
    {
        var first = new ServiceBoardRecord("ABC", "", true, At, "a", "x");
        var removed = first with { IsActive = false, ChangedUtc = At.AddSeconds(1) };

        Assert.True(removed.IsNewerThan(first));
        Assert.False(first.IsNewerThan(removed));
    }

    [Fact]
    public void Tester_list_has_only_active_uids_sorted_and_empty_list_has_empty_hash()
    {
        var boards = new[]
        {
            new ServiceBoardRecord("FF", "", true, At, "a", "s1"),
            new ServiceBoardRecord("0A", "", true, At, "a", "s2"),
            new ServiceBoardRecord("11", "", false, At, "a", "s3"),
        };

        var uids = ServiceBoardRecord.ActiveUids(boards);
        Assert.Equal(["0A", "FF"], uids);
        Assert.Equal(16, ServiceBoardRecord.ListHash(uids).Length);
        Assert.NotEqual(ServiceBoardRecord.ListHash(uids), ServiceBoardRecord.ListHash(["0A"]));
        Assert.Equal(string.Empty, ServiceBoardRecord.ListHash([]));
    }

    [Fact]
    public void Empty_directory_does_not_change_beacon_digest()
    {
        var vector = new Dictionary<string, long> { ["n"] = 3 };
        var masters = Array.Empty<MasterRecord>();

        Assert.Equal(PrecheckSync.Digest(vector, masters), PrecheckSync.Digest(vector, masters, []));
        Assert.NotEqual(
            PrecheckSync.Digest(vector, masters),
            PrecheckSync.Digest(vector, masters, [new ServiceBoardRecord("AB", "", true, At, "a", "sig")]));
    }
}
