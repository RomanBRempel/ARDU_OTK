using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace ARDU_OTK;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    private Window? _window;

    /// <summary>
    /// Главное окно приложения.
    /// </summary>
    /// <remarks>
    /// Нужно файловым диалогам: приложение unpackaged, и пикеры обязаны
    /// получить окно-владелец через WinRT-интероп, иначе падают в рантайме.
    /// </remarks>
    public static Window MainWindow =>
        Current is App { _window: { } window }
            ? window
            : throw new InvalidOperationException("Главное окно ещё не создано.");


    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        // Тема — до InitializeComponent: разметка приложения разбирается уже
        // здесь, и цвета в ней подставляются по теме, действующей на этот
        // момент. Записать тему позже WinUI не даёт вовсе.
        Services.UiTheme.Apply(Services.UiTheme.Load(), this);

        InitializeComponent();

        // Необработанное исключение в WinUI гасит процесс без следов: Windows
        // показывает только 0xC000027B. Пишем причину в файл, иначе на цеховом
        // ПК разобраться невозможно.
        UnhandledException += OnUnhandledException;

        // Брошенные задачи (`_ = SomethingAsync()`) процесс не гасят, но и следов
        // не оставляют: причина отказа пропадала бы молча.
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogError("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>Окно создано и показано: дальше исключения UI не гасят процесс.</summary>
    private static volatile bool _started;

    /// <summary>
    /// Политика необработанных исключений.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 🔴 Обработчики событий в WinUI — <c>async void</c>, и любое исключение,
    /// упущенное в одном из них, доходит сюда. Гасить из-за него весь процесс
    /// значит бросать борт посреди приёмки с открытым портом и незакрытым
    /// прогоном: сбой одной кнопки оборачивался перезапуском стенда.
    /// </para>
    /// <para>
    /// Поэтому после запуска исключение пишется в журнал, оператору показывается
    /// сообщение в окне (не модальное — модальный диалог мог бы столкнуться с
    /// уже открытым и сам упасть), а процесс продолжает работу. До запуска окна
    /// исключение по-прежнему фатально: продолжать с недостроенным окном нечем.
    /// </para>
    /// </remarks>
    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        if (!_started)
        {
            LogFatal("UnhandledException", e.Exception);
            e.Handled = false;
            return;
        }

        LogError("UnhandledException", e.Exception);
        e.Handled = true;

        try
        {
            (_window as MainWindow)?.ShowUnhandledError(e.Exception);
        }
        catch (Exception ex)
        {
            // Показ сообщения — вспомогательный. Его отказ не должен поднимать
            // новое необработанное исключение поверх исходного.
            LogError("ShowUnhandledError", ex);
        }
    }

    /// <summary>Пишет перехваченную, но неожиданную ошибку в тот же журнал, что и аварии.</summary>
    internal static void LogError(string context, Exception? ex) => LogFatal(context, ex);

    /// <summary>Путь к журналу аварий. Рядом с данными, а не в каталоге установки.</summary>
    internal static string CrashLogPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ARDU_OTK.Data",
        "startup-errors.log");

    internal static void LogFatal(string context, Exception? ex)
    {
        try
        {
            var path = CrashLogPath;
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            System.IO.File.AppendAllText(
                path,
                $"[{DateTimeOffset.Now:O}] {context}: {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Журнал — вспомогательный. Его отказ не должен подменять исходную ошибку.
        }
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        try
        {
            // Масштаб применяется до создания окна: размеры подставляются в
            // разметку при её загрузке, и страница, построенная раньше вызова,
            // осталась бы с исходными шрифтами.
            Services.UiScale.Apply(Services.UiScale.Load());

            _window = new MainWindow();
            _window.Activate();
            _started = true;
        }
        catch (Exception ex)
        {
            LogFatal("OnLaunched", ex);
            throw;
        }
    }
}
