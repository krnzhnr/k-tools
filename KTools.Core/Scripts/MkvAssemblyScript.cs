// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Services.Contracts;

using ExecutionContext = KTools_App.Models.ExecutionContext;

namespace KTools_App.Scripts;

/// <summary>
/// Скрипт сборки медиа-контейнера MKV из отдельных компонентов (видео, аудио, субтитры) на основе утилиты mkvmerge.
/// Сопоставляет входные файлы по базовому имени (stem) и объединяет их в единый файл.
/// Все комментарии, логирование и XML-документация выполнены исключительно на русском языке.
/// </summary>
public sealed class MkvAssemblyScript(
    ILogService logService,
    ISettingsManager settingsManager,
    IPathManager pathManager,
    IMkvmergeRunner mkvmergeRunner,
    IMediaProbeService mediaProbeService,
    IFFmpegRunner ffmpegRunner)
    : AbstractScript(logService, settingsManager, pathManager)
{
    private readonly IMkvmergeRunner _mkvmergeRunner = mkvmergeRunner ?? throw new System.ArgumentNullException(nameof(mkvmergeRunner));
    private readonly IMediaProbeService _mediaProbeService = mediaProbeService ?? throw new System.ArgumentNullException(nameof(mediaProbeService));
    private readonly IFFmpegRunner _ffmpegRunner = ffmpegRunner ?? throw new System.ArgumentNullException(nameof(ffmpegRunner));

    /// <summary>
    /// Русское название скрипта.
    /// </summary>
    public override string Name => AppConstants.ScriptMetadata.MuxerName;

    /// <summary>
    /// Русское описание возможностей скрипта для вывода в UI.
    /// </summary>
    public override string Description => AppConstants.ScriptMetadata.MuxerDesc;

    /// <summary>
    /// Категория медиаобработки.
    /// </summary>
    public override string Category => AppConstants.ScriptCategory.Containers;

    /// <summary>
    /// Название системной Fluent-иконки.
    /// </summary>
    public override string IconName => AppConstants.ScriptIcons.MkvAssembly;

    /// <summary>
    /// Поддерживаемые расширения медиафайлов для добавления в очередь.
    /// Включает видео-контейнеры, аудио-потоки и файлы субтитров.
    /// </summary>
    public override string[] FileExtensions => [.. AppConstants.VideoContainers, .. AppConstants.AudioContainers, .. AppConstants.AudioStreams, .. AppConstants.SubtitleExtensions];

    /// <summary>
    /// Обязательные бинарные зависимости скрипта.
    /// </summary>
    public override string[] RequiredDependencies => ["mkvtoolnix", "ffmpeg"];

    /// <summary>
    /// Очередь накапливается: видео и сопутствующие дорожки добавляются последовательно,
    /// поэтому сброс очереди при добавлении новых файлов здесь недопустим.
    /// </summary>
    public override bool KeepQueueOnAdd => true;

    /// <summary>
    /// Декларативная схема настроек скрипта.
    /// </summary>
    public override List<SettingField> SettingsSchema =>
    [
        new SettingField(
            "output_container",
            "Формат контейнера",
            SettingType.Combo,
            "MKV",
            "Сборка",
            options: ["MKV", "MP4"]
        ),
        new SettingField(
            "subs_full_title",
            "Заголовок полных субтитров",
            SettingType.Text,
            "Субтитры",
            "Субтитры"
        ),
        new SettingField(
            "subs_signs_title",
            "Заголовок надписей",
            SettingType.Text,
            "Надписи",
            "Субтитры"
        ),
        new SettingField(
            "clean_tracks",
            "Удалить лишние дорожки из источника",
            SettingType.Checkbox,
            true,
            "Сборка"
        ),
        new SettingField(
            "position_before_builtin",
            "Поместить новые дорожки перед встроенными",
            SettingType.Checkbox,
            false,
            "Сборка",
            visibleIfKey: "clean_tracks",
            visibleIfValues: ["False"]
        ),
        new SettingField(
            "audio_title_prompt",
            "Спрашивать заголовок аудио",
            SettingType.Expander,
            false,
            "Аудио",
            comment: "При добавлении аудиофайлов спрашивать общий заголовок дорожек, заготовки хранятся ниже",
            childFields:
            [
                new SettingField(
                    "audio_title_default",
                    "Заголовок по умолчанию",
                    SettingType.Text,
                    string.Empty,
                    "Аудио",
                    comment: "Подставляется в диалог и применяется без спроса, если он выключен"
                ),
                new SettingField(
                    "audio_title_presets",
                    "Заготовленные заголовки",
                    SettingType.KeywordList,
                    new List<Dictionary<string, object>>(),
                    "Аудио",
                    comment: "Включённые строки показываются в диалоге для мгновенного применения"
                )
            ]
        )
    ];

    /// <summary>
    /// Возвращает только видео-контейнеры из очереди файлов.
    /// Аудио и субтитры обрабатываются как сопутствующие файлы вместе с видео.
    /// </summary>
    public override List<FileQueueItem> GetProcessableFiles(List<FileQueueItem> allFiles)
    {
        return [.. allFiles
            .Where(f => AppConstants.VideoContainers.Contains(
                Path.GetExtension(f.FilePath).ToLowerInvariant()))];
    }

    /// <summary>
    /// Асинхронное выполнение сборки MKV для одного файла.
    /// Если переданный файл не является видеофайлом (например, аудио или субтитры), он пропускается,
    /// так как его обработка происходит совместно с соответствующим видеофайлом.
    /// </summary>
    public override async Task<ExecutionResult> ExecuteSingleAsync(
        string filePath,
        Dictionary<string, object> settings,
        string? outputPath,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (IsCancellationRequested(cancellationToken))
        {
            return ExecutionResult.Cancelled(
                context,
                new[] { "Обработка отменена до запуска элемента." },
                errorCode: "cancelled-before-start",
                cleanupState: CleanupState.NotStarted);
        }
        List<string> results = [];

        string ext = Path.GetExtension(filePath).ToLowerInvariant();

        // 1. Проверяем, является ли текущий файл видео-контейнером.
        // Если это сопутствующий аудиофайл или файл субтитров, мы его пропускаем.
        if (!AppConstants.VideoContainers.Contains(ext))
        {
            return BuildCompanionSkipResult(filePath, results, progressCallback, fileIndex, totalCount, context);
        }

        string stem = Path.GetFileNameWithoutExtension(filePath);

        _logService.Write("script.mkv_assembly.started", LogLevel.Debug, LogStatus.Running, $"Начата сборка контейнера MKV для видеофайла '{LogProps.FileName(filePath)}'", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)));

        // 2. Извлекаем пользовательские настройки
        (string subsFullTitle, string subsSignsTitle, bool cleanTracks, bool positionBeforeBuiltin) = ReadMuxSettings(settings);

        // 3. Сопутствующие аудио- и субтитровые файлы строго из очереди пользователя.
        (List<(string Path, bool ExplicitMain, string? ManualTitle)> audioCandidates,
         List<(string Path, MuxSubsRole Role)> subsTracks) = CollectQueueSources(filePath, stem);

        List<string> audioPaths = [.. audioCandidates.Select(c => c.Path)];
        List<string> subsPaths = [.. subsTracks.Select(t => t.Path)];

        LogDetectedSources(audioPaths, subsTracks, subsPaths, cleanTracks);

        // 4. Формирование путей назначения и проверка перезаписи
        (string finalOutputFile, bool isMp4, bool overwrite) = ResolveTargetFile(filePath, outputPath, settings);

        // 5. Проверка существования выходного файла при отключенной перезаписи
        if (File.Exists(finalOutputFile) && !overwrite)
        {
            return BuildOutputExistsResult(filePath, finalOutputFile, results, progressCallback, fileIndex, totalCount, context);
        }

        // 5a. Обработка сборки контейнера MP4 (несколько внешних дорожек)
        if (isMp4)
        {
            return await AssembleMp4Async(
                filePath,
                stem,
                finalOutputFile,
                audioPaths,
                subsPaths,
                cleanTracks,
                overwrite,
                results,
                progressCallback,
                fileIndex,
                totalCount,
                context,
                cancellationToken);
        }

        // 6. Формирование аргументов входных файлов для mkvmerge
        List<MkvInputSource> mkvInputs = await BuildMkvInputsAsync(
            filePath,
            stem,
            settings,
            cleanTracks,
            audioPaths,
            audioCandidates,
            subsTracks,
            subsPaths,
            subsSignsTitle,
            subsFullTitle,
            cancellationToken);

        // Вызов кастомного порядка дорожек, если требуется
        List<string>? extraArgs = await BuildTrackOrderAsync(
            filePath,
            audioPaths,
            subsPaths,
            cleanTracks,
            positionBeforeBuiltin,
            cancellationToken);

        // 7. Запуск процесса сборки через MkvmergeRunner с мониторингом отмены
        progressCallback(fileIndex, totalCount, $"Сборка MKV: {stem}...", 0.0);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, cancellationToken);

        ProcessResult? success = null;
        try
        {
            success = await _mkvmergeRunner.RunAsync(
                finalOutputFile,
                mkvInputs,
                title: stem,
                extraArgs: extraArgs,
                onProgress: progress =>
                {
                    progressCallback(fileIndex, totalCount, $"Сборка MKV | {progress:F1}%", progress);
                },
                cancellationToken: cts.Token
            );
        }
        catch (System.Exception ex)
        {
            string runErr = $"❌ Критическая ошибка при сборке MKV для '{stem}': {ex.Message}";
            _logService.Write("script.mkv_assembly.mkv_failed", LogLevel.Error, LogStatus.Failed, $"Сборка контейнера MKV для '{stem}' не выполнена", ex, Name, properties: LogProps.Create("ErrorCode", "MKV_ASSEMBLY_FAILED").With("Container", "mkv").With("Retryable", true));
            results.Add(runErr);
        }

        // 8. Обработка завершения и отмены операции
        if (IsCancelled)
        {
            CleanupIfCancelled(finalOutputFile);
            string cancelMsg = $"⚠ Сборка отменена пользователем: {Path.GetFileName(finalOutputFile)}";
            _logService.Write("script.mkv_assembly.cancelled", LogLevel.Info, LogStatus.Cancelled, cancelMsg, source: Name, properties: LogProps.Create("Reason", "UserRequested").With("CleanupState", "NotStarted"));
            results.Add(cancelMsg);
            return ExecutionResult.Cancelled(
                context,
                results,
                errorCode: "cancelled",
                outputFile: finalOutputFile,
                outputExists: File.Exists(finalOutputFile),
                cleanupState: CleanupState.Completed);
        }

        bool mkvOutputReady = success?.IsSuccess == true && File.Exists(finalOutputFile);
        ExecutionResult? outcomeFailure = await ReportAssemblyOutcomeAsync(
            mkvOutputReady,
            finalOutputFile,
            filePath,
            stem,
            results,
            progressCallback,
            fileIndex,
            totalCount,
            context);

        if (outcomeFailure is not null)
        {
            return outcomeFailure;
        }

        if (mkvOutputReady)
        {
            return ExecutionResult.Succeeded(
                context,
                results,
                outputFile: finalOutputFile,
                outputExists: true);
        }
        return ExecutionResult.Failed(
            context,
            results,
            errorCode: "output-missing",
            outputFile: finalOutputFile,
            outputExists: File.Exists(finalOutputFile),
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Формирует пропуск сопутствующего файла: его обрабатывает сборка вместе с видео.
    /// </summary>
    private ExecutionResult BuildCompanionSkipResult(
        string filePath,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        string skipMsg = $"[Сборка MKV] Пропуск сопутствующего файла (обрабатывается вместе с видео): '{Path.GetFileName(filePath)}'";
        _logService.Write("script.mkv_assembly.skipped", LogLevel.Info, LogStatus.Skipped, skipMsg, source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)));
        progressCallback(fileIndex, totalCount, $"Пропуск (сопутствующий файл): {Path.GetFileName(filePath)}", 100.0);
        results.Add($"⏭ ПРОПУСК (сопутствующий файл): {Path.GetFileName(filePath)}");
        return ExecutionResult.Skipped(
            context,
            results,
            errorCode: "companion-file");
    }

    /// <summary>
    /// Читает настройки сборки и разово мигрирует старые значения заголовков субтитров.
    /// </summary>
    private (string SubsFullTitle, string SubsSignsTitle, bool CleanTracks, bool PositionBeforeBuiltin) ReadMuxSettings(
        Dictionary<string, object> settings)
    {
        string subsFullTitle = GetSettingValue(settings, "subs_full_title", "Субтитры");
        string subsSignsTitle = GetSettingValue(settings, "subs_signs_title", "Надписи");
        // Разовая миграция со старых дефолтов ("Полные" / "[Надписи]"): если пользователь
        // значение не менял, подменяем новым и сохраняем, иначе старые дефолты из файла
        // настроек перекрывали бы новые.
        subsFullTitle = MigrateSubsTitle("subs_full_title", subsFullTitle, "Полные", "Субтитры");
        subsSignsTitle = MigrateSubsTitle("subs_signs_title", subsSignsTitle, "[Надписи]", "Надписи");
        bool cleanTracks = GetSettingValue(settings, "clean_tracks", true);
        bool positionBeforeBuiltin = GetSettingValue(settings, "position_before_builtin", false);

        return (subsFullTitle, subsSignsTitle, cleanTracks, positionBeforeBuiltin);
    }

    /// <summary>
    /// Ищет сопутствующие аудио- и субтитровые файлы в очереди пользователя и сортирует их.
    /// </summary>
    private (List<(string Path, bool ExplicitMain, string? ManualTitle)> Audio,
             List<(string Path, MuxSubsRole Role)> Subs) CollectQueueSources(
        string filePath,
        string stem)
    {
        // Имя файла — главный источник правды: точное совпадение либо префикс через разделитель
        // (например, "video.dub.mka", "video.en.srt", "video.signs.ass"). К одному видео привязывается N дорожек.
        // Ручная привязка через дроп-зону (MuxPinnedStem) имеет приоритет над автосопоставлением.
        // Роль субтитров (полные/надписи/прочие) определяется суффиксом через MuxTrackTyper.
        // Основная аудиодорожка — явно помеченная (зона "RU Аудио (Осн.)") или первая по имени.
        List<(string Path, bool ExplicitMain, string? ManualTitle)> audioCandidates = [];
        List<(string Path, MuxSubsRole Role)> subsTracks = [];

        foreach (var queueItem in FilesQueue)
        {
            if (queueItem.FilePath == filePath)
            {
                continue; // Пропускаем сам видеофайл
            }

            string qExt = Path.GetExtension(queueItem.FilePath).ToLowerInvariant();
            string qStem = Path.GetFileNameWithoutExtension(queueItem.FilePath);

            if (!MuxGroupMatcher.BelongsToVideo(stem, qStem, queueItem.MuxPinnedStem))
            {
                continue;
            }

            if (AppConstants.AudioContainers.Contains(qExt) || AppConstants.AudioStreams.Contains(qExt))
            {
                if (!audioCandidates.Any(c => string.Equals(c.Path, queueItem.FilePath, StringComparison.OrdinalIgnoreCase)))
                {
                    audioCandidates.Add((queueItem.FilePath, queueItem.MuxAudioMain, queueItem.MuxAudioTitle));
                }
            }
            else if (AppConstants.SubtitleExtensions.Contains(qExt))
            {
                if (!subsTracks.Any(t => string.Equals(t.Path, queueItem.FilePath, StringComparison.OrdinalIgnoreCase)))
                {
                    subsTracks.Add((queueItem.FilePath, MuxTrackTyper.ResolveSubsRole(stem, qStem, queueItem.MuxRoleOverride)));
                }
            }
        }

        // Основная дорожка идёт первой; остальные сортируются по имени.
        audioCandidates.Sort((left, right) =>
        {
            int mainCmp = (left.ExplicitMain ? 0 : 1).CompareTo(right.ExplicitMain ? 0 : 1);
            return mainCmp != 0 ? mainCmp : StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
        });
        subsTracks.Sort((left, right) =>
        {
            int roleCmp = MuxTrackTyper.GetRoleOrder(left.Role).CompareTo(MuxTrackTyper.GetRoleOrder(right.Role));
            return roleCmp != 0 ? roleCmp : StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
        });

        return (audioCandidates, subsTracks);
    }

    /// <summary>
    /// Пишет в журнал найденные сопутствующие дорожки и выбранный режим сборки.
    /// </summary>
    private void LogDetectedSources(
        List<string> audioPaths,
        List<(string Path, MuxSubsRole Role)> subsTracks,
        List<string> subsPaths,
        bool cleanTracks)
    {
        foreach (string found in audioPaths)
        {
            _logService.Write("script.mkv_assembly.audio_detected", LogLevel.Debug, LogStatus.Succeeded, "Сопутствующий аудиофайл найден в очереди", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(found)).With("Stage", "audio"));
        }
        foreach (var (subsPath, role) in subsTracks)
        {
            _logService.Write("script.mkv_assembly.subtitles_detected", LogLevel.Debug, LogStatus.Succeeded, $"Сопутствующий файл субтитров найден в очереди ({MuxTrackTyper.GetRoleLabel(role)})", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(subsPath)).With("Stage", "subtitles"));
        }

        _logService.Write("script.mkv_assembly.mode_resolved", LogLevel.Debug, LogStatus.Succeeded, $"Режим сборки определён: {(cleanTracks ? "только выбранные дорожки" : "встроенные дорожки сохраняются")}, внешних аудио: {audioPaths.Count}, субтитров: {subsPaths.Count}", source: Name, properties: LogProps.Create("Count", audioPaths.Count).With("Total", subsPaths.Count).With("Stage", "mode"));
    }

    /// <summary>
    /// Вычисляет итоговый путь сборки, формат контейнера и признак перезаписи.
    /// </summary>
    private (string FinalOutputFile, bool IsMp4, bool Overwrite) ResolveTargetFile(
        string filePath,
        string? outputPath,
        Dictionary<string, object> settings)
    {
        string stem = Path.GetFileNameWithoutExtension(filePath);
        string directory = Path.GetDirectoryName(filePath) ?? string.Empty;

        string containerChoice = GetSettingValue(settings, "output_container", "MKV");
        bool isMp4 = containerChoice.Equals("MP4", StringComparison.OrdinalIgnoreCase);
        string targetExt = isMp4 ? ".mp4" : ".mkv";

        string targetDir = string.IsNullOrEmpty(outputPath)
            ? directory
            : outputPath;

        string targetFile = Path.Combine(targetDir, $"{stem}{targetExt}");
        string finalOutputFile = GetSafeOutputPath(filePath, targetFile, settings);

        bool overwrite = _settingsManager.GetSetting("General", "OverwriteExisting", false);

        return (finalOutputFile, isMp4, overwrite);
    }

    /// <summary>
    /// Формирует пропуск, когда выходной файл уже существует и перезапись выключена.
    /// </summary>
    private ExecutionResult BuildOutputExistsResult(
        string filePath,
        string finalOutputFile,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        string skipExist = $"⏭ ПРОПУСК (файл существует): {Path.GetFileName(finalOutputFile)}";
        _logService.Write("script.mkv_assembly.output_exists", LogLevel.Info, LogStatus.Skipped, skipExist, source: Name, properties: LogProps.Create("OutputName", LogProps.FileName(filePath)).With("ArtifactExists", true));
        progressCallback(fileIndex, totalCount, $"Пропуск (существует): {Path.GetFileName(finalOutputFile)}", 100.0);
        results.Add(skipExist);
        return ExecutionResult.Skipped(
            context,
            results,
            errorCode: "output-exists",
            outputFile: finalOutputFile,
            outputExists: true);
    }

    /// <summary>
    /// Собирает контейнер MP4 внешними дорожками через FFmpeg и возвращает итог операции.
    /// </summary>
    private async Task<ExecutionResult> AssembleMp4Async(
        string filePath,
        string stem,
        string finalOutputFile,
        List<string> audioPaths,
        List<string> subsPaths,
        bool cleanTracks,
        bool overwrite,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context,
        CancellationToken cancellationToken)
    {
        List<string> mp4AudioPaths = [];
        List<string> mp4SubsPaths = [];
        int skippedExternal = FilterMp4Inputs(filePath, audioPaths, subsPaths, results, mp4AudioPaths, mp4SubsPaths);

        progressCallback(fileIndex, totalCount, $"Сборка MP4: {stem}...", 0.0);

        using var ctsMp4 = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, cancellationToken);

        ProcessResult? mp4Success = null;
        try
        {
            mp4Success = await _ffmpegRunner.RunAsync(
                inputPath: filePath,
                outputPath: finalOutputFile,
                extraArgs: BuildMp4Arguments(mp4AudioPaths, mp4SubsPaths, cleanTracks),
                overwrite: overwrite,
                onProgress: progress =>
                {
                    progressCallback(fileIndex, totalCount, $"Сборка MP4 | {progress.Percent:F1}%", progress.Percent);
                },
                cancellationToken: ctsMp4.Token
            );
        }
        catch (System.Exception ex)
        {
            string runErr = $"❌ Ошибка при сборке MP4 для '{stem}': {ex.Message}";
            _logService.Write("script.mkv_assembly.mp4_failed", LogLevel.Error, LogStatus.Failed, $"Сборка контейнера MP4 для '{stem}' не выполнена", ex, Name, properties: LogProps.Create("ErrorCode", "MP4_ASSEMBLY_FAILED").With("Container", "mp4").With("Retryable", true));
            results.Add(runErr);
        }

        if (IsCancelled)
        {
            CleanupIfCancelled(finalOutputFile);
            string cancelMsg = $"⚠ Сборка отменена пользователем: {Path.GetFileName(finalOutputFile)}";
            _logService.Write("script.mkv_assembly.cancelled", LogLevel.Info, LogStatus.Cancelled, cancelMsg, source: Name, properties: LogProps.Create("Reason", "UserRequested").With("CleanupState", "NotStarted"));
            results.Add(cancelMsg);
            return ExecutionResult.Cancelled(
                context,
                results,
                errorCode: "cancelled",
                outputFile: finalOutputFile,
                outputExists: File.Exists(finalOutputFile),
                cleanupState: CleanupState.Completed);
        }

        bool mp4OutputReady = mp4Success?.IsSuccess == true && File.Exists(finalOutputFile);
        if (mp4OutputReady)
        {
            progressCallback(fileIndex, totalCount, "Сборка завершена!", 100.0);
            string successMsg = $"✅ Собран контейнер MP4: {Path.GetFileName(finalOutputFile)}";
            _logService.Write("script.mkv_assembly.completed", LogLevel.Info, LogStatus.Succeeded, successMsg, source: Name, properties: LogProps.Create("OutputName", LogProps.FileName(filePath)).With("Verified", true));
            results.Add(successMsg);
        }
        else
        {
            await CleanupFailedOutputFileAsync(finalOutputFile);
            string failMsg = $"❌ Ошибка сборки MP4-файла: {Path.GetFileName(finalOutputFile)}";
            _logService.Write("script.mkv_assembly.failed", LogLevel.Error, LogStatus.Failed, failMsg, source: Name, properties: LogProps.Create("ErrorCode", "MKV_ASSEMBLY_FAILED").With("InputName", LogProps.FileName(filePath)).With("Retryable", true));
            results.Add(failMsg);
        }

        if (mp4OutputReady)
        {
            return skippedExternal > 0
                ? ExecutionResult.PartiallySucceeded(
                    context,
                    results,
                    errorCode: "external-inputs-skipped",
                    outputFile: finalOutputFile,
                    outputExists: true,
                    cleanupState: CleanupState.Partial)
                : ExecutionResult.Succeeded(
                    context,
                    results,
                    outputFile: finalOutputFile,
                    outputExists: true);
        }
        return ExecutionResult.Failed(
            context,
            results,
            errorCode: "output-missing",
            outputFile: finalOutputFile,
            outputExists: File.Exists(finalOutputFile),
            cleanupState: CleanupState.Completed);
    }

    /// <summary>
    /// Отбрасывает внешние входы, которые контейнер MP4 не принимает, и возвращает число пропущенных.
    /// </summary>
    private int FilterMp4Inputs(
        string filePath,
        List<string> audioPaths,
        List<string> subsPaths,
        List<string> results,
        List<string> mp4AudioPaths,
        List<string> mp4SubsPaths)
    {
        int skippedExternal = 0;
        foreach (string candidate in audioPaths)
        {
            string aExt = Path.GetExtension(candidate).ToLowerInvariant();
            if (aExt == ".flac" || aExt == ".thd" || aExt == ".truehd" || aExt == ".dts" || aExt == ".dtshd")
            {
                string warnAudio = $"⚠ [Сборка MP4] Внешний аудиофайл '{Path.GetFileName(candidate)}' имеет формат {aExt.TrimStart('.').ToUpperInvariant()}, который не поддерживается контейнером MP4, и будет пропущен.";
                _logService.Write("script.mkv_assembly.audio_warning", LogLevel.Warning, LogStatus.PartiallySucceeded, warnAudio, source: Name, properties: LogProps.Create("ErrorCode", "MUX_AUDIO_WARNING").With("InputName", LogProps.FileName(filePath)));
                results.Add(warnAudio);
                skippedExternal++;
                continue;
            }
            mp4AudioPaths.Add(candidate);
        }

        foreach (string candidate in subsPaths)
        {
            string sExt = Path.GetExtension(candidate).ToLowerInvariant();
            if (sExt == ".ass" || sExt == ".ssa")
            {
                string warnSub = $"⚠ [Сборка MP4] Субтитры формата ASS/SSA ({Path.GetFileName(candidate)}) не поддерживаются контейнером MP4 и будут пропущены.";
                _logService.Write("script.mkv_assembly.subtitles_warning", LogLevel.Warning, LogStatus.PartiallySucceeded, warnSub, source: Name, properties: LogProps.Create("ErrorCode", "MUX_SUBTITLES_WARNING").With("InputName", LogProps.FileName(filePath)));
                results.Add(warnSub);
                skippedExternal++;
                continue;
            }
            mp4SubsPaths.Add(candidate);
        }

        return skippedExternal;
    }

    /// <summary>
    /// Собирает аргументы FFmpeg для MP4: внешние входы, маппинг дорожек и mov_text для субтитров.
    /// </summary>
    private static List<string> BuildMp4Arguments(
        List<string> mp4AudioPaths,
        List<string> mp4SubsPaths,
        bool cleanTracks)
    {
        // Внешние входы перечисляются после входа 0 (видео) в порядке: аудио, затем субтитры.
        List<string> mp4InputArgs = [];
        foreach (string externalAudio in mp4AudioPaths)
        {
            mp4InputArgs.AddRange((string[])["-i", $"\"{externalAudio}\""]);
        }
        foreach (string externalSubs in mp4SubsPaths)
        {
            mp4InputArgs.AddRange((string[])["-i", $"\"{externalSubs}\""]);
        }

        List<string> extraArgsMp4 = [.. mp4InputArgs, "-c", "copy", "-movflags", "+faststart"];
        extraArgsMp4.Add("-map");
        extraArgsMp4.Add("0:v");

        if (mp4AudioPaths.Count > 0)
        {
            for (int i = 0; i < mp4AudioPaths.Count; i++)
            {
                extraArgsMp4.Add("-map");
                extraArgsMp4.Add($"{1 + i}:a");
            }
        }
        else if (!cleanTracks)
        {
            extraArgsMp4.Add("-map");
            extraArgsMp4.Add("0:a?");
        }

        if (mp4SubsPaths.Count > 0)
        {
            int subsInputIdx = 1 + mp4AudioPaths.Count;
            for (int i = 0; i < mp4SubsPaths.Count; i++)
            {
                extraArgsMp4.Add("-map");
                extraArgsMp4.Add($"{subsInputIdx + i}:s");
            }
            extraArgsMp4.Add("-c:s");
            extraArgsMp4.Add("mov_text");
        }
        else if (!cleanTracks)
        {
            extraArgsMp4.Add("-sn");
        }

        return extraArgsMp4;
    }

    /// <summary>
    /// Формирует входы mkvmerge: видео, внешние аудиодорожки и субтитры.
    /// </summary>
    private async Task<List<MkvInputSource>> BuildMkvInputsAsync(
        string filePath,
        string stem,
        Dictionary<string, object> settings,
        bool cleanTracks,
        List<string> audioPaths,
        List<(string Path, bool ExplicitMain, string? ManualTitle)> audioCandidates,
        List<(string Path, MuxSubsRole Role)> subsTracks,
        List<string> subsPaths,
        string subsSignsTitle,
        string subsFullTitle,
        CancellationToken cancellationToken)
    {
        List<MkvInputSource> mkvInputs = [];

        // Настройка видео-источника
        List<string> videoArgs = [];
        if (cleanTracks)
        {
            if (audioPaths.Count > 0)
            {
                videoArgs.Add("--no-audio");
            }
            if (subsPaths.Count > 0)
            {
                videoArgs.Add("--no-subtitles");
            }
            videoArgs.Add("--no-global-tags");
            videoArgs.Add("--no-track-tags");
        }
        mkvInputs.Add(new MkvInputSource(filePath, videoArgs));

        await AddAudioInputsAsync(
            mkvInputs,
            stem,
            settings,
            audioPaths,
            audioCandidates,
            cancellationToken);

        await AddSubtitleInputsAsync(
            mkvInputs,
            filePath,
            subsTracks,
            subsSignsTitle,
            subsFullTitle,
            cancellationToken);

        return mkvInputs;
    }

    /// <summary>
    /// Добавляет внешние аудио-источники с заголовками и флагами default/forced.
    /// </summary>
    private async Task AddAudioInputsAsync(
        List<MkvInputSource> mkvInputs,
        string stem,
        Dictionary<string, object> settings,
        List<string> audioPaths,
        List<(string Path, bool ExplicitMain, string? ManualTitle)> audioCandidates,
        CancellationToken cancellationToken)
    {
        // Первая дорожка — основная (зона "RU Аудио (Осн.)" или первая по имени):
        // флаги default/forced. Язык всех внешних дорожек — русский.
        // Приоритет заголовка: ручной из диалога дропа, затем заголовок по умолчанию
        // из настроек, затем заголовок из метаданных файла, затем различающаяся часть имени.
        string defaultAudioTitle = SanitizeTrackTitle(GetSettingValue(settings, "audio_title_default", string.Empty));
        for (int i = 0; i < audioPaths.Count; i++)
        {
            bool isMain = i == 0;
            string audioStem = Path.GetFileNameWithoutExtension(audioPaths[i]);
            string manualTitle = SanitizeTrackTitle(audioCandidates[i].ManualTitle);
            string embeddedTitle = await GetEmbeddedAudioTitleAsync(audioPaths[i], cancellationToken);
            string audioTitle = !string.IsNullOrWhiteSpace(manualTitle)
                ? manualTitle
                : !string.IsNullOrWhiteSpace(defaultAudioTitle)
                    ? defaultAudioTitle
                    : !string.IsNullOrWhiteSpace(embeddedTitle)
                        ? embeddedTitle
                        : MuxTrackTyper.InferTrackTitle(stem, audioStem);
            if (!string.IsNullOrWhiteSpace(manualTitle) || !string.IsNullOrWhiteSpace(defaultAudioTitle))
            {
                _logService.Write("script.mkv_assembly.audio_title_applied", LogLevel.Debug, LogStatus.Succeeded, $"Заголовок аудиодорожки задан вручную: '{LogProps.FileName(audioPaths[i])}'", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(audioPaths[i])).With("Value", audioTitle));
            }

            var audioArgs = new List<string>
            {
                "--audio-tracks", "0",
                "--language", "0:rus",
                "--default-track", isMain ? "0:yes" : "0:no",
                "--forced-display-flag", isMain ? "0:yes" : "0:no"
            };
            if (!string.IsNullOrWhiteSpace(audioTitle))
            {
                // Сырой заголовок без ручных кавычек: квотирование выполняет CliArgument в раннере.
                audioArgs.AddRange((string[])["--track-name", $"0:{audioTitle}"]);
            }
            mkvInputs.Add(new MkvInputSource(audioPaths[i], audioArgs));
        }
    }

    /// <summary>
    /// Добавляет внешние источники субтитров, разрешая дубли заголовков числовым суффиксом.
    /// </summary>
    private async Task AddSubtitleInputsAsync(
        List<MkvInputSource> mkvInputs,
        string filePath,
        List<(string Path, MuxSubsRole Role)> subsTracks,
        string subsSignsTitle,
        string subsFullTitle,
        CancellationToken cancellationToken)
    {
        // Порядок: надписи, полные, прочие. Флаги default/forced получают надписи
        // (первые из них), остальные дорожки добавляются без флагов.
        // Надписи получают отдельный заголовок из настроек.
        // Дубли заголовков разрешаются по образцу №62: занятый заголовок уходит
        // с числовым суффиксом (_1, _2), существующая дорожка не перезаписывается.
        var usedSubsTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (subsTracks.Count > 0)
        {
            try
            {
                var probedStructure = await _mediaProbeService.ProbeAsync(filePath, cancellationToken);
                if (probedStructure != null)
                {
                    foreach (var probedTrack in probedStructure.Tracks)
                    {
                        if (probedTrack.TrackType.Equals("subtitles", StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(probedTrack.Name))
                        {
                            usedSubsTitles.Add(probedTrack.Name.Trim());
                        }
                    }
                }
            }
            catch (System.Exception ex)
            {
                _logService.Write(
                    "script.mkv_assembly.subs_probe_failed",
                    LogLevel.Debug,
                    LogStatus.Skipped,
                    "Встроенные заголовки субтитров не прочитаны, контроль дублей идёт только по добавляемым дорожкам",
                    ex,
                    Name,
                    properties: LogProps
                        .Create("InputName", LogProps.FileName(filePath))
                        .With("ErrorCode", "SUBS_TITLES_PROBE_FAILED"));
            }
        }

        bool signsDefaultAssigned = false;
        for (int i = 0; i < subsTracks.Count; i++)
        {
            bool isSignsDefault = subsTracks[i].Role == MuxSubsRole.Signs && !signsDefaultAssigned;
            if (subsTracks[i].Role == MuxSubsRole.Signs)
            {
                signsDefaultAssigned = true;
            }
            string requestedTitle = subsTracks[i].Role == MuxSubsRole.Signs ? subsSignsTitle : subsFullTitle;
            // Сырое значение без санитизации (ишью #85): кавычки держит CliArgument,
            // здесь только разрешение дублей по образцу №62.
            string trackTitle = ResolveUniqueSubsTitleRaw(requestedTitle, usedSubsTitles);
            if (!string.IsNullOrEmpty(trackTitle))
            {
                usedSubsTitles.Add(trackTitle);
            }
            if (!trackTitle.Equals(requestedTitle ?? string.Empty, StringComparison.Ordinal))
            {
                _logService.Write(
                    "script.mkv_assembly.subs_title_conflict",
                    LogLevel.Warning,
                    LogStatus.Changed,
                    $"Дорожка субтитров с заголовком '{requestedTitle}' уже есть в сборке, применён заголовок '{trackTitle}'",
                    source: Name,
                    properties: LogProps
                        .Create("Key", subsTracks[i].Role == MuxSubsRole.Signs ? "subs_signs_title" : "subs_full_title")
                        .With("Value", trackTitle)
                        .With("OutputName", LogProps.FileName(filePath)));
            }
            var subsArgs = new List<string>
            {
                "--subtitle-tracks", "0",
                "--language", "0:rus",
                "--default-track", isSignsDefault ? "0:yes" : "0:no",
                "--forced-display-flag", isSignsDefault ? "0:yes" : "0:no"
            };
            if (!string.IsNullOrWhiteSpace(trackTitle))
            {
                // Сырой заголовок без ручных кавычек: квотирование выполняет CliArgument в раннере.
                subsArgs.AddRange((string[])["--track-name", $"0:{trackTitle}"]);
            }
            mkvInputs.Add(new MkvInputSource(subsTracks[i].Path, subsArgs));
        }
    }

    /// <summary>
    /// Строит пользовательский порядок дорожек, когда встроенные дорожки сохраняются.
    /// </summary>
    private async Task<List<string>?> BuildTrackOrderAsync(
        string filePath,
        List<string> audioPaths,
        List<string> subsPaths,
        bool cleanTracks,
        bool positionBeforeBuiltin,
        CancellationToken cancellationToken)
    {
        List<string>? extraArgs = null;
        if (!cleanTracks && (audioPaths.Count > 0 || subsPaths.Count > 0))
        {
            try
            {
                var mediaStructure = await _mediaProbeService.ProbeAsync(filePath, cancellationToken);
                if (mediaStructure != null)
                {
                    List<string> orderParts = [];
                    var videoTrack = mediaStructure.Tracks.FirstOrDefault(t => t.TrackType.Equals("video", System.StringComparison.OrdinalIgnoreCase));
                    if (videoTrack != null)
                    {
                        orderParts.Add($"0:{videoTrack.TrackId}");
                    }

                    int nextInputIdx = 1;

                    // Если новые дорожки позиционируются ПЕРЕД встроенными
                    if (positionBeforeBuiltin)
                    {
                        for (int audioIdx = 0; audioIdx < audioPaths.Count; audioIdx++)
                        {
                            orderParts.Add($"{nextInputIdx}:0");
                            nextInputIdx++;
                        }
                        for (int subsIdx = 0; subsIdx < subsPaths.Count; subsIdx++)
                        {
                            orderParts.Add($"{nextInputIdx}:0");
                            nextInputIdx++;
                        }
                    }

                    // Добавляем все остальные встроенные дорожки
                    foreach (var track in mediaStructure.Tracks)
                    {
                        if (videoTrack != null && track.TrackId == videoTrack.TrackId)
                        {
                            continue; // Видео уже добавлено первым
                        }
                        orderParts.Add($"0:{track.TrackId}");
                    }

                    // Если новые дорожки позиционируются ПОСЛЕ встроенных (по умолчанию)
                    if (!positionBeforeBuiltin)
                    {
                        for (int audioIdx = 0; audioIdx < audioPaths.Count; audioIdx++)
                        {
                            orderParts.Add($"{nextInputIdx}:0");
                            nextInputIdx++;
                        }
                        for (int subsIdx = 0; subsIdx < subsPaths.Count; subsIdx++)
                        {
                            orderParts.Add($"{nextInputIdx}:0");
                            nextInputIdx++;
                        }
                    }

                    extraArgs =
                    [
                        "--track-order",
                        string.Join(",", orderParts)
                    ];
                    _logService.Write("script.mkv_assembly.track_order", LogLevel.Debug, LogStatus.Succeeded, "Сформирован пользовательский порядок дорожек для сборки", source: Name, properties: LogProps.Create("Count", orderParts.Count).With("ArgumentCount", orderParts.Count));
                }
            }
            catch (System.Exception ex)
            {
                _logService.Write("script.mkv_assembly.track_order_failed", LogLevel.Warning, LogStatus.PartiallySucceeded, "Порядок дорожек для сборки не построен, применён порядок по умолчанию", ex, Name, properties: LogProps.Create("ErrorCode", "TRACK_ORDER_FAILED"));
            }
        }

        return extraArgs;
    }

    /// <summary>
    /// Пишет итог сборки MKV и возвращает результат с ошибкой, если он возник при записи итога.
    /// </summary>
    private async Task<ExecutionResult?> ReportAssemblyOutcomeAsync(
        bool mkvOutputReady,
        string finalOutputFile,
        string filePath,
        string stem,
        List<string> results,
        ScriptProgressCallback progressCallback,
        int fileIndex,
        int totalCount,
        ExecutionContext context)
    {
        try
        {
            if (mkvOutputReady)
            {
                progressCallback(fileIndex, totalCount, "Сборка завершена!", 100.0);
                string successMsg = $"✅ Собран контейнер MKV: {Path.GetFileName(finalOutputFile)}";
                _logService.Write("script.mkv_assembly.completed", LogLevel.Info, LogStatus.Succeeded, successMsg, source: Name, properties: LogProps.Create("OutputName", LogProps.FileName(filePath)).With("Verified", true));
                results.Add(successMsg);
            }
            else
            {
                await CleanupFailedOutputFileAsync(finalOutputFile);
                string failMsg = $"❌ Ошибка сборки MKV-файла: {Path.GetFileName(finalOutputFile)}";
                _logService.Write("script.mkv_assembly.failed", LogLevel.Error, LogStatus.Failed, failMsg, source: Name, properties: LogProps.Create("ErrorCode", "MKV_ASSEMBLY_FAILED").With("InputName", LogProps.FileName(filePath)).With("Retryable", true));
                results.Add(failMsg);
            }
        }
        catch (System.Exception ex)
        {
            await CleanupFailedOutputFileAsync(finalOutputFile);
            string errorMsg = $"❌ Ошибка выполнения скрипта для {Path.GetFileName(filePath)}";
            results.Add(errorMsg);
            _logService.Write("script.mkv_assembly.failed", LogLevel.Error, LogStatus.Failed, $"Сборка контейнера MKV для '{stem}' не выполнена", ex, Name, properties: LogProps.Create("ErrorCode", "MKV_ASSEMBLY_FAILED").With("Retryable", true));
            return ExecutionResult.FromException(
                context,
                ex,
                results,
                errorCode: "assembly-exception",
                outputFile: finalOutputFile,
                outputExists: File.Exists(finalOutputFile),
                cleanupState: CleanupState.Completed);
        }

        return null;
    }


    /// <summary>
    /// Разово мигрирует заголовок субтитров со старого значения по умолчанию на новое,
    /// если пользователь его не менял. Возвращает действующее значение.
    /// </summary>
    private string MigrateSubsTitle(string key, string current, string oldDefault, string newDefault)
    {
        if (!current.Equals(oldDefault, StringComparison.Ordinal))
        {
            return current;
        }

        try
        {
            string groupName = _settingsManager.GetSafeGroupName(Name);
            _settingsManager.SetSetting(groupName, key, newDefault);
        }
        catch (System.Exception ex)
        {
            _logService.Write("script.mkv_assembly.setting_migration_failed", LogLevel.Warning, LogStatus.PartiallySucceeded, $"Настройка '{LogRedactor.CompactSafeToken(key)}' не перенесена, применено значение по умолчанию", ex, Name, properties: LogProps.Create("ErrorCode", "SETTING_MIGRATION_FAILED").With("Key", LogRedactor.CompactSafeToken(key)));
        }

        return newDefault;
    }

    /// <summary>
    /// Чистит ручной заголовок дорожки: обрезка пробелов и замена кавычек на апострофы.
    /// Центральное квотирование выполняет CliArgument в раннере, замена оставлена
    /// для читаемости заголовков в плеерах. Пустой вход даёт пустую строку.
    /// </summary>
    private static string SanitizeTrackTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        return title.Trim().Replace("\"", "'", StringComparison.Ordinal);
    }

    /// <summary>
    /// Подбирает свободный заголовок дорожки субтитров по образцу №62, но без санитизации:
    /// заголовки сборки передаются сырыми (ишью #85, кавычки экранирует CliArgument).
    /// При совпадении с занятым добавляет числовой суффикс вида «_1», «_2».
    /// Сравнение без учёта регистра. Пустой вход даёт пустую строку.
    /// </summary>
    /// <param name="desiredTitle">Запрошенный заголовок дорожки субтитров.</param>
    /// <param name="taken">Занятые заголовки (встроенные и уже назначенные).</param>
    /// <returns>Исходный заголовок либо заголовок с числовым суффиксом.</returns>
    private static string ResolveUniqueSubsTitleRaw(string? desiredTitle, HashSet<string> taken)
    {
        if (string.IsNullOrEmpty(desiredTitle))
        {
            return string.Empty;
        }

        if (!taken.Contains(desiredTitle))
        {
            return desiredTitle;
        }

        int counter = 1;
        string candidate;
        do
        {
            candidate = $"{desiredTitle}_{counter.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            counter++;
        }
        while (taken.Contains(candidate));

        return candidate;
    }

    /// <summary>
    /// Извлекает заголовок первой аудиодорожки из метаданных файла (поле Title/Name).
    /// При отсутствии метаданных или ошибке пробы возвращает пустую строку —
    /// вызывающий код использует заголовок из имени файла.
    /// Кавычки заменяются апострофами для читаемости, квотирование — за CliArgument.
    /// </summary>
    private async Task<string> GetEmbeddedAudioTitleAsync(string audioPath, CancellationToken cancellationToken = default)
    {
        try
        {
            var structure = await _mediaProbeService.ProbeAsync(audioPath, cancellationToken);
            var track = structure?.Tracks.FirstOrDefault(t => t.TrackType.Equals("audio", System.StringComparison.OrdinalIgnoreCase));
            string title = track?.Name?.Trim() ?? string.Empty;
            return title.Replace("\"", "'", StringComparison.Ordinal);
        }
        catch (System.Exception ex)
        {
            _logService.Write("script.mkv_assembly.title_probe_failed", LogLevel.Debug, LogStatus.Skipped, $"Заголовок дорожки не прочитан, используется имя файла '{LogProps.FileName(audioPath)}'", ex, Name, properties: LogProps.Create("ErrorCode", "TRACK_TITLE_PROBE_FAILED").With("InputName", LogProps.FileName(audioPath)));
            return string.Empty;
        }
    }

    public override string GetOutputExtension(string inputPath)
    {
        return ".mkv";
    }
}
