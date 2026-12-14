using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Services.Tester;

/// <summary>Прошивка тестера, приехавшая вместе с этой сборкой ARDU_OTK.</summary>
/// <param name="Version">Версия прошивки (равна версии выпуска ARDU_OTK).</param>
/// <param name="Path">Файл образа приложения ESP32-S3.</param>
public sealed record BundledTesterFirmware(string Version, string Path);

/// <summary>Итог приёма отметок с тестера.</summary>
/// <param name="Accepted">Принято новых.</param>
/// <param name="Duplicates">Уже были в реестре (подтверждение прошлой выдачи потерялось).</param>
/// <param name="Rejected">Отброшено: подпись не сошлась или запись не от тестера.</param>
public sealed record TesterCollectReport(int Accepted, int Duplicates, int Rejected);

/// <summary>
/// Работа станции с тестером ESP32: настройка, приём отметок, обновление прошивки.
/// </summary>
/// <remarks>
/// Каждое действие открывает порт и закрывает его по завершении: тестер
/// подключают к станции ненадолго, и держать порт открытым значит мешать
/// монитору порта и прошивальщику, если ими пользуются параллельно.
/// </remarks>
public sealed class TesterService
{
    /// <summary>Каталог прошивки тестера внутри установки ARDU_OTK.</summary>
    public const string FirmwareFolder = "Tester";

    public const string FirmwareImage = "esp32-tester.bin";

    public const string FirmwareManifest = "esp32-tester.json";

    private readonly SqliteCalibrationStore _store;

