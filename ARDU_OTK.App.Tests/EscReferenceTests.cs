using System.Text.Json.Nodes;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Services.Tester;
using ARDU_OTK.Shared.Esc;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.App.Tests;

/// <summary>
/// Раздел эталона «Регулятор AM32» на станции: хранение и миграция, выгрузка
/// эталона, загрузка в тестер (ref_begin / ref_esc / ref_end), esc_read.
/// </summary>
public sealed class EscReferenceTests : IAsyncLifetime
{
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

    private static EscReferenceSection Section(int count = 2, string minFirmware = "2.18") =>
        EscReferenceSection.Create(
            minFirmware,
            Enumerable.Range(Am32Eeprom.FirstSetting, count).Select(o => new EscField(o, (byte)(o * 3))))!;

    private async Task<long> CreateAsync(string name, EscReferenceSection? esc)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".param");
        await File.WriteAllTextAsync(path, "COMPASS_USE,1\n");
        return await _store.CreateReferenceAsync(
            new NewCalibrationReference(name, string.Empty, ReferenceParameters.Load(path), 10, 10, false, "тест") { Esc = esc });
    }

    [Fact]
    public async Task Section_is_stored_and_enters_fingerprint()
    {
        var esc = Section();
        var withEsc = (await _store.GetReferenceAsync(await CreateAsync("С регулятором", esc)))!;
        var plain = (await _store.GetReferenceAsync(await CreateAsync("Без регулятора", null)))!;

        Assert.True(EscReferenceSection.SameContent(esc, withEsc.Esc));
        Assert.Equal(EscReferenceSection.Fingerprint(withEsc.ParamHash, esc), withEsc.Fingerprint);
        Assert.NotEqual(withEsc.ParamHash, withEsc.Fingerprint);

        Assert.Null(plain.Esc);
        Assert.Equal(plain.ParamHash, plain.Fingerprint);
    }

    [Fact]
    public async Task Migration_from_v12_keeps_references_without_section()
    {
        var id = await CreateAsync("Борт-А", null);
        var dbPath = _store.DatabaseFilePath;
        _store.Dispose();
        SqliteConnection.ClearAllPools();

        // Форма v12: у эталона нет раздела регулятора.
        await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE Reference DROP COLUMN EscFirmware;
                ALTER TABLE Reference DROP COLUMN EscFields;
                PRAGMA user_version = 12;
                """;
            await command.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        _store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test");
        await _store.InitializeAsync();

        var reference = (await _store.GetReferenceAsync(id))!;
        Assert.Null(reference.Esc);
        Assert.Equal(reference.ParamHash, reference.Fingerprint);
        Assert.Equal(13, SqliteCalibrationStore.SchemaVersion);

        var withEsc = (await _store.GetReferenceAsync(await CreateAsync("Борт-Б", Section())))!;
        Assert.NotNull(withEsc.Esc);
    }

    [Fact]
    public async Task Package_carries_section_and_old_package_still_reads()
    {
        var reference = (await _store.GetReferenceAsync(await CreateAsync("С регулятором", Section(3, ""))))!;

        var package = ReferencePackage.FromReference(reference, [], "тест");
        Assert.Equal(ReferencePackage.CurrentVersion, package.Version);
        var draft = ReferencePackage.FromJson(package.ToJson()).ToDraft("Копия");
        Assert.True(EscReferenceSection.SameContent(reference.Esc, draft.Esc));

        // Эталон без раздела выгружается прежней версией — его принимают старые станции.
        var plain = (await _store.GetReferenceAsync(await CreateAsync("Без регулятора", null)))!;
        var plainPackage = ReferencePackage.FromReference(plain, [], "тест");
        Assert.Equal(ReferencePackage.VersionWithoutEsc, plainPackage.Version);

        // Файл прежнего выпуска — без полей раздела вовсе.
        var json = JsonNode.Parse(plainPackage.ToJson())!.AsObject();
        json.Remove("EscFirmware");
        json.Remove("EscFields");
        Assert.Null(ReferencePackage.FromJson(json.ToJsonString()).ToDraft("Старый").Esc);

        // Испорченный раздел — отказ файла, а не эталон без проверки регуляторов.
        json["EscFields"] = "3=1";
        Assert.Throws<InvalidDataException>(() => ReferencePackage.FromJson(json.ToJsonString()));
    }

    /// <summary>Тестер со стороны протокола — как обработчики ref_* в otk_protocol.cpp.</summary>
    private sealed class FakeTester(bool supportsEsc, int? acceptEsc = null) : ITesterChannel
    {
        public List<JsonObject> Requests { get; } = [];
        public List<(int Offset, int Value)> Esc { get; } = [];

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
                    if (supportsEsc)
                    {
                        response["features"] = new JsonArray("esc");
                    }

                    response["reference"] = new JsonObject
                    {
                        ["id"] = "local:1", ["hash"] = "h", ["name"] = "n", ["firmware"] = "",
                        ["params"] = 1, ["rules"] = 0, ["esc"] = Esc.Count, ["escFw"] = "2.18",
                    };
                    break;
                case "ref_esc":
                    Assert.True(supportsEsc);
                    var items = request["items"]!.AsArray();
                    Assert.InRange(items.Count, 1, 32);
                    Esc.AddRange(items.Select(i => (i![0]!.GetValue<int>(), i[1]!.GetValue<int>())));
                    response["received"] = Esc.Count;
                    break;
                case "ref_end":
                    if (supportsEsc)
                    {
                        response["esc"] = acceptEsc ?? Esc.Count;
                    }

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
                    break;
            }

            return Task.FromResult(response);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string Cmd(JsonObject r) => r["cmd"]!.GetValue<string>();

    private async Task<CalibrationReference> ReferenceWithEscAsync(int fields) =>
        (await _store.GetReferenceAsync(await CreateAsync("Эталон " + fields, Section(fields))))!;

    [Fact]
    public async Task Esc_fields_go_in_frames_of_32_and_ref_begin_announces_them()
    {
        var reference = await ReferenceWithEscAsync(70);
        var compact = TesterReference.Build(reference);
        var tester = new FakeTester(supportsEsc: true);

        await new TesterClient(tester).LoadReferenceAsync(compact, null);

        var begin = tester.Requests.Single(r => Cmd(r) == "ref_begin");
        Assert.Equal(70, begin["esc"]!.GetValue<int>());
        Assert.Equal("2.18", begin["escFw"]!.GetValue<string>());
        Assert.Equal(reference.Fingerprint, begin["hash"]!.GetValue<string>());
        Assert.Equal(3, tester.Requests.Count(r => Cmd(r) == "ref_esc"));
        Assert.Equal(reference.Esc!.Fields.Select(static f => (f.Offset, (int)f.Value)), tester.Esc);

        // Порядок кадров: параметры и правила раньше раздела, ref_end последним.
        var order = tester.Requests.Select(Cmd).ToList();
        Assert.True(order.IndexOf("ref_params") < order.IndexOf("ref_esc"));
        Assert.Equal("ref_end", order[^1]);
    }

    [Fact]
    public async Task Shortfall_of_esc_fields_in_ref_end_is_an_error()
    {
        var compact = TesterReference.Build(await ReferenceWithEscAsync(5));
        var tester = new FakeTester(supportsEsc: true, acceptEsc: 4);

        await Assert.ThrowsAsync<TesterException>(() => new TesterClient(tester).LoadReferenceAsync(compact, null));
    }

    [Fact]
    public async Task Tester_without_esc_feature_gets_reference_without_section_and_a_warning()
    {
        var reference = await ReferenceWithEscAsync(5);
        var tester = new FakeTester(supportsEsc: false);
        var client = new TesterClient(tester);
        var info = await client.HelloAsync();

        Assert.False(info.SupportsEsc);
        Assert.NotNull(TesterService.EscWarning(reference, info));

        await client.LoadReferenceAsync(TesterReference.Build(reference), null, withEsc: info.SupportsEsc);

        var begin = tester.Requests.Single(r => Cmd(r) == "ref_begin");
        Assert.False(begin.ContainsKey("esc"));
        Assert.DoesNotContain(tester.Requests, r => Cmd(r) == "ref_esc");

        // Эталон без раздела — предупреждать не о чем.
        var plain = (await _store.GetReferenceAsync(await CreateAsync("Без регулятора", null)))!;
        Assert.Null(TesterService.EscWarning(plain, info));
    }

    [Fact]
    public async Task Plain_reference_keeps_param_hash_and_sends_no_esc()
    {
        var plain = (await _store.GetReferenceAsync(await CreateAsync("Без регулятора", null)))!;
        var tester = new FakeTester(supportsEsc: true);

        await new TesterClient(tester).LoadReferenceAsync(TesterReference.Build(plain), null);

        var begin = tester.Requests.Single(r => Cmd(r) == "ref_begin");
        Assert.Equal(plain.ParamHash, begin["hash"]!.GetValue<string>());
        Assert.False(begin.ContainsKey("esc"));
        Assert.DoesNotContain(tester.Requests, r => Cmd(r) == "ref_esc");
    }

    [Fact]
    public async Task Hello_reports_features_mode_and_reference_section()
    {
        var info = await new TesterClient(new FakeTester(supportsEsc: true)).HelloAsync();

        Assert.True(info.SupportsEsc);
        Assert.Equal("fc", info.Mode);
        Assert.Equal("2.18", info.Reference!.EscFirmware);
        Assert.Equal(0, info.Reference.Esc);
    }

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
