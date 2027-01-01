// -*- coding: utf-8 -*-
using FluentAssertions;

using KTools_App.Core;
using KTools_App.Encoders;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.Tests.TestHelpers;

using Moq;

namespace KTools_App.Tests.Integration;

/// <summary>
/// Живая матрица детектора чёрных полос на реальном FFmpeg: синтетические файлы
/// с известной геометрией полос (0–4 стороны, симметрия/асимметрия, нечётные значения,
/// тонкие полосы на границе tolerance, меняющиеся и полнокадровые сегменты) прогоняются
/// через продакшен-путь <see cref="VideoEncodingScript"/> с настоящим
/// <see cref="FFmpegRunner"/> (cropdetect) — проверяется, что итоговый crop-фильтр
/// не срезает живой контент сверх округления детектора до чётного.
///
/// Категория RequiresFfmpeg: без рабочего FFmpeg набор завершается Inconclusive,
/// поэтому безопасен в CI. Локальный прогон:
///   dotnet test KTools.slnx -c Debug -p:Platform=x64 --filter "TestCategory=RequiresFfmpeg"
/// Класс помечен DoNotParallelize: тесты генерируют файлы в общей временной папке
/// и последовательно гоняют реальный ffmpeg — параллель по методам даёт ложные таймауты.
/// Все комментарии написаны на русском языке.
/// </summary>
[TestClass]
[TestCategory("RequiresFfmpeg")]
[DoNotParallelize]
public sealed class CropDetectionLiveMatrixTests
{
    private const int SrcW = 1920;
    private const int SrcH = 1080;

    private static string _ffmpeg = null!;
    private static TempDirectoryScope _scope = null!;

    private RecordingLogService _log = null!;
    private VideoEncodingScript _script = null!;

    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        string? ffmpeg = FfmpegTestHost.ResolveFfmpeg();
        if (ffmpeg == null)
        {
            Assert.Inconclusive("Рабочий FFmpeg не найден (PATH, KTools, bin репозитория): живая матрица пропущена.");
        }

