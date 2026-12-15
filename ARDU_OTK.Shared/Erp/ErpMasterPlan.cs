using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Shared.Erp;

/// <summary>Одна правка справочника мастеров по данным ERP.</summary>
public sealed record ErpMasterChange(Guid Id, string Code, string Name, bool IsActive, bool IsNew);

/// <summary>
/// Что поменять в справочнике мастеров, чтобы слесари ERP были в нём.
/// </summary>
/// <remarks>
/// <para>
/// Слесари бывают и из ERP, и местные: местных мастеров импорт не трогает
/// никогда — их ключ ERP не выдаёт. Мастер из ERP узнаётся по ключу, который
/// ERP детерминированно выводит из работника, поэтому повторный импорт правит
/// того же мастера, а не заводит двойника.
/// </para>
/// <para>
/// Выключенного в ERP слесаря, которого на станции нет, не заводим: он ни
/// к чему не привязан. Табельный номер мастера из ERP — номер работника в ERP.
/// </para>
/// </remarks>
public static class ErpMasterPlan
{
    public static IReadOnlyList<ErpMasterChange> Plan(IEnumerable<ErpFitter> fitters, IEnumerable<MasterRecord> existing)
    {
        ArgumentNullException.ThrowIfNull(fitters);
        ArgumentNullException.ThrowIfNull(existing);

        var byId = existing.ToDictionary(m => m.Id);
        var changes = new List<ErpMasterChange>();
        foreach (var fitter in fitters)
        {
            if (fitter.MasterId == Guid.Empty)
            {
                continue;
            }

            var name = Clean(fitter.Name, MasterRecord.MaxNameLength);
            if (name.Length == 0)
            {
                continue;
            }

            var code = fitter.UserId.ToString(CultureInfo.InvariantCulture);
            if (!byId.TryGetValue(fitter.MasterId, out var current))
            {
                if (fitter.IsActive)
                {
                    changes.Add(new ErpMasterChange(fitter.MasterId, code, name, true, IsNew: true));
                }

                continue;
            }

            if (current.Name != name || current.Code != code || current.IsActive != fitter.IsActive)
            {
                changes.Add(new ErpMasterChange(fitter.MasterId, code, name, fitter.IsActive, IsNew: false));
            }
        }

        return changes;
    }

    /// <summary>Одна строка без лишних пробелов, не длиннее предела справочника.</summary>
    private static string Clean(string? text, int max)
    {
        var oneLine = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return oneLine.Length > max ? oneLine[..max].TrimEnd() : oneLine;
    }
}
