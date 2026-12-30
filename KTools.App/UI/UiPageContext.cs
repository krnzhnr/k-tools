// -*- coding: utf-8 -*-
using KTools_App.Encoders;
using KTools_App.Infrastructure;
using KTools_App.Services.Contracts;
using KTools_App.ViewModels;

namespace KTools_App.UI;

/// <summary>
/// Явный набор зависимостей UI-слоя, собранный в корне композиции.
/// Передаётся страницам через параметр навигации, чтобы страницы и контролы
/// получали сервисы без обращения к статическому локатору <c>App.Services</c>.
/// </summary>
public sealed class UiPageContext
{
    /// <summary>Журнал приложения.</summary>
    public required ILogService LogService { get; init; }

    /// <summary>Менеджер настроек приложения.</summary>
    public required ISettingsManager SettingsManager { get; init; }

    /// <summary>Служба диалоговых окон.</summary>
    public required IDialogService DialogService { get; init; }

    /// <summary>Менеджер путей приложения.</summary>
    public required IPathManager PathManager { get; init; }

    /// <summary>Служба зондирования медиаконтейнеров.</summary>
    public required IMediaProbeService MediaProbeService { get; init; }

    /// <summary>Менеджер зависимостей (внешних утилит).</summary>
    public required IDependencyManager DependencyManager { get; init; }

    /// <summary>Модель представления страницы настроек.</summary>
    public required SettingsViewModel SettingsViewModel { get; init; }

    /// <summary>Создаёт модель представления домашней страницы.</summary>
    public required Func<HomeViewModel> CreateHomeViewModel { get; init; }

    /// <summary>Создаёт модель представления страницы журнала.</summary>
    public required Func<LogViewModel> CreateLogViewModel { get; init; }

    /// <summary>Создаёт модель представления рабочей панели.</summary>
    public required Func<WorkPanelViewModel> CreateWorkPanelViewModel { get; init; }

    /// <summary>Создаёт модель представления выбора дорожек.</summary>
    public required Func<TrackSelectionViewModel> CreateTrackSelectionViewModel { get; init; }

    /// <summary>Создаёт модель представления настроек скрипта.</summary>
    public required Func<ScriptSettingsViewModel> CreateScriptSettingsViewModel { get; init; }

    /// <summary>Создаёт модель представления страницы компонентов.</summary>
    public required Func<DependencySetupViewModel> CreateDependencySetupViewModel { get; init; }

    /// <summary>Возвращает парсер ASS-субтитров.</summary>
    public required Func<IAssParser> CreateAssParser { get; init; }

    /// <summary>Возвращает службу осциллограмм аудио.</summary>
    public required Func<IAudioWaveformService> CreateAudioWaveformService { get; init; }

    /// <summary>Возвращает менеджер моделей распознавания речи Whisper.</summary>
    public required Func<IWhisperModelManager> CreateWhisperModelManager { get; init; }

    /// <summary>Возвращает кэш аппаратных возможностей кодирования.</summary>
    public required Func<IHardwareCapabilityCache> CreateHardwareCapabilityCache { get; init; }
}

/// <summary>
/// Параметр навигации WinUI Frame: сервисы UI-слоя и исходный параметр страницы
/// (скрипт для рабочей панели, действие для страницы настроек).
/// </summary>
public sealed class PageNavigationParameter
{
    /// <summary>Инициализирует параметр навигации.</summary>
    /// <param name="context">Сервисы UI-слоя из корня композиции.</param>
    /// <param name="payload">Исходный параметр страницы.</param>
    public PageNavigationParameter(UiPageContext context, object? payload)
    {
        Context = context ?? throw new ArgumentNullException(nameof(context));
        Payload = payload;
    }

    /// <summary>Сервисы UI-слоя.</summary>
    public UiPageContext Context { get; }

    /// <summary>Исходный параметр страницы.</summary>
    public object? Payload { get; }
}
