using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Services.Tester;

/// <summary>Эталон, загруженный в тестер.</summary>
public sealed record TesterReferenceInfo(string Id, string Hash, string Name, string Firmware, int Params, int Rules);

/// <summary>Что тестер сообщил о себе.</summary>
public sealed record TesterInfo(
    int Protocol,
    string Chip,
    string Mac,
    string Firmware,
    bool KeySet,
    string Transport,
    int Queue,
    TesterReferenceInfo? Reference,
    string Ssid = "",
    string Name = "",
    TesterCheck? Check = null,
    string MasterId = "",
    string MasterName = "",
    TesterServiceList? Service = null)
{
    /// <summary>Как тестер показывать: имя, а без него — MAC.</summary>
    public string DisplayName => Name.Length > 0 ? Name : Mac;
}

/// <summary>
/// Список сервисных бортов на тестере: отпечаток (<see cref="ServiceBoardRecord.ListHash"/>)
/// и число UID. <c>null</c> в <see cref="TesterInfo.Service"/> — прошивка без сервисной проверки.
/// </summary>
public sealed record TesterServiceList(string Hash, int Count);

/// <summary>Канал, которым тестер отдаёт отметки.</summary>
public sealed record TesterTransport(string Mode, string Ssid, string Password)
{
    public static TesterTransport Usb { get; } = new("usb", string.Empty, string.Empty);

    public static TesterTransport Wifi(string ssid, string password) => new("wifi", ssid, password);
}

/// <summary>Команды протокола тестера поверх кабеля или сети.</summary>
public sealed class TesterClient
{
    /// <summary>Версия протокола, которую понимает станция.</summary>
    public const int ProtocolVersion = 2;

    private const int ItemsPerFrame = 32;

    /// <summary>Байт прошивки в одном кадре: base64 от 768 байт — 1024 знака.</summary>
    private const int FirmwareChunk = 768;

    private readonly ITesterChannel _link;

    public TesterClient(ITesterChannel link) => _link = link ?? throw new ArgumentNullException(nameof(link));

    public async Task<TesterInfo> HelloAsync(CancellationToken ct = default, int attempts = 3)
    {
        var r = await _link.RequestAsync(new JsonObject { ["cmd"] = "hello" }, attempts: attempts, ct: ct).ConfigureAwait(false);

        TesterReferenceInfo? reference = r["reference"] is JsonObject o
            ? new TesterReferenceInfo(
                Str(o, "id"), Str(o, "hash"), Str(o, "name"), Str(o, "firmware"),
                o["params"]?.GetValue<int>() ?? 0, o["rules"]?.GetValue<int>() ?? 0)
            : null;

        return new TesterInfo(
            r["proto"]?.GetValue<int>() ?? 0,
            Str(r, "chip"),
            Str(r, "mac"),
            Str(r, "fw"),
            r["keySet"]?.GetValue<bool>() ?? false,
            Str(r, "transport"),
            r["queue"]?.GetValue<int>() ?? 0,
            reference,
            Str(r, "ssid"),
            Str(r, "name"),
            TesterCheck.Parse(r["check"]),
            r["master"] is JsonObject m ? Str(m, "id") : string.Empty,
            r["master"] is JsonObject n ? Str(n, "name") : string.Empty,
            r["service"] is JsonObject svc
                ? new TesterServiceList(Str(svc, "hash"), svc["count"] is JsonValue c && c.TryGetValue<int>(out var count) ? count : 0)
                : null);
    }

    /// <summary>
    /// Загружает список сервисных бортов: тестер, прочитав UID из списка,
    /// проверяет GPS и компас вместо сверки параметров. Действующим список
    /// становится только целиком, как эталон.
    /// </summary>
    /// <param name="sortedUids">Включённые UID по возрастанию (<see cref="ServiceBoardRecord.ActiveUids"/>).</param>
    public async Task LoadServiceListAsync(IReadOnlyList<string> sortedUids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sortedUids);
        await _link.RequestAsync(
            new JsonObject
            {
                ["cmd"] = "svc_begin",
                ["hash"] = ServiceBoardRecord.ListHash(sortedUids),
                ["count"] = sortedUids.Count,
            },
            ct: ct).ConfigureAwait(false);

