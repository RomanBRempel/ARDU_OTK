using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ARDU_OTK.Services;
using ARDU_OTK.Shared.Security;

namespace ARDU_OTK;

/// <summary>
/// Окно приложения. Содержит навигацию и кадр со страницами: рабочий экран
/// стенда и раздел настроек.
/// </summary>
public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        AppWindow.SetIcon("Assets/AppIcon.ico");

        // Frame гасит исключение навигации и поднимает NavigationFailed; без
        // подписки процесс просто умирает с 0xC000027B без объяснений.
        RootFrame.NavigationFailed += (_, e) => App.LogFatal("NavigationFailed", e.Exception);

        // 🔴 Первым открывается вход, а не рабочий экран: на стенде работают
        // только пользователи сети по эталонам сети, и новая установка обязана
        // сначала принять пакет администратора.
        AppServices.Instance.Network.SessionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(ApplySession);
        RootFrame.Navigate(typeof(NetworkGatePage));
    }

    /// <summary>
    /// Переключает окно по сессии: без пользователя — экран входа и скрытое
    /// меню, с пользователем — рабочий экран и пункты по роли.
    /// </summary>
    /// <summary>Открывает «Сеть» — администрирование: пользователи и мастера.</summary>
    public void ShowNetworkAdmin()
    {
        if (AppServices.Instance.Network.IsAdmin)
        {
            RootNav.SelectedItem = NetworkItem;
        }
    }

    private void ApplySession()
    {
        var user = AppServices.Instance.Network.Session;
        RootNav.IsPaneVisible = user is not null;
        NetworkItem.Visibility = AppServices.Instance.Network.IsAdmin ? Visibility.Visible : Visibility.Collapsed;

        if (user is null)
        {
            RootFrame.Navigate(typeof(NetworkGatePage));
            RootFrame.BackStack.Clear();
            return;
        }

        SessionItem.Content = $"Выйти · {user.DisplayName} ({OtkRoles.Caption(user.Role)})";
        if (RootFrame.CurrentSourcePageType == typeof(NetworkGatePage))
        {
            RootNav.SelectedItem = StandItem;
            RootFrame.Navigate(typeof(MainPage));
            RootFrame.BackStack.Clear();
        }
    }

    private void OnLogoutTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        // Выйти посреди прогона нельзя: прогон подписан вошедшим, и смена
        // пользователя на ходу сделала бы подпись ложной.
        if (AppServices.Instance.IsBusy)
        {
            return;
        }

        AppServices.Instance.Network.Logout();
    }

    /// <summary>
    /// Пересобирает текущую страницу после смены масштаба шрифтов.
    /// </summary>
    /// <remarks>
    /// Ресурс размера подставляется в элемент при загрузке разметки и потом
    /// не пересчитывается, поэтому одной записи в словарь ресурсов мало:
    /// уже построенная страница осталась бы с прежними шрифтами. Страницы в
    /// кадре не кэшируются, так что повторная навигация создаёт их заново.
    /// </remarks>
    public void RebuildCurrentPage()
    {
        Type? page = RootFrame.CurrentSourcePageType;
        if (page is null)
        {
            return;
        }

        RootFrame.Navigate(page);
        RootFrame.BackStack.Clear();
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        // 🔴 Без вошедшего пользователя — только вход, каким бы путём ни пришёл
        // выбор пункта. Скрытого меню мало: NavigationView поднимает выбор и
        // сам, при загрузке окна (пункт «Стенд» выбран в разметке), и этот
        // выбор уводил на рабочий экран в обход входа.
        if (AppServices.Instance.Network.Session is null)
        {
            if (RootFrame.CurrentSourcePageType != typeof(NetworkGatePage))
            {
                RootFrame.Navigate(typeof(NetworkGatePage));
            }

            return;
        }

        if (_revertingSelection)
        {
            return;
        }

        var tag = (args.SelectedItem as NavigationViewItem)?.Tag as string;
        var target = args.IsSettingsSelected
            ? typeof(SettingsPage)
            : tag switch
            {
                "references" => typeof(ReferencesPage),
                "esc" => typeof(EscSettingsPage),
                "osd" => typeof(OsdPage),
                "tester" => typeof(TesterPage),
                "runs" => typeof(RunsPage),
                "network" => typeof(NetworkAdminPage),
                _ => typeof(MainPage),
            };

        // Переход на ту же страницу её пересоздал бы — а с ней и всё, что она держит.
        if (target == RootFrame.CurrentSourcePageType)
        {
            return;
        }

        if (NavigationBlockReason() is { } reason)
        {
            RevertSelection();
            ShowNavigationBlocked(reason);
            return;
        }

        RootFrame.Navigate(target);
    }

    /// <summary>Пункт меню возвращается к открытой странице, раз уход с неё не состоялся.</summary>
    private bool _revertingSelection;

    private void RevertSelection()
    {
        _revertingSelection = true;
        try
        {
            RootNav.SelectedItem = RootFrame.CurrentSourcePageType == typeof(MainPage) ? StandItem : null;
        }
        finally
        {
            _revertingSelection = false;
        }
    }

    /// <summary>
    /// Почему с текущей страницы сейчас уходить нельзя; <c>null</c> — можно.
    /// </summary>
    /// <remarks>
    /// 🔴 Приёмка (сессия, открытый прогон, собранные проверки) живёт в рабочем
    /// экране, а страницы в кадре не кэшируются: переход пересоздаёт экран, и
    /// новый ничего не знает о начатой приёмке. Сессия при этом остаётся в
    /// AppServices и держит COM-порт, прогон в реестре — открытым, и стенд
    /// застревает до перезапуска. Пока состояние приёмки не переехало из
    /// страницы в службы (долг), уход с открытой приёмкой запрещён.
    /// </remarks>
    private string? NavigationBlockReason()
    {
        if (RootFrame.Content is MainPage page && page.NavigationBlockReason is { } reason)
        {
            return reason;
        }

        return AppServices.Instance.IsAcceptanceRunning
            ? "Идёт приёмка: порт занят её сессией. Завершите приёмку на рабочем экране."
            : null;
    }

    /// <summary>Сообщает оператору, что переход не выполнен и почему.</summary>
    public void ShowNavigationBlocked(string reason) =>
        ShowWindowMessage(InfoBarSeverity.Warning, "Переход недоступен", reason);

    /// <summary>
    /// Сообщает о перехваченном необработанном исключении.
    /// </summary>
    /// <remarks>
    /// Не модальный диалог, а полоса в окне: ContentDialog поверх уже открытого
    /// диалога бросает исключение сам, и сообщение о сбое порождало бы новый сбой.
    /// </remarks>
    public void ShowUnhandledError(Exception ex) =>
        ShowWindowMessage(
            InfoBarSeverity.Error,
            "Внутренняя ошибка",
            $"{ex.GetType().Name}: {ex.Message} Работа продолжается; подробности — в {App.CrashLogPath}.");

    private void ShowWindowMessage(InfoBarSeverity severity, string title, string message)
    {
        WindowBar.Severity = severity;
        WindowBar.Title = title;
        WindowBar.Message = message;
        WindowBar.IsOpen = true;
    }
}
