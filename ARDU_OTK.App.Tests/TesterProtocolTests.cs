using System.Text.Json.Nodes;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Services.Tester;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.App.Tests;

/// <summary>
/// Тестер ESP32: кадры протокола и сверка, которую повторяет прошивка.
/// </summary>
public sealed class TesterProtocolTests
{
    // --- Кадры --------------------------------------------------------------

    [Fact]
    public void Crc_matches_zlib_check_value()
    {
        // Контрольное значение CRC-32/ISO-HDLC для "123456789" — его же даёт otk::crc32.
        Assert.Equal("CBF43926", TesterFrame.Crc("123456789"));
    }

    [Fact]
    public void Frame_roundtrips()
    {
        const string json = "{\"seq\":1,\"cmd\":\"hello\",\"name\":\"Борт-А\"}";
        Assert.Equal(json, TesterFrame.TryDecode(TesterFrame.Encode(json)));
    }

    [Theory]
    [InlineData("[PRECHECK] 120/900 received, re-requested 20")]
    [InlineData("@OTK {\"seq\":1}*00000000")]
    [InlineData("@OTK {\"seq\":1}")]
    [InlineData("")]
    public void Log_lines_and_damaged_frames_are_not_frames(string line)
    {
        Assert.Null(TesterFrame.TryDecode(line));
    }

    // --- Компактный эталон и сверка ----------------------------------------

    private static CalibrationReference Reference(string text, string roles = "", string firmware = "") => new(
        3, "Борт-Б", "", "b.param", "MissionPlanner", text, "hash-b", 0,
        5, 5, true, roles, firmware, "test", DateTimeOffset.UtcNow, null, 0);

    private static Dictionary<string, ParamValue> Board(params (string Name, float Value, MavParamType Type)[] items) =>
        items.ToDictionary(i => i.Name, i => new ParamValue(i.Name, i.Value, i.Type), StringComparer.Ordinal);

    [Fact]
    public void Compact_reference_drops_uncontrolled_names_and_sorts_ordinally()
    {
        var compact = TesterReference.Build(Reference("RC1_MIN,1000\nCOMPASS_DEV_ID,97539\nATC_RAT_RLL_P,0.135\n"));

        Assert.Equal(["ATC_RAT_RLL_P", "RC1_MIN"], compact.Params.Select(p => p.Name));
        Assert.Equal(0.135f, compact.Params[0].Value);
        Assert.Equal(BitConverter.SingleToInt32Bits(1000f).ToString("X8"), compact.Params[1].BitsHex);
    }

    [Theory]
    [InlineData("COMPASS_DEV_ID", false)]
    [InlineData("COMPASS_DEV_ID2", false)]
    [InlineData("COMPASS_PRIO1_ID", false)]
    [InlineData("BARO1_DEVID", false)]
    [InlineData("RC1_MIN", true)]
    [InlineData("compass_dev_id3", false)]
    public void Tester_rules_classify_like_role_map(string name, bool controlled)
    {
        var reference = Reference("RC1_MIN,1000\n");
        var compact = TesterReference.Build(reference);

        Assert.Equal(reference.ToRoleMap().IsControlled(name), compact.IsControlled(name));
        Assert.Equal(controlled, compact.IsControlled(name));
    }

    [Theory]
    [InlineData("*", "ANY", true)]
    [InlineData("COMPASS_PRIO?_ID", "COMPASS_PRIO2_ID", true)]
    [InlineData("COMPASS_PRIO?_ID", "COMPASS_PRIO12_ID", false)]
    [InlineData("*_DEVID", "BARO1_DEVID", true)]
    [InlineData("*_DEVID", "BARO1_DEVID2", false)]
    [InlineData("INS_ACC*_ID", "INS_ACC2_ID", true)]
    [InlineData("INS_ACC*_ID", "INS_ACC_ID", true)]
    [InlineData("abc", "ABC", true)]
    [InlineData("", "", true)]
    [InlineData("", "A", false)]
    public void Glob_matches_like_firmware(string pattern, string name, bool expected)
    {
        Assert.Equal(expected, TesterReference.GlobMatch(pattern, name));
    }

