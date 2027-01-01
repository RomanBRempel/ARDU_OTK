using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Net;
using ARDU_OTK.Shared.Erp;
using ARDU_OTK.Shared.Esc;
using ARDU_OTK.Shared.Network;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Tests;

/// <summary>Регулятор AM32: таблица полей, разбор блока, раздел эталона и его отпечаток, отметка mode=esc.</summary>
public sealed class EscTests
{
    private const string ParamHash = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

    /// <summary>Имена — контракт с прошивкой тестера (тестер пишет их в detail сам).</summary>
    [Theory]
    [InlineData(1, "ESC.eeprom_version")]
    [InlineData(3, "ESC.version_major")]
    [InlineData(4, "ESC.version_minor")]
    [InlineData(5, "ESC.max_ramp")]
    [InlineData(9, "ESC.current_p")]
    [InlineData(11, "ESC.current_d")]
    [InlineData(40, "ESC.sine_mode_changeover_thottle_level")]
    [InlineData(13, "ESC.brake_on_zero_throttle")]
    [InlineData(14, "ESC.demag_comp")]
    [InlineData(17, "ESC.dir_reversed")]
    [InlineData(18, "ESC.bi_direction")]
    [InlineData(26, "ESC.motor_kv")]
    [InlineData(27, "ESC.motor_poles")]
    [InlineData(30, "ESC.beep_volume")]
    [InlineData(32, "ESC.servo_low_threshold")]
    [InlineData(36, "ESC.low_voltage_cut_off")]
    [InlineData(43, "ESC.limits_temperature")]
    [InlineData(44, "ESC.limits_current")]
    [InlineData(46, "ESC.input_type")]
    [InlineData(47, "ESC.auto_advance")]
    [InlineData(0, "ESC.byte0")]
    [InlineData(2, "ESC.byte2")]
    [InlineData(15, "ESC.byte15")]
    [InlineData(16, "ESC.byte16")]
    [InlineData(48, "ESC.byte48")]
    [InlineData(176, "ESC.can_can_node")]
    [InlineData(183, "ESC.can_term_enable")]
    [InlineData(184, "ESC.byte184")]
    [InlineData(100, "ESC.byte100")]
    public void Field_names_follow_eeprom_h(int offset, string name) =>
        Assert.Equal(name, Am32Eeprom.FieldName(offset));

    [Fact]
    public void Default_control_is_settings_without_reserved_bytes()
    {
        var controlled = Am32Eeprom.DefaultControlled;
        Assert.Equal(41, controlled.Count);
        Assert.Equal(5, controlled[0]);
        Assert.Equal(47, controlled[^1]);
        Assert.DoesNotContain(15, controlled);
        Assert.DoesNotContain(16, controlled);
        Assert.All(controlled, o => Assert.DoesNotContain("byte", Am32Eeprom.FieldName(o), StringComparison.Ordinal));
    }

    [Fact]
    public void Block_is_parsed_from_esc_read_hex()
    {
        var bytes = new byte[192];
        bytes[1] = 3;
        bytes[3] = 2;
        bytes[4] = 18;
        bytes[26] = 55;

        var image = Am32EepromImage.FromHex(Convert.ToHexString(bytes).ToLowerInvariant());

        Assert.Equal(3, image.EepromVersion);
        Assert.Equal("2.18", image.Firmware);
        Assert.Equal(55, image[26]);
        Assert.Throws<FormatException>(() => Am32EepromImage.FromHex(Convert.ToHexString(new byte[191])));
        Assert.Throws<FormatException>(() => Am32EepromImage.FromHex("zz"));
    }

    [Fact]
    public void Versions_compare_numerically()
    {
        Assert.Equal((2, 18), Am32Eeprom.ParseVersion("2.18"));
        Assert.Null(Am32Eeprom.ParseVersion("2"));
        Assert.Null(Am32Eeprom.ParseVersion("v2.18"));
        Assert.True(Am32Eeprom.IsAtLeast((2, 18), (2, 9)));
        Assert.False(Am32Eeprom.IsAtLeast((2, 9), (2, 18)));
        Assert.True(Am32Eeprom.IsAtLeast((3, 0), (2, 18)));
    }

    [Fact]
    public void Settings_are_sorted_and_round_trip_through_text()
    {
        var settings = EscSettings.Create(" 2.18 ", [new EscField(26, 55), new EscField(17, 1)])!;

        Assert.Equal("2.18", settings.MinFirmware);
        Assert.Equal([17, 26], settings.Fields.Select(static f => f.Offset));
        Assert.Equal("17=1\n26=55", settings.FieldsText());
        Assert.True(EscSettings.SameContent(settings, EscSettings.Parse("2.18", settings.FieldsText())));
        Assert.Equal("ESC.motor_kv", settings.Fields[1].Name);
    }

