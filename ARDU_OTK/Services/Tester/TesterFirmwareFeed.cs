using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace ARDU_OTK.Services.Tester;

/// <summary>
/// Отдельные выпуски прошивки тестера на GitHub (теги <c>tester-v*</c>):
/// поиск, загрузка, проверка подписи и выбор лучшей прошивки для тестеров.
/// </summary>
/// <remarks>
/// <para>
/// Прошивка вшита и в выпуск приложения, но тот выходит после полной сборки.
/// Отдельный выпуск — только прошивка: исправление в ней доходит до тестеров
/// без пересборки и переустановки ARDU_OTK.
/// </para>
/// <para>
/// 🔴 Прошивка из сети ставится только с верной подписью описания
/// (<c>esp32-tester.json.sig</c>, ECDSA P-256 / SHA-256) и совпавшими SHA-256
/// всех файлов. Закрытый ключ — только в секрете репозитория
/// (<c>TESTER_FW_SIGNING_KEY</c>), открытый — <see cref="PublicKey"/>. Без этого
/// любой, кто подменит ответ в сети, залил бы свою прошивку во все тестеры.
/// Проверка повторяется при каждом чтении с диска, не только при загрузке.
/// </para>
/// </remarks>
public static class TesterFirmwareFeed
{
    /// <summary>Открытый ключ подписи выпусков прошивки, SubjectPublicKeyInfo в base64.</summary>
    public const string PublicKey =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEil7HhkAOrNIqmhj9nm7/9aVTgEk358Ouk6P1fVy2ihN2sjxZ4v4BpTXBYdtR2mX0Z5M21pJp51d0VuapBkPIPA==";

    public const string SignatureFile = TesterService.FirmwareManifest + ".sig";

    /// <summary>Префикс тегов отдельных выпусков прошивки.</summary>
    public const string TagPrefix = "tester-v";

    /// <summary>Каталог скачанных прошивок внутри каталога данных станции.</summary>
    public const string DownloadsFolder = "TesterFirmware";

    private const string ReleasesApi = "https://api.github.com/repos/RomanBRempel/ARDU_OTK/releases?per_page=30";

    private const long MaxFileBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Лучшая прошивка для тестеров: самая новая из вшитой в установку и
    /// проверенных скачанных. <c>null</c> — нет ни той, ни другой.
    /// </summary>
    /// <param name="dataRoot">Каталог данных станции; <c>null</c> — только вшитая.</param>
    public static BundledTesterFirmware? FindBest(string? dataRoot, string? installDirectory = null)
    {
        var bundled = TesterService.FindBundledFirmware(installDirectory);
        var downloaded = dataRoot is null ? null : FindDownloaded(Path.Combine(dataRoot, DownloadsFolder), bundled?.Esptool);
        if (downloaded is null)
        {
            return bundled;
        }

        return bundled is null || Compare(downloaded.Version, bundled.Version) > 0 ? downloaded : bundled;
    }

