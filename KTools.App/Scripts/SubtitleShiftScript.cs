// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Models;
using KTools_App.Services.Contracts;

using ExecutionContext = KTools_App.Models.ExecutionContext;

namespace KTools_App.Scripts;

/// <summary>
/// Скрипт для изменения тайминга (сдвига времени) субтитров форматов SRT, ASS, SSA и WebVTT.
/// Все комментарии, логи и документация выполнены на русском языке согласно регламенту.
/// </summary>
public sealed class SubtitleShiftScript : AbstractScript
{
    private static readonly Regex SrtVttTimeRegex = new(
        @"^((?:\d{1,2}:)?\d{2}:\d{2}[,\.]\d{1,3})\s*-->\s*((?:\d{1,2}:)?\d{2}:\d{2}[,\.]\d{1,3})(.*)$",
        RegexOptions.Compiled);

    public SubtitleShiftScript(ILogService logService, ISettingsManager settingsManager, IPathManager pathManager)
        : base(logService, settingsManager, pathManager)
    {
    }

    /// <summary>
    /// Локализованное название скрипта.
    /// </summary>
    public override string Name => AppConstants.ScriptMetadata.SubtitleShiftName;

    /// <summary>
    /// Описание назначения скрипта для UI.
    /// </summary>
    public override string Description => AppConstants.ScriptMetadata.SubtitleShiftDesc;

    /// <summary>
    /// Категория обработки.
    /// </summary>
    public override string Category => AppConstants.ScriptCategory.Subtitles;

    /// <summary>
    /// Имя системной Fluent-иконки.
    /// </summary>
    public override string IconName => AppConstants.ScriptIcons.SubtitlesShift;

    /// <summary>
    /// Поддерживаемые входящие форматы файлов субтитров.
    /// </summary>
    public override string[] FileExtensions => AppConstants.SubtitleExtensions.ToArray();

    /// <summary>
    /// Зависимости скрипта (для сдвига субтитров внешние утилиты не требуются).
    /// </summary>
    public override string[] RequiredDependencies => Array.Empty<string>();

    /// <summary>
    /// Поддерживает ли параллельную обработку файлов.
    /// </summary>
    public override bool SupportsParallel => true;

    /// <summary>
    /// Декларативная схема параметров настроек скрипта.
    /// </summary>
    public override List<SettingField> SettingsSchema => new()
    {
        new SettingField(
            "ShiftMs",
            "Величина сдвига (мс или Ч:ММ:СС.сс)",
            SettingType.Text,
            "1000",
            "Настройки сдвига"),

        new SettingField(
            "ShiftDirection",
            "Направление сдвига",
            SettingType.Combo,
            ShiftDirectionLabels.Forward,
            "Настройки сдвига",
            options: new List<string> { ShiftDirectionLabels.Forward, ShiftDirectionLabels.Backward })
    };

    /// <summary>
    /// Асинхронное выполнение сдвига тайминга для одного файла субтитров.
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
        var results = new List<string>();
        string originalName = Path.GetFileName(filePath);
        string originalExt = Path.GetExtension(filePath);

        _logService.Write("script.subtitle_shift.started", LogLevel.Debug, LogStatus.Running, $"Начат сдвиг таймингов субтитров '{originalName}'", source: Name, properties: LogProps.Create("InputName", LogProps.FileName(filePath)));
        progressCallback(fileIndex, totalCount, "Чтение файла...", 0.0);
        object shiftMsRaw = GetSettingValue(settings, "ShiftMs", (object)"1000");
        int shiftMs = ParseShiftValue(shiftMsRaw);
        ShiftDirection direction = ShiftDirectionLabels.Parse(GetSettingValue(settings, "ShiftDirection", ShiftDirectionLabels.Forward));
        string directionLabel = ShiftDirectionLabels.GetLabel(direction);

        _logService.Write("script.subtitle_shift.parameters", LogLevel.Debug, LogStatus.Running, $"Параметры сдвига: {shiftMs} мс, направление {LogRedactor.CompactSafeToken(directionLabel)}", source: Name, properties: LogProps.Create("DurationMs", (double)shiftMs).With("InputName", LogProps.FileName(filePath)));

        // Определение целевой директории
        string targetDir = string.IsNullOrEmpty(outputPath)
            ? Path.GetDirectoryName(filePath) ?? AppContext.BaseDirectory
            : outputPath;

        string outputName = $"{Path.GetFileNameWithoutExtension(filePath)}_shifted{originalExt}";
        string outputFilePath = Path.Combine(targetDir, outputName);
        outputFilePath = GetSafeOutputPath(filePath, outputFilePath, settings);

