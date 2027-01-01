using System;
using System.Collections.Generic;
using System.Linq;

namespace ARDU_OTK.Shared.Erp;

/// <summary>
/// Тестеры, которых станция слышала с прошлого доклада в ERP
/// (<see cref="ErpProtocol.TestersPath"/>): по кабелю (ответ <c>hello</c>) и в
/// сети (сигнал тестера). По каждому — последнее, что он сам о себе сообщил.
/// </summary>
/// <remarks>
/// Только в памяти: доклад служит показу в боте («режим дошёл»), а после
/// перезапуска станция снова услышит свои тестеры. Потокобезопасен.
/// </remarks>
public sealed class ErpTesterSightings
{
    private readonly object _lock = new();
    private readonly Dictionary<string, ErpTesterReport> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _reported = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Тестер услышан. Сведения старше уже доложенных или ждущих доклада не берутся.</summary>
    public void Observe(ErpTesterReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var deviceId = report.DeviceId.Trim();
        if (deviceId.Length == 0)
        {
            return;
        }

        var item = report with
        {
            DeviceId = deviceId,
            SeenAt = report.SeenAt.ToUniversalTime(),
            Name = Empty(report.Name),
            MasterId = Empty(report.MasterId),
            Mode = Empty(report.Mode),
            Firmware = Empty(report.Firmware),
        };

        lock (_lock)
        {
            if (_reported.TryGetValue(deviceId, out var reported) && item.SeenAt <= reported)
            {
                return;
            }

            if (_pending.TryGetValue(deviceId, out var known) && item.SeenAt < known.SeenAt)
            {
                return;
            }

            _pending[deviceId] = item;
        }
    }

    /// <summary>Пачка к докладу, не больше <paramref name="limit"/>, давно услышанные первыми.</summary>
    public IReadOnlyList<ErpTesterReport> Take(int limit)
    {
        lock (_lock)
        {
            return [.. _pending.Values.OrderBy(t => t.SeenAt).Take(limit)];
        }
    }

    /// <summary>
    /// Пачка принята ERP. Тестер, услышанный ещё раз, пока пачка была в пути,
    /// остаётся к следующему докладу.
    /// </summary>
    public void MarkReported(IEnumerable<ErpTesterReport> sent)
    {
        ArgumentNullException.ThrowIfNull(sent);
        lock (_lock)
        {
            foreach (var item in sent)
            {
                _reported[item.DeviceId] = item.SeenAt;
                if (_pending.TryGetValue(item.DeviceId, out var pending) && pending.SeenAt <= item.SeenAt)
                {
                    _pending.Remove(item.DeviceId);
                }
            }
        }
    }

    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
