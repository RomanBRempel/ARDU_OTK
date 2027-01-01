using System;
using System.ComponentModel;
using System.Globalization;
using ARDU_OTK.Services.Sync;
using ARDU_OTK.Services.Tester;
using ARDU_OTK.Shared.Precheck;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace ARDU_OTK;

/// <summary>
/// Тестер в списке экрана «Тестеры»: подключённый кабелем, слышимый в Wi‑Fi
/// или и то и другое. Один тестер — одна строка, ключ — MAC.
/// </summary>
public sealed class TesterRow : INotifyPropertyChanged
{
    private TesterInfo? _info;
    private NetworkTester? _network;
    private string? _port;
    private string _status = string.Empty;
    private bool _failed;

    /// <summary>Ключ строки для платы, которая не ответила как тестер: MAC станция ещё не знает.</summary>
    public const string UnknownPrefix = "port:";

    public TesterRow(string mac) => Mac = mac;

    /// <summary>
    /// Плата на кабеле, которая не ответила как тестер ARDU_OTK: новая ESP32 или
    /// чужая прошивка. Строка нужна, чтобы её можно было выбрать и прошить.
    /// </summary>
    public bool IsUnknown => Mac.StartsWith(UnknownPrefix, StringComparison.Ordinal);

    public static string UnknownKey(string port) => UnknownPrefix + port;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Mac { get; }

    /// <summary>Подключён кабелем к этому порту.</summary>
    public string? Port => _port;

    /// <summary>Тестер в сети, как он описал себя в последнем сигнале.</summary>
    public NetworkTester? Network => _network;

    /// <summary>Последний ответ на опрос — полнее сигнала из сети.</summary>
    public TesterInfo? Info => _info;

    public bool Online => _port is not null || _network?.Online == true;

    /// <summary>
    /// Куда слать команды. Кабель надёжнее и умеет прошивку с нуля, поэтому
    /// тестер на кабеле настраивается по кабелю, даже если он виден и в сети.
    /// </summary>
    public TesterTarget? Target =>
        _port is not null ? TesterTarget.Usb(_port)
        : _network is { Online: true } n ? TesterTarget.Network(n.Control, Mac)
        : null;

    public string Title
    {
        get
        {
            if (IsUnknown)
            {
                return "Плата без прошивки тестера на " + (_port ?? Mac[UnknownPrefix.Length..]);
            }

            var name = _info?.Name is { Length: > 0 } n ? n : _network?.Name ?? string.Empty;
            return name.Length > 0 ? name : Mac;
        }
    }

    public string Name => _info?.Name ?? _network?.Name ?? string.Empty;

    public string Firmware => _info?.Firmware ?? _network?.Firmware ?? string.Empty;

    /// <summary>Ключ эталона на тестере (как <c>StationPrecheck.ReferenceKey</c>); пусто — не загружен.</summary>
    public string ReferenceId => _info?.Reference?.Id ?? _network?.ReferenceId ?? string.Empty;

    public string ReferenceName => _info?.Reference?.Name ?? _network?.ReferenceName ?? string.Empty;

    /// <summary>Хеш эталона на тестере; <c>null</c> — неизвестен (тестер слышен только в сети).</summary>
    public string? ReferenceHash => _info?.Reference?.Hash;

    /// <summary>Канал отметок: <c>usb</c> или <c>wifi</c>; тестер, слышимый в сети, — точно Wi‑Fi.</summary>
    public string Transport => _info?.Transport is { Length: > 0 } t ? t : _network is not null ? "wifi" : string.Empty;

    public string Ssid => _info?.Ssid ?? string.Empty;

    /// <summary>Мастер, за которым закреплён тестер; пусто — не закреплён.</summary>
    public string MasterId => _info?.MasterId ?? _network?.MasterId ?? string.Empty;

    public string MasterName => _info?.MasterName ?? _network?.MasterName ?? string.Empty;

    // Свежее из двух, как CurrentCheck: режим могли сменить по сети после опроса по кабелю.
    private bool NetworkFresher => _network is { Online: true } || _info is null;

    /// <summary>Режим, который тестер сам сообщил (<see cref="TesterModes"/>); <c>null</c> — прошивка без режимов.</summary>
    public string? Mode => NetworkFresher ? _network?.Mode ?? _info?.Mode : _info?.Mode ?? _network?.Mode;

    public string Where
    {
        get
        {
            var parts = new System.Collections.Generic.List<string>();
            if (_port is not null)
            {
                parts.Add("USB " + _port);
            }

            if (_network is { } n)
            {
                parts.Add(n.Online
                    ? "Wi‑Fi " + n.Control.Address
                    : string.Create(CultureInfo.CurrentCulture, $"Wi‑Fi — не в сети с {n.LastSeenUtc.ToLocalTime():HH:mm}"));
            }

            return parts.Count == 0 ? "не на связи" : string.Join(" · ", parts);
        }
    }