    [Fact]
    public void Empty_settings_are_none_and_bad_settings_are_refused()
    {
        Assert.Null(EscSettings.Create("2.18", []));
        Assert.Null(EscSettings.Parse("2.18", ""));
        Assert.Throws<ArgumentException>(() => EscSettings.Create("", [new EscField(3, 2)]));
        Assert.Throws<ArgumentException>(() => EscSettings.Create("", [new EscField(192, 0)]));
        Assert.Throws<ArgumentException>(() => EscSettings.Create("", [new EscField(26, 1), new EscField(26, 2)]));
        Assert.Throws<ArgumentException>(() => EscSettings.Create("2.x", [new EscField(26, 1)]));
        Assert.Throws<FormatException>(() => EscSettings.Parse("", "26=300"));
    }

    /// <summary>Правило отпечатка — контракт: тестер хранит его, отметки несут его в referenceHash.</summary>
    [Fact]
    public void Hash_is_sha256_of_fixed_text()
    {
        var settings = EscSettings.Create("2.18", [new EscField(26, 55), new EscField(17, 1)])!;
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "esc/1\n2.18\n17=1\n26=55"))).ToLowerInvariant();

        Assert.Equal(expected, settings.Hash);
        Assert.Equal(64, settings.Hash.Length);
        Assert.NotEqual(settings.Hash, EscSettings.Create("2.18", [new EscField(17, 1), new EscField(26, 56)])!.Hash);
        Assert.NotEqual(settings.Hash, EscSettings.Create("", [new EscField(17, 1), new EscField(26, 55)])!.Hash);
    }

    [Fact]
    public void Hash_without_min_version_keeps_empty_line()
    {
        var settings = EscSettings.Create("", [new EscField(26, 55)])!;
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "esc/1\n\n26=55"))).ToLowerInvariant();
        Assert.Equal(expected, settings.Hash);
    }

    private static readonly byte[] NetworkKey = Enumerable.Range(1, 32).Select(static i => (byte)i).ToArray();

    private static EscSettingsRecord Revision(string fields, DateTimeOffset at, string by = "station-a") => new(
        Guid.Parse("11111111-2222-3333-4444-555555555555"),
        "2.18",
        fields,
        "AM32 35A",
        at,
        by,
        string.Empty);

    [Fact]
    public void Network_settings_are_signed_and_tampering_is_refused()
    {
        var at = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        var signed = Revision("17=1\n26=55", at).Sign(NetworkKey);

        Assert.True(signed.IsAcceptable(NetworkKey));
        Assert.False(signed.IsAcceptable(new byte[32]));
        Assert.False((signed with { FieldsText = "17=1\n26=56" }).IsAcceptable(NetworkKey));
        Assert.False(Revision("17=1\n26=55", at).IsAcceptable(NetworkKey));

        // Поля, которые не разбираются, тестерам не отдать — такая редакция не принимается.
        Assert.False(Revision("26=300", at).Sign(NetworkKey).IsAcceptable(NetworkKey));
        Assert.False(Revision("26=55\n17=1", at).Sign(NetworkKey).IsAcceptable(NetworkKey));
    }

    [Fact]
    public void Later_revision_wins_and_json_round_trips()
    {
        var at = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        var older = Revision("26=55", at).Sign(NetworkKey);
        var newer = Revision("", at.AddSeconds(1)).Sign(NetworkKey);
        var sameTimeOtherStation = Revision("26=55", at, "station-b").Sign(NetworkKey);

        Assert.True(newer.IsNewerThan(older));
        Assert.False(older.IsNewerThan(newer));
        Assert.True(sameTimeOtherStation.IsNewerThan(older));

        var back = EscSettingsRecord.FromJson(System.Text.Json.Nodes.JsonNode.Parse(newer.ToJson().ToJsonString()));
        Assert.Equal(newer, back);
        Assert.True(back!.IsCleared);
        Assert.Null(back.Settings);
    }

    [Fact]
    public void Tester_gets_revision_id_and_settings_hash_or_nothing()
    {
        var at = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        var record = Revision("17=1\n26=55", at);

        var (id, hash, count) = EscSettingsRecord.ForTester(record);
        Assert.Equal("11111111-2222-3333-4444-555555555555", id);
        Assert.Equal(record.Settings!.Hash, hash);
        Assert.Equal(2, count);

        Assert.Equal((string.Empty, string.Empty, 0), EscSettingsRecord.ForTester(null));
        Assert.Equal((string.Empty, string.Empty, 0), EscSettingsRecord.ForTester(Revision("", at)));
    }

    [Fact]
    public void Station_digest_without_settings_is_unchanged()
    {
        var vector = new Dictionary<string, long> { ["node"] = 3 };
        var at = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            PrecheckSync.Digest(vector, [], []),
            PrecheckSync.Digest(vector, [], [], null));
        Assert.NotEqual(
            PrecheckSync.Digest(vector, [], []),
            PrecheckSync.Digest(vector, [], [], Revision("26=55", at).Sign(NetworkKey)));
    }

    private static PrecheckRecord EscSample() => new(
        Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"),
        "ESC-3A0029000E51333437363834",
        PrecheckSources.Esp32,
        "AA:BB:CC:DD:EE:FF",
        "2b1f2a4e-0000-4000-8000-000000000001",
        "fp",
        "AM32 2.18",
        "ESC 06351F00",
        PrecheckVerdicts.Pass,
        """[{"name":"ESC.motor_kv","kind":"fixed","expected":"55","actual":"50"}]""",
        new DateTimeOffset(2026, 12, 18, 10, 0, 0, 5, TimeSpan.Zero),
        string.Empty)
    {
        Mode = PrecheckModes.Esc,
    };

    /// <summary>Отметка регулятора — формат /3: вид проверки esc, итогов датчиков нет (пустые строки).</summary>
    [Fact]
    public void Esc_record_uses_mode_format_with_empty_sensor_results()
    {
        Assert.True(PrecheckSignature.NeedsModeFormat(EscSample()));
        Assert.Equal(
            "ardu-otk-precheck/3\n"
          + "6f9619ff-8b86-d011-b42d-00c04fc964ff\n"
          + "ESC-3A0029000E51333437363834\n"
          + "esp32\n"
          + "AA:BB:CC:DD:EE:FF\n"
          + "2b1f2a4e-0000-4000-8000-000000000001\n"
          + "fp\n"
          + "AM32 2.18\n"
          + "ESC 06351F00\n"
          + "pass\n"
          + "2026-12-18T10:00:00.005Z\n"
          + "\n"
          + "\n"
          + "esc\n"
          + "\n"
          + "\n"
          + """[{"name":"ESC.motor_kv","kind":"fixed","expected":"55","actual":"50"}]""",
            PrecheckSignature.Canonical(EscSample()));
    }

    [Fact]
    public void Esc_record_is_signed_verified_and_consistent()
    {
        var key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;
        var signed = PrecheckSignature.Sign(EscSample(), key);

        Assert.True(PrecheckSignature.Verify(signed, key));
        Assert.True(PrecheckSync.IsAcceptable(signed, key));
        Assert.False(PrecheckSignature.Verify(signed with { Mode = PrecheckModes.Params }, key));
        Assert.False(PrecheckSignature.Verify(signed with { ReferenceHash = ParamHash }, key));

        // Итоги датчиков у регулятора не бывают.
        Assert.False(PrecheckSync.IsAcceptable(PrecheckSignature.Sign(EscSample() with { Gps = true, Compass = true }, key), key));

        var back = PrecheckSync.ReadRecord(PrecheckSync.ToJson(signed, withOrigin: false))!;
        Assert.True(back.IsEsc);
        Assert.True(PrecheckSync.IsAcceptable(back, key));
    }

    [Fact]
    public async Task Erp_receives_esc_prechecks_with_mode_esc()
    {
        string? body = null;
        var handler = new CaptureHandler(b => body = b);
        var client = new ErpClient(new HttpClient(handler), "https://erp.example", "tok");
        var at = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

        var result = await client.SendPrechecksAsync(
            [new ErpPrecheck("e-1", "ESC-3A00", "esp32", "AA:BB", "pass", at, "ref", "fp", "AM32 2.18", "ESC 06351F00", "[]", null, null, PrecheckModes.Esc)],
            CancellationToken.None);

        Assert.True(result.Ok);
        using var doc = JsonDocument.Parse(body!);
        var item = doc.RootElement.GetProperty("prechecks")[0];
        Assert.Equal("esc", item.GetProperty("mode").GetString());
        Assert.False(item.TryGetProperty("gps", out _));
        Assert.False(item.TryGetProperty("compass", out _));
    }

    private sealed class CaptureHandler(Action<string?> capture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            capture(request.Content is null ? null : await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"station":"Стенд-1","accepted":1,"duplicates":0}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}
