// -*- coding: utf-8 -*-
using System.Runtime.InteropServices;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Services.Contracts;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;

namespace KTools_App.UI.Pages;

/// <summary>
/// Окно-контейнер для отображения страницы предпросмотра субтитров.
/// </summary>
public sealed class SubtitlePreviewWindow : Window
{
    private const int WM_NCHITTEST = 0x0084;
    private const int HTSYSMENU = 3;
    private const int HTCAPTION = 2;

    private delegate IntPtr SubclassProc(
        IntPtr hWnd,
        uint uMsg,
        IntPtr wParam,
        IntPtr lParam,
        uint uIdSubclass,
        IntPtr dwRefData);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(
        "comctl32.dll",
        CharSet = CharSet.Auto,
        EntryPoint = "SetWindowSubclass",
        ExactSpelling = true)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd,
        SubclassProc subclassProc,
        uint uIdSubclass,
        IntPtr dwRefData);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(
        "comctl32.dll",
        CharSet = CharSet.Auto,
        EntryPoint = "DefSubclassProc",
        ExactSpelling = true)]
    private static extern IntPtr DefSubclassProc(
        IntPtr hWnd,
        uint uMsg,
        IntPtr wParam,
        IntPtr lParam);

    private readonly SubclassProc? _subclassProcDelegate;
    private readonly ISettingsManager _settingsManager;
    private readonly ILogService _logService;

    /// <summary>
    /// Смоук-хук (шаг subtitle-preview): создаёт модель представления предпросмотра
    /// с теми же зависимостями, что и рабочая панель перед открытием окна.
    /// </summary>
    /// <param name="filterState">Состояние фильтрации скрипта субтитров.</param>
    /// <param name="settingsGroupName">Группа настроек скрипта.</param>
    /// <param name="settingsManager">Менеджер настроек приложения.</param>
    /// <param name="assParser">Парсер ASS-субтитров.</param>
    /// <param name="logService">Журнал приложения.</param>
    /// <returns>Новая модель представления окна предпросмотра.</returns>
    internal static SubtitlePreviewViewModel CreateViewModelForSelfTest(
        SubtitleFilterState filterState,
        string settingsGroupName,
        ISettingsManager settingsManager,
        IAssParser assParser,
        ILogService logService)
        => new(
            filterState,
            settingsGroupName,
            assParser,
            settingsManager,
            logService);

    /// <summary>
    /// Инициализирует новый экземпляр класса SubtitlePreviewWindow.
    /// </summary>
    /// <param name="viewModel">Модель представления предпросмотра.</param>
    /// <param name="assParser">Парсер ASS-субтитров.</param>
    /// <param name="settingsManager">Менеджер настроек приложения.</param>
    /// <param name="logService">Журнал приложения.</param>
    public SubtitlePreviewWindow(
        SubtitlePreviewViewModel viewModel,
        IAssParser assParser,
        ISettingsManager settingsManager,
        ILogService logService)
    {
        _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        Title = "Предпросмотр субтитров и настройка фильтров";

        // В качестве содержимого устанавливаем страницу,
        // чтобы избежать ошибок приведения типов XAML-компилятора к FrameworkElement.
        var page = new SubtitlePreviewPage(viewModel, assParser);
        page.OwnerWindow = this;
        Content = page;

        // Расширяем контент в область заголовка окна
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(page.TitleBarElement);

        // Применение сохраненной темы оформления
        try
        {
            string theme = _settingsManager.Theme;
            if (Content is FrameworkElement rootElement)
            {
                rootElement.RequestedTheme = theme.ToLowerInvariant() switch
                {
                    "light" => ElementTheme.Light,
                    "dark" => ElementTheme.Dark,
                    _ => ElementTheme.Default
                };
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "subtitle_preview.theme_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                "Не удалось применить тему к окну предпросмотра, применена тема по умолчанию",
                ex,
                "SubtitlePreviewWindow",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Stage"] = "theme",
                    ["ErrorCode"] = "theme-apply-failed"
                });
        }

        // Применение эффекта фона (Mica или Acrylic)
        try
        {
            string backdrop = _settingsManager.BackdropType;
            if (backdrop.Equals("Acrylic", StringComparison.OrdinalIgnoreCase))
            {
                SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
            }
            else
            {
                SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "subtitle_preview.backdrop_failed",
                LogLevel.Warning,
                LogStatus.PartiallySucceeded,
                "Не удалось применить эффект фона к окну предпросмотра",
                ex,
                "SubtitlePreviewWindow",
                properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Stage"] = "backdrop",
                    ["ErrorCode"] = "backdrop-apply-failed"
                });
        }

        // Настройка размеров и центрирования окна
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
        if (appWindow != null)
        {
            if (Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
            {
                appWindow.TitleBar.PreferredTheme = Microsoft.UI.Windowing.TitleBarTheme.UseDefaultAppMode;
                appWindow.TitleBar.IconShowOptions = Microsoft.UI.Windowing.IconShowOptions.HideIconAndSystemMenu;
            }
            appWindow.Resize(new Windows.Graphics.SizeInt32(1600, 1000));

            var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                windowId,
                Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);

            if (displayArea != null)
            {
                var screenWidth = displayArea.WorkArea.Width;
                var screenHeight = displayArea.WorkArea.Height;
                var x = (screenWidth - 1600) / 2;
                var y = (screenHeight - 1000) / 2;
                appWindow.Move(new Windows.Graphics.PointInt32(x, y));
            }
            // Подключение subclass-процедуры для отключения системного меню на иконке
            try
            {
                if (hwnd != IntPtr.Zero)
                {
                    _subclassProcDelegate = new SubclassProc(WindowSubclassProc);
                    SetWindowSubclass(hwnd, _subclassProcDelegate, 1, IntPtr.Zero);
                }
            }
            catch (Exception ex)
            {
                _logService.Write(
                    "subtitle_preview.handler_failed",
                    LogLevel.Warning,
                    LogStatus.PartiallySucceeded,
                    "Не удалось установить обработчик сообщений окна предпросмотра",
                    ex,
                    "SubtitlePreviewWindow",
                    properties: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["Stage"] = "window_handler",
                        ["ErrorCode"] = "handler-install-failed"
                    });
            }
        }
    }

    private IntPtr WindowSubclassProc(
        IntPtr hWnd,
        uint uMsg,
        IntPtr wParam,
        IntPtr lParam,
        uint uIdSubclass,
        IntPtr dwRefData)
    {
        if (uMsg == WM_NCHITTEST)
        {
            IntPtr result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            if (result.ToInt32() == HTSYSMENU)
            {
                return new IntPtr(HTCAPTION);
            }
            return result;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }
}