    /// <summary>Самая новая проверенная прошивка среди скачанных.</summary>
    /// <param name="esptool">esptool.exe из установки: в отдельный выпуск он не входит.</param>
    public static BundledTesterFirmware? FindDownloaded(string root, string? esptool, string publicKey = PublicKey)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        BundledTesterFirmware? best = null;
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            var firmware = LoadVerified(folder, esptool, publicKey);
            if (firmware is not null && (best is null || Compare(firmware.Version, best.Version) > 0))
            {
                best = firmware;
            }
        }

        return best;
    }

    /// <summary>
    /// Прошивка из каталога выпуска, если подпись описания верна, протокол
    /// понятен станции и хеши всех файлов совпали; иначе <c>null</c>.
    /// </summary>
    public static BundledTesterFirmware? LoadVerified(string folder, string? esptool, string publicKey = PublicKey)
    {
        try
        {
            var manifestPath = Path.Combine(folder, TesterService.FirmwareManifest);
            var signaturePath = Path.Combine(folder, SignatureFile);
            if (!File.Exists(manifestPath) || !File.Exists(signaturePath))
            {
                return null;
            }

            var manifestBytes = File.ReadAllBytes(manifestPath);
            if (!VerifySignature(manifestBytes, File.ReadAllBytes(signaturePath), publicKey))
            {
                return null;
            }

            var manifest = ParseManifest(manifestBytes);
            if (manifest is null || manifest.Protocol != TesterClient.ProtocolVersion)
            {
                return null;
            }

            var flash = new List<(uint, string)>();
            string? image = null;
            foreach (var (offset, name) in manifest.Flash)
            {
                var file = Path.Combine(folder, name);
                if (!File.Exists(file) || !HashMatches(File.ReadAllBytes(file), manifest.Sha256[name]))
                {
                    return null;
                }

                flash.Add((offset, file));
                if (string.Equals(name, TesterService.FirmwareImage, StringComparison.OrdinalIgnoreCase))
                {
                    image = file;
                }
            }

            return image is null ? null : new BundledTesterFirmware(manifest.Version, image, flash, esptool, FromRelease: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Ищет на GitHub отдельный выпуск прошивки новее <paramref name="current"/>
    /// и скачивает его в <paramref name="root"/>. Возвращает версию скачанной
    /// прошивки; <c>null</c> — новее нет.
    /// </summary>
    /// <exception cref="TesterException">Выпуск найден, но не прошёл проверку.</exception>
    public static async Task<string?> DownloadNewerAsync(
        HttpClient http,
        string root,
        string? current,
        CancellationToken ct = default)
    {
        using var listing = JsonDocument.Parse(await http.GetStringAsync(ReleasesApi, ct).ConfigureAwait(false));

        // Самый новый выпуск прошивки новее текущей; черновики не в счёт.
        (string Version, JsonElement Assets)? newest = null;
        foreach (var release in listing.RootElement.EnumerateArray())
        {
            var tag = release.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            if (tag is null || !tag.StartsWith(TagPrefix, StringComparison.Ordinal)
                || (release.TryGetProperty("draft", out var draft) && draft.GetBoolean()))
            {
                continue;
            }

            var version = tag[TagPrefix.Length..];
            if (!Version.TryParse(version, out _)
                || (current is not null && Compare(version, current) <= 0)
                || (newest is not null && Compare(version, newest.Value.Version) <= 0))
            {
                continue;
            }

            newest = (version, release.GetProperty("assets").Clone());
        }

        if (newest is null)
        {
            return null;
        }

        var (newVersion, assets) = newest.Value;
        var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            var url = asset.GetProperty("browser_download_url").GetString();
            if (name is not null && url is not null)
            {
                urls[name] = url;
            }
        }

        var target = Path.Combine(root, newVersion);
        var staging = Path.Combine(root, ".download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var manifestBytes = await DownloadAsync(http, urls, TesterService.FirmwareManifest, ct).ConfigureAwait(false);
            var signature = await DownloadAsync(http, urls, SignatureFile, ct).ConfigureAwait(false);
            if (!VerifySignature(manifestBytes, signature, PublicKey))
            {
                throw new TesterException($"Выпуск прошивки {newVersion}: подпись не сошлась, прошивка отброшена.");
            }

            var manifest = ParseManifest(manifestBytes)
                ?? throw new TesterException($"Выпуск прошивки {newVersion}: описание не читается.");
            if (!string.Equals(manifest.Version, newVersion, StringComparison.Ordinal))
            {
                throw new TesterException($"Выпуск прошивки {newVersion}: описание говорит о версии {manifest.Version}.");
            }

            if (manifest.Protocol != TesterClient.ProtocolVersion)
            {
                throw new TesterException(string.Create(
                    CultureInfo.CurrentCulture,
                    $"Прошивка {newVersion} говорит на протоколе {manifest.Protocol}, станция — на {TesterClient.ProtocolVersion}. Обновите ARDU_OTK."));
            }

            await File.WriteAllBytesAsync(Path.Combine(staging, TesterService.FirmwareManifest), manifestBytes, ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(staging, SignatureFile), signature, ct).ConfigureAwait(false);
            foreach (var name in manifest.Sha256.Keys)
            {
                var bytes = await DownloadAsync(http, urls, name, ct).ConfigureAwait(false);
                if (!HashMatches(bytes, manifest.Sha256[name]))
                {
                    throw new TesterException($"Выпуск прошивки {newVersion}: файл {name} не совпал с описанием.");
                }

                await File.WriteAllBytesAsync(Path.Combine(staging, name), bytes, ct).ConfigureAwait(false);
            }

            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.Move(staging, target);
            return newVersion;
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    /// <summary>Подпись описания: ECDSA P-256 / SHA-256, DER (так подписывает openssl).</summary>
    public static bool VerifySignature(byte[] data, byte[] signature, string publicKey)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    /// <summary>Сравнение версий вида 1.2.3; нечитаемая версия — младше любой.</summary>
    public static int Compare(string a, string b)
    {
        var okA = Version.TryParse(a, out var va);
        var okB = Version.TryParse(b, out var vb);
        return (okA, okB) switch
        {
            (true, true) => va!.CompareTo(vb),
            (true, false) => 1,
            (false, true) => -1,
            _ => 0,
        };
    }

    private static async Task<byte[]> DownloadAsync(HttpClient http, Dictionary<string, string> urls, string name, CancellationToken ct)
    {
        if (!urls.TryGetValue(name, out var url))
        {
            throw new TesterException($"В выпуске прошивки нет файла {name}.");
        }

        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxFileBytes)
        {
            throw new TesterException($"Файл {name} в выпуске прошивки слишком велик.");
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return bytes.Length > MaxFileBytes ? throw new TesterException($"Файл {name} в выпуске прошивки слишком велик.") : bytes;
    }

    private static bool HashMatches(byte[] bytes, string expectedHex) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(expectedHex));

    private sealed record Manifest(
        string Version,
        int Protocol,
        IReadOnlyList<(uint Offset, string Name)> Flash,
        IReadOnlyDictionary<string, string> Sha256);

    private static Manifest? ParseManifest(byte[] bytes)
    {
        try
        {
            return ParseManifestCore(bytes);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static Manifest? ParseManifestCore(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var version = root.GetProperty("version").GetString();
        if (string.IsNullOrWhiteSpace(version) || !Version.TryParse(version, out _))
        {
            return null;
        }

        var sha = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in root.GetProperty("sha256").EnumerateObject())
        {
            sha[entry.Name] = entry.Value.GetString() ?? string.Empty;
        }

        var flash = new List<(uint, string)>();
        foreach (var part in root.GetProperty("flash").EnumerateObject())
        {
            var name = Path.GetFileName(part.Value.GetString() ?? string.Empty);
            if (!part.Name.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                || !uint.TryParse(part.Name.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var offset)
                || name.Length == 0 || !sha.ContainsKey(name))
            {
                // Каждый файл образа обязан иметь хеш в подписанном описании.
                return null;
            }

            flash.Add((offset, name));
        }

        return flash.Count == 0 ? null : new Manifest(version.Trim(), root.GetProperty("protocol").GetInt32(), flash, sha);
    }
}
