// -*- coding: utf-8 -*-
using FluentAssertions;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.Tests.TestHelpers;

using Moq;

namespace KTools_App.Tests;

/// <summary>
/// Юнит-тесты для комплексного скрипта кодирования видео VideoEncodingScript.
/// Все комментарии написаны на русском языке.
/// </summary>
[TestClass]
public class VideoEncodingScriptTests
{
    private Mock<ILogService> _logServiceMock = null!;
    private Mock<ISettingsManager> _settingsManagerMock = null!;
    private Mock<IPathManager> _pathManagerMock = null!;
    private Mock<IFFmpegRunner> _ffmpegRunnerMock = null!;
    private Mock<IMediaProbeService> _mediaProbeServiceMock = null!;
    private VideoEncodingScript _script = null!;

    [TestInitialize]
    public void Setup()
    {
        _logServiceMock = new Mock<ILogService>();
        _settingsManagerMock = new Mock<ISettingsManager>();
        _pathManagerMock = new Mock<IPathManager>();
        _ffmpegRunnerMock = new Mock<IFFmpegRunner>();
        _mediaProbeServiceMock = new Mock<IMediaProbeService>();

        // Инициализируем мок для фонового определения NVENC
        _ffmpegRunnerMock.Setup(r => r.CheckNvencSupportAsync()).ReturnsAsync(true);

        // Инициализируем реестр энкодеров для тестов
        var encoders = new List<KTools_App.Encoders.IVideoEncoder>
        {
            new KTools_App.Encoders.NvencEncoder(),
            new KTools_App.Encoders.CpuEncoder()
        };
        var hardwareCacheMock = new Mock<KTools_App.Encoders.IHardwareCapabilityCache>();
        hardwareCacheMock.Setup(c => c.IsNvencSupported).Returns(true);
        var registry = new KTools_App.Encoders.VideoEncoderRegistry(encoders, hardwareCacheMock.Object);

        _script = new VideoEncodingScript(
            _logServiceMock.Object,
            _settingsManagerMock.Object,
            _pathManagerMock.Object,
            _ffmpegRunnerMock.Object,
            _mediaProbeServiceMock.Object,
            registry
        );
    }

    /// <summary>
    /// Проверяет базовые свойства скрипта кодирования видео.
    /// </summary>
    [TestMethod]
    public void ScriptProperties_VerifyCorrectValues()
    {
        _script.Category.Should().Be("Видео");
        _script.IconName.Should().Be(AppConstants.ScriptIcons.VideoEncoding);
        _script.FileExtensions.Should().Contain(".mkv");
        _script.RequiredDependencies.Should().Contain("ffmpeg");
    }

    /// <summary>
    /// Кодирование видео обязано идти строго последовательно: параллельный запуск
    /// поднимает по энкодеру на каждый файл очереди и кладёт машину.
    /// </summary>
    [TestMethod]
    public void SupportsParallel_Always_ReturnsFalse()
    {
        _script.SupportsParallel.Should().BeFalse("видеокодирование не должно распараллеливаться");
    }

    /// <summary>
    /// Проверяет, что в схеме доступен единый CPU-энкодер с селектором программного кодека.
    /// </summary>
    [TestMethod]
    public void SettingsSchema_ContainsCpuEncoderWithCodecSelector()
    {
        // Act
        var schema = _script.SettingsSchema;

        // Assert
        var encoderField = schema.FirstOrDefault(f => f.Key == "encoder");
        encoderField.Should().NotBeNull();
        encoderField!.Options.Should().Contain("CPU");

        var cpuCodecField = schema.FirstOrDefault(f => f.Key == "cpu_codec");
        cpuCodecField.Should().NotBeNull();
        cpuCodecField!.Type.Should().Be(SettingType.Combo);
        cpuCodecField.Options.Should().BeEquivalentTo("HEVC / H.265", "AVC / H.264");
    }