        // Проверка флага перезаписи существующего файла
        bool overwrite = _settingsManager.GetSetting("General", "OverwriteExisting", false);
        if (File.Exists(outputFilePath) && !overwrite)
        {
            string msg = $"Пропуск (существует): {outputName}";
            progressCallback(fileIndex, totalCount, msg, 100.0);
            results.Add($"⏭ ПРОПУСК (файл существует): {outputName}");
            _logService.Write("script.subtitle_shift.output_exists", LogLevel.Info, LogStatus.Skipped, $"Файл результата '{LogProps.FileName(outputFilePath)}' уже существует, обработка пропущена", source: Name, properties: LogProps.Create("OutputName", LogProps.FileName(outputFilePath)).With("ArtifactExists", true));
            return ExecutionResult.Skipped(
                context,
                results,
                errorCode: "output-exists",
                outputFile: outputFilePath,
                outputExists: true);
        }

        Exception? terminalException = null;

        try
        {
            // Чтение файла с автоопределением кодировки (UTF-8 или Windows-1251)
            string content = ReadFileWithFallbackEncoding(filePath);
            string[] lines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            var updatedLines = new List<string>(lines.Length);

            bool isAss = originalExt.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
                         originalExt.Equals(".ssa", StringComparison.OrdinalIgnoreCase);

            int totalLines = lines.Length;
            int removedCues = 0;
            for (int i = 0; i < totalLines; i++)
            {
                if (IsCancelled)
                {
                    break;
                }

                string line = lines[i];

                string? processed = isAss
                    ? ProcessAssLine(line, shiftMs, direction)
                    : ProcessSrtVttLine(line, shiftMs, direction);

                if (processed is null)
                {
                    // Реплика целиком ушла в минус: удаляем её, а не клампим в ноль.
                    removedCues++;
                    if (!isAss)
                    {
                        // Откатываем уже добавленный номер реплики до пустого разделителя блоков.
                        int lastBlank = updatedLines.FindLastIndex(l => string.IsNullOrWhiteSpace(l));
                        if (lastBlank >= 0)
                        {
                            updatedLines.RemoveRange(lastBlank + 1, updatedLines.Count - lastBlank - 1);
                        }

                        // Пропускаем строки текста реплики до пустого разделителя блоков.
                        while (i + 1 < totalLines && !string.IsNullOrWhiteSpace(lines[i + 1]))
                        {
                            i++;
                        }
                    }
                }
                else
                {
                    updatedLines.Add(processed);
                }

                if (i % 100 == 0 || i == totalLines - 1)
                {
                    double percent = ((double)(i + 1) / totalLines) * 100.0;
                    progressCallback(fileIndex, totalCount, $"Обработка строк: {i + 1}/{totalLines}", percent);
                }
            }

            if (IsCancelled)
            {
                results.Add($"⚠ Отменено: {outputName}");
                _logService.Write("script.subtitle_shift.cancelled", LogLevel.Info, LogStatus.Cancelled, $"Сдвиг таймингов для '{originalName}' отменён", source: Name, properties: LogProps.Create("Reason", "UserRequested").With("CleanupState", "NotStarted"));
                return ExecutionResult.Cancelled(
                    context,
                    results,
                    errorCode: "cancelled",
                    outputFile: outputFilePath,
                    outputExists: File.Exists(outputFilePath),
                    cleanupState: CleanupState.Completed);
            }

            // Запись результата в UTF-8
            await File.WriteAllLinesAsync(outputFilePath, updatedLines, Encoding.UTF8);

            _logService.Write("script.subtitle_shift.completed", LogLevel.Info, LogStatus.Succeeded, $"Файл субтитров сохранён: '{LogProps.FileName(outputFilePath)}', удалено ушедших в минус реплик: {removedCues}", source: Name, properties: LogProps.Create("OutputName", LogProps.FileName(outputFilePath)).With("Verified", true).With("Count", removedCues));
            progressCallback(fileIndex, totalCount, "Завершено", 100.0);
            results.Add(removedCues > 0 ? $"✔ Сдвиг выполнен успешно: {outputName} (удалено реплик: {removedCues})" : $"✔ Сдвиг выполнен успешно: {outputName}");
            return ExecutionResult.Succeeded(
                context,
                results,
                outputFile: outputFilePath,
                outputExists: File.Exists(outputFilePath));
        }
        catch (Exception ex)
        {
            _logService.Write("script.subtitle_shift.failed", LogLevel.Error, LogStatus.Failed, $"Сдвиг таймингов субтитров '{originalName}' не выполнен", ex, Name, properties: LogProps.Create("ErrorCode", "SUBTITLE_SHIFT_FAILED").With("InputName", LogProps.FileName(filePath)).With("Retryable", true));
            results.Add($"❌ Ошибка: {originalName}");
            progressCallback(fileIndex, totalCount, "Ошибка выполнения", 100.0);
            terminalException = ex;
        }