        foreach (var chunk in sortedUids.Chunk(ItemsPerFrame))
        {
            var items = new JsonArray();
            foreach (var uid in chunk)
            {
                items.Add(uid);
            }

            await _link.RequestAsync(new JsonObject { ["cmd"] = "svc_items", ["items"] = items }, ct: ct).ConfigureAwait(false);
        }

        var end = await _link.RequestAsync(new JsonObject { ["cmd"] = "svc_end" }, ct: ct).ConfigureAwait(false);
        var stored = end["count"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : -1;
        if (stored != sortedUids.Count)
        {
            throw new TesterException($"Тестер принял {stored} сервисных UID из {sortedUids.Count}.");
        }
    }

    /// <summary>
    /// Закрепляет тестер за мастером: тот впишется в каждую следующую отметку.
    /// <c>null</c> — открепить.
    /// </summary>
    public Task SetMasterAsync(MasterRecord? master, CancellationToken ct = default) =>
        _link.RequestAsync(
            new JsonObject
            {
                ["cmd"] = "master",
                ["id"] = master?.Id.ToString("D", CultureInfo.InvariantCulture) ?? string.Empty,
                ["name"] = master?.Name ?? string.Empty,
            },
            ct: ct);

    /// <summary>Имя тестера; пустое — показывать MAC.</summary>
    public Task SetNameAsync(string name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _link.RequestAsync(new JsonObject { ["cmd"] = "name", ["name"] = name.Trim() }, ct: ct);
    }

