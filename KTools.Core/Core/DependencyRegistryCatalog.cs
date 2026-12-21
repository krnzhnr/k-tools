// -*- coding: utf-8 -*-
namespace KTools_App.Core;

/// <summary>
/// Каталог зависимостей KTools по умолчанию: перечень записей реестра с параметрами
/// скачивания, распаковки и верификации.
/// </summary>
internal static class DependencyRegistryCatalog
{
    /// <summary>
    /// Инициализирует внутренний реестр зависимостей KTools.
    /// Пины SHA-256 (ишью 84) заданы только для неизменяемых сторонних артефактов
    /// (node, whisper): их содержимое фиксировано релизом апстрима и сверено с
    /// официальными источниками. Архивы deps-v1 пересобираются каждым пушем в main
    /// и nightly-сборка yt-dlp — мутабельные каналы: статический пин невозможен,
    /// пропуск сверки для них фиксируется событием dependency.hash.skipped.
    /// </summary>
    public static List<DependencyInfo> CreateDefault()
    {
        return new List<DependencyInfo>
        {
            // Ишью 54: FFmpeg и QAAC — отдельные записи реестра. QAAC поставляется
            // в составе архива FFmpeg (тот же tar.xz в ту же подпапку), но карточка,
            // статус установки, версия и обновления у него свои.
            new DependencyInfo
            {
                Key = "ffmpeg",
                DisplayName = "FFmpeg",
                Description = "Кодирование аудио и видеодорожек",
                IconName = "video",
                Subfolder = "ffmpeg",
                SizeMb = 471.4,
                ArchiveSizeMb = 122.0,
                ArchiveName = "ffmpeg.tar.xz",
                VerifyBinary = "kt-ffmpeg.exe",
                IsRequired = true
            },

            new DependencyInfo
            {
                Key = "qaac",
                DisplayName = "QAAC",
                Description = "Кодирование Apple AAC через qaac64 (рантайм Apple Application Support, поставляется в архиве FFmpeg)",
                IconName = "audio",
                Subfolder = "ffmpeg",
                SizeMb = 471.4,
                ArchiveSizeMb = 122.0,
                ArchiveName = "ffmpeg.tar.xz",
                VerifyBinary = "qaac64.exe",
                IsRequired = false
            },

            new DependencyInfo
            {
                Key = "mkvtoolnix",
                DisplayName = "MKVToolNix",
                Description = "Слияние, сборка и парсинг контейнеров MKV",
                IconName = "share",
                Subfolder = "mkvtoolnix",
                SizeMb = 20.6,
                ArchiveSizeMb = 5.68,
                ArchiveName = "mkvtoolnix.tar.xz",
                VerifyBinary = "mkvmerge.exe",
                IsRequired = true
            },

            new DependencyInfo
            {
                Key = "eac3to",
                DisplayName = "eac3to",
                Description = "Изменение скорости аудио (PAL NTSC)",
                IconName = "music",
                Subfolder = "eac3to",
                SizeMb = 11.4,
                ArchiveSizeMb = 3.89,
                ArchiveName = "eac3to.tar.xz",
                VerifyBinary = "eac3to.exe",
                IsRequired = false
            },

            new DependencyInfo
            {
                Key = "dee",
                DisplayName = "Dolby Encoding Engine",
                Description = "Профессиональный даунмикс аудио в Stereo 2.0",
                IconName = "headphone",
                Subfolder = "DEE",
                SizeMb = 185.8,
                ArchiveSizeMb = 48.1,
                ArchiveName = "dee.tar.xz",
                VerifyBinary = "dee.exe",
                IsRequired = false
            },

            new DependencyInfo
            {
                Key = "eac3to_decoders",
                DisplayName = "Декодеры eac3to",
                Description = "Декодеры Nero для поддержки AAC/DTS",
                IconName = "music",
                Subfolder = "eac3to_decoders",
                SizeMb = 5.0,
                ArchiveSizeMb = 4.8,
                ArchiveName = "eac3to_decoders.tar.xz",
                VerifyBinary = "eac3to Decoder Pack 1.4.exe",
                IsRequired = false
            },

            new DependencyInfo
            {
                Key = "yt-dlp",
                DisplayName = "yt-dlp (Nightly)",
                Description = "Загрузка медиа-контента из сети (nightly-сборка)",
                IconName = "globe",
                Subfolder = "yt-dlp",
                SizeMb = 50.0,
                ArchiveSizeMb = 50.0,
                ArchiveName = "yt-dlp.exe",
                VerifyBinary = "yt-dlp.exe",
                IsRequired = false,
                // Ишью 84: nightly-канал осознанно мутабельный (rolling): статический пин невозможен.
                // Эффективная фиксация версии — в настройках (Updates/YtDlpInstalledVersion после
                // установки) с фоновой проверкой и автообновлением; пропуск сверки логируется.
                CustomDownloadUrl = "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases/latest/download/yt-dlp.exe",
                IsRawExecutable = true
            },

            new DependencyInfo
            {
                Key = "node",
                DisplayName = "Node.js (Portable)",
                Description = "Локальное окружение выполнения JavaScript",
                IconName = "globe",
                Subfolder = "node",
                SizeMb = 70.0,
                ArchiveSizeMb = 35.0,
                ArchiveName = "node-v22.11.0-win-x64.zip",
                VerifyBinary = "node.exe",
                IsRequired = false,
                CustomDownloadUrl = "https://nodejs.org/dist/v22.11.0/node-v22.11.0-win-x64.zip",
                StripTopLevelFolder = true,
                // Ишью 84: неизменяемый апстрим-артефакт, хеш из официального SHASUMS256.txt (nodejs.org/dist).
                Sha256 = "905373a059aecaf7f48c1ce10ffbd5334457ca00f678747f19db5ea7d256c236"
            },

            new DependencyInfo
            {
                Key = "whisper_cpu",
                DisplayName = "Whisper (CPU)",
                Description = "Распознавание речи на процессоре (AVX2)",
                IconName = "audio",
                Subfolder = "whisper-cpu",
                SizeMb = 18.0,
                ArchiveSizeMb = 8.5,
                ArchiveName = "whisper-bin-x64.zip",
                VerifyBinary = "whisper-cli.exe",
                IsRequired = false,
                CustomDownloadUrl = "https://github.com/ggml-org/whisper.cpp/releases/download/b5130/whisper-bin-x64.zip",
                StripTopLevelFolder = true,
                // Ишью 84: неизменяемый ассет релиза b5130, хеш из digest официального GitHub API.
                Sha256 = "f9ec6c52a2e949b62ab51fa21d0d497958f9e41c3010c157c4e42932d5316f3c"
            },

            new DependencyInfo
            {
                Key = "whisper_cuda",
                DisplayName = "Whisper (NVIDIA CUDA)",
                Description = "Распознавание речи на GPU NVIDIA (CUDA)",
                IconName = "audio",
                Subfolder = "whisper-cuda",
                SizeMb = 675.0,
                ArchiveSizeMb = 675.0,
                ArchiveName = "whisper-cublas-12.4.0-bin-x64.zip",
                VerifyBinary = "whisper-cli.exe",
                IsRequired = false,
                CustomDownloadUrl = "https://github.com/ggml-org/whisper.cpp/releases/download/b5130/whisper-cublas-12.4.0-bin-x64.zip",
                StripTopLevelFolder = true,
                // Ишью 84: неизменяемый ассет релиза b5130, хеш из digest официального GitHub API.
                Sha256 = "af520ddd034d985b55dfeea3e465ed93653ba2aee1a55e865033edc548c272a7"
            },
        };
    }
}
