using System.Security.Cryptography;
using System.Text;
using ARDU_OTK.Services.Tester;

namespace ARDU_OTK.App.Tests;

/// <summary>Выпуск прошивки тестера: подпись, хеши, протокол, выбор новейшей.</summary>
public sealed class TesterFirmwareFeedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-feed-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _publicKey;

    public TesterFirmwareFeedTests()
    {
        Directory.CreateDirectory(_root);
        _publicKey = Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());
    }

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static readonly string[] Files = [TesterService.FirmwareImage, "bootloader.bin", "partitions.bin", "boot_app0.bin"];

    /// <summary>Каталог выпуска так, как его собирает tester-firmware.yml.</summary>
    private string Release(string version, int protocol = TesterClient.ProtocolVersion, Action<string>? tamper = null)
    {
        var folder = Path.Combine(_root, version);
        Directory.CreateDirectory(folder);
        var sha = new StringBuilder();
        foreach (var name in Files)
        {
            var bytes = Encoding.UTF8.GetBytes(name + version);
            File.WriteAllBytes(Path.Combine(folder, name), bytes);
            sha.Append(sha.Length == 0 ? string.Empty : ",").Append($"\"{name}\":\"{Convert.ToHexStringLower(SHA256.HashData(bytes))}\"");
        }

        var manifest = Encoding.UTF8.GetBytes(
            "{\"version\":\"" + version + "\",\"protocol\":" + protocol
            + ",\"chip\":\"ESP32-S3\",\"flash\":{\"0x0\":\"bootloader.bin\",\"0x8000\":\"partitions.bin\",\"0xe000\":\"boot_app0.bin\",\"0x10000\":\"esp32-tester.bin\"},\"sha256\":{"
            + sha + "}}");
        File.WriteAllBytes(Path.Combine(folder, TesterService.FirmwareManifest), manifest);
        File.WriteAllBytes(
            Path.Combine(folder, TesterFirmwareFeed.SignatureFile),
            _key.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        tamper?.Invoke(folder);
        return folder;
    }

    [Fact]
    public void Signed_release_loads_with_full_flash_map()
    {
        var firmware = TesterFirmwareFeed.LoadVerified(Release("0.20.1"), "esptool.exe", _publicKey);

        Assert.NotNull(firmware);
        Assert.Equal("0.20.1", firmware.Version);
        Assert.Equal(4, firmware.Flash.Count);
        Assert.True(firmware.CanFlashFromScratch);
        Assert.Contains(firmware.Flash, f => f.Offset == 0x10000 && f.Path == firmware.Path);

        var args = TesterService.EsptoolArguments(firmware, "COM17", 460800);
        Assert.Equal(["--chip", "esp32s3", "--port", "COM17", "--baud", "460800"], args.Take(6));
        Assert.Contains("write-flash", args);
        var offsets = args.Where(a => a.StartsWith("0x", StringComparison.Ordinal)).ToList();
        Assert.Equal(["0x0", "0x8000", "0xe000", "0x10000"], offsets);
        Assert.EndsWith("esp32-tester.bin", args[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Without_esptool_release_cannot_flash_from_scratch() =>
        Assert.False(TesterFirmwareFeed.LoadVerified(Release("0.20.2"), null, _publicKey)!.CanFlashFromScratch);

    [Fact]
    public void Release_is_refused_when_anything_does_not_match()
    {
        // Чужой ключ.
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Null(TesterFirmwareFeed.LoadVerified(Release("1.0.0"), null, Convert.ToBase64String(other.ExportSubjectPublicKeyInfo())));

        // Подменён образ после подписи.
        Assert.Null(TesterFirmwareFeed.LoadVerified(
            Release("1.0.1", tamper: f => File.WriteAllBytes(Path.Combine(f, TesterService.FirmwareImage), [0xEE])), null, _publicKey));

        // Подменено описание после подписи.
        Assert.Null(TesterFirmwareFeed.LoadVerified(
            Release("1.0.2", tamper: f => File.AppendAllText(Path.Combine(f, TesterService.FirmwareManifest), " ")), null, _publicKey));

        // Нет подписи.
        Assert.Null(TesterFirmwareFeed.LoadVerified(
            Release("1.0.3", tamper: f => File.Delete(Path.Combine(f, TesterFirmwareFeed.SignatureFile))), null, _publicKey));

        // Протокол, которого станция не понимает.
        Assert.Null(TesterFirmwareFeed.LoadVerified(Release("1.0.4", protocol: TesterClient.ProtocolVersion + 1), null, _publicKey));
    }

    [Fact]
    public void Newest_valid_download_wins()
    {
        Release("0.20.1");
        Release("0.20.3");
        Release("0.20.9", tamper: f => File.WriteAllBytes(Path.Combine(f, "bootloader.bin"), [1]));

        Assert.Equal("0.20.3", TesterFirmwareFeed.FindDownloaded(_root, null, _publicKey)!.Version);
    }

    [Fact]
    public void Production_key_reads()
    {
        // Открытый ключ в коде должен импортироваться: опечатка в нём молча
        // отключила бы все отдельные выпуски.
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(TesterFirmwareFeed.PublicKey), out _);
        Assert.Equal(256, ecdsa.KeySize);
    }

    [Theory]
    [InlineData("<html>502 Bad Gateway</html>")]
    [InlineData("{\"message\":\"API rate limit exceeded\"}")]
    [InlineData("[{\"tag_name\":\"tester-v9.0.0\"}]")]
    [InlineData("[{\"tag_name\":\"tester-v9.0.0\",\"draft\":\"no\",\"assets\":[]}]")]
    [InlineData("[{\"tag_name\":42,\"assets\":[]}]")]
    [InlineData("[{\"tag_name\":\"tester-v9.0.0\",\"assets\":{}}]")]
    [InlineData("[1, \"x\", null]")]
    public void Malformed_listing_means_no_release(string listing) =>
        Assert.Null(TesterFirmwareFeed.SelectNewest(listing, "0.20.0"));

    [Fact]
    public void Newest_release_is_selected_and_broken_entries_skipped()
    {
        const string listing = """
            [
              {"tag_name":"tester-v0.21.0","draft":false,"assets":[
                {"name":"esp32-tester.json","browser_download_url":"https://x/a"},
                {"name":42},
                "junk"]},
              {"tag_name":"tester-v0.22.0","draft":true,"assets":[]},
              {"tag_name":"tester-v0.23.0"},
              {"tag_name":"v1.0.0","draft":false,"assets":[]},
              {"tag_name":"tester-v0.19.0","draft":false,"assets":[]}
            ]
            """;

        var newest = TesterFirmwareFeed.SelectNewest(listing, "0.20.0");

        Assert.NotNull(newest);
        Assert.Equal("0.21.0", newest.Value.Version);
        Assert.Equal("https://x/a", Assert.Single(newest.Value.Urls).Value);
    }

    [Fact]
    public async Task Download_with_malformed_listing_returns_null()
    {
        using var http = new HttpClient(new StubHandler("[{\"tag_name\":\"tester-v9.0.0\"}]"));
        Assert.Null(await TesterFirmwareFeed.DownloadNewerAsync(http, Path.Combine(_root, "dl"), "0.20.0"));
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    [Theory]
    [InlineData("0.20.1", "0.19.9", 1)]
    [InlineData("0.20.10", "0.20.9", 1)]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("0.0.0-dev", "0.1.0", -1)]
    public void Versions_compare_numerically(string a, string b, int sign) =>
        Assert.Equal(sign, Math.Sign(TesterFirmwareFeed.Compare(a, b)));
}
