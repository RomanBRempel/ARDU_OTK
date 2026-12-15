using System.Text.Json.Nodes;
using ARDU_OTK.Shared.Network;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Tests;

/// <summary>Мастер в отметке предпроверки и справочник мастеров.</summary>
public sealed class MasterTests
{
    private static readonly byte[] Key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;

    private static PrecheckRecord Sample() => new(
        Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"),
        "3A0029000E51333437363834",
        PrecheckSources.Esp32,
        "AA:BB:CC:DD:EE:FF",
        "2b1f2a4e-0000-4000-8000-000000000001",
        "abc123",
        "ArduCopter V4.5.7 (abcdef12)",
        "MatekH743",
        PrecheckVerdicts.Pass,
        "[]",
        new DateTimeOffset(2026, 12, 14, 10, 32, 5, 123, TimeSpan.Zero),
        string.Empty);

    [Fact]
    public void Record_without_master_keeps_format_1()
    {
        Assert.StartsWith(PrecheckSignature.FormatTag + "\n", PrecheckSignature.Canonical(Sample()), StringComparison.Ordinal);
    }

    [Fact]
    public void Canonical_form_with_master_is_pinned()
    {
        // 🔴 Контракт с прошивкой тестера (otk_records.cpp): байт в байт.
        var record = Sample() with { MasterId = "0f8fad5b-d9cb-469f-a165-70867728950e", MasterName = "Иванов И. И." };
        Assert.Equal(
            "ardu-otk-precheck/2\n6f9619ff-8b86-d011-b42d-00c04fc964ff\n3A0029000E51333437363834\nesp32\nAA:BB:CC:DD:EE:FF\n"
            + "2b1f2a4e-0000-4000-8000-000000000001\nabc123\nArduCopter V4.5.7 (abcdef12)\nMatekH743\npass\n"
            + "2026-12-14T10:32:05.123Z\n0f8fad5b-d9cb-469f-a165-70867728950e\nИванов И. И.\n[]",
            PrecheckSignature.Canonical(record));
    }

    [Fact]
    public void Master_is_covered_by_signature_and_travels_with_record()
    {
        var signed = PrecheckSignature.Sign(Sample() with { MasterId = Guid.NewGuid().ToString("D"), MasterName = "Петров" }, Key);

        Assert.True(PrecheckSignature.Verify(signed, Key));
        Assert.False(PrecheckSignature.Verify(signed with { MasterName = "Сидоров" }, Key));
        Assert.False(PrecheckSignature.Verify(signed with { MasterId = string.Empty, MasterName = string.Empty }, Key));

        var back = PrecheckSync.ReadRecord(PrecheckSync.ToJson(signed, withOrigin: false))!;
        Assert.Equal(signed.MasterId, back.MasterId);
        Assert.Equal("Петров", back.MasterName);
        Assert.True(PrecheckSync.IsAcceptable(back, Key));
    }

    private static MasterRecord Master(string name = "Иванов И. И.", int minute = 0, string node = "n1") =>
        new MasterRecord(
            Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), "1024", name, true,
            new DateTimeOffset(2026, 12, 15, 9, minute, 0, TimeSpan.Zero), node, string.Empty).Sign(Key);

    [Fact]
    public void Master_edition_is_signed_by_network_key()
    {
        var master = Master();
        Assert.True(master.IsAcceptable(Key));
        Assert.False(master.IsAcceptable(PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!));
        Assert.False((master with { Name = "Чужой" }).IsAcceptable(Key));
        Assert.False((master with { IsActive = false }).IsAcceptable(Key));
        Assert.False((master with { Signature = string.Empty }).IsAcceptable(Key));

        var back = MasterRecord.FromJson(JsonNode.Parse(master.ToJson().ToJsonString()))!;
        Assert.Equal(master, back);
        Assert.True(back.IsAcceptable(Key));
    }

    [Fact]
    public void Later_edition_wins_and_ties_break_the_same_everywhere()
    {
        var early = Master("Старое", minute: 1);
        var late = Master("Новое", minute: 2);
        Assert.True(late.IsNewerThan(early));
        Assert.False(early.IsNewerThan(late));

        var a = Master("А", minute: 3, node: "n1");
        var b = Master("Б", minute: 3, node: "n2");
        Assert.True(b.IsNewerThan(a) ^ a.IsNewerThan(b));
    }

    [Fact]
    public void Fingerprint_ignores_order_and_follows_edits()
    {
        var one = Master();
        var two = new MasterRecord(Guid.NewGuid(), "", "Петров", true, one.ChangedUtc, "n1", string.Empty).Sign(Key);

        Assert.Equal(MasterRecord.Fingerprint([one, two]), MasterRecord.Fingerprint([two, one]));
        Assert.NotEqual(MasterRecord.Fingerprint([one, two]), MasterRecord.Fingerprint([Master("Иванов", minute: 5), two]));
    }
}
