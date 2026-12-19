using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Shared.Labels;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.Services.Store;

/// <summary>
/// Печать этикеток станции: портал, где выдаются ЕТ, и принтер этикеток, привязанный к станции по IP.
/// </summary>
/// <param name="PortalToken">Токен сервисного аккаунта станции в портале; на диске — под DPAPI.</param>
public sealed record LabelSettings(
    string PortalUrl,
    string PortalToken,
    string PrinterHost,
    int PrinterPort,
    LabelPrinterProtocol PrinterProtocol)
{
    public static LabelSettings Empty { get; } =
        new(string.Empty, string.Empty, string.Empty, LabelPrinterAddress.DefaultIppPort, LabelPrinterProtocol.Ipp);

    public bool HasPortal => PortalUrl.Length > 0 && PortalToken.Length > 0;

    public bool HasPrinter => PrinterHost.Length > 0;
}

public sealed partial class SqliteCalibrationStore
{
    private const string SettingLabelPrefix = "label.";
    private const string SettingLabelPortalUrl = "label.portalUrl";
    private const string SettingLabelPortalToken = "label.portalToken";
    private const string SettingLabelPrinterHost = "label.printerHost";
    private const string SettingLabelPrinterPort = "label.printerPort";
    private const string SettingLabelPrinterProtocol = "label.printerProtocol";

    // Своя энтропия: токен портала не должен расшифровываться как токен ERP и наоборот.
    private static readonly byte[] LabelTokenEntropy = Encoding.UTF8.GetBytes("ARDU_OTK.label-portal-token/1");

    public async Task<LabelSettings> GetLabelSettingsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var values = await ReadSettingsAsync(connection, null, SettingLabelPrefix, ct).ConfigureAwait(false);
            var protocol = values.TryGetValue(SettingLabelPrinterProtocol, out var p) && p == "raw"
                ? LabelPrinterProtocol.Raw
                : LabelPrinterProtocol.Ipp;
            var port = values.TryGetValue(SettingLabelPrinterPort, out var portText)
                && int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : LabelPrinterAddress.DefaultPort(protocol);
            return new LabelSettings(
                values.TryGetValue(SettingLabelPortalUrl, out var url) ? url : string.Empty,
                values.TryGetValue(SettingLabelPortalToken, out var token) ? UnprotectToken(token, LabelTokenEntropy) : string.Empty,
                values.TryGetValue(SettingLabelPrinterHost, out var host) ? host : string.Empty,
                port,
                protocol);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveLabelSettingsAsync(LabelSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var now = FormatUtc(DateTimeOffset.UtcNow);
                var token = settings.PortalToken.Trim();
                await UpsertSettingAsync(connection, transaction, SettingLabelPortalUrl, settings.PortalUrl.Trim(), now, ct).ConfigureAwait(false);
                await UpsertSettingAsync(connection, transaction, SettingLabelPortalToken,
                    token.Length == 0 ? null : ProtectToken(token, LabelTokenEntropy), now, ct).ConfigureAwait(false);
                await UpsertSettingAsync(connection, transaction, SettingLabelPrinterHost, settings.PrinterHost.Trim(), now, ct).ConfigureAwait(false);
                await UpsertSettingAsync(connection, transaction, SettingLabelPrinterPort,
                    settings.PrinterPort.ToString(CultureInfo.InvariantCulture), now, ct).ConfigureAwait(false);
                await UpsertSettingAsync(connection, transaction, SettingLabelPrinterProtocol,
                    settings.PrinterProtocol == LabelPrinterProtocol.Raw ? "raw" : "ipp", now, ct).ConfigureAwait(false);
                await CommitAsync(transaction, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
