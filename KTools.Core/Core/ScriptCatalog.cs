// -*- coding: utf-8 -*-
namespace KTools_App.Core;

/// <summary>
/// Единый каталог типов скриптов обработки медиа.
/// Из него строятся и регистрация скриптов в DI, и реестр скриптов,
/// поэтому новый скрипт добавляется в одном месте.
/// Порядок элементов задаёт порядок скриптов в реестре и навигации.
/// </summary>
public static class ScriptCatalog
{
    /// <summary>
    /// Типы всех скриптов приложения в порядке их следования в реестре.
    /// </summary>
    public static IReadOnlyList<Type> ScriptTypes { get; } =
    [
        typeof(Scripts.MetadataCleanupScript),
        typeof(Scripts.VideoEncodingScript),
        typeof(Scripts.ContainerConversionScript),
        typeof(Scripts.AudioEncodingScript),
        typeof(Scripts.AudioDownmixScript),
        typeof(Scripts.AudioSpeedScript),
        typeof(Scripts.AudioChannelsScript),
        typeof(Scripts.AudioShiftScript),
        typeof(Scripts.AudioTransplantScript),
        typeof(Scripts.MkvAssemblyScript),
        typeof(Scripts.StreamManagementScript),
        typeof(Scripts.StreamReplacementScript),
        typeof(Scripts.TrackExtractorScript),
        typeof(Scripts.SubtitlesConvertScript),
        typeof(Scripts.SubtitleShiftScript),
        typeof(Scripts.SpeechRecognitionScript),
        typeof(Scripts.MediaDownloaderScript),
        typeof(Scripts.BitrateViewerScript),
    ];
}
