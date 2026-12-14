using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace ARDU_OTK.Services.Sync;

/// <summary>Что брандмауэр Windows решает о входящих соединениях к ARDU_OTK.</summary>
public enum FirewallStatus
{
    /// <summary>Узнать не удалось (служба брандмауэра недоступна).</summary>
    Unknown,

    /// <summary>Разрешающего правила нет: соседи и тестер по Wi‑Fi до станции не дозвонятся.</summary>
    NotAllowed,

    /// <summary>Есть запрещающее правило — обычно оставшееся от отказа в окне Windows.</summary>
    Blocked,

    /// <summary>Входящие разрешены.</summary>
    Allowed,
}

/// <summary>
/// Правило брандмауэра Windows для обмена со станциями.
/// </summary>
/// <remarks>
/// <para>
/// ARDU_OTK ставится без прав администратора, а разрешить программу в
/// брандмауэре без них нельзя. Поэтому правило добавляется отдельным действием
/// по кнопке: Windows один раз спрашивает пароль администратора (UAC), и
/// правило ставится только для этой программы и только в частных и доменных
/// сетях.
/// </para>
/// <para>
/// 🔴 Прежние правила для программы сначала удаляются. Отказ в окне «Брандмауэр
/// заблокировал некоторые функции» оставляет запрещающее правило, а запрет в
/// брандмауэре Windows сильнее разрешения: добавленное поверх разрешение
/// ничего бы не изменило.
/// </para>
/// </remarks>
public static class FirewallRule
{
    public const string RuleName = "ARDU_OTK station sync";

    private const int DirectionIn = 1;
    private const int ActionBlock = 0;
    private const int ActionAllow = 1;
    private const int ErrorCancelled = 1223;

    /// <summary>Программа, которой выдаётся правило: постоянный путь установки.</summary>
    public static string ProgramPath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ARDU_OTK.exe");

    /// <summary>Читает правила брандмауэра. Права администратора не нужны.</summary>
    public static Task<FirewallStatus> GetStatusAsync() => Task.Run(GetStatus);

    private static FirewallStatus GetStatus()
    {
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: false);
            if (type is null)
            {
                return FirewallStatus.Unknown;
            }

            dynamic policy = Activator.CreateInstance(type)!;
            var path = ProgramPath;
            var allowed = false;
            var blocked = false;

            foreach (dynamic rule in policy.Rules)
            {
                string? application = rule.ApplicationName;
                if (!string.Equals(application, path, StringComparison.OrdinalIgnoreCase)
                    || !(bool)rule.Enabled
                    || (int)rule.Direction != DirectionIn)
                {
                    continue;
                }

                switch ((int)rule.Action)
                {
                    case ActionBlock:
                        blocked = true;
                        break;
                    case ActionAllow:
                        allowed = true;
                        break;
                }
            }

            return blocked ? FirewallStatus.Blocked : allowed ? FirewallStatus.Allowed : FirewallStatus.NotAllowed;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return FirewallStatus.Unknown;
        }
    }

    /// <summary>
    /// Ставит разрешающее правило с повышением прав. <c>false</c> — пользователь
    /// отказался в окне UAC.
    /// </summary>
    /// <exception cref="InvalidOperationException">netsh завершился с ошибкой.</exception>
    public static async Task<bool> AllowAsync()
    {
        var path = ProgramPath;
        if (path.Contains('"', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Путь программы содержит кавычку — правило не поставить.");
        }

        var commands =
            $"netsh advfirewall firewall delete rule name=all dir=in program=\"{path}\" >nul 2>&1 & "
          + $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow "
          + $"program=\"{path}\" enable=yes profile=domain,private";

        var start = new ProcessStartInfo("cmd.exe", "/c " + commands)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return false;
        }

        if (process is null)
        {
            return false;
        }

        using (process)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"netsh завершился с кодом {process.ExitCode}.");
            }
        }

        return true;
    }
}
