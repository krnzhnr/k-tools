// -*- coding: utf-8 -*-
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KTools_App.Core;

/// <summary>
/// Модель данных, представляющая внешнюю бинарную зависимость приложения (например, FFmpeg или MKVToolNix).
/// Содержит метаданные для отображения в интерфейсе и параметры для скачивания/верификации.
/// </summary>
public class DependencyInfo
{
    /// <summary>
    /// Уникальный текстовый идентификатор зависимости (ключ).
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Отображаемое имя зависимости в интерфейсе пользователя.
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Подробное описание назначения зависимости.
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Имя иконки для визуального сопоставления.
    /// </summary>
    public string IconName { get; set; } = string.Empty;

    /// <summary>
    /// Подпапка внутри каталога bin/, куда будет распакована зависимость.
    /// </summary>
    public string Subfolder { get; set; } = string.Empty;

    /// <summary>
    /// Приблизительный размер зависимости на диске после распаковки (в мегабайтах).
    /// </summary>
    public double SizeMb { get; set; }

    /// <summary>
    /// Приблизительный размер скачиваемого архива (в мегабайтах).
    /// </summary>
    public double ArchiveSizeMb { get; set; }

    /// <summary>
    /// Имя архивного файла (.tar.xz) в облачном хранилище релизов.
    /// </summary>
    public string ArchiveName { get; set; } = string.Empty;

    /// <summary>
    /// Контрольная сумма SHA-256 скачиваемого файла в шестнадцатеричном виде.
    /// Сверяется после скачивания до распаковки и запуска; пустое значение означает пропуск сверки.
    /// </summary>
    public string? Sha256 { get; set; }

    /// <summary>
    /// Относительный путь к исполняемому файлу-маркеру для проверки успешности установки.
    /// </summary>
    public string VerifyBinary { get; set; } = string.Empty;

    /// <summary>
    /// Указывает, является ли зависимость строго обязательной для базовой работы приложения.
    /// </summary>
    public bool IsRequired { get; set; }

    /// <summary>
    /// Прямая ссылка для скачивания зависимости. Если не задана, используется базовый URL релизов.
    /// </summary>
    public string? CustomDownloadUrl { get; set; }

    /// <summary>
    /// Указывает, является ли зависимость чистым исполняемым файлом (без архивации).
    /// </summary>
    public bool IsRawExecutable { get; set; }

    /// <summary>
    /// Указывает на необходимость удаления верхнего уровня вложенности папок при распаковке архива.
    /// </summary>
    public bool StripTopLevelFolder { get; set; }

    /// <summary>
    /// Возвращает соответствующую системную иконку WinUI для отображения на карточке.
    /// </summary>
    public Symbol IconSymbol => IconName.ToLowerInvariant() switch
    {
        "video" => Symbol.Video,
        "share" => Symbol.Share,
        "audio" => Symbol.Audio,
        "music" => Symbol.Audio,
        "headphone" => Symbol.Audio,
        "globe" => Symbol.Globe,
        _ => Symbol.Document
    };

    /// <summary>
    /// Возвращает цвет фона подложки иконки с прозрачностью 20% в зависимости от типа зависимости.
    /// </summary>
    public Brush CategoryBgColor => Key.ToLowerInvariant() switch
    {
        "ffmpeg" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x1B, 0x9D, 0xE3)),       // Голубой
        // Ишью 54: QAAC поставляется в архиве FFmpeg — та же голубая гамма.
        "qaac" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x1B, 0x9D, 0xE3)),           // Голубой
        "mkvtoolnix" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0xEB, 0x6E, 0x4D)),   // Терракотовый
        "eac3to" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x28, 0xCA, 0xC6)),       // Бирюзовый
        "dee" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x28, 0xCA, 0xC6)),          // Бирюзовый
        "eac3to_decoders" => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x28, 0xCA, 0xC6)), // Бирюзовый
        "yt-dlp" => new SolidColorBrush(AppConstants.CategoryColors.NetworkBg),
        "node" => new SolidColorBrush(AppConstants.CategoryColors.NetworkBg),
        "whisper_cpu" or "whisper_cuda" => new SolidColorBrush(AppConstants.CategoryColors.SubtitlesBg),
        _ => new SolidColorBrush(ColorHelper.FromArgb(0x33, 0xFF, 0xFF, 0xFF))
    };

    /// <summary>
    /// Возвращает основной контрастный цвет иконки в зависимости от типа зависимости.
    /// </summary>
    public Brush CategoryFgColor => Key.ToLowerInvariant() switch
    {
        "ffmpeg" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x1B, 0x9D, 0xE3)),
        // Ишью 54: QAAC поставляется в архиве FFmpeg — та же голубая гамма.
        "qaac" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x1B, 0x9D, 0xE3)),
        "mkvtoolnix" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xEB, 0x6E, 0x4D)),
        "eac3to" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x28, 0xCA, 0xC6)),
        "dee" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x28, 0xCA, 0xC6)),
        "eac3to_decoders" => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x28, 0xCA, 0xC6)),
        "yt-dlp" => new SolidColorBrush(AppConstants.CategoryColors.NetworkFg),
        "node" => new SolidColorBrush(AppConstants.CategoryColors.NetworkFg),
        "whisper_cpu" or "whisper_cuda" => new SolidColorBrush(AppConstants.CategoryColors.SubtitlesFg),
        _ => new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xFF, 0xFF, 0xFF))
    };
}
