// -*- coding: utf-8 -*-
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
}