    /// <summary>
    /// Проверяет построение аргументов командной строки для NVENC при включенном режиме Lossless.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_NvencLossless_GeneratesCorrectArgs()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        // Настраиваем зондирование медиафайла
        var structure = new MediaStructure
        {
            FilePath = tempSourceFile,
            Duration = 120.0
        };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video stream" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        // Перехватываем аргументы запуска FFmpeg
        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<List<string>>(),
            It.IsAny<List<string>>(),
            It.IsAny<bool>(),
            It.IsAny<double>(),
            It.IsAny<Action<ProgressInfo>>(),
            It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "lossless", true },
            { "v_qp", 0 },
            { "nvenc_preset", "p1" },
            { "force_10bit", false }
        };

        try
        {
            // Act
            var results = await _script.ExecuteSingleAsync(
                tempSourceFile,
                settings,
                tempOutputDir,
                (idx, total, status, pct, fps, bit) => { },
                0,
                1
            );

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("-c:v");
            capturedExtraArgs.Should().Contain("hevc_nvenc");
            capturedExtraArgs.Should().Contain("-preset");
            capturedExtraArgs.Should().Contain("p1");
            capturedExtraArgs.Should().Contain("-rc");
            capturedExtraArgs.Should().Contain("constqp");
            capturedExtraArgs.Should().Contain("-tune");
            capturedExtraArgs.Should().Contain("lossless");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет авторасчет битрейта и буфера при обычном кодировании NVENC (без Lossless).
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_NvencWithAutoBitrate_GeneratesCorrectArgs()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "lossless", false },
            { "nvenc_rc", "vbr_hq" },
            { "v_bitrate", 5000 },
            { "auto_bitrate", true },
            { "nvenc_preset", "p7" },
            { "force_10bit", true }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("p010le"); // Так как force_10bit = true и NVENC
            capturedExtraArgs.Should().Contain("-b:v");
            capturedExtraArgs.Should().Contain("5000k");
            // Проверка авторасчета: minrate = целевой = 5000, maxrate = 5000*2 = 10000, bufsize = maxrate*2 = 20000
            capturedExtraArgs.Should().Contain("-minrate");
            capturedExtraArgs.Should().Contain("5000k");
            capturedExtraArgs.Should().Contain("-maxrate");
            capturedExtraArgs.Should().Contain("10000k");
            capturedExtraArgs.Should().Contain("-bufsize");
            capturedExtraArgs.Should().Contain("20000k");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что при отключенном Lossless генерируется пользовательский пресет и обычный режим битрейта (не constqp).
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_NvencNonLossless_UsesOriginalPresetAndRc()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "lossless", false }, // Отключен Lossless
            { "nvenc_rc", "vbr_hq" },
            { "v_bitrate", 6000 },
            { "auto_bitrate", false },
            { "min_bitrate", 4000 },
            { "max_bitrate", 8000 },
            { "bufsize", 16000 },
            { "nvenc_preset", "p5" }, // Пользовательский пресет p5 вместо p1
            { "force_10bit", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("-preset");
            capturedExtraArgs.Should().Contain("p5"); // Ожидаем p5
            capturedExtraArgs.Should().Contain("-rc");
            capturedExtraArgs.Should().Contain("vbr");
            capturedExtraArgs.Should().NotContain("lossless");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет генерацию аргументов для программного кодирования (libx265 CPU).
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_CpuLibx265_GeneratesCorrectArgs()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "lossless", false },
            { "x265_preset", "slower" },
            { "x265_rc", "CRF" },
            { "x265_crf", 18 },
            { "x265_advanced_options", true },
            { "x265_tune", "animation" },
            { "x265_aq_mode", "2" },
            { "x265_lookahead", "20" },
            { "force_10bit", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("-c:v");
            capturedExtraArgs.Should().Contain("libx265");
            capturedExtraArgs.Should().Contain("-preset");
            capturedExtraArgs.Should().Contain("slower");
            capturedExtraArgs.Should().Contain("-crf");
            capturedExtraArgs.Should().Contain("18");
            capturedExtraArgs.Should().Contain("-tune");
            capturedExtraArgs.Should().Contain("animation");
            capturedExtraArgs.Should().Contain("-x265-params");
            capturedExtraArgs.Should().Contain(s => s.Contains("aq-mode=2"));
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет генерацию аргументов для программного кодирования H.264 (libx264 CPU).
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_CpuLibx264_GeneratesCorrectArgs()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "hevc", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "cpu_codec", "AVC / H.264" },
            { "lossless", false },
            { "x264_preset", "veryfast" },
            { "x264_rc", "CRF" },
            { "x264_crf", 20 },
            { "force_10bit", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("-c:v");
            capturedExtraArgs.Should().Contain("libx264");
            capturedExtraArgs.Should().Contain("-preset");
            capturedExtraArgs.Should().Contain("veryfast");
            capturedExtraArgs.Should().Contain("-crf");
            capturedExtraArgs.Should().Contain("20");
            capturedExtraArgs.Should().NotContain("-tag:v", "H.264 не должен использовать тег hvc1");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет миграцию сохранённого идентификатора encoder=x265 времён отдельного X265Encoder:
    /// кодирование идёт через CPU с кодеком HEVC по умолчанию, прежние настройки x265_* применяются.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_LegacyX265EncoderId_MigratesToCpuHevc()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "x265" },
            { "lossless", false },
            { "x265_preset", "medium" },
            { "x265_rc", "CRF" },
            { "x265_crf", 23 },
            { "force_10bit", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("libx265");
            capturedExtraArgs.Should().Contain("-crf");
            capturedExtraArgs.Should().Contain("23");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет логику вшивания субтитров и временного извлечения встроенных шрифтов.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_WithSubtitlesAndFonts_ExtractsAndBurnsThem()
    {
        // Arrange
        string tempSourceFile = Path.Combine(Path.GetTempPath(), "test_file.mkv");
        File.WriteAllText(tempSourceFile, "dummy media file");

        string tempOutputDir = Path.GetTempPath();

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        // Добавляем видеодорожку
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        // Добавляем дорожку субтитров надписей
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "subtitles", Codec = "ass", Name = "Надписи", IsDefault = true });
        // Добавляем вложенный шрифт
        structure.Attachments.Add(new MediaAttachment { AttachmentId = 0, FileName = "customfont.ttf", MimeType = "application/x-truetype-font" });

        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        // Настраиваем извлечение шрифтов: пакетный запуск ничего не извлекает (fallback по одному файлу)
        _ffmpegRunnerMock.Setup(r => r.ExtractAttachmentsBatchAsync(tempSourceFile, It.IsAny<List<(int StreamIndex, string OutputPath)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>());

        _ffmpegRunnerMock.Setup(r => r.ExtractAttachmentAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockBuilders.ProcessSucceeded());

        // Настраиваем извлечение субтитров (записываем фиктивный файл)
        _ffmpegRunnerMock.Setup(r => r.ExtractSubtitleAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()))
            .Callback<string, int, string, bool, CancellationToken, ProcessExecutionContext>((inP, idx, outP, rel, ct, processContext) =>File.WriteAllText(outP, "[Events]\nDialogue: ..."))
            .ReturnsAsync(MockBuilders.ProcessSucceeded());

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "lossless", true },
            { "v_qp", 0 },
            { "nvenc_preset", "p1" },
            { "force_10bit", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            _ffmpegRunnerMock.Verify(r => r.ExtractAttachmentAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
            _ffmpegRunnerMock.Verify(r => r.ExtractSubtitleAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);

            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("-vf");
            capturedExtraArgs.Should().Contain(s => s.Contains("subtitles=filename=") && s.Contains("fontsdir="));
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет генерацию аргументов для программного кодирования (libx265 CPU) в режиме битрейта (ABR).
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_CpuLibx265_BitrateMode_GeneratesCorrectArgs()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "lossless", false },
            { "x265_preset", "medium" },
            { "x265_rc", "Битрейт (ABR)" },
            { "x265_v_bitrate", 5500 },
            { "x265_advanced_options", true },
            { "x265_tune", "grain" },
            { "x265_aq_mode", "1" },
            { "x265_lookahead", "30" },
            { "force_10bit", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("-c:v");
            capturedExtraArgs.Should().Contain("libx265");
            capturedExtraArgs.Should().Contain("-b:v");
            capturedExtraArgs.Should().Contain("5500k");
            capturedExtraArgs.Should().Contain("-maxrate");
            capturedExtraArgs.Should().Contain("11000k");
            capturedExtraArgs.Should().Contain("-bufsize");
            capturedExtraArgs.Should().Contain("22000k");
            capturedExtraArgs.Should().Contain("-tune");
            capturedExtraArgs.Should().Contain("grain");
            capturedExtraArgs.Should().Contain("-x265-params");
            capturedExtraArgs.Should().Contain(s => s.Contains("aq-mode=1") && s.Contains("rc-lookahead=30"));
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет корректность выбора аудиодорожки по приоритету языков,
    /// когда в настройках приоритета указан код 'rus', а в дорожке — 'ru'.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_AudioLangPriority_SelectsRuTrackForRusPriority()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        // Видеопоток
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Видео" });
        // Первая аудиодорожка: японская, установлена как дорожка по умолчанию
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "audio", Codec = "aac", Language = "jpn", IsDefault = true, Name = "Japanese Audio" });
        // Вторая аудиодорожка: русская, не по умолчанию
        structure.Tracks.Add(new MediaTrack { TrackId = 2, TrackType = "audio", Codec = "aac", Language = "ru", IsDefault = false, Name = "Russian Audio" });
        
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "x265_preset", "medium" },
            { "x265_rc", "Битрейт (ABR)" },
            { "x265_v_bitrate", 2000 },
            { "audio_codec", "copy" },
            { "audio_lang_priority", new List<Dictionary<string, object>>
                {
                    new() { { "word", "rus" }, { "active", true } },
                    new() { { "word", "jpn" }, { "active", false } }
                }
            }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            // Проверяем, что в аргументах запуска FFmpeg для аудиопотока выбран относительный индекс 1 (соответствует второй аудиодорожке, т.е. TrackId=2)
            // Картографирование дорожек в FFmpeg для аудио: "-map 0:a:1"
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("-map");
            capturedExtraArgs.Should().Contain("0:a:1?");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что при использовании кодека NVENC HEVC добавляется флаг -tag:v hvc1 для совместимости с MP4.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_NvencHevc_IncludesTagHvc1()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 30.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "nvenc" },
            { "output_container", ".mp4" },
            { "lossless", true },
            { "v_qp", 0 }
        };

        try
        {
            // Act
            string targetMp4 = Path.Combine(tempOutputDir, "test_output.mp4");
            await _script.ExecuteSingleAsync(tempSourceFile, settings, targetMp4, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("-tag:v");
            capturedExtraArgs.Should().Contain("hvc1");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что при burn_in_subtitles = false надписи не извлекаются и не добавлены в фильтр -vf.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_BurnInDisabled_DoesNotAddSubtitlesFilter()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 30.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "subtitle", Codec = "ass", Name = "Надписи" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain("-vf");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что выбранный кастомный контейнер output_container (.mkv) учитывается при сборке пути.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_CustomContainer_GeneratesCorrectExtension()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 30.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        string? capturedOutputPath = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedOutputPath = outP
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "output_container", ".mkv" }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedOutputPath.Should().NotBeNull();
            capturedOutputPath.Should().EndWith(".mkv");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет наличие всех необходимых полей параметров для фильтра автоматической обрезки в схеме настроек (Expander).
    /// </summary>
    [TestMethod]
    public void SettingsSchema_ContainsAutoCropFields()
    {
        // Act
        var schema = _script.SettingsSchema;

        // Assert
        var cropEnabled = schema.FirstOrDefault(f => f.Key == "autocrop_enabled");
        cropEnabled.Should().NotBeNull();
        cropEnabled!.Type.Should().Be(SettingType.Expander);
        cropEnabled.Group.Should().Be("Видео:Фильтры");
        cropEnabled.ChildFields.Should().NotBeNull();
        cropEnabled.ChildFields.Should().HaveCount(8);

        var cropLimit = cropEnabled.ChildFields.FirstOrDefault(f => f.Key == "autocrop_limit");
        cropLimit.Should().NotBeNull();
        cropLimit!.Type.Should().Be(SettingType.Float);

        var cropRound = cropEnabled.ChildFields.FirstOrDefault(f => f.Key == "autocrop_round");
        cropRound.Should().NotBeNull();
        cropRound!.Type.Should().Be(SettingType.Int);
        cropRound.DefaultValue.Should().Be(2, "дефолтная кратность только чётность: большее значение cropdetect округляет область вниз и срезает живой контент");

        var cropMode = cropEnabled.ChildFields.FirstOrDefault(f => f.Key == "autocrop_mode");
        cropMode.Should().NotBeNull();
        cropMode!.Type.Should().Be(SettingType.Combo);
        cropMode.Options.Should().Contain(new[] { "black", "mvedges" });

        var cropProbe = cropEnabled.ChildFields.FirstOrDefault(f => f.Key == "autocrop_probe_frames");
        cropProbe.Should().NotBeNull();

        var cropSkip = cropEnabled.ChildFields.FirstOrDefault(f => f.Key == "autocrop_skip_frames");
        cropSkip.Should().NotBeNull();

        var cropReset = cropEnabled.ChildFields.FirstOrDefault(f => f.Key == "autocrop_reset_frames");
        cropReset.Should().NotBeNull();

        var cropPoints = cropEnabled.ChildFields.FirstOrDefault(f => f.Key == "autocrop_probe_points");
        cropPoints.Should().NotBeNull();
        cropPoints!.Type.Should().Be(SettingType.Int);

        var cropTolerance = cropEnabled.ChildFields.FirstOrDefault(f => f.Key == "autocrop_tolerance");
        cropTolerance.Should().NotBeNull();
        cropTolerance!.Type.Should().Be(SettingType.Int);
    }

    /// <summary>
    /// Проверяет, что при включенном AutoCrop выполняется вызов DetectCropAsync и формируется фильтр crop в -vf.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_AutoCropEnabled_AppliesCropFilter()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Resolution = "1920x1080", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        _ffmpegRunnerMock.Setup(r => r.DetectCropAsync(
            tempSourceFile,
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()
        )).ReturnsAsync("1920:800:0:140");

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "autocrop_enabled", true },
            { "autocrop_limit", 0.094 },
            { "autocrop_round", 16 },
            { "burn_in_subtitles", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("crop=1920:800:0:140");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет установку текста бейджика кадрирования на элементе очереди при обнаружении черных полос.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_AutoCropDetected_SetsCropBadgeOnQueueItem()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "hevc", Resolution = "1920x1080", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        _ffmpegRunnerMock.Setup(r => r.DetectCropAsync(
            tempSourceFile,
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()
        )).ReturnsAsync("1920:816:0:132");

        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var queueItem = new FileQueueItem(tempSourceFile);
        _script.FilesQueue.Add(queueItem);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "autocrop_enabled", true },
            { "burn_in_subtitles", false }
        };
        UseLiveSettings(settings);

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            queueItem.CropBadgeText.Should().Be("1920x1080 ➔ 1920x816");
            queueItem.HasCropBadge.Should().BeTrue();
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет отмену микрообрезки по ширине или высоте, если разница не превышает порог tolerance.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_AutoCropTolerance_CancelsMicroCrop()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "hevc", Resolution = "1920x1080", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        // Имитируем, что детектор отрезал 8px с боков (1904px) и полосы по высоте (800px)
        _ffmpegRunnerMock.Setup(r => r.DetectCropAsync(
            tempSourceFile,
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()
        )).ReturnsAsync("1904:800:8:140");

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var queueItem = new FileQueueItem(tempSourceFile);
        _script.FilesQueue.Add(queueItem);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "autocrop_enabled", true },
            { "autocrop_tolerance", 16 }, // Порог 16px: разница 1920 - 1904 = 16px должна сброситься в 1920
            { "burn_in_subtitles", false }
        };
        UseLiveSettings(settings);

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert: ширина восстановлена до 1920, центрирование cropX = 0, высота 800 (полосы 140px)
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("crop=1920:800:0:140");
            queueItem.CropBadgeText.Should().Be("1920x1080 ➔ 1920x800");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет отмену кадрирования, если в одной из контрольных точек обнаружен полнокадровый фрагмент (IMAX / Open Matte).
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_AutoCropImax_CancelsCropWhenFullScreenDetectedInAnyPoint()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "hevc", Resolution = "1920x1080", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        // В первой точке (15s) - 1920x800, во второй точке (30s) - IMAX полноэкранный 1920x1080
        _ffmpegRunnerMock.SetupSequence(r => r.DetectCropAsync(
            tempSourceFile,
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()
        ))
        .ReturnsAsync("1920:800:0:140")
        .ReturnsAsync("1920:1080:0:0")
        .ReturnsAsync("1920:800:0:140");

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var queueItem = new FileQueueItem(tempSourceFile);
        _script.FilesQueue.Add(queueItem);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "autocrop_enabled", true },
            { "autocrop_probe_points", 3 },
            { "burn_in_subtitles", false }
        };
        UseLiveSettings(settings);

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert: кроп не должен применяться вовсе
            if (capturedExtraArgs != null && capturedExtraArgs.Contains("-vf"))
            {
                int vfIdx = capturedExtraArgs.IndexOf("-vf");
                capturedExtraArgs[vfIdx + 1].Should().NotContain("crop=");
            }
            queueItem.HasCropBadge.Should().BeFalse();
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что при асимметричных полосах итог берётся по объединению точек,
    /// а не по центрированию: нижний край — максимум по точкам.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_AutoCropAsymmetricBands_UsesUnionBottomEdge()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Resolution = "1920x1080", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        // Точки дают нижние края 940 и 938: объединение обязано оставить 940 (высота 798),
        // а не центрировать 798 по кадру (y=141) и не резать контент снизу.
        _ffmpegRunnerMock.SetupSequence(r => r.DetectCropAsync(
            tempSourceFile,
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()
        ))
        .ReturnsAsync("1920:798:0:142")
        .ReturnsAsync("1920:796:0:142")
        .ReturnsAsync("1920:798:0:142");

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "autocrop_enabled", true },
            { "autocrop_round", 2 },
            { "burn_in_subtitles", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("crop=1920:798:0:142");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет объединение по верхнему краю: итог начинается с минимальной y
    /// и заканчивается на максимальном нижнем крае, контент не режется.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_AutoCropUnionTopEdge_KeepsEarliestContent()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Resolution = "1920x1080", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        // Точки 1920x776@130 (нижний край 906) и 1920x798@142 (нижний край 940):
        // правильный единый прямоугольник — 1920x810@130, а не max+центр (y=140).
        _ffmpegRunnerMock.SetupSequence(r => r.DetectCropAsync(
            tempSourceFile,
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()
        ))
        .ReturnsAsync("1920:776:0:130")
        .ReturnsAsync("1920:798:0:142")
        .ReturnsAsync("1920:776:0:130");

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "autocrop_enabled", true },
            { "autocrop_round", 2 },
            { "burn_in_subtitles", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("crop=1920:810:0:130");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет боковые полосы (pillarbox): x берётся из детекта, а не центрируется.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_AutoCropPillarbox_UsesDetectedXOffset()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Resolution = "1920x1080", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        SetupCropDetection(tempSourceFile, "1400:1080:260:0");

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) =>capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "autocrop_enabled", true },
            { "autocrop_round", 2 },
            { "burn_in_subtitles", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("crop=1400:1080:260:0");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что после неуспешного запуска (сбой зондирования структуры)
    /// фоновое превью снова работает: флаг выполнения сброшен, бейдж обновляется.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ProbeFailure_ResetsExecutingFlagForPreview()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Resolution = "1920x1080", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("ffprobe недоступен"));

        var queueItem = new FileQueueItem(tempSourceFile) { MediaInfo = structure };
        _script.FilesQueue.Add(queueItem);

        var liveSettings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "autocrop_enabled", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };
        UseLiveSettings(liveSettings);

        try
        {
            // Act: запуск падает на зондировании структуры
            ExecutionResult result = await _script.ExecuteSingleAsync(
                tempSourceFile,
                new Dictionary<string, object> { { "encoder", "cpu" } },
                Path.GetTempPath(),
                (idx, total, status, pct, fps, bit) => { },
                0,
                1);

            // Assert: запуск неуспешен, но превью не мёртво — бейдж обновляется
            // (1920x1080 * 0.5 = 960x540, высота приводится к стандартному ряду 480 -> 852x480)
            result.IsFailure.Should().BeTrue();
            _script.NotifySettingsChanged();
            await WaitForBadgeAsync(queueItem, "1920x1080 ➔ 852x480");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что неудачная подмена оригинала не сообщается как успех:
    /// результат частичный с кодом source-replacement-failed, исходник сохраняется.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SourceReplacementFails_ReportsPartialAndKeepsSource()
    {
        // Arrange
        using var scope = new TempDirectoryScope();
        string source = scope.CreateFile("encode.mkv", "оригинал");
        SetupStructure(source);
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "overwrite_source", true }
        };

        // Act — FFmpeg «успешен», но файл результата не создан
        ExecutionResult result = await _script.ExecuteSingleAsync(
            source,
            settings,
            outputPath: null,
            progressCallback: (idx, total, status, pct, fps, bit) => { },
            fileIndex: 0,
            totalCount: 1);

        // Assert
        result.Status.Should().Be(ExecutionStatus.PartiallySucceeded,
            "неудачная подмена оригинала не является полным успехом");
        result.ErrorCode.Should().Be("source-replacement-failed");
        result.OutputExists.Should().BeFalse("выходной файл не создан");
        result.CleanupState.Should().Be(CleanupState.Failed);
        File.Exists(source).Should().BeTrue("исходный файл обязан сохраниться");
        File.ReadAllText(source).Should().Be("оригинал");
    }

    /// <summary>
    /// Проверяет, что неудачная подмена не оставляет временных артефактов на диске.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SourceReplacementFails_LeavesNoArtifacts()
    {
        // Arrange
        using var scope = new TempDirectoryScope();
        string source = scope.CreateFile("encode-artifacts.mkv", "оригинал");
        SetupStructure(source);
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "overwrite_source", true }
        };

        // Act
        await _script.ExecuteSingleAsync(
            source,
            settings,
            outputPath: null,
            progressCallback: (idx, total, status, pct, fps, bit) => { },
            fileIndex: 0,
            totalCount: 1);

        // Assert
        Directory.GetFiles(scope.RootPath).Should().ContainSingle("на диске остаётся только исходный файл");
    }

    /// <summary>
    /// Проверяет успешную подмену оригинала: результат оказывается по пути исходника.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SourceReplacementSucceeds_ReturnsSucceeded()
    {
        // Arrange
        using var scope = new TempDirectoryScope();
        string source = scope.CreateFile("encode-good.mkv", "оригинал");
        SetupStructure(source);
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).ReturnsAsync((string input, string output, List<string> extra, List<string> inputArgs, bool overwrite, double duration, Action<ProgressInfo> onProgress, CancellationToken token, ProcessExecutionContext? processContext) =>
        {
            File.WriteAllText(output, "перекодировано");
            return MockBuilders.ProcessSucceeded();
        });

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "overwrite_source", true }
        };

        // Act
        ExecutionResult result = await _script.ExecuteSingleAsync(
            source,
            settings,
            outputPath: null,
            progressCallback: (idx, total, status, pct, fps, bit) => { },
            fileIndex: 0,
            totalCount: 1);

        // Assert
        result.Status.Should().Be(ExecutionStatus.Succeeded);
        result.OutputFile.Should().Be(source);
        result.OutputExists.Should().BeTrue();
        File.ReadAllText(source).Should().Be("перекодировано");
    }

    private void SetupStructure(string path)
    {
        MediaStructure structure = new() { FilePath = path, Duration = 10.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(path, It.IsAny<CancellationToken>())).ReturnsAsync(structure);
    }

    /// <summary>
    /// Проверяет присутствие поля настройки sub_not_found_action в блоке и вкладке Субтитры.
    /// </summary>
    [TestMethod]
    public void SettingsSchema_ContainsSubNotFoundActionField()
    {
        var schema = _script.SettingsSchema;
        schema.Should().NotBeNull();

        var field = schema.Find(f => f.Key == "sub_not_found_action");
        field.Should().NotBeNull();
        field!.Group.Should().Be("Субтитры");
        field.Type.Should().Be(SettingType.Combo);
        field.DefaultValue.Should().Be("Пропускать хардсаб");
        field.Options.Should().Contain("Пропускать хардсаб");
        field.Options.Should().Contain("Спрашивать");
    }

    /// <summary>
    /// Проверяет, что при отсутствии совпадений по ключевым словам и режиме 'Пропускать хардсаб' сторонние субтитры не вшиваются.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SubtitlesNotFound_SkipHardsubMode_DoesNotExtractOrBurnSubtitles()
    {
        // Arrange
        string tempSourceFile = Path.Combine(Path.GetTempPath(), "test_nosubs.mkv");
        File.WriteAllText(tempSourceFile, "dummy media");

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 30.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        // Дорожка не содержит ключевого слова "Надписи"
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "subtitles", Codec = "ass", Name = "Full Dialogue", IsDefault = true });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, ctx) => capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "burn_in_subtitles", true },
            { "sub_not_found_action", "Пропускать хардсаб" }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, Path.GetTempPath(), (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert: субтитры не извлекались и не передавались в фильтр -vf
            _ffmpegRunnerMock.Verify(r => r.ExtractSubtitleAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>(), It.IsAny<ProcessExecutionContext>()), Times.Never);
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain(s => s.Contains("subtitles="));
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что при режиме 'Спрашивать' пользователю предлагается выбор дорожки через диалог, и выбранная дорожка вшивается.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SubtitlesNotFound_AskMode_UserChoosesTrack_ExtractsAndBurnsChosenTrack()
    {
        // Arrange
        string tempSourceFile = Path.Combine(Path.GetTempPath(), "test_ask_subs.mkv");
        File.WriteAllText(tempSourceFile, "dummy media");

        var chosenTrack = new MediaTrack { TrackId = 2, TrackType = "subtitles", Codec = "ass", Name = "User Chosen Subs" };
        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 30.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "subtitles", Codec = "ass", Name = "Full Dialogue" });
        structure.Tracks.Add(chosenTrack);
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        var dialogMock = new Mock<IDialogService>();
        dialogMock.Setup(d => d.ChooseSubtitleTrackAsync(
                Path.GetFileName(tempSourceFile),
                It.IsAny<IReadOnlyList<MediaTrack>>()))
            .ReturnsAsync(chosenTrack);

        var encoders = new List<KTools_App.Encoders.IVideoEncoder>
        {
            new KTools_App.Encoders.NvencEncoder(),
            new KTools_App.Encoders.CpuEncoder()
        };
        var hardwareCacheMock = new Mock<KTools_App.Encoders.IHardwareCapabilityCache>();
        hardwareCacheMock.Setup(c => c.IsNvencSupported).Returns(true);
        var registry = new KTools_App.Encoders.VideoEncoderRegistry(encoders, hardwareCacheMock.Object);

        var scriptWithDialog = new VideoEncodingScript(
            _logServiceMock.Object,
            _settingsManagerMock.Object,
            _pathManagerMock.Object,
            _ffmpegRunnerMock.Object,
            _mediaProbeServiceMock.Object,
            registry,
            dialogMock.Object);

        _ffmpegRunnerMock.Setup(r => r.ExtractSubtitleAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>(), It.IsAny<ProcessExecutionContext>()))
            .Callback<string, int, string, bool, CancellationToken, ProcessExecutionContext>((inP, idx, outP, rel, ct, ctx) => File.WriteAllText(outP, "[Events]\nDialogue: ..."))
            .ReturnsAsync(MockBuilders.ProcessSucceeded());

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, ctx) => capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "burn_in_subtitles", true },
            { "sub_not_found_action", "Спрашивать" }
        };

        try
        {
            // Act
            await scriptWithDialog.ExecuteSingleAsync(tempSourceFile, settings, Path.GetTempPath(), (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            dialogMock.Verify(d => d.ChooseSubtitleTrackAsync(Path.GetFileName(tempSourceFile), It.IsAny<IReadOnlyList<MediaTrack>>()), Times.Once);
            _ffmpegRunnerMock.Verify(r => r.ExtractSubtitleAsync(tempSourceFile, 1, It.IsAny<string>(), true, It.IsAny<CancellationToken>(), It.IsAny<ProcessExecutionContext>()), Times.Once);
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain(s => s.Contains("subtitles="));
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что при режиме 'Спрашивать', если пользователь отменил диалог (null), хардсаб пропускается.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SubtitlesNotFound_AskMode_UserSkips_DoesNotBurnSubtitles()
    {
        // Arrange
        string tempSourceFile = Path.Combine(Path.GetTempPath(), "test_ask_skip.mkv");
        File.WriteAllText(tempSourceFile, "dummy media");

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 30.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "subtitles", Codec = "ass", Name = "Full Dialogue" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        var dialogMock = new Mock<IDialogService>();
        dialogMock.Setup(d => d.ChooseSubtitleTrackAsync(
                Path.GetFileName(tempSourceFile),
                It.IsAny<IReadOnlyList<MediaTrack>>()))
            .ReturnsAsync((MediaTrack?)null); // Пользователь нажал "Пропустить хардсаб"

        var encoders = new List<KTools_App.Encoders.IVideoEncoder>
        {
            new KTools_App.Encoders.NvencEncoder(),
            new KTools_App.Encoders.CpuEncoder()
        };
        var hardwareCacheMock = new Mock<KTools_App.Encoders.IHardwareCapabilityCache>();
        hardwareCacheMock.Setup(c => c.IsNvencSupported).Returns(true);
        var registry = new KTools_App.Encoders.VideoEncoderRegistry(encoders, hardwareCacheMock.Object);

        var scriptWithDialog = new VideoEncodingScript(
            _logServiceMock.Object,
            _settingsManagerMock.Object,
            _pathManagerMock.Object,
            _ffmpegRunnerMock.Object,
            _mediaProbeServiceMock.Object,
            registry,
            dialogMock.Object);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, ctx) => capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "burn_in_subtitles", true },
            { "sub_not_found_action", "Спрашивать" }
        };

        try
        {
            // Act
            await scriptWithDialog.ExecuteSingleAsync(tempSourceFile, settings, Path.GetTempPath(), (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            dialogMock.Verify(d => d.ChooseSubtitleTrackAsync(Path.GetFileName(tempSourceFile), It.IsAny<IReadOnlyList<MediaTrack>>()), Times.Once);
            _ffmpegRunnerMock.Verify(r => r.ExtractSubtitleAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>(), It.IsAny<ProcessExecutionContext>()), Times.Never);
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain(s => s.Contains("subtitles="));
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что значение 'Спрашивать' с другим регистром и пробелами тоже приводит к запросу выбора дорожки.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SubtitlesNotFound_AskModeValueCaseInsensitive_AsksUser()
    {
        // Arrange
        string tempSourceFile = Path.Combine(Path.GetTempPath(), "test_ask_case.mkv");
        File.WriteAllText(tempSourceFile, "dummy media");

        var chosenTrack = new MediaTrack { TrackId = 1, TrackType = "subtitles", Codec = "ass", Name = "Full Dialogue" };
        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 30.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        structure.Tracks.Add(chosenTrack);
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        var dialogMock = new Mock<IDialogService>();
        dialogMock.Setup(d => d.ChooseSubtitleTrackAsync(
                Path.GetFileName(tempSourceFile),
                It.IsAny<IReadOnlyList<MediaTrack>>()))
            .ReturnsAsync(chosenTrack);

        var encoders = new List<KTools_App.Encoders.IVideoEncoder>
        {
            new KTools_App.Encoders.NvencEncoder(),
            new KTools_App.Encoders.CpuEncoder()
        };
        var hardwareCacheMock = new Mock<KTools_App.Encoders.IHardwareCapabilityCache>();
        hardwareCacheMock.Setup(c => c.IsNvencSupported).Returns(true);
        var registry = new KTools_App.Encoders.VideoEncoderRegistry(encoders, hardwareCacheMock.Object);

        var scriptWithDialog = new VideoEncodingScript(
            _logServiceMock.Object,
            _settingsManagerMock.Object,
            _pathManagerMock.Object,
            _ffmpegRunnerMock.Object,
            _mediaProbeServiceMock.Object,
            registry,
            dialogMock.Object);

        _ffmpegRunnerMock.Setup(r => r.ExtractSubtitleAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>(), It.IsAny<ProcessExecutionContext>()))
            .Callback<string, int, string, bool, CancellationToken, ProcessExecutionContext>((inP, idx, outP, rel, ct, ctx) => File.WriteAllText(outP, "[Events]\nDialogue: ..."))
            .ReturnsAsync(MockBuilders.ProcessSucceeded());

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, ctx) => capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "burn_in_subtitles", true },
            { "sub_not_found_action", "  спрашивать " }
        };

        try
        {
            // Act
            await scriptWithDialog.ExecuteSingleAsync(tempSourceFile, settings, Path.GetTempPath(), (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            dialogMock.Verify(d => d.ChooseSubtitleTrackAsync(Path.GetFileName(tempSourceFile), It.IsAny<IReadOnlyList<MediaTrack>>()), Times.Once);
            _ffmpegRunnerMock.Verify(r => r.ExtractSubtitleAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>(), It.IsAny<ProcessExecutionContext>()), Times.Once);
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что при режиме 'Спрашивать' и полном отсутствии дорожек субтитров запрос не показывается:
    /// выбирать не из чего, хардсаб пропускается без извлечения.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SubtitlesNotFound_AskMode_NoTracks_DoesNotAskAndSkips()
    {
        // Arrange
        string tempSourceFile = Path.Combine(Path.GetTempPath(), "test_ask_no_tracks.mkv");
        File.WriteAllText(tempSourceFile, "dummy media");

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 30.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "audio", Codec = "aac", Name = "Audio" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        var dialogMock = new Mock<IDialogService>();
        dialogMock.Setup(d => d.ChooseSubtitleTrackAsync(
                Path.GetFileName(tempSourceFile),
                It.IsAny<IReadOnlyList<MediaTrack>>()))
            .ReturnsAsync((MediaTrack?)null);

        var encoders = new List<KTools_App.Encoders.IVideoEncoder>
        {
            new KTools_App.Encoders.NvencEncoder(),
            new KTools_App.Encoders.CpuEncoder()
        };
        var hardwareCacheMock = new Mock<KTools_App.Encoders.IHardwareCapabilityCache>();
        hardwareCacheMock.Setup(c => c.IsNvencSupported).Returns(true);
        var registry = new KTools_App.Encoders.VideoEncoderRegistry(encoders, hardwareCacheMock.Object);

        var scriptWithDialog = new VideoEncodingScript(
            _logServiceMock.Object,
            _settingsManagerMock.Object,
            _pathManagerMock.Object,
            _ffmpegRunnerMock.Object,
            _mediaProbeServiceMock.Object,
            registry,
            dialogMock.Object);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, ctx) => capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "burn_in_subtitles", true },
            { "sub_not_found_action", "Спрашивать" }
        };

        try
        {
            // Act
            await scriptWithDialog.ExecuteSingleAsync(tempSourceFile, settings, Path.GetTempPath(), (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            dialogMock.Verify(d => d.ChooseSubtitleTrackAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<MediaTrack>>()), Times.Never);
            _ffmpegRunnerMock.Verify(r => r.ExtractSubtitleAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>(), It.IsAny<ProcessExecutionContext>()), Times.Never);
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain(s => s.Contains("subtitles="));
            _logServiceMock.Verify(l => l.Write(
                "script.video_encoding.subtitles_not_found_skipped",
                LogLevel.Info,
                LogStatus.Skipped,
                It.Is<string>(m => m.Contains("нет дорожек субтитров")),
                It.IsAny<Exception>(),
                It.IsAny<string>(),
                It.IsAny<LogContext>(),
                It.IsAny<IReadOnlyDictionary<string, object?>>()), Times.Once);
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что при режиме 'Спрашивать', но без подключённой службы диалогов кодирование
    /// продолжается без запроса и без исключения: хардсаб пропускается.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SubtitlesNotFound_AskMode_NoDialogService_SkipsWithoutThrow()
    {
        // Arrange
        string tempSourceFile = Path.Combine(Path.GetTempPath(), "test_ask_no_dialog.mkv");
        File.WriteAllText(tempSourceFile, "dummy media");

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 30.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "subtitles", Codec = "ass", Name = "Full Dialogue" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);

        List<string>? capturedExtraArgs = null;
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, ctx) => capturedExtraArgs = extArgs
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "burn_in_subtitles", true },
            { "sub_not_found_action", "Спрашивать" }
        };

        try
        {
            // Act: базовый _script собран без службы диалогов.
            await _script.ExecuteSingleAsync(tempSourceFile, settings, Path.GetTempPath(), (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            _ffmpegRunnerMock.Verify(r => r.ExtractSubtitleAsync(tempSourceFile, It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>(), It.IsAny<ProcessExecutionContext>()), Times.Never);
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain(s => s.Contains("subtitles="));
            _logServiceMock.Verify(l => l.Write(
                "script.video_encoding.subtitles_prompt_unavailable",
                LogLevel.Warning,
                LogStatus.Skipped,
                It.IsAny<string>(),
                It.IsAny<Exception>(),
                It.IsAny<string>(),
                It.IsAny<LogContext>(),
                It.IsAny<IReadOnlyDictionary<string, object?>>()), Times.Once);
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Создаёт структуру с одной видеодорожкой заданного разрешения для тестов масштабирования.
    /// </summary>
    private MediaStructure CreateScaleStructure(string file, string resolution)
    {
        var structure = new MediaStructure { FilePath = file, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Resolution = resolution, Name = "Video" });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(file, It.IsAny<CancellationToken>())).ReturnsAsync(structure);
        return structure;
    }

    /// <summary>
    /// Подменяет живые настройки скрипта, читаемые фоновым превью, заданным словарём.
    /// </summary>
    private void UseLiveSettings(Dictionary<string, object> settings)
    {
        _settingsManagerMock.Setup(m => m.GetAllSettingsInGroup(It.IsAny<string>())).Returns(settings);
    }

    /// <summary>
    /// Ожидает появления ожидаемого текста бейджа у элемента очереди.
    /// </summary>
    private static async Task WaitForBadgeAsync(FileQueueItem item, string expected, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (string.Equals(item.CropBadgeText, expected, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(100);
        }

        item.CropBadgeText.Should().Be(expected);
    }

    /// <summary>
    /// Перехватывает аргументы запуска FFmpeg для проверки собранной команды кодирования.
    /// </summary>
    private void SetupRunCapture(Action<List<string>> onCapture)
    {
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, processContext) => onCapture(extArgs)
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());
    }

    /// <summary>
    /// Настраивает детектор чёрных полос на возврат заданной области кадрирования во всех точках.
    /// </summary>
    private void SetupCropDetection(string file, string crop)
    {
        _ffmpegRunnerMock.Setup(r => r.DetectCropAsync(
            file,
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<double>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<int>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()
        )).ReturnsAsync(crop);
    }

    /// <summary>
    /// Настраивает извлечение субтитров с записью фиктивного файла для проверки фильтра hardsub.
    /// </summary>
    private void SetupSubtitleExtraction(string file)
    {
        _ffmpegRunnerMock.Setup(r => r.ExtractSubtitleAsync(
            file,
            It.IsAny<int>(),
            It.IsAny<string>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<ProcessExecutionContext>()
        )).Callback<string, int, string, bool, CancellationToken, ProcessExecutionContext>(
            (inP, idx, outP, rel, ct, processContext) => File.WriteAllText(outP, "[Events]\nDialogue: ...")
        ).ReturnsAsync(MockBuilders.ProcessSucceeded());
    }

    /// <summary>
    /// Проверяет наличие экспандера изменения разрешения и дочерних полей в схеме настроек.
    /// </summary>
    [TestMethod]
    public void SettingsSchema_ContainsResizeFields()
    {
        // Act
        var schema = _script.SettingsSchema;

        // Assert
        var resizeEnabled = schema.FirstOrDefault(f => f.Key == "resize_enabled");
        resizeEnabled.Should().NotBeNull();
        resizeEnabled!.Type.Should().Be(SettingType.Expander);
        resizeEnabled.Group.Should().Be("Видео:Фильтры");
        resizeEnabled.DefaultValue.Should().Be(false);
        resizeEnabled.ChildFields.Should().NotBeNull();
        resizeEnabled.ChildFields.Should().HaveCount(3);

        var factor = resizeEnabled.ChildFields.FirstOrDefault(f => f.Key == "resize_factor");
        factor.Should().NotBeNull();
        factor!.Type.Should().Be(SettingType.Combo);
        factor.DefaultValue.Should().Be("0.5");
        factor.Options.Should().BeEquivalentTo("0.25", "0.5", "0.75", "1.5", "2.0");

        var algorithm = resizeEnabled.ChildFields.FirstOrDefault(f => f.Key == "resize_algorithm");
        algorithm.Should().NotBeNull();
        algorithm!.Type.Should().Be(SettingType.Combo);
        algorithm.DefaultValue.Should().Be("lanczos");
        algorithm.Options.Should().Contain(new[] { "lanczos", "bicubic", "bilinear", "spline" });

        var allowUpscale = resizeEnabled.ChildFields.FirstOrDefault(f => f.Key == "resize_allow_upscale");
        allowUpscale.Should().NotBeNull();
        allowUpscale!.Type.Should().Be(SettingType.Checkbox);
        allowUpscale.DefaultValue.Should().Be(false);

        schema.Should().NotContain(f => f.Key == "resize_mode");
        schema.SelectMany(f => f.ChildFields).Should().NotContain(f => f.Key == "resize_target");
    }

    /// <summary>
    /// Проверяет, что включённый ресайз добавляет фильтр scale с разрешением от исходника.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeEnabled_AppliesScaleFilter()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "3840x2160");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert: 3840x2160 × 0.5 даёт ровно стандартное 1920x1080
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=1920:1080:flags=lanczos");
            _logServiceMock.Verify(l => l.Write(
                "scale.applied",
                LogLevel.Info,
                LogStatus.Succeeded,
                It.IsAny<string>(),
                It.IsAny<Exception>(),
                It.IsAny<string>(),
                It.IsAny<LogContext>(),
                It.IsAny<IReadOnlyDictionary<string, object?>>()), Times.Once);
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет, что выключенный ресайз не добавляет фильтр scale в команду.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeDisabled_OmitsScaleFilter()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "3840x2160");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain("-vf");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет строгий порядок фильтров subtitles, crop, scale при совместном применении.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeWithCropAndSubtitles_PreservesFilterOrder()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;

        var structure = new MediaStructure { FilePath = tempSourceFile, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Resolution = "3840x2160", Name = "Video" });
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "subtitles", Codec = "ass", Name = "Надписи", IsDefault = true });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(tempSourceFile, It.IsAny<CancellationToken>())).ReturnsAsync(structure);
        SetupSubtitleExtraction(tempSourceFile);
        SetupCropDetection(tempSourceFile, "3840:1600:0:280");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", true },
            { "autocrop_enabled", true },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            string vf = capturedExtraArgs[vfIdx + 1];
            int subIdx = vf.IndexOf("subtitles=", StringComparison.Ordinal);
            int cropIdx = vf.IndexOf("crop=", StringComparison.Ordinal);
            int scaleIdx = vf.IndexOf("scale=", StringComparison.Ordinal);
            subIdx.Should().BeGreaterThanOrEqualTo(0);
            cropIdx.Should().BeGreaterThan(subIdx);
            scaleIdx.Should().BeGreaterThan(cropIdx);
            vf.Should().Contain("crop=3840:1600:0:280");
            vf.Should().Contain("scale=1728:720:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет пропуск масштабирования при запрещённом увеличении кадра.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeUpscaleDenied_SkipsScale()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1280x720");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "1.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act: 1280x720 × 1.5 даёт 1920x1080 — больше исходника, увеличение запрещено
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain(s => s.Contains("scale="));
            _logServiceMock.Verify(l => l.Write(
                "scale.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                It.IsAny<string>(),
                It.IsAny<Exception>(),
                It.IsAny<string>(),
                It.IsAny<LogContext>(),
                It.IsAny<IReadOnlyDictionary<string, object?>>()), Times.Once);
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет чётность сторон результата масштабирования при нечётном исходнике.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeKeepsEvenDimensions()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1281x721");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=640:360:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет приведение результата к стандартному ряду при дробном коэффициенте.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeFactorSnapsToStandardResolution()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1920x1080");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0.75" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act: 1080 × 0.75 = 810 — ближайшее стандартное 720, ширина пропорционально
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=1280:720:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет применение увеличения кадра при разрешённом апскейле.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeUpscaleAllowed_AppliesScaleFilter()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1280x720");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "1.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", true }
        };

        try
        {
            // Act: 1280x720 × 1.5 даёт стандартное 1920x1080
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=1920:1080:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет расчёт выходного разрешения от кадра после кропа, а не от исходника.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeWithCrop_ComputesTargetFromCroppedFrame()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1920x1080");
        SetupCropDetection(tempSourceFile, "1920:800:0:140");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "autocrop_enabled", true },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert: база 1920x800 после кропа, 800 × 0.5 = 400 — ближайшее стандартное 360
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("crop=1920:800:0:140,scale=864:360:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет суффикс масштабирования в бейдже элемента очереди при кодировании.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeApplied_SetsScaleBadgeSuffix()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1920x1080");
        SetupCropDetection(tempSourceFile, "1920:800:0:140");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var queueItem = new FileQueueItem(tempSourceFile);
        _script.FilesQueue.Add(queueItem);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "autocrop_enabled", true },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };
        UseLiveSettings(settings);

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            queueItem.CropBadgeText.Should().Be("1920x1080 ➔ 1920x800 ➔ 864x360");
            queueItem.HasCropBadge.Should().BeTrue();
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет тихий превью-бейдж без кропа до запуска кодирования.
    /// </summary>
    [TestMethod]
    public async Task PreviewRefresh_ResizeWithoutCrop_SetsBadgeBeforeExecution()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        CreateScaleStructure(tempSourceFile, "3840x2160");

        var queueItem = new FileQueueItem(tempSourceFile);
        _script.FilesQueue.Add(queueItem);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "autocrop_enabled", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };
        UseLiveSettings(settings);

        try
        {
            // Act
            _script.NotifySettingsChanged();
            await WaitForBadgeAsync(queueItem, "3840x2160 ➔ 1920x1080");

            // Assert: детект кропа не запускался, кодирование не запускалось
            _ffmpegRunnerMock.Verify(r => r.DetectCropAsync(
                It.IsAny<string>(),
                It.IsAny<double>(),
                It.IsAny<int>(),
                It.IsAny<double>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()), Times.Never);
            _ffmpegRunnerMock.Verify(r => r.RunAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
                It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет однократную запись пропуска масштабирования с ожидаемой причиной.
    /// </summary>
    private void VerifyScaleSkippedWithReason(string reason)
    {
        _logServiceMock.Verify(l => l.Write(
            "scale.skipped",
            LogLevel.Debug,
            LogStatus.Skipped,
            It.IsAny<string>(),
            It.IsAny<Exception>(),
            It.IsAny<string>(),
            It.IsAny<LogContext>(),
            It.Is<IReadOnlyDictionary<string, object?>>(p => HasScaleSkipReason(p, reason))), Times.Once);
    }

    /// <summary>
    /// Проверяет причину пропуска масштабирования в свойствах события журнала.
    /// </summary>
    private static bool HasScaleSkipReason(IReadOnlyDictionary<string, object?>? properties, string reason)
    {
        if (properties == null)
        {
            return false;
        }

        return properties.TryGetValue("Reason", out object? value) &&
            string.Equals(value?.ToString(), reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// Строит структуру с видеодорожкой заданного разрешения и дорожкой надписей для тестов комбинаций фильтров.
    /// </summary>
    private MediaStructure SetupSubtitleVideoStructure(string file, string resolution)
    {
        var structure = new MediaStructure { FilePath = file, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Resolution = resolution, Name = "Video" });
        structure.Tracks.Add(new MediaTrack { TrackId = 1, TrackType = "subtitles", Codec = "ass", Name = "Надписи", IsDefault = true });
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(file, It.IsAny<CancellationToken>())).ReturnsAsync(structure);
        SetupSubtitleExtraction(file);
        return structure;
    }

    /// <summary>
    /// Проверяет связку надписей и кропа без ресайза: порядок subtitles, crop без scale.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SubtitlesAndCropWithoutResize_PreservesFilterOrder()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        SetupSubtitleVideoStructure(tempSourceFile, "3840x2160");
        SetupCropDetection(tempSourceFile, "3840:1600:0:280");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", true },
            { "autocrop_enabled", true },
            { "resize_enabled", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            string vf = capturedExtraArgs[vfIdx + 1];
            int subIdx = vf.IndexOf("subtitles=", StringComparison.Ordinal);
            int cropIdx = vf.IndexOf("crop=", StringComparison.Ordinal);
            subIdx.Should().BeGreaterThanOrEqualTo(0);
            cropIdx.Should().BeGreaterThan(subIdx);
            vf.Should().Contain("crop=3840:1600:0:280");
            vf.Should().NotContain("scale=");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет связку надписей и ресайза без кропа: порядок subtitles, scale без crop.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_SubtitlesAndResizeWithoutCrop_PreservesFilterOrder()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        SetupSubtitleVideoStructure(tempSourceFile, "3840x2160");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", true },
            { "autocrop_enabled", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            string vf = capturedExtraArgs[vfIdx + 1];
            int subIdx = vf.IndexOf("subtitles=", StringComparison.Ordinal);
            int scaleIdx = vf.IndexOf("scale=", StringComparison.Ordinal);
            subIdx.Should().BeGreaterThanOrEqualTo(0);
            scaleIdx.Should().BeGreaterThan(subIdx);
            vf.Should().NotContain("crop=");
            vf.Should().Contain("scale=1920:1080:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет пропуск масштабирования при неизвестном разрешении исходника.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeUnknownResolution_SkipsScale()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, string.Empty);

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain("-vf");
            VerifyScaleSkippedWithReason("ResolutionUnknown");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет пропуск масштабирования при некорректном коэффициенте.
    /// </summary>
    [TestMethod]
    [DataRow("abc")]
    [DataRow("0")]
    [DataRow("-1")]
    [DataRow("NaN")]
    public async Task ExecuteSingleAsync_ResizeInvalidFactor_SkipsScale(string factor)
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1920x1080");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", factor },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain("-vf");
            VerifyScaleSkippedWithReason("InvalidFactor");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет пропуск масштабирования при совпадении целевого разрешения с исходным.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeTargetEqualsSource_SkipsScale()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1920x1080");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "1.0" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", true }
        };

        try
        {
            // Act: 1080 × 1.0 даёт ровно исходные 1920x1080 — масштабировать нечего
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain(s => s.Contains("scale="));
            VerifyScaleSkippedWithReason("TargetEqualsSource");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет откат неизвестного алгоритма масштабирования к lanczos.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeInvalidAlgorithm_FallsBackToLanczos()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "3840x2160");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "nearest" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=1920:1080:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет подстановку выбранного алгоритма масштабирования в фильтр.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeNonDefaultAlgorithm_AppliesInFilter()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "3840x2160");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "bicubic" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=1920:1080:flags=bicubic");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет разбор коэффициента с десятичной запятой.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeFactorWithComma_AppliesScaleFilter()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "3840x2160");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0,5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act: запятая нормализуется в точку и даёт те же 1920x1080
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=1920:1080:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет выбор меньшей высоты при равной удалённости от стандартного ряда.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeSnapTie_SelectsSmallerHeight()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1200x1200");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act: 1200 × 0.5 = 600 — равноудалено от 480 и 720, выбирается меньшее
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=480:480:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет приведение крошечного коэффициента к минимальному стандартному разрешению.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeTinyFactor_SnapsToMinimumStandard()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1920x1080");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0.01" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act: 1080 × 0.01 = 11 — ниже всего ряда, итог приводится к 240 с сохранением пропорций
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=426:240:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет откат пустого коэффициента к значению по умолчанию.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeEmptyFactor_FallsBackToDefault()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "3840x2160");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", string.Empty },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act: пустая строка читается как дефолтные 0.5
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=1920:1080:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет чтение коэффициента из элемента JSON с числовым значением.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeNumericJsonFactor_AppliesScaleFilter()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "3840x2160");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        using var factorDoc = System.Text.Json.JsonDocument.Parse("0.5");
        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", factorDoc.RootElement },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=1920:1080:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет отсутствие суффикса бейджа при пропущенном масштабировании.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_ResizeSkipped_LeavesBadgeEmpty()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1280x720");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var queueItem = new FileQueueItem(tempSourceFile);
        _script.FilesQueue.Add(queueItem);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "1.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };
        UseLiveSettings(settings);

        try
        {
            // Act: 1280x720 × 1.5 даёт 1920x1080 — увеличение запрещено
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().NotContain(s => s.Contains("scale="));
            queueItem.CropBadgeText.Should().BeNull();
            queueItem.HasCropBadge.Should().BeFalse();
            VerifyScaleSkippedWithReason("UpscaleDenied");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет совместную работу программного энкодера NVENC и фильтра масштабирования.
    /// </summary>
    [TestMethod]
    public async Task ExecuteSingleAsync_NvencWithResize_CombinesEncoderAndScaleFilter()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "3840x2160");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "NVENC" },
            { "lossless", true },
            { "v_qp", 0 },
            { "nvenc_preset", "p1" },
            { "force_10bit", false },
            { "burn_in_subtitles", false },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };

        try
        {
            // Act
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            capturedExtraArgs.Should().NotBeNull();
            capturedExtraArgs.Should().Contain("hevc_nvenc");
            int vfIdx = capturedExtraArgs!.IndexOf("-vf");
            vfIdx.Should().BeGreaterThanOrEqualTo(0);
            capturedExtraArgs[vfIdx + 1].Should().Be("scale=1920:1080:flags=lanczos");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    /// <summary>
    /// Проверяет полный пересчёт превью при изменении любого параметра кропа.
    /// </summary>
    [TestMethod]
    public async Task PreviewRefresh_CropSettingsChanged_RecalculatesEverything()
    {
        // Arrange
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        CreateScaleStructure(tempSourceFile, "1920x1080");
        SetupCropDetection(tempSourceFile, "1920:800:0:140");

        List<string>? capturedExtraArgs = null;
        SetupRunCapture(args => capturedExtraArgs = args);

        var queueItem = new FileQueueItem(tempSourceFile);
        _script.FilesQueue.Add(queueItem);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "cpu" },
            { "burn_in_subtitles", false },
            { "autocrop_enabled", true },
            { "autocrop_tolerance", 16 },
            { "resize_enabled", true },
            { "resize_factor", "0.5" },
            { "resize_algorithm", "lanczos" },
            { "resize_allow_upscale", false }
        };
        UseLiveSettings(settings);

        try
        {
            // Act: кодирование кэширует кроп 1920x800
            await _script.ExecuteSingleAsync(tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);
            queueItem.CropBadgeText.Should().Be("1920x1080 ➔ 1920x800 ➔ 864x360");

            // Меняем любой параметр кропа и детект: кэш обязан сброситься и пересчитаться
            settings["autocrop_tolerance"] = 48;
            SetupCropDetection(tempSourceFile, "1920:720:0:180");
            _script.NotifySettingsChanged();
            await WaitForBadgeAsync(queueItem, "1920x1080 ➔ 1920x720 ➔ 960x360");

            // Assert
            queueItem.HasCropBadge.Should().BeTrue();
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }
}

