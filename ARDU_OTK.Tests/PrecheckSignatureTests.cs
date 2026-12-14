using ARDU_OTK.Shared.Network;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Tests;

public sealed class PrecheckSignatureTests
{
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
    public void Signed_record_verifies_with_key_of_same_network()
    {
        var code = NetworkSeal.GenerateCode();
        var signed = PrecheckSignature.Sign(Sample(), PrecheckSignature.DeriveKey(code)!);

        Assert.True(signed.IsSigned);
        Assert.True(PrecheckSignature.Verify(signed, PrecheckSignature.DeriveKey(code.ToLowerInvariant())!));
        Assert.False(PrecheckSignature.Verify(signed, PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!));
    }

    [Fact]
    public void Any_changed_statement_field_breaks_signature()
    {
        var key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;
        var signed = PrecheckSignature.Sign(Sample(), key);

        Assert.False(PrecheckSignature.Verify(signed with { Verdict = PrecheckVerdicts.Fail }, key));
        Assert.False(PrecheckSignature.Verify(signed with { BoardUid = "3A0029000E51333437363835" }, key));
        Assert.False(PrecheckSignature.Verify(signed with { ReferenceHash = "abc124" }, key));
        Assert.False(PrecheckSignature.Verify(signed with { Detail = "[{}]" }, key));
        Assert.False(PrecheckSignature.Verify(signed with { CheckedUtc = signed.CheckedUtc.AddSeconds(1) }, key));
    }

    [Fact]
    public void Fields_assigned_by_receiving_station_are_not_signed()
    {
        var key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;
        var signed = PrecheckSignature.Sign(Sample(), key);

        Assert.True(PrecheckSignature.Verify(
            signed with { OriginNode = "node", OriginSeq = 42, ReceivedUtc = DateTimeOffset.UtcNow },
            key));
    }

    [Fact]
    public void Unsigned_or_garbage_signature_is_rejected()
    {
        var key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;

        Assert.False(PrecheckSignature.Verify(Sample(), key));
        Assert.False(PrecheckSignature.Verify(Sample() with { Signature = "not base64!" }, key));
    }

    [Fact]
    public void Key_is_not_derived_without_valid_network_code()
    {
        Assert.Null(PrecheckSignature.DeriveKey(null));
        Assert.Null(PrecheckSignature.DeriveKey(""));
        Assert.Null(PrecheckSignature.DeriveKey("abc"));
    }

    /// <summary>
    /// Каноническая форма — контракт с прошивкой тестера ESP32: тест фиксирует её дословно.
    /// </summary>
    [Fact]
    public void Canonical_form_is_fixed()
    {
        Assert.Equal(
            "ardu-otk-precheck/1\n"
          + "6f9619ff-8b86-d011-b42d-00c04fc964ff\n"
          + "3A0029000E51333437363834\n"
          + "esp32\n"
          + "AA:BB:CC:DD:EE:FF\n"
          + "2b1f2a4e-0000-4000-8000-000000000001\n"
          + "abc123\n"
          + "ArduCopter V4.5.7 (abcdef12)\n"
          + "MatekH743\n"
          + "pass\n"
          + "2026-12-14T10:32:05.123Z\n"
          + "[]",
            PrecheckSignature.Canonical(Sample()));
    }

    [Fact]
    public void Newline_inside_statement_field_is_refused()
    {
        Assert.Throws<ArgumentException>(() => PrecheckSignature.Canonical(Sample() with { DeviceId = "a\nb" }));
    }
}