    public Task SyncTimeAsync(CancellationToken ct = default) =>
        _link.RequestAsync(new JsonObject { ["cmd"] = "time", ["unixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, ct: ct);

    public Task SetKeyAsync(byte[] key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _link.RequestAsync(new JsonObject { ["cmd"] = "key", ["hex"] = Convert.ToHexString(key) }, ct: ct);
    }

    public Task SetTransportAsync(TesterTransport transport, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        var request = new JsonObject { ["cmd"] = "transport", ["mode"] = transport.Mode };
        if (transport.Mode == "wifi")
        {
            request["ssid"] = transport.Ssid;
            request["password"] = transport.Password;
        }

        return _link.RequestAsync(request, ct: ct);
    }

    /// <summary>Загружает компактный эталон. Действующим он становится только целиком.</summary>
    public async Task LoadReferenceAsync(TesterReference reference, IProgress<string>? progress, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reference);

        await _link.RequestAsync(
            new JsonObject
            {
                ["cmd"] = "ref_begin",
                ["id"] = reference.Id,
                ["hash"] = reference.Hash,
                ["name"] = reference.Name,
                ["firmware"] = reference.Firmware,
                ["params"] = reference.Params.Count,
                ["rules"] = reference.Rules.Count,
            },
            ct: ct).ConfigureAwait(false);

        for (var i = 0; i < reference.Params.Count; i += ItemsPerFrame)
        {
            var items = new JsonArray();
            foreach (var p in reference.Params.Skip(i).Take(ItemsPerFrame))
            {
                items.Add(new JsonArray(p.Name, p.BitsHex));
            }

            await _link.RequestAsync(new JsonObject { ["cmd"] = "ref_params", ["items"] = items }, ct: ct).ConfigureAwait(false);
            progress?.Report(string.Create(
                CultureInfo.CurrentCulture,
                $"эталон: {Math.Min(i + ItemsPerFrame, reference.Params.Count)} из {reference.Params.Count} параметров"));
        }

        for (var i = 0; i < reference.Rules.Count; i += ItemsPerFrame)
        {
            var items = new JsonArray();
            foreach (var rule in reference.Rules.Skip(i).Take(ItemsPerFrame))
            {
                items.Add(new JsonArray(rule.Pattern, rule.Controlled ? 1 : 0));
            }

            await _link.RequestAsync(new JsonObject { ["cmd"] = "ref_rules", ["items"] = items }, ct: ct).ConfigureAwait(false);
        }

        await _link.RequestAsync(new JsonObject { ["cmd"] = "ref_end" }, TimeSpan.FromSeconds(10), ct: ct).ConfigureAwait(false);
    }

    /// <summary>Самая старая неподтверждённая отметка; <c>null</c> — очередь пуста.</summary>
    public async Task<PrecheckRecord?> NextAsync(CancellationToken ct = default)
    {
        var r = await _link.RequestAsync(
            new JsonObject { ["cmd"] = "next", ["unixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
            ct: ct).ConfigureAwait(false);

        return r["record"] is JsonObject o ? ParseRecord(o) : null;
    }

    public Task AckAsync(Guid id, CancellationToken ct = default) =>
        _link.RequestAsync(new JsonObject { ["cmd"] = "ack", ["id"] = id.ToString("D", CultureInfo.InvariantCulture) }, ct: ct);

    /// <summary>
    /// Пишет новую прошивку в свободный раздел тестера. Тестер проверяет MD5 и
    /// перезагружается в неё сам; прежняя остаётся загрузочной при любом сбое.
    /// </summary>
    public async Task UpdateFirmwareAsync(byte[] image, IProgress<string>? progress, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        var md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(image)).ToLowerInvariant();
        await _link.RequestAsync(
            new JsonObject { ["cmd"] = "fw_begin", ["size"] = image.Length, ["md5"] = md5 },
            TimeSpan.FromSeconds(15),
            ct: ct).ConfigureAwait(false);

        try
        {
            for (var offset = 0; offset < image.Length; offset += FirmwareChunk)
            {
                var length = Math.Min(FirmwareChunk, image.Length - offset);
                await _link.RequestAsync(
                    new JsonObject
                    {
                        ["cmd"] = "fw_data",
                        ["offset"] = offset,
                        ["data"] = Convert.ToBase64String(image, offset, length),
                    },
                    TimeSpan.FromSeconds(5),
                    attempts: 4,
                    ct).ConfigureAwait(false);

                if (offset % (FirmwareChunk * 32) == 0)
                {
                    progress?.Report(string.Create(
                        CultureInfo.CurrentCulture,
                        $"прошивка: {offset * 100L / image.Length}%"));
                }
            }

            progress?.Report("прошивка: проверка образа…");
            await _link.RequestAsync(new JsonObject { ["cmd"] = "fw_end" }, TimeSpan.FromSeconds(30), attempts: 1, ct).ConfigureAwait(false);
        }
        catch
        {
            // Брошенная запись в свободный раздел безвредна, но тестеру стоит
            // знать, что её не продолжат. Ответ здесь не важен.
            try
            {
                await _link.RequestAsync(new JsonObject { ["cmd"] = "fw_abort" }, attempts: 1, ct: CancellationToken.None).ConfigureAwait(false);
            }
            catch (TesterException)
            {
            }

            throw;
        }
    }

    /// <summary>Отметка из ответа <c>next</c>.</summary>
    /// <exception cref="TesterException">Поля не разбираются.</exception>
    public static PrecheckRecord ParseRecord(JsonObject o)
    {
        ArgumentNullException.ThrowIfNull(o);
        try
        {
            return new PrecheckRecord(
                Guid.Parse(Str(o, "id")),
                Str(o, "boardUid").Trim().ToUpperInvariant(),
                Str(o, "source"),
                Str(o, "deviceId"),
                Str(o, "referenceId"),
                Str(o, "referenceHash"),
                Str(o, "firmware"),
                Str(o, "boardType"),
                Str(o, "verdict"),
                Str(o, "detail"),
                DateTimeOffset.ParseExact(
                    Str(o, "checkedUtc"),
                    PrecheckSignature.TimestampFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                Str(o, "signature"))
            {
                MasterId = Str(o, "masterId"),
                MasterName = Str(o, "masterName"),
                Mode = Str(o, "mode") is { Length: > 0 } mode ? mode : PrecheckModes.Params,
                Gps = PrecheckSync.Flag(o, "gps"),
                Compass = PrecheckSync.Flag(o, "compass"),
            };
        }
        catch (FormatException ex)
        {
            throw new TesterException("Тестер прислал отметку, которую не удалось разобрать: " + ex.Message, ex);
        }
    }

    private static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
}