    [Fact]
    public void Tester_evaluation_reports_the_same_mismatches_as_station()
    {
        var reference = Reference(
            "RC1_MIN,1000\nRC1_MAX,2000\nATC_RAT_RLL_P,0.135\nSERVO9_FUNCTION,33\nCOMPASS_DEV_ID,97539\n",
            firmware: "ArduCopter V4.5.7 (abcdef12)");

        var board = Board(
            ("RC1_MIN", 1100, MavParamType.Int16),          // differs
            ("RC1_MAX", 2000, MavParamType.Int16),          // равен
            ("ATC_RAT_RLL_P", 0.1350001f, MavParamType.Real32), // в допуске
            ("COMPASS_DEV_ID", 12345, MavParamType.Int32),  // не контролируется
            ("BATT_MONITOR", 4, MavParamType.Int8));        // extra
        // SERVO9_FUNCTION отсутствует на борту — missing.

        const string boardFirmware = "ArduCopter V4.5.8 (00000000)";

        var station = StationPrecheck.Mismatches(
            ParameterTransfer.Plan(reference.ParseParameters().Values, board, reference.ToRoleMap()),
            reference,
            boardFirmware);
        var tester = TesterReference.Build(reference).Evaluate(boardFirmware, board);

        static IEnumerable<string> Keys(IEnumerable<PrecheckMismatch> list) =>
            list.Select(m => m.Kind + ":" + (m.Kind == "firmware" ? "" : m.Name)).Order(StringComparer.Ordinal);

        Assert.Equal(Keys(station), Keys(tester));
        Assert.Contains(tester, m => m is { Kind: "differs", Name: "RC1_MIN" });
        Assert.Contains(tester, m => m is { Kind: "missing", Name: "SERVO9_FUNCTION" });
        Assert.Contains(tester, m => m is { Kind: "extra", Name: "BATT_MONITOR" });
        Assert.Contains(tester, m => m.Kind == "firmware");
    }

    [Fact]
    public void Integer_parameters_compare_after_bankers_rounding()
    {
        // MathF.Round на станции и nearbyintf в прошивке: 2.5 → 2, 3.5 → 4.
        var reference = Reference("RC1_MIN,2\nRC2_MIN,4\n");
        var tester = TesterReference.Build(reference).Evaluate(null, Board(
            ("RC1_MIN", 2.5f, MavParamType.Int16),
            ("RC2_MIN", 3.5f, MavParamType.Int16)));

        Assert.Empty(tester);
    }

    // --- Отметка тестера ---------------------------------------------------

    [Fact]
    public void Record_from_tester_parses_and_verifies()
    {
        var key = PrecheckSignature.DeriveKey(ARDU_OTK.Shared.Network.NetworkSeal.GenerateCode())!;

        var unsigned = new PrecheckRecord(
            Guid.Parse("0b5a2d1c-7f3e-4a19-9c55-2e8f0d4b6a71"),
            "3A0029000E51333437363834",
            PrecheckSources.Esp32,
            "F4:12:FA:00:11:22",
            "local:3",
            "hash-b",
            "ArduCopter V4.5.7 (abcdef12)",
            "0x00000032",
            PrecheckVerdicts.Pass,
            "[]",
            new DateTimeOffset(2026, 12, 14, 10, 30, 15, 123, TimeSpan.Zero),
            string.Empty);
        var signature = PrecheckSignature.Sign(unsigned, key).Signature;

        var json = new JsonObject
        {
            ["id"] = "0b5a2d1c-7f3e-4a19-9c55-2e8f0d4b6a71",
            ["boardUid"] = "3a0029000e51333437363834",
            ["source"] = "esp32",
            ["deviceId"] = "F4:12:FA:00:11:22",
            ["referenceId"] = "local:3",
            ["referenceHash"] = "hash-b",
            ["firmware"] = "ArduCopter V4.5.7 (abcdef12)",
            ["boardType"] = "0x00000032",
            ["verdict"] = "pass",
            ["detail"] = "[]",
            ["checkedUtc"] = "2026-12-14T10:30:15.123Z",
            ["signature"] = signature,
        };

        var record = TesterClient.ParseRecord(json);

        Assert.Equal(unsigned.CheckedUtc, record.CheckedUtc);
        Assert.Equal("3A0029000E51333437363834", record.BoardUid);
        Assert.True(PrecheckSignature.Verify(record, key));
    }

