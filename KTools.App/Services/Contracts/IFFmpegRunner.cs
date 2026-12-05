// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using KTools_App.Infrastructure;

namespace KTools_App.Services.Contracts;

/// <summary>
/// Интерфейс обертки для запуска процессов утилит FFmpeg и FFprobe.
/// Каждый метод возвращает типизированный результат выполнения с проверкой
/// кода возврата, ожидаемого артефакта и результата разбора.
/// </summary>
public interface IFFmpegRunner
{
    /// <summary>
    /// Запустить процесс обработки через FFmpeg асинхронно с отслеживанием прогресса.
    /// </summary>
    Task<ProcessResult> RunAsync(
        string inputPath,
        string? outputPath = null,
        List<string>? extraArgs = null,
        List<string>? inputArgs = null,
        bool overwrite = false,
        double totalDuration = 0.0,
        Action<ProgressInfo>? onProgress = null,
        CancellationToken cancellationToken = default,
        ProcessExecutionContext? context = null);

    /// <summary>
    /// Перегрузка с предельным сроком ожидания зависшего кодирования (ишью #110):
    /// без него stall GPU-энкодера ждёт вечно. Отдельный метод (а не optional-параметр),
    /// чтобы существующие моки Moq с 9 аргументами продолжали привязываться.
    /// </summary>
    Task<ProcessResult> RunAsync(
        string inputPath,
        string? outputPath,
        List<string>? extraArgs,
        List<string>? inputArgs,
        bool overwrite,
        double totalDuration,
        Action<ProgressInfo>? onProgress,
        CancellationToken cancellationToken,
        ProcessExecutionContext? context,
        TimeSpan? timeout);

    /// <summary>
    /// Получить техническую информацию о медиафайле в формате JSON через ffprobe.
    /// </summary>
    Task<JsonDocument?> GetVideoInfoAsync(string filePath, ProcessExecutionContext? context = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Быстро определяет длительность медиафайла в секундах путем считывания заголовочного вывода FFmpeg (Duration: HH:MM:SS.ms).
    /// Используется как высоконадежный фоллбэк для сырых потоков (AC3, EAC3, DTS, MP3 VBR), где ffprobe возвращает N/A.
    /// </summary>
    /// <param name="filePath">Абсолютный путь к исследуемому медиафайлу.</param>
    /// <param name="cancellationToken">Токен отмены зонда (ишью #122): прерванный зонд не ждёт процесс.</param>
    /// <returns>Длительность в секундах или 0.0 при невозможности определить.</returns>
    Task<double> ProbeDurationViaFfmpegAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Извлечь выбранную дорожку субтитров и перекодировать её в формат ASS.
    /// </summary>
    Task<ProcessResult> ExtractSubtitleAsync(
        string inputFile,
        int streamIndex,
        string outputPath,
        bool relative = false,
        CancellationToken cancellationToken = default,
        ProcessExecutionContext? context = null);

    /// <summary>
    /// Извлечь встроенное вложение (файл шрифта) из медиафайла.
    /// </summary>
    Task<ProcessResult> ExtractAttachmentAsync(
        string inputFile,
        int streamIndex,
        string outputPath,
        CancellationToken cancellationToken = default,
        ProcessExecutionContext? context = null);

    /// <summary>
    /// Извлечь несколько вложений одним запуском FFmpeg (все флаги -dump_attachment за раз).
    /// Возвращает список путей успешно извлеченных вложений.
    /// </summary>
    Task<List<string>> ExtractAttachmentsBatchAsync(
        string inputFile,
        List<(int StreamIndex, string OutputPath)> attachments,
        CancellationToken cancellationToken = default,
        ProcessExecutionContext? context = null);

    /// <summary>
    /// Проверить поддержку кодирования с аппаратным ускорением NVIDIA NVENC.
    /// </summary>
    Task<bool> CheckNvencSupportAsync();

    /// <summary>
    /// Проверить поддержку параметра Temporal AQ для NVENC.
    /// </summary>
    Task<bool> CheckNvencTemporalAqSupportAsync();

    /// <summary>
    /// Проверить поддержку аппаратного кодирования AV1 через NVENC (наличие AV1-блока в видеокарте).
    /// </summary>
    Task<bool> CheckNvencAv1SupportAsync();

    /// <summary>
    /// Проверить поддержку GPU-конвертации формата через scale_cuda.
    /// Выполняется короткая функциональная проба цепочки hwupload_cuda + scale_cuda
    /// на синтетике: успех доказывает и наличие фильтров в сборке FFmpeg,
    /// и рабочее устройство CUDA. Неудача означает откат на CPU-конвертацию.
    /// </summary>
    Task<bool> CheckScaleCudaSupportAsync();

    /// <summary>
    /// Выполнить зондирование и автоматическое определение обрезки черных полос (cropdetect).
    /// </summary>
    Task<string?> DetectCropAsync(
        string filePath,
        double skipSeconds = 0,
        int probeFrames = 25,
        double limit = 0.0941176,
        int round = 16,
        int skip = 2,
        int reset = 0,
        string mode = "black",
        CancellationToken cancellationToken = default);
}