    public string Details
    {
        get
        {
            var reference = _info?.Reference?.Name ?? _network?.ReferenceName;
            var queue = _info?.Queue ?? _network?.Queue ?? 0;
            var service = _info?.Service?.Count ?? _network?.ServiceCount;
            return string.Create(
                CultureInfo.CurrentCulture,
                $"режим {(Mode is { } mode ? TesterModes.Caption(mode) : "— обновите прошивку тестера")} · мастер {(MasterName.Length > 0 ? MasterName : "не закреплён")} · прошивка {(Firmware.Length == 0 ? "?" : Firmware)} · эталон {(reference is { Length: > 0 } ? reference : "не загружен")}{(service is { } n ? $" · сервисных бортов {n}" : string.Empty)} · не отдано {queue}");
        }
    }

    // Свежее из двух: сигнал из сети приходит раз в 10 с, опрос — по кнопке.
    private TesterCheck? CurrentCheck =>
        _network is { Online: true } n && n.Check is not null ? n.Check : _info?.Check ?? _network?.Check;

    /// <summary>Что тестер видит сейчас — причина цвета его индикатора.</summary>
    public string Check
    {
        get
        {
            var check = CurrentCheck;
            return check is null ? string.Empty
                : check.Led.Length > 0 ? check.Led + ": " + check.Text
                : "сейчас: " + check.Text;
        }
    }

    /// <summary>Сигнал индикатора тестера; <c>null</c> — тестер не на связи или прошивка цвет не сообщает.</summary>
    public LedLook? Led => Online && CurrentCheck is { LedCode.Length: > 0 } c ? TesterCheck.Look(c.LedCode) : null;

    /// <summary>Индикатор на экране: тот же цвет, что у светодиода тестера.</summary>
    public Brush LedBrush
    {
        get
        {
            var look = Led;
            if (look is null)
            {
                return new SolidColorBrush(Colors.Transparent);
            }

            // Доли 0..4, как в прошивке; погашенный канал чуть подсвечен, чтобы белый на светлой теме был виден.
            static byte Channel(byte share) => (byte)(share * 255 / 4);
            return new SolidColorBrush(Windows.UI.Color.FromArgb(255, Channel(look.R), Channel(look.G), Channel(look.B)));
        }
    }

    public Visibility LedVisibility => Led is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Мигание — по часам станции той же формулой, что в прошивке (фаза со светодиодом не совпадает).</summary>
    public double LedOpacity => Led?.IsOn(Environment.TickCount64) == false ? 0.15 : 1.0;

    /// <summary>Мигает ли индикатор — такт экрана нужен только таким строкам.</summary>
    public bool LedBlinks => Led is { Blink: not LedBlink.Steady };

    /// <summary>Такт мигания индикатора на экране.</summary>
    public void TickLed() => Raise(nameof(LedOpacity));

    public Visibility CheckVisibility => Check.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Итог последнего действия над этим тестером.</summary>
    public string Status => _status;

    public Visibility StatusVisibility => _status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    public bool StatusFailed => _failed;

    public double Opacity => Online ? 1.0 : 0.55;

    public void SetUsb(string port, TesterInfo info)
    {
        _port = port;
        _info = info;
        RaiseAll();
    }

    /// <summary>Плата на порту молчит на опрос: прошивки тестера на ней нет.</summary>
    public void SetUsbUnknown(string port)
    {
        _port = port;
        _info = null;
        RaiseAll();
    }

    public void ClearUsb()
    {
        _port = null;
        RaiseAll();
    }

    public void SetNetwork(NetworkTester tester)
    {
        _network = tester;
        RaiseAll();
    }

    public void SetInfo(TesterInfo info)
    {
        _info = info;
        RaiseAll();
    }

    public void SetStatus(string status, bool failed)
    {
        _status = status;
        _failed = failed;
        Raise(nameof(Status));
        Raise(nameof(StatusVisibility));
        Raise(nameof(StatusFailed));
    }

    private void RaiseAll()
    {
        foreach (var name in new[] { nameof(Port), nameof(Network), nameof(Info), nameof(Online), nameof(Target), nameof(Title), nameof(Name), nameof(Firmware), nameof(MasterId), nameof(MasterName), nameof(Mode), nameof(Where), nameof(Details), nameof(Opacity), nameof(Check), nameof(CheckVisibility), nameof(Led), nameof(LedBrush), nameof(LedVisibility), nameof(LedOpacity), nameof(LedBlinks) })
        {
            Raise(name);
        }
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
