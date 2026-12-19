using System.Text.Json.Nodes;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Services.Tester;
using ARDU_OTK.Shared.Esc;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.App.Tests;

/// <summary>
/// Настройки регуляторов AM32 сети на станции: хранение, приём от соседа,
/// миграция (раздел убран из эталона), загрузка в тестер (esc_begin /
/// esc_items / esc_end), esc_read и состояние тестера в режиме ESC.
/// </summary>
public sealed class EscSettingsTests : IAsyncLifetime
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(static i => (byte)i).ToArray();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-esc-" + Guid.NewGuid().ToString("N"));
    private SqliteCalibrationStore _store = null!;

    public async Task InitializeAsync()
    {
        _store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test");
        await _store.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Временный каталог.
        }

        return Task.CompletedTask;
    }

    private static EscSettings Settings(int count = 2, string minFirmware = "2.18") =>
        EscSettings.Create(
            minFirmware,
            Enumerable.Range(Am32Eeprom.FirstSetting, count).Select(o => new EscField(o, (byte)(o * 3))))!;

    private async Task<long> CreateReferenceAsync(string name)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".param");
        await File.WriteAllTextAsync(path, "COMPASS_USE,1\n");
        return await _store.CreateReferenceAsync(
            new NewCalibrationReference(name, string.Empty, ReferenceParameters.Load(path), 10, 10, false, "тест"));
    }

    [Fact]
    public async Task Settings_are_stored_signed_and_replaced_by_each_save()
    {
        Assert.Null(await _store.GetEscSettingsAsync());

        var first = await _store.SaveEscSettingsAsync(Settings(), " AM32 35A ", Key);
        var stored = (await _store.GetEscSettingsAsync())!;
        Assert.Equal(first, stored);
        Assert.Equal("AM32 35A", stored.Note);
        Assert.True(stored.IsAcceptable(Key));
        Assert.True(EscSettings.SameContent(Settings(), stored.Settings));

        // Очистка — тоже редакция: новее прежней, без полей.
        var cleared = await _store.SaveEscSettingsAsync(null, string.Empty, Key);
        Assert.True(cleared.IsNewerThan(first));
        Assert.NotEqual(first.Id, cleared.Id);
        Assert.True((await _store.GetEscSettingsAsync())!.IsCleared);
    }

    [Fact]
    public async Task Neighbour_revision_is_merged_only_if_newer_and_signed()
    {
        var mine = await _store.SaveEscSettingsAsync(Settings(), string.Empty, Key);

        var older = mine with { Id = Guid.NewGuid(), ChangedUtc = mine.ChangedUtc.AddMinutes(-1), FieldsText = "5=1" };
        Assert.False(await _store.MergeEscSettingsAsync(older.Sign(Key), Key));

        var newer = mine with { Id = Guid.NewGuid(), ChangedUtc = mine.ChangedUtc.AddMinutes(1), FieldsText = "5=1", ChangedBy = "other" };
        Assert.False(await _store.MergeEscSettingsAsync(newer.Sign(new byte[32]), Key));
        Assert.True(await _store.MergeEscSettingsAsync(newer.Sign(Key), Key));
        Assert.Equal("5=1", (await _store.GetEscSettingsAsync())!.FieldsText);
    }

    [Fact]
    public async Task Migration_from_v13_drops_reference_section_and_adds_settings()
    {
        var id = await CreateReferenceAsync("Борт-А");
        var dbPath = _store.DatabaseFilePath;
        _store.Dispose();
        SqliteConnection.ClearAllPools();

        // Форма v13: раздел регулятора у эталона, таблицы набора сети нет.
        await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE EscSettings;
                ALTER TABLE Reference ADD COLUMN EscFirmware TEXT NOT NULL DEFAULT '';
                ALTER TABLE Reference ADD COLUMN EscFields   TEXT NOT NULL DEFAULT '';
                UPDATE Reference SET EscFirmware = '2.18', EscFields = '26=55';
                PRAGMA user_version = 13;
                """;
            await command.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        _store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test");
        await _store.InitializeAsync();

        Assert.Equal(14, SqliteCalibrationStore.SchemaVersion);
        Assert.NotNull(await _store.GetReferenceAsync(id));
        // Раздел не переносится в набор сети (решение 2026-12-18: «просто убрать»).
        Assert.Null(await _store.GetEscSettingsAsync());

        await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Reference') WHERE name LIKE 'Esc%';";
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Package_is_version_1_and_version_2_with_section_still_reads()
    {
        var reference = (await _store.GetReferenceAsync(await CreateReferenceAsync("Борт")))!;

        var package = ReferencePackage.FromReference(reference, [], "тест");
        Assert.Equal(1, package.Version);
        var json = JsonNode.Parse(package.ToJson())!.AsObject();
        Assert.False(json.ContainsKey("EscFields"));

        // Пакет выпусков 0.26–0.27 с разделом: читается, раздел пропускается.
        json["Version"] = 2;
        json["EscFirmware"] = "2.18";
        json["EscFields"] = "26=55";
        var draft = ReferencePackage.FromJson(json.ToJsonString()).ToDraft("Копия");
        Assert.Equal(reference.ParamHash, draft.Parameters.Hash);

        json["Version"] = 3;
        Assert.Throws<InvalidDataException>(() => ReferencePackage.FromJson(json.ToJsonString()));
    }

    [Fact]
    public async Task Reference_goes_to_tester_with_param_hash_and_no_esc()
    {
        var reference = (await _store.GetReferenceAsync(await CreateReferenceAsync("Борт")))!;
        var tester = new FakeTester(supportsEsc: true);

        await new TesterClient(tester).LoadReferenceAsync(TesterReference.Build(reference), null);

        var begin = tester.Requests.Single(r => Cmd(r) == "ref_begin");
        Assert.Equal(reference.ParamHash, begin["hash"]!.GetValue<string>());
        Assert.False(begin.ContainsKey("esc"));
        Assert.DoesNotContain(tester.Requests, r => Cmd(r) == "ref_esc");
    }

    /// <summary>Тестер со стороны протокола — как обработчики esc_* в otk_protocol.cpp.</summary>
    private sealed class FakeTester(bool supportsEsc, int? acceptEsc = null) : ITesterChannel
    {
        public List<JsonObject> Requests { get; } = [];
        public List<(int Offset, int Value)> Esc { get; } = [];
        public string EscId { get; private set; } = string.Empty;
        private int _announced;

        public event EventHandler<string>? LogLine { add { } remove { } }

        public string Where => "fake";

        public Task<JsonObject> RequestAsync(JsonObject request, TimeSpan? timeout = null, int attempts = 3, CancellationToken ct = default)
        {
            Requests.Add(request);
            var response = new JsonObject { ["ok"] = true };
            switch (request["cmd"]!.GetValue<string>())
            {
                case "hello":
                    response["proto"] = TesterClient.ProtocolVersion;
                    response["mode"] = "fc";
                    response["features"] = supportsEsc ? new JsonArray("escset") : new JsonArray("esc");
                    if (supportsEsc)
                    {
                        response["esc"] = new JsonObject { ["id"] = EscId, ["hash"] = "", ["count"] = Esc.Count, ["fw"] = "" };
                    }

                    break;
                case "esc_begin":
                    Assert.True(supportsEsc);
                    Esc.Clear();
                    EscId = request["id"]!.GetValue<string>();
                    _announced = request["count"]!.GetValue<int>();
                    break;
                case "esc_items":
                    var items = request["items"]!.AsArray();
                    Assert.InRange(items.Count, 1, 32);
                    Esc.AddRange(items.Select(i => (i![0]!.GetValue<int>(), i[1]!.GetValue<int>())));
                    response["received"] = Esc.Count;
                    break;
                case "esc_end":
                    response["id"] = EscId;
                    response["count"] = acceptEsc ?? (Esc.Count == _announced ? Esc.Count : -1);
                    break;
                case "esc_read":
                    var block = new byte[192];
                    block[1] = 3;
                    block[3] = 2;
                    block[4] = 18;
                    block[26] = 55;
                    response["devinfo"] = "06351F00";
                    response["fw"] = "2.18";
                    response["eepromVersion"] = 3;
                    response["hex"] = Convert.ToHexString(block);
                    response["via"] = "fc";
                    response["slot"] = 1;
                    break;
            }

            return Task.FromResult(response);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string Cmd(JsonObject r) => r["cmd"]!.GetValue<string>();

    [Fact]
    public async Task Settings_go_in_frames_of_32_with_revision_id_and_hash()
    {
        var record = await _store.SaveEscSettingsAsync(Settings(70), string.Empty, Key);
        var tester = new FakeTester(supportsEsc: true);

        await new TesterClient(tester).LoadEscSettingsAsync(record);

        var begin = tester.Requests.Single(r => Cmd(r) == "esc_begin");
        Assert.Equal(record.Id.ToString("D"), begin["id"]!.GetValue<string>());
        Assert.Equal(record.Settings!.Hash, begin["hash"]!.GetValue<string>());
        Assert.Equal("2.18", begin["fw"]!.GetValue<string>());
        Assert.Equal(70, begin["count"]!.GetValue<int>());
        Assert.Equal(3, tester.Requests.Count(r => Cmd(r) == "esc_items"));
        Assert.Equal(record.Settings.Fields.Select(static f => (f.Offset, (int)f.Value)), tester.Esc);
        Assert.Equal("esc_end", Cmd(tester.Requests[^1]));
    }

    [Fact]
    public async Task Cleared_settings_empty_the_tester()
    {
        var cleared = await _store.SaveEscSettingsAsync(null, string.Empty, Key);
        var tester = new FakeTester(supportsEsc: true);

        await new TesterClient(tester).LoadEscSettingsAsync(cleared);

        var begin = tester.Requests.Single(r => Cmd(r) == "esc_begin");
        Assert.Equal(string.Empty, begin["id"]!.GetValue<string>());
        Assert.Equal(0, begin["count"]!.GetValue<int>());
        Assert.DoesNotContain(tester.Requests, r => Cmd(r) == "esc_items");
    }

    [Fact]
    public async Task Shortfall_of_esc_fields_in_esc_end_is_an_error()
    {
        var record = await _store.SaveEscSettingsAsync(Settings(5), string.Empty, Key);
        var tester = new FakeTester(supportsEsc: true, acceptEsc: 4);

        await Assert.ThrowsAsync<TesterException>(() => new TesterClient(tester).LoadEscSettingsAsync(record));
    }

    [Fact]
    public async Task Old_esc_firmware_is_warned_and_new_one_reports_its_settings()
    {
        var record = await _store.SaveEscSettingsAsync(Settings(), string.Empty, Key);

        // Прошивки 0.24–0.25: признак "esc", раздел в эталоне — набор не примут.
        var old = await new TesterClient(new FakeTester(supportsEsc: false)).HelloAsync();
        Assert.False(old.SupportsEsc);
        Assert.Null(old.EscSettings);
        Assert.NotNull(TesterService.EscWarning(record, old));
        Assert.Null(TesterService.EscWarning(null, old));
        Assert.Null(TesterService.EscWarning(record with { FieldsText = string.Empty }, old));

        var fresh = await new TesterClient(new FakeTester(supportsEsc: true)).HelloAsync();
        Assert.True(fresh.SupportsEsc);
        Assert.Equal(string.Empty, fresh.EscSettings!.Id);
        Assert.Null(TesterService.EscWarning(record, fresh));
    }

    /// <summary>Тестер с прямой отправкой в ERP: hello.erp и команда erp.</summary>
    private sealed class ErpTester : ITesterChannel
    {
        public List<JsonObject> Requests { get; } = [];

        public event EventHandler<string>? LogLine { add { } remove { } }

        public string Where => "fake";

        public Task<JsonObject> RequestAsync(JsonObject request, TimeSpan? timeout = null, int attempts = 3, CancellationToken ct = default)
        {
            Requests.Add(request);
            var response = new JsonObject { ["ok"] = true };
            if (request["cmd"]!.GetValue<string>() == "hello")
            {
                response["proto"] = TesterClient.ProtocolVersion;
                response["mac"] = "AA:BB:CC:DD:EE:FF";
                response["features"] = new JsonArray("escset", "erp");
                response["erp"] = new JsonObject
                {
                    ["url"] = "https://os.strigon.tech",
                    ["tokenSet"] = true,
                    ["active"] = true,
                    ["pending"] = 3,
                    ["sentAt"] = 1766200000000L,
                    ["error"] = "",
                };
            }

            return Task.FromResult(response);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Hello_reports_direct_erp_and_erp_command_carries_url_and_token()
    {
        var tester = new ErpTester();
        var client = new TesterClient(tester);

        var info = await client.HelloAsync();
        Assert.True(info.SupportsErp);
        Assert.Equal(new TesterErpInfo("https://os.strigon.tech", true, true, 3, 1766200000000L, string.Empty), info.Erp);
        Assert.Contains("не отправлено 3", TesterService.ErpNote(info));

        await client.SetErpAsync("https://os.strigon.tech", "t-1");
        var erp = tester.Requests[^1];
        Assert.Equal("erp", Cmd(erp));
        Assert.Equal("https://os.strigon.tech", erp["url"]!.GetValue<string>());
        Assert.Equal("t-1", erp["token"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true, "https://os.strigon.tech/", "tok", "https://os.strigon.tech")]
    [InlineData(true, " https://erp.example/base ", "tok", "https://erp.example/base")]
    [InlineData(true, "http://localhost:8000", "tok", null)]
    [InlineData(false, "https://os.strigon.tech", "tok", null)]
    [InlineData(true, "https://os.strigon.tech", "", null)]
    public void Erp_url_for_tester_is_https_without_trailing_slash(bool enabled, string url, string token, string? expected) =>
        Assert.Equal(expected, TesterService.ErpUrlForTester(new ErpSettings(enabled, url, token)));

    [Theory]
    [InlineData("""{"mode":"esc","phase":"esc_wait","led":"blue_slow"}""", false)]
    [InlineData("""{"mode":"esc","phase":"esc_check","via":"fc","escFw":"2.18","led":"blue_fast"}""", false)]
    [InlineData("""{"mode":"esc","phase":"esc_pass","fixed":3,"mismatches":0,"led":"green"}""", false)]
    [InlineData("""{"mode":"esc","phase":"esc_fail","fixed":0,"mismatches":2,"led":"magenta"}""", true)]
    [InlineData("""{"mode":"esc","phase":"esc_error","message":"NACK","led":"orange"}""", true)]
    public void Esc_check_state_is_described_without_fc_field(string json, bool bad)
    {
        var check = TesterCheck.Parse(JsonNode.Parse(json))!;
        Assert.Equal(bad, check.Bad);
        Assert.StartsWith("регулятор", check.Text, StringComparison.Ordinal);
        Assert.NotEmpty(check.Led);
    }

    [Fact]
    public void Esc_stand_slots_and_session_counts_are_named()
    {
        var check = TesterCheck.Parse(JsonNode.Parse(
            """{"mode":"esc","phase":"esc_fail","via":"fc","slots":"+F-~.S--","ok":5,"failed":1,"mismatches":2,"led":"magenta"}"""))!;

        Assert.True(check.Bad);
        Assert.Contains("слоты 1✓ 2✗ 4… 5 ждёт 6 образец", check.Text, StringComparison.Ordinal);
        Assert.Contains("годен 5, не годен 1", check.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("3", check.Text.Split("слоты")[1].Split('·')[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Esc_power_hint_when_no_slot_answers()
    {
        var check = TesterCheck.Parse(JsonNode.Parse(
            """{"mode":"esc","phase":"esc_wait","message":"power?","slots":"--------","ok":0,"failed":0,"led":"blue_slow"}"""))!;

        Assert.False(check.Bad);
        Assert.Contains("питание", check.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("слоты", check.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Esc_read_returns_parsed_block()
    {
        var read = await new TesterClient(new FakeTester(supportsEsc: true)).EscReadAsync();

        Assert.Equal("06351F00", read.DevInfo);
        Assert.Equal("2.18", read.Firmware);
        Assert.Equal(3, read.EepromVersion);
        Assert.Equal("fc", read.Via);
        Assert.Equal(55, read.Image[26]);
    }
}