        if (terminalException is not null)
        {
            return ExecutionResult.FromException(
                context,
                terminalException,
                results,
                errorCode: "subtitle-shift-failed",
                outputFile: outputFilePath,
                outputExists: File.Exists(outputFilePath),
                cleanupState: CleanupState.Completed);
        }

        return ExecutionResult.Failed(
            context,
            results,
            errorCode: "output-missing",
            outputFile: outputFilePath,
            outputExists: File.Exists(outputFilePath));
    }

    private string? ProcessSrtVttLine(string line, int shiftMs, ShiftDirection direction)
    {
        var match = SrtVttTimeRegex.Match(line);
        if (!match.Success)
        {
            return line;
        }

        string startStr = match.Groups[1].Value;
        string endStr = match.Groups[2].Value;
        string remainder = match.Groups[3].Value;

        char separator = startStr.Contains(',') ? ',' : '.';

        TimeSpan startTs = ParseSrtVttTime(startStr);
        TimeSpan endTs = ParseSrtVttTime(endStr);

        if (!TryShiftCue(startTs, endTs, shiftMs, direction, out TimeSpan newStart, out TimeSpan newEnd))
        {
            return null;
        }

        string newStartText = FormatSrtVttTime(newStart, separator);
        string newEndText = FormatSrtVttTime(newEnd, separator);

        return $"{newStartText} --> {newEndText}{remainder}";
    }

    private string? ProcessAssLine(string line, int shiftMs, ShiftDirection direction)
    {
        string prefix = string.Empty;
        if (line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
        {
            prefix = "Dialogue:";
        }
        else if (line.StartsWith("Comment:", StringComparison.OrdinalIgnoreCase))
        {
            prefix = "Comment:";
        }
        else
        {
            return line;
        }

        string fieldsPart = line.Substring(prefix.Length);
        string[] fields = fieldsPart.Split(',', 10);

        if (fields.Length < 9)
        {
            return line;
        }

        string startStr = fields[1].Trim();
        string endStr = fields[2].Trim();

        TimeSpan startTs = ParseAssTime(startStr);
        TimeSpan endTs = ParseAssTime(endStr);

        if (!TryShiftCue(startTs, endTs, shiftMs, direction, out TimeSpan newStart, out TimeSpan newEnd))
        {
            return null;
        }

        fields[1] = FormatAssTime(newStart);
        fields[2] = FormatAssTime(newEnd);

        return $"{prefix}{string.Join(',', fields)}";
    }

    /// <summary>
    /// Сдвигает границы реплики.
    /// Политика для ушедших в минус реплик (ишью #91, поведение сохраняется):
    /// реплика, целиком ушедшая в минус (конец не позже нуля), отбрасывается (false),
    /// а не превращается в нулевую; частично ушедшее начало ограничивается нулём
    /// (кламп), конец при этом остаётся сдвинутым — длительность реплики урезается.
    /// </summary>
    private static bool TryShiftCue(TimeSpan start, TimeSpan end, int shiftMs, ShiftDirection direction, out TimeSpan shiftedStart, out TimeSpan shiftedEnd)
    {
        TimeSpan shift = TimeSpan.FromMilliseconds(shiftMs);
        shiftedStart = direction == ShiftDirection.Forward ? start + shift : start - shift;
        shiftedEnd = direction == ShiftDirection.Forward ? end + shift : end - shift;
        if (shiftedEnd <= TimeSpan.Zero)
        {
            return false;
        }

        if (shiftedStart < TimeSpan.Zero)
        {
            shiftedStart = TimeSpan.Zero;
        }

        return true;
    }

    private TimeSpan ParseSrtVttTime(string timeStr)
    {
        string clean = timeStr.Replace(',', '.');
        string[] parts = clean.Split('.');
        string[] t = parts[0].Split(':');
        int h = t.Length > 2 ? int.Parse(t[0], System.Globalization.CultureInfo.InvariantCulture) : 0;
        int m = t.Length > 2 ? int.Parse(t[1], System.Globalization.CultureInfo.InvariantCulture) : int.Parse(t[0], System.Globalization.CultureInfo.InvariantCulture);
        int s = t.Length > 2 ? int.Parse(t[2], System.Globalization.CultureInfo.InvariantCulture) : int.Parse(t[1], System.Globalization.CultureInfo.InvariantCulture);
        string msStr = parts.Length > 1 ? parts[1] : "0";
        if (msStr.Length == 1) msStr += "00";
        else if (msStr.Length == 2) msStr += "0";
        else if (msStr.Length > 3) msStr = msStr.Substring(0, 3);
        int ms = int.Parse(msStr, System.Globalization.CultureInfo.InvariantCulture);
        return new TimeSpan(0, h, m, s, ms);
    }

    private string FormatSrtVttTime(TimeSpan ts, char separator)
    {
        int hours = (int)ts.TotalHours;
        return $"{hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}{separator}{ts.Milliseconds:D3}";
    }

    private TimeSpan ParseAssTime(string timeStr)
    {
        string[] parts = timeStr.Split('.');
        string[] t = parts[0].Split(':');
        int h = int.Parse(t[0]);
        int m = int.Parse(t[1]);
        int s = int.Parse(t[2]);
        int cs = int.Parse(parts[1]);
        return new TimeSpan(0, h, m, s, cs * 10);
    }

    private string FormatAssTime(TimeSpan ts)
    {
        int hours = (int)ts.TotalHours;
        int cs = ts.Milliseconds / 10;
        return $"{hours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{cs:D2}";
    }

    private string ReadFileWithFallbackEncoding(string filePath)
    {
        var utf8Strict = new UTF8Encoding(false, true);
        try
        {
            return File.ReadAllText(filePath, utf8Strict);
        }
        catch
        {
            var cp1251 = Encoding.GetEncoding("windows-1251");
            return File.ReadAllText(filePath, cp1251);
        }
    }

    /// <summary>
    /// Разбирает величину сдвига, которая может быть представлена в миллисекундах или формате Aegisub (Ч:ММ:СС.сс).
    /// </summary>
    private int ParseShiftValue(object rawValue)
    {
        if (rawValue == null) return 0;

        if (rawValue is int intVal)
        {
            return intVal;
        }
        if (rawValue is long longVal)
        {
            return (int)longVal;
        }

        string input = rawValue.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return 0;
        input = input.Trim();

        // 1. Проверяем, является ли числом (миллисекунды)
        if (int.TryParse(input, out int ms))
        {
            return ms;
        }

        // 2. Проверяем формат с 3 знаками (Ч:ММ:СС.ммм или Ч:ММ:СС,ммм)
        if (input.Length == 11 && input[1] == ':' && input[4] == ':' && (input[7] == '.' || input[7] == ','))
        {
            try
            {
                int hours = int.Parse(input.Substring(0, 1));
                int minutes = int.Parse(input.Substring(2, 2));
                int seconds = int.Parse(input.Substring(5, 2));
                int millis = int.Parse(input.Substring(8, 3));

                long totalMs = ((hours * 3600L) + (minutes * 60L) + seconds) * 1000L + millis;
                return (int)totalMs;
            }
            catch (Exception ex)
            {
                _logService.Write("subtitle.timing.parse_failed", LogLevel.Warning, LogStatus.Skipped, $"Тайминг с миллисекундами не разобран: {input}", ex, Name, properties: LogProps.Create("ErrorCode", "TIMING_PARSE_FAILED").With("InputName", LogProps.FileName(input)));
            }
        }

        // 3. Проверяем формат Aegisub (Ч:ММ:СС.сс или Ч:ММ:СС,сс)
        if (input.Length == 10 && input[1] == ':' && input[4] == ':' && (input[7] == '.' || input[7] == ','))
        {
            try
            {
                int hours = int.Parse(input.Substring(0, 1));
                int minutes = int.Parse(input.Substring(2, 2));
                int seconds = int.Parse(input.Substring(5, 2));
                int hundredths = int.Parse(input.Substring(8, 2));

                long totalMs = ((hours * 3600L) + (minutes * 60L) + seconds) * 1000L + (hundredths * 10L);
                return (int)totalMs;
            }
            catch (Exception ex)
            {
                _logService.Write("subtitle.timing.aegisub_parse_failed", LogLevel.Warning, LogStatus.Skipped, $"Тайминг Aegisub не разобран: {input}", ex, Name, properties: LogProps.Create("ErrorCode", "AEGISUB_TIMING_PARSE_FAILED").With("InputName", LogProps.FileName(input)));
            }
        }

        // 4. Общий разбор через TimeSpan
        string tsInput = input.Replace(',', '.');
        if (TimeSpan.TryParse(tsInput, System.Globalization.CultureInfo.InvariantCulture, out TimeSpan parsedTs))
        {
            return (int)parsedTs.TotalMilliseconds;
        }

        _logService.Write("subtitle.shift_value.unknown_format", LogLevel.Warning, LogStatus.Skipped, $"Формат величины сдвига не распознан: {input}, применён сдвиг 0 мс", source: Name, properties: LogProps.Create("ErrorCode", "UNKNOWN_SHIFT_FORMAT").With("InputName", LogProps.FileName(input)));
        return 0;
    }
}
