// -*- coding: utf-8 -*-
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using FluentAssertions;
using KTools_App.Core;
using KTools_App.Infrastructure;
using KTools_App.Services.Contracts;

namespace KTools_App.Tests;

/// <summary>
/// Юнит-тесты для сервиса анализа метаданных MediaProbeService и кадровых парсеров аудиопотоков.
/// Все комментарии написаны исключительно на русском языке.
/// </summary>
[TestClass]
public class MediaProbeServiceTests
{
    private Mock<ILogService> _logServiceMock = null!;
    private Mock<IMkvmergeRunner> _mkvmergeRunnerMock = null!;
    private Mock<IFFmpegRunner> _ffmpegRunnerMock = null!;
    private Mock<ISettingsManager> _settingsManagerMock = null!;
    private string? _tempDir;

    [TestInitialize]
    public void Setup()
    {
        _logServiceMock = new Mock<ILogService>();
        _mkvmergeRunnerMock = new Mock<IMkvmergeRunner>();
        _ffmpegRunnerMock = new Mock<IFFmpegRunner>();
        _settingsManagerMock = new Mock<ISettingsManager>();
        _tempDir = null;
    }

    [TestCleanup]
    public void Cleanup()
    {
        // Удаляем уникальную временную папку теста, если она была создана.
        if (!string.IsNullOrEmpty(_tempDir) && Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, true);
            }
            catch (IOException)
            {
                // Папка занята другим процессом: не роняем результат теста при очистке.
            }
        }
    }

    /// <summary>
    /// Проверяет базовый вызов ProbeAsync и возвращение корректной структуры MediaStructure.
    /// </summary>
    [TestMethod]
    public async Task ProbeAsync_NonExistentFile_ReturnsNull()
    {
        // Arrange
        var probeService = new MediaProbeService(
            _logServiceMock.Object,
            _mkvmergeRunnerMock.Object,
            _ffmpegRunnerMock.Object,
            _settingsManagerMock.Object
        );

        // Act
        var result = await probeService.ProbeAsync("non_existent_file.mkv");

        // Assert
        result.Should().BeNull();
    }

    /// <summary>
    /// Проверяет, что при отсутствии длительности в контейнере и потоках ffprobe, сервис обращается к FFmpeg заголовочному зонду.
    /// </summary>
    [TestMethod]
    public async Task ProbeAsync_RawAudioStreamWithoutFormatDuration_FallsBackToFfmpegHeaderProbe()
    {
        // Arrange
        string testPath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(testPath, "dummy media content");

            string jsonNoDuration = """
            {
                "format": { "bit_rate": "384000" },
                "streams": [
                    {
                        "index": 0,
                        "codec_name": "ac3",
                        "codec_type": "audio",
                        "channels": 6
                    }
                ]
            }
            """;
            var doc = System.Text.Json.JsonDocument.Parse(jsonNoDuration);
            _ffmpegRunnerMock.Setup(f => f.GetVideoInfoAsync(testPath, It.IsAny<ProcessExecutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(doc);
            _ffmpegRunnerMock.Setup(f => f.ProbeDurationViaFfmpegAsync(testPath, It.IsAny<CancellationToken>()))
                .ReturnsAsync(245.5);

            var probeService = new MediaProbeService(
                _logServiceMock.Object,
                _mkvmergeRunnerMock.Object,
                _ffmpegRunnerMock.Object,
                _settingsManagerMock.Object
            );

            // Act
            var result = await probeService.ProbeAsync(testPath);

            // Assert
            result.Should().NotBeNull();
            result!.Duration.Should().Be(245.5);
            _ffmpegRunnerMock.Verify(f => f.ProbeDurationViaFfmpegAsync(testPath, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (File.Exists(testPath)) File.Delete(testPath);
        }
    }

    /// <summary>
    /// Проверяет, что зонд с заранее отменённым токеном не запускает процессы
    /// mkvmerge/ffprobe/ffmpeg для MKV-файла и возвращает null (ишью #122).
    /// </summary>
    [TestMethod]
    public async Task ProbeAsync_PrecancelledToken_DoesNotStartRunnerProcesses()
    {
        // Arrange
        _tempDir = Path.Combine(Path.GetTempPath(), "KToolsProbeCancel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        string testPath = Path.Combine(_tempDir, "clip.mkv");
        File.WriteAllText(testPath, "dummy media content");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var probeService = new MediaProbeService(
            _logServiceMock.Object,
            _mkvmergeRunnerMock.Object,
            _ffmpegRunnerMock.Object,
            _settingsManagerMock.Object
        );

        // Act
        var result = await probeService.ProbeAsync(testPath, cancelled.Token);

        // Assert
        result.Should().BeNull("отменённый зонд не выполняет анализ");
        _mkvmergeRunnerMock.Verify(f => f.IdentifyAsync(It.IsAny<string>(), It.IsAny<ProcessExecutionContext>(), It.IsAny<CancellationToken>()), Times.Never, "отмена до запуска не должна стартовать mkvmerge");
        _ffmpegRunnerMock.Verify(f => f.GetVideoInfoAsync(It.IsAny<string>(), It.IsAny<ProcessExecutionContext>(), It.IsAny<CancellationToken>()), Times.Never, "отмена до запуска не должна стартовать ffprobe");
        _ffmpegRunnerMock.Verify(f => f.ProbeDurationViaFfmpegAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never, "отмена до запуска не должна стартовать заголовочный зонд");
    }

    /// <summary>
    /// Проверяет per-item отмену зонда (ишью #124): отмена активного зонда возвращает null,
    /// а слот семафора освобождается, и следующий зонд того же лимита выполняется успешно.
    /// </summary>
    [TestMethod]
    public async Task CancelProbe_ActiveProbe_ReturnsNullAndFreesSemaphoreSlot()
    {
        // Arrange: лимит в один слот, чтобы утечка слота повесила второй зонд.
        _tempDir = Path.Combine(Path.GetTempPath(), "KToolsProbePerItem_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        string pathA = Path.Combine(_tempDir, "a.mp4");
        string pathB = Path.Combine(_tempDir, "b.mp4");
        File.WriteAllText(pathA, "dummy media content");
        File.WriteAllText(pathB, "dummy media content");

        _settingsManagerMock.SetupGet(s => s.EnableParallel).Returns(false);

        const string jsonWithDuration = """
        {
            "format": { "duration": "123.4" },
            "streams": [
                { "index": 0, "codec_name": "h264", "codec_type": "video", "width": 1920, "height": 1080, "avg_frame_rate": "25/1", "r_frame_rate": "25/1" }
            ]
        }
        """;

        var entered = new ManualResetEventSlim(false);
        _ffmpegRunnerMock
            .Setup(f => f.GetVideoInfoAsync(It.IsAny<string>(), It.IsAny<ProcessExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns(async (string requestedPath, ProcessExecutionContext? context, CancellationToken token) =>
            {
                entered.Set();
                await Task.Delay(400);
                return System.Text.Json.JsonDocument.Parse(jsonWithDuration);
            });

        var probeService = new MediaProbeService(
            _logServiceMock.Object,
            _mkvmergeRunnerMock.Object,
            _ffmpegRunnerMock.Object,
            _settingsManagerMock.Object);

        // Act: запускаем зонд A, дожидаемся входа в процесс, отменяем только его.
        Task<MediaStructure?> probeA = probeService.ProbeAsync(pathA);
        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("зонд A обязан войти в процесс ffprobe");
        probeService.CancelProbe(pathA);
        MediaStructure? resultA = await probeA;

        Task<MediaStructure?> probeB = probeService.ProbeAsync(pathB);
        MediaStructure? resultB = await probeB;

        // Assert
        resultA.Should().BeNull("отменённый per-item зонд возвращает null, а не добегает");
        resultB.Should().NotBeNull("слот семафора обязан освободиться для следующего зонда");
        resultB!.Duration.Should().Be(123.4);
    }

    /// <summary>
    /// Проверяет, что при массовом параллельном зондировании число одновременно
    /// живых проб не превышает выделенный лимит, даже если общая параллельность выше.
    /// </summary>
    [TestMethod]
    public async Task ProbeAsync_ManyConcurrentProbes_LimitsLiveProbesToFour()
    {
        // Arrange: 16 файлов при разрешённой общей параллельности 16.
        _tempDir = Path.Combine(Path.GetTempPath(), "KToolsProbeLimit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        const int fileCount = 16;
        string[] paths = new string[fileCount];
        for (int i = 0; i < fileCount; i++)
        {
            paths[i] = Path.Combine(_tempDir, $"clip{i:00}.mp4");
            File.WriteAllText(paths[i], "dummy media content");
        }

        _settingsManagerMock.SetupGet(s => s.EnableParallel).Returns(true);
        _settingsManagerMock.SetupGet(s => s.MaxParallelTasks).Returns(16);

        const string jsonWithDuration = """
        {
            "format": { "duration": "123.4" },
            "streams": [
                { "index": 0, "codec_name": "h264", "codec_type": "video", "width": 1920, "height": 1080, "avg_frame_rate": "25/1", "r_frame_rate": "25/1" }
            ]
        }
        """;

        int live = 0;
        int peak = 0;
        _ffmpegRunnerMock
            .Setup(f => f.GetVideoInfoAsync(It.IsAny<string>(), It.IsAny<ProcessExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                int current = Interlocked.Increment(ref live);
                int observed = Volatile.Read(ref peak);
                while (current > observed && Interlocked.CompareExchange(ref peak, current, observed) != observed)
                {
                    observed = Volatile.Read(ref peak);
                }

                try
                {
                    await Task.Delay(100);
                }
                finally
                {
                    Interlocked.Decrement(ref live);
                }

                return System.Text.Json.JsonDocument.Parse(jsonWithDuration);
            });

        var probeService = new MediaProbeService(
            _logServiceMock.Object,
            _mkvmergeRunnerMock.Object,
            _ffmpegRunnerMock.Object,
            _settingsManagerMock.Object);

        // Act
        var results = await Task.WhenAll(paths.Select(p => probeService.ProbeAsync(p)));

        // Assert
        results.Should().HaveCount(fileCount);
        results.Should().OnlyContain(r => r != null);
        peak.Should().BeLessThanOrEqualTo(4, "одновременно живых проб не должно быть больше выделенного лимита");
    }
}
