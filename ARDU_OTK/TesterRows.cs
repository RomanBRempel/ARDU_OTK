using System;
using System.ComponentModel;
using System.Globalization;
using ARDU_OTK.Services.Sync;
using ARDU_OTK.Services.Tester;
using Microsoft.UI.Xaml;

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

    public TesterRow(string mac) => Mac = mac;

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
            var name = _info?.Name is { Length: > 0 } n ? n : _network?.Name ?? string.Empty;
            return name.Length > 0 ? name : Mac;
        }
    }

    public string Name => _info?.Name ?? _network?.Name ?? string.Empty;

    public string Firmware => _info?.Firmware ?? _network?.Firmware ?? string.Empty;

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
            return string.Create(
                CultureInfo.CurrentCulture,
                $"прошивка {(Firmware.Length == 0 ? "?" : Firmware)} · эталон {(reference is { Length: > 0 } ? reference : "не загружен")} · не отдано {queue}");
        }
    }

    /// <summary>Что тестер видит сейчас — причина цвета его индикатора.</summary>
    public string Check
    {
        get
        {
            // Свежее из двух: сигнал из сети приходит раз в 10 с, опрос — по кнопке.
            var check = _network is { Online: true } n && n.Check is not null ? n.Check : _info?.Check ?? _network?.Check;
            return check is null ? string.Empty
                : check.Led.Length > 0 ? "● " + check.Led + ": " + check.Text
                : "сейчас: " + check.Text;
        }
    }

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
        foreach (var name in new[] { nameof(Port), nameof(Network), nameof(Info), nameof(Online), nameof(Target), nameof(Title), nameof(Name), nameof(Firmware), nameof(Where), nameof(Details), nameof(Opacity), nameof(Check), nameof(CheckVisibility) })
        {
            Raise(name);
        }
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