        _ffmpeg = ffmpeg;
        _scope = new TempDirectoryScope();
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _scope?.Dispose();
    }

    [TestInitialize]
    public void Setup()
    {
        _log = new RecordingLogService();

        var pathMock = new Mock<IPathManager>();
        pathMock.Setup(p => p.GetBinaryPath(It.IsAny<string>())).Returns(_ffmpeg);

        var settingsMock = new Mock<ISettingsManager>();
        settingsMock.Setup(m => m.GetAllSettingsInGroup(It.IsAny<string>()))
            .Returns(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                { "autocrop_enabled", true },
                { "resize_enabled", false },
            });
        settingsMock.Setup(m => m.GetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string _, string d) => d);
        settingsMock.Setup(m => m.GetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string _, string _, bool d) => d);
        settingsMock.Setup(m => m.GetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()))
            .Returns((string _, string _, int d) => d);
        settingsMock.Setup(m => m.GetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<double>()))
            .Returns((string _, string _, double d) => d);
        settingsMock.Setup(m => m.GetSafeGroupName(It.IsAny<string>()))
            .Returns((string n) => n);

        // Проба структуры не нужна: детект и превью берут разрешение из MediaInfo элемента очереди.
        var probeMock = new Mock<IMediaProbeService>();

        var hardwareMock = new Mock<IHardwareCapabilityCache>();
        hardwareMock.Setup(c => c.IsNvencSupported).Returns(false);
        var registry = new VideoEncoderRegistry(
            new List<IVideoEncoder> { new NvencEncoder(), new CpuEncoder() },
            hardwareMock.Object);

        var script = new VideoEncodingScript(
            _log,
            settingsMock.Object,
            pathMock.Object,
            new CapturingFfmpegRunner(_log, pathMock.Object),
            probeMock.Object,
            registry);
        _script = script;
    }

    // ---------- Генерация синтетики ----------

    /// <summary>
    /// Один сегмент файла: полоса слева/сверху/справа/снизу в пикселях чёрного цвета.
    /// </summary>
    private readonly record struct Segment(int DurationSec, int Left, int Top, int Right, int Bottom);

    /// <summary>
    /// Собирает тестовый MKV: каждый сегмент — testsrc2 в чёрной рамке заданных полос,
    /// сегменты склеиваются через concat. Файл кэшируется в общей временной папке класса.
    /// </summary>
    private string GenerateFile(string name, params Segment[] segments)
    {
        string path = _scope.GetFullPath(name + ".mkv");
        if (File.Exists(path))
        {
            return path;
        }

        var parts = new List<string>();
        var labels = new List<string>();
        for (int i = 0; i < segments.Length; i++)
        {
            Segment s = segments[i];
            int cw = SrcW - s.Left - s.Right;
            int ch = SrcH - s.Top - s.Bottom;
            cw.Should().BeGreaterThan(0, "геометрия сегмента должна оставлять видимую область");
            ch.Should().BeGreaterThan(0, "геометрия сегмента должна оставлять видимую область");
            parts.Add($"testsrc2=duration={s.DurationSec}:size={cw}x{ch}:rate=25,format=yuv420p[s{i}]");
            parts.Add($"color=c=black:s={SrcW}x{SrcH}:r=25:d={s.DurationSec}[k{i}]");
            parts.Add($"[k{i}][s{i}]overlay={s.Left}:{s.Top}[v{i}]");
            labels.Add($"[v{i}]");
        }

        string filter = string.Join(";", parts) + ";" + string.Concat(labels)
            + $"concat=n={segments.Length}:v=1:a=0,format=yuv420p[out]";
        string args = $"-y -filter_complex \"{filter}\" -map \"[out]\" -c:v libx264 -preset veryfast -crf 16 -pix_fmt yuv420p \"{path}\"";
        FfmpegTestHost.RunResult run = FfmpegTestHost.Run(_ffmpeg, args, 300000);
        run.ExitCode.Should().Be(0, $"генерация {name} должна завершаться успешно: {run.ErrorTail}");
        File.Exists(path).Should().BeTrue($"файл {name} должен существовать после генерации");

        return path;
    }

    /// <summary>
    /// Ставит файл в очередь скрипта с заранее известной структурой (1920x1080, длительность);
    /// возвращает элемент без ожидания превью (для кейсов без кропа ожидание идёт по журналу).
    /// </summary>
    private Task<FileQueueItem> QueueFileAsync(string path, double durationSec)
    {
        var structure = new MediaStructure { FilePath = path, Duration = durationSec };
        structure.Tracks.Add(new MediaTrack
        {
            TrackId = 0,
            TrackType = "video",
            Codec = "h264",
            Resolution = $"{SrcW}x{SrcH}",
            Name = "Video",
        });

        var item = new FileQueueItem(path) { MediaInfo = structure };
        _script.FilesQueue.Add(item);
        return Task.FromResult(item);
    }

    /// <summary>
    /// Ставит файл в очередь и дожидается фонового пересчёта превью-бейджа.
    /// </summary>
    private async Task<FileQueueItem> QueueAndWaitBadgeAsync(string path, double durationSec)
    {
        FileQueueItem item = await QueueFileAsync(path, durationSec);

        // Превью запускается по добавлению в очередь (дебаунс 400 мс); ждём до 2 минут
        // с запасом на медленные машины и холодный старт ffmpeg.
        DateTime deadline = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < deadline)
        {
            if (!string.IsNullOrEmpty(item.CropBadgeText))
            {
                return item;
            }

            await Task.Delay(250);
        }

        Assert.Fail($"Превью-бейдж не появился за 2 минуты для {Path.GetFileName(path)}; события: {string.Join(", ", _log.Events.Select(e => e.EventId).Distinct())}");
        throw new InvalidOperationException("недостижимо");
    }

    /// <summary>
    /// Ждёт завершения прохождения детектора (событие completed/not_required/fullscreen),
    /// для кейсов без кропа: бейдж не появляется по дизайну, ждать его бессмысленно.
    /// </summary>
    private async Task WaitDetectorFinishedAsync()
    {
        DateTime deadline = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < deadline)
        {
            if (_log.EventsById("crop.detector.completed").Count > 0
                || _log.EventsById("crop.detector.not_required").Count > 0
                || _log.EventsById("crop.detector.fullscreen_detected").Count > 0
                || _log.EventsById("crop.detector.indeterminate").Count > 0)
            {
                return;
            }

            await Task.Delay(250);
        }

        Assert.Fail($"Детектор не завершился за 2 минуты; события: {string.Join(", ", _log.Events.Select(e => e.EventId).Distinct())}");
    }

    /// <summary>
    /// Итоговый crop-фильтр из журнала детектора (событие crop.detector.completed),
    /// либо null, если детектор кроп не применил.
    /// </summary>
    private string? CompletedCropFilter()
    {
        RecordedLogEvent? completed = _log.EventsById("crop.detector.completed").LastOrDefault();
        return completed?.GetProperty<string>("Resolution");
    }

    // ---------- Матрица ----------

    [TestMethod]
    public async Task LiveCrop_NoBands_NoCropApplied()
    {
        // Arrange
        string file = GenerateFile("00_nobands", new Segment(60, 0, 0, 0, 0));

        // Act
        FileQueueItem item = await QueueFileAsync(file, 60);
        await WaitDetectorFinishedAsync();

        // Assert: полнокадровые точки -> кропа нет, бейджа нет
        CompletedCropFilter().Should().BeNull("без чёрных полос кадрирование не применяется");
        item.CropBadgeText.Should().BeNullOrEmpty("бейдж не должен появляться без кропа");
    }

    [TestMethod]
    public async Task LiveCrop_TopBandOnly_CropsTopExactly()
    {
        string file = GenerateFile("01_top_only", new Segment(60, 0, 200, 0, 0));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1920:880:0:200");
    }

    [TestMethod]
    public async Task LiveCrop_BottomBandOnly_CropsBottomExactly()
    {
        string file = GenerateFile("02_bottom_only", new Segment(60, 0, 0, 0, 200));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1920:880:0:0");
    }

    [TestMethod]
    public async Task LiveCrop_LeftBandOnly_CropsLeftExactly()
    {
        string file = GenerateFile("03_left_only", new Segment(60, 300, 0, 0, 0));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1620:1080:300:0");
    }

    [TestMethod]
    public async Task LiveCrop_RightBandOnly_CropsRightExactly()
    {
        string file = GenerateFile("04_right_only", new Segment(60, 0, 0, 300, 0));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1620:1080:0:0");
    }

    [TestMethod]
    public async Task LiveCrop_SymmetricTopBottom_CropsBothExactly()
    {
        string file = GenerateFile("05_sym_tb", new Segment(60, 0, 140, 0, 140));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1920:800:0:140");
    }

    [TestMethod]
    public async Task LiveCrop_AsymmetricTopBottom142_140_MatchesIlyaFile()
    {
        // Файл из жалобы: полоса сверху 142, снизу 140 -> crop=1920:798:0:142
        string file = GenerateFile("06_asym_tb_142_140", new Segment(60, 0, 142, 0, 140));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1920:798:0:142", "асимметричные полосы учитываются по реальным координатам, без центрирования");
    }

    [TestMethod]
    public async Task LiveCrop_AsymmetricTopBottom200_80_CropsExactly()
    {
        string file = GenerateFile("07_asym_tb_200_80", new Segment(60, 0, 200, 0, 80));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1920:800:0:200");
    }

    [TestMethod]
    public async Task LiveCrop_SymmetricLeftRight_CropsBothExactly()
    {
        string file = GenerateFile("08_sym_lr", new Segment(60, 260, 0, 260, 0));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1400:1080:260:0");
    }

    [TestMethod]
    public async Task LiveCrop_AsymmetricLeftRight300_120_CropsExactly()
    {
        string file = GenerateFile("09_asym_lr_300_120", new Segment(60, 300, 0, 120, 0));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1500:1080:300:0");
    }

    [TestMethod]
    public async Task LiveCrop_AllFourSidesSymmetric_CropsExactly()
    {
        string file = GenerateFile("10_all4_sym", new Segment(60, 260, 140, 260, 140));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1400:800:260:140");
    }

    [TestMethod]
    public async Task LiveCrop_AllFourSidesAsymmetric_CropsExactly()
    {
        string file = GenerateFile("11_all4_asym", new Segment(60, 300, 200, 120, 80));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1500:800:300:200");
    }

    [TestMethod]
    public async Task LiveCrop_ThreeSidesTopLeftBottom_CropsExactly()
    {
        string file = GenerateFile("12_three_top_left_bottom", new Segment(60, 260, 140, 0, 140));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1660:800:260:140");
    }

    [TestMethod]
    public async Task LiveCrop_ThreeSidesTopRightBottom_CropsExactly()
    {
        string file = GenerateFile("13_three_mix", new Segment(60, 0, 142, 300, 140));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1620:798:0:142");
    }

    [TestMethod]
    public async Task LiveCrop_OddBands141_139_DetectorRoundsInsideByAtMost2Px()
    {
        // Нечётные полосы: cropdetect при round=2 округляет область внутрь.
        // Проверяем инвариант: срезка живого контента не хуже 2 px с любой стороны.
        string file = GenerateFile("14_odd_141_139", new Segment(60, 0, 141, 0, 139));

        await QueueAndWaitBadgeAsync(file, 60);

        string? crop = CompletedCropFilter();
        crop.Should().NotBeNull("полосы 141/139 детектируются и обрезаются");
        (int w, int h, int x, int y) = ParseCrop(crop!);
        y.Should().BeInRange(139, 143, "верхняя кромка не глубже округления детектора");
        (SrcH - (y + h)).Should().BeInRange(137, 141, "нижняя полоса срезана точно, без захвата контента сверх округления");
    }

    [TestMethod]
    public async Task LiveCrop_OddLeftBand301_InsideRoundingOnly()
    {
        string file = GenerateFile("15_odd_left_301", new Segment(60, 301, 0, 0, 0));

        await QueueAndWaitBadgeAsync(file, 60);

        string? crop = CompletedCropFilter();
        crop.Should().NotBeNull();
        (int w, int h, int x, int y) = ParseCrop(crop!);
        x.Should().BeInRange(299, 303, "левая кромка не глубже округления детектора до чётного");
        (x + w).Should().BeLessThanOrEqualTo(SrcW, "область не выходит за правый край кадра");
    }

    [TestMethod]
    public async Task LiveCrop_TinyTopBand8_WithinTolerance_NoCrop()
    {
        // Полоса 8 px <= tolerance 16: сторона сбрасывается к исходной конструктивно.
        string file = GenerateFile("16_tiny_top8", new Segment(60, 0, 8, 0, 0));

        FileQueueItem item = await QueueFileAsync(file, 60);
        await WaitDetectorFinishedAsync();

        CompletedCropFilter().Should().BeNull("микрообрезка в пределах допуска отменяется");
        item.CropBadgeText.Should().BeNullOrEmpty();
    }

    [TestMethod]
    public async Task LiveCrop_TinyAllSides8_WithinTolerance_NoCrop()
    {
        string file = GenerateFile("21_tiny_all_8", new Segment(60, 8, 8, 8, 8));

        FileQueueItem item = await QueueFileAsync(file, 60);
        await WaitDetectorFinishedAsync();

        CompletedCropFilter().Should().BeNull("все полосы в пределах допуска — кропа нет");
        item.CropBadgeText.Should().BeNullOrEmpty();
    }

    [TestMethod]
    public async Task LiveCrop_TopBand18_AboveTolerance_CropsExactly()
    {
        // 18 px > tolerance 16: обрезка применяется.
        string file = GenerateFile("18_tiny_top18_rev", new Segment(60, 0, 18, 0, 0));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1920:1062:0:18");
    }

    [TestMethod]
    public async Task LiveCrop_BandsChangeMidFile_UnionCoversWholeFile()
    {
        // Первая половина 140/140, вторая 200/80: единый прямоугольник обязан покрывать
        // обе геометрии (верх 140, низ до 1000) и не резать контент ни в одном сегменте.
        string file = GenerateFile(
            "19_changing_bands",
            new Segment(30, 0, 140, 0, 140),
            new Segment(30, 0, 200, 0, 80));

        await QueueAndWaitBadgeAsync(file, 60);

        CompletedCropFilter().Should().Be("1920:860:0:140", "union по контрольным точкам покрывает обе геометрии");
    }

    [TestMethod]
    public async Task LiveCrop_FullFramePart_CancelsWholeCropImaxGuard()
    {
        // Полнокадровый сегмент в контрольной точке отменяет кадрирование целиком.
        string file = GenerateFile(
            "20_fullframe_part",
            new Segment(30, 0, 140, 0, 140),
            new Segment(30, 0, 0, 0, 0));

        FileQueueItem item = await QueueFileAsync(file, 60);
        await WaitDetectorFinishedAsync();

        CompletedCropFilter().Should().BeNull("IMAX-гард: полнокадровая точка отменяет весь кроп");
        item.CropBadgeText.Should().BeNullOrEmpty("бейдж не появляется при отмене кропа");
        _log.EventsById("crop.detector.fullscreen_detected").Should().NotBeEmpty("отмена зафиксирована предупреждением журнала");
    }

    [TestMethod]
    public async Task LiveCrop_OddAllSides_InsideRoundingOnly()
    {
        string file = GenerateFile("22_odd_all4", new Segment(60, 301, 141, 119, 139));

        await QueueAndWaitBadgeAsync(file, 60);

        string? crop = CompletedCropFilter();
        crop.Should().NotBeNull();
        (int w, int h, int x, int y) = ParseCrop(crop!);
        x.Should().BeInRange(299, 303);
        y.Should().BeInRange(139, 143);
        (SrcW - (x + w)).Should().BeInRange(117, 121, "правая полоса 119 — округление детектора внутрь не глубже 2 px");
        (SrcH - (y + h)).Should().BeInRange(137, 141, "нижняя полоса 139 — округление детектора внутрь не глубже 2 px");
    }

    private static (int W, int H, int X, int Y) ParseCrop(string filter)
    {
        string[] parts = filter.Split(':');
        parts.Should().HaveCount(4, "итоговый crop обязан быть четырёхчастным w:h:x:y");
        return (int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
    }

    /// <summary>
    /// Двойник раннера: DetectCropAsync делегирует настоящему FFmpegRunner
    /// (живой cropdetect через IPathManager на выбранный бинарник), остальные
    /// члены интерфейса — заглушки: превью-путь детектора их не использует,
    /// а кодирование в этих тестах не запускается.
    /// </summary>
    private sealed class CapturingFfmpegRunner : IFFmpegRunner
    {
        private readonly FFmpegRunner _inner;

        public CapturingFfmpegRunner(ILogService logService, IPathManager pathManager)
        {
            _inner = new FFmpegRunner(logService, pathManager);
        }

        /// <summary>
        /// Настоящий cropdetect через производственный раннер.
        /// </summary>
        public Task<string?> DetectCropAsync(
            string filePath,
            double skipSeconds = 0,
            int probeFrames = 25,
            double limit = 0.0941176,
            int round = 2,
            int skip = 2,
            int reset = 0,
            string mode = "black",
            CancellationToken cancellationToken = default)
        {
            return _inner.DetectCropAsync(filePath, skipSeconds, probeFrames, limit, round, skip, reset, mode, cancellationToken);
        }

        /// <summary>
        /// Заглушка кодирования (9 аргументов): успех без запуска энкодера.
        /// </summary>
        public Task<ProcessResult> RunAsync(
            string inputPath,
            string? outputPath = null,
            List<string>? extraArgs = null,
            List<string>? inputArgs = null,
            bool overwrite = false,
            double totalDuration = 0.0,
            Action<ProgressInfo>? onProgress = null,
            CancellationToken cancellationToken = default,
            ProcessExecutionContext? context = null)
        {
            if (!string.IsNullOrWhiteSpace(outputPath) && !File.Exists(outputPath))
            {
                File.WriteAllText(outputPath, "stub");
            }

            ProcessExecutionContext effectiveContext = context ?? ProcessExecutionContext.Create("ffmpeg");
            return Task.FromResult(ProcessResult.Succeeded(
                effectiveContext,
                processId: ProcessExecutionContext.CreateProcessId(),
                pid: 4242,
                exitCode: 0,
                outputExists: outputPath is null ? null : true));
        }

        /// <summary>
        /// Перегрузка с таймаутом (10 аргументов) сводится к той же заглушке.
        /// </summary>
        public Task<ProcessResult> RunAsync(
            string inputPath,
            string? outputPath,
            List<string>? extraArgs,
            List<string>? inputArgs,
            bool overwrite,
            double totalDuration,
            Action<ProgressInfo>? onProgress,
            CancellationToken cancellationToken,
            ProcessExecutionContext? context,
            TimeSpan? timeout)
        {
            return RunAsync(inputPath, outputPath, extraArgs, inputArgs, overwrite, totalDuration, onProgress, cancellationToken, context);
        }

        /// <summary>
        /// Остальные члены интерфейса скрипту превью не нужны — честные заглушки.
        /// </summary>
        public Task<System.Text.Json.JsonDocument?> GetVideoInfoAsync(string filePath, ProcessExecutionContext? context = null, CancellationToken cancellationToken = default)
            => Task.FromResult<System.Text.Json.JsonDocument?>(null);

        public Task<double> ProbeDurationViaFfmpegAsync(string filePath, CancellationToken cancellationToken = default)
            => Task.FromResult(0.0);

        public Task<ProcessResult> ExtractSubtitleAsync(string inputFile, int streamIndex, string outputPath, bool relative = false, CancellationToken cancellationToken = default, ProcessExecutionContext? context = null)
            => RunAsync(inputFile, outputPath, null, null, false, 0.0, null, cancellationToken, context);

        public Task<ProcessResult> ExtractAttachmentAsync(string inputFile, int streamIndex, string outputPath, CancellationToken cancellationToken = default, ProcessExecutionContext? context = null)
            => RunAsync(inputFile, outputPath, null, null, false, 0.0, null, cancellationToken, context);

        public Task<List<string>> ExtractAttachmentsBatchAsync(string inputFile, List<(int StreamIndex, string OutputPath)> attachments, CancellationToken cancellationToken = default, ProcessExecutionContext? context = null)
            => Task.FromResult(new List<string>());

        public Task<bool> CheckNvencSupportAsync() => Task.FromResult(false);

        public Task<bool> CheckNvencTemporalAqSupportAsync() => Task.FromResult(false);

        public Task<bool> CheckNvencAv1SupportAsync() => Task.FromResult(false);

        public Task<bool> CheckScaleCudaSupportAsync() => Task.FromResult(false);
    }
}