    [Fact]
    public void Bundled_firmware_is_absent_without_manifest()
    {
        var dir = Path.Combine(Path.GetTempPath(), "otk-tester-fw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, TesterService.FirmwareFolder));
        try
        {
            Assert.Null(TesterService.FindBundledFirmware(dir));

            File.WriteAllBytes(Path.Combine(dir, TesterService.FirmwareFolder, TesterService.FirmwareImage), [1, 2, 3]);
            File.WriteAllText(
                Path.Combine(dir, TesterService.FirmwareFolder, TesterService.FirmwareManifest),
                "﻿{\"version\":\"1.4.0\",\"chip\":\"ESP32-S3\"}");

            var bundled = TesterService.FindBundledFirmware(dir);
            Assert.Equal("1.4.0", bundled?.Version);
            Assert.False(bundled!.CanFlashFromScratch);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Full_image_and_esptool_enable_flashing_from_scratch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "otk-tester-full-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(dir, TesterService.FirmwareFolder);
        Directory.CreateDirectory(Path.Combine(folder, "esptool"));
        try
        {
            foreach (var name in new[] { TesterService.FirmwareImage, "bootloader.bin", "partitions.bin", "boot_app0.bin", "esptool/esptool.exe" })
            {
                File.WriteAllBytes(Path.Combine(folder, name), [1]);
            }

            File.WriteAllText(
                Path.Combine(folder, TesterService.FirmwareManifest),
                """
                {"version":"0.19.0","chip":"ESP32-S3","flash":{"0x0":"bootloader.bin","0x8000":"partitions.bin","0xe000":"boot_app0.bin","0x10000":"esp32-tester.bin"}}
                """);

            var bundled = TesterService.FindBundledFirmware(dir)!;
            Assert.True(bundled.CanFlashFromScratch);

            var args = TesterService.EsptoolArguments(bundled, "COM17", 460800);
            Assert.Equal(["--chip", "esp32s3", "--port", "COM17", "--baud", "460800"], args.Take(6));
            Assert.Contains("write-flash", args);
            var offsets = args.Where(a => a.StartsWith("0x", StringComparison.Ordinal)).ToList();
            Assert.Equal(["0x0", "0x8000", "0xe000", "0x10000"], offsets);
            Assert.EndsWith("esp32-tester.bin", args[^1], StringComparison.Ordinal);

            // Отсутствующая часть образа — запись с нуля запрещена: плата осталась бы без загрузчика.
            File.Delete(Path.Combine(folder, "bootloader.bin"));
            Assert.False(TesterService.FindBundledFirmware(dir)!.CanFlashFromScratch);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Writing at 0x00020000 [=====>                        ]  21.3% 98304/461824 bytes...", 21)]
    [InlineData("Writing at 0x0004c000... (100 %)", 100)]
    [InlineData("Wrote 502544 bytes (321405 compressed) at 0x00010000 in 7.9 seconds.", null)]
    [InlineData("Connecting....", null)]
    public void Esptool_progress_is_read_from_its_output(string line, int? expected)
    {
        Assert.Equal(expected, TesterService.EsptoolPercent(line));
    }
}