    public TesterService(SqliteCalibrationStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Строка журнала тестера во время любого действия. Приходит из фонового потока.</summary>
    public event EventHandler<string>? LogLine;

    /// <summary>
    /// Прошивка тестера из этой установки; <c>null</c> — сборка без неё (локальная, разработческая).
    /// </summary>
    public static BundledTesterFirmware? FindBundledFirmware(string? baseDirectory = null)
    {
        var folder = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, FirmwareFolder);
        var image = Path.Combine(folder, FirmwareImage);
        var manifest = Path.Combine(folder, FirmwareManifest);
        if (!File.Exists(image) || !File.Exists(manifest))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            var version = doc.RootElement.GetProperty("version").GetString();
            return string.IsNullOrWhiteSpace(version) ? null : new BundledTesterFirmware(version.Trim(), image);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Прошивка тестера отстаёт от прошивки этой установки (или новее её).</summary>
    public static bool NeedsUpdate(TesterInfo info, BundledTesterFirmware? bundled) =>
        bundled is not null && !string.Equals(info.Firmware, bundled.Version, StringComparison.Ordinal);

    /// <summary>Что тестер сообщает о себе.</summary>
    public Task<TesterInfo> InspectAsync(string portName, CancellationToken ct = default) =>
        WithClientAsync(portName, (client, c) => client.HelloAsync(c), ct);

    /// <summary>
    /// Настраивает тестер: время, ключ сети, канал выдачи и эталон.
    /// </summary>
    /// <exception cref="TesterException">Стенд не в сети, протокол не совпал или тестер отказал.</exception>
    public async Task<TesterInfo> ConfigureAsync(
        string portName,
        CalibrationReference reference,
        TesterTransport transport,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(transport);

        var network = await _store.GetNetworkStateAsync(ct).ConfigureAwait(false);
        var key = PrecheckSignature.DeriveKey(network.NetworkCode)
            ?? throw new TesterException(
                "Стенд не подключён к сети ОТК: ключа, которым тестер подписывает отметки, нет.");

        var compact = TesterReference.Build(reference);

        return await WithClientAsync(
            portName,
            async (client, c) =>
            {
                var info = await client.HelloAsync(c).ConfigureAwait(false);
                EnsureProtocol(info);

                progress?.Report("время и ключ сети");
                await client.SyncTimeAsync(c).ConfigureAwait(false);
                await client.SetKeyAsync(key, c).ConfigureAwait(false);
                await client.SetTransportAsync(transport, c).ConfigureAwait(false);

                await client.LoadReferenceAsync(compact, progress, c).ConfigureAwait(false);
                return await client.HelloAsync(c).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Забирает накопленные тестером отметки в реестр. Каждая подтверждается
    /// тестеру только после того, как легла в реестр.
    /// </summary>
    public async Task<TesterCollectReport> CollectAsync(
        string portName,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        var network = await _store.GetNetworkStateAsync(ct).ConfigureAwait(false);
        var key = PrecheckSignature.DeriveKey(network.NetworkCode)
            ?? throw new TesterException("Стенд не подключён к сети ОТК: проверить подпись отметок нечем.");

        return await WithClientAsync(
            portName,
            async (client, c) =>
            {
                EnsureProtocol(await client.HelloAsync(c).ConfigureAwait(false));

                int accepted = 0, duplicates = 0, rejected = 0;
                while (await client.NextAsync(c).ConfigureAwait(false) is { } record)
                {
                    // 🔴 Отметка с чужой подписью не принимается, но из очереди
                    // тестера всё равно уходит: иначе она навсегда перекрыла бы
                    // все следующие. Тестер с ключом другой сети надо настроить заново.
                    if (record.Source != PrecheckSources.Esp32 || !PrecheckSignature.Verify(record, key))
                    {
                        rejected++;
                    }
                    else if ((await _store.AddPrecheckAsync(record, c).ConfigureAwait(false)).Added)
                    {
                        accepted++;
                    }
                    else
                    {
                        duplicates++;
                    }

                    await client.AckAsync(record.Id, c).ConfigureAwait(false);
                    progress?.Report(string.Create(
                        CultureInfo.CurrentCulture,
                        $"отметок принято: {accepted}, отклонено: {rejected}"));
                }

                return new TesterCollectReport(accepted, duplicates, rejected);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Обновляет прошивку тестера образом из этой установки и дожидается его
    /// возвращения с новой версией.
    /// </summary>
    public async Task<TesterInfo> UpdateFirmwareAsync(
        string portName,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        var bundled = FindBundledFirmware()
            ?? throw new TesterException("В этой установке ARDU_OTK нет прошивки тестера.");
        var image = await File.ReadAllBytesAsync(bundled.Path, ct).ConfigureAwait(false);

        await WithClientAsync(
            portName,
            async (client, c) =>
            {
                await client.HelloAsync(c).ConfigureAwait(false);
                await client.UpdateFirmwareAsync(image, progress, c).ConfigureAwait(false);
                return 0;
            },
            ct).ConfigureAwait(false);

        // Тестер перезагружается в новую прошивку: ждём его на том же порту.
        progress?.Report("тестер перезагружается…");
        for (var attempt = 0; ; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            try
            {
                var info = await InspectAsync(portName, ct).ConfigureAwait(false);
                if (!string.Equals(info.Firmware, bundled.Version, StringComparison.Ordinal))
                {
                    throw new TesterException(
                        $"Тестер вернулся с прошивкой {info.Firmware}, ожидалась {bundled.Version}.");
                }

                return info;
            }
            catch (TesterException) when (attempt < 5)
            {
                // Ещё загружается.
            }
        }
    }

    private static void EnsureProtocol(TesterInfo info)
    {
        if (info.Protocol != TesterClient.ProtocolVersion)
        {
            throw new TesterException(string.Create(
                CultureInfo.CurrentCulture,
                $"Тестер говорит на протоколе {info.Protocol}, станция — на {TesterClient.ProtocolVersion}. Обновите прошивку тестера."));
        }
    }

    private async Task<T> WithClientAsync<T>(
        string portName,
        Func<TesterClient, CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        var link = await Task.Run(() => TesterLink.Open(portName), ct).ConfigureAwait(false);
        await using (link.ConfigureAwait(false))
        {
            EventHandler<string> forward = (_, line) => LogLine?.Invoke(this, line);
            link.LogLine += forward;
            try
            {
                return await action(new TesterClient(link), ct).ConfigureAwait(false);
            }
            finally
            {
                link.LogLine -= forward;
            }
        }
    }
}
