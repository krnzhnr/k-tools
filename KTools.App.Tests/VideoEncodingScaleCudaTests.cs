// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using FluentAssertions;
using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Encoders;
using KTools_App.Infrastructure;
using KTools_App.Models;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.Tests.TestHelpers;

namespace KTools_App.Tests;

/// <summary>
/// Проверки GPU-конвертации пиксельного формата через scale_cuda:
/// выбор фильтра энкодером, проба и кэш возможности, вставка в команду скрипта
/// и рантайм-откат на CPU при отказе инициализации фильтра.
/// Все комментарии написаны на русском языке.
/// </summary>
[TestClass]
public class VideoEncodingScaleCudaTests
{
    private RecordingLogService _logService = null!;
    private Mock<ISettingsManager> _settingsManagerMock = null!;
    private Mock<IPathManager> _pathManagerMock = null!;
    private Mock<IFFmpegRunner> _ffmpegRunnerMock = null!;
    private Mock<IMediaProbeService> _mediaProbeServiceMock = null!;
    private Mock<IHardwareCapabilityCache> _hardwareCacheMock = null!;

    [TestInitialize]
    public void Setup()
    {
        _logService = new RecordingLogService();
        _settingsManagerMock = new Mock<ISettingsManager>();
        _pathManagerMock = new Mock<IPathManager>();
        _ffmpegRunnerMock = new Mock<IFFmpegRunner>();
        _mediaProbeServiceMock = new Mock<IMediaProbeService>();
        _hardwareCacheMock = new Mock<IHardwareCapabilityCache>();
        _hardwareCacheMock.Setup(c => c.IsNvencSupported).Returns(true);
        _hardwareCacheMock.Setup(c => c.IsNvencScaleCudaSupported).Returns(true);
    }

    private static readonly EncoderSharedContext LosslessOff = new(IsLossless: false, Force10Bit: false, ContainerExtension: ".mkv");
    private static readonly EncoderSharedContext Force10 = new(IsLossless: false, Force10Bit: true, ContainerExtension: ".mkv");

    private static Dictionary<string, object> NvencSettings(string codec, Dictionary<string, object> extra)
    {
        var settings = new Dictionary<string, object> { { "nvenc_codec", codec } };
        foreach (var kv in extra)
        {
            settings[kv.Key] = kv.Value;
        }
        return settings;
    }

    // ---------- Уровень энкодера ----------

    [TestMethod]
    public void Nvenc_Force10BitHevc_ReturnsScaleCudaFilter()
    {
        // Arrange
        var encoder = new NvencEncoder();

        // Act
        string? filter = encoder.GetGpuFormatFilter(
            NvencSettings("HEVC / H.265", new Dictionary<string, object>()), Force10);

        // Assert
        filter.Should().Be("scale_cuda=format=p010le");
    }

    [TestMethod]
    public void Nvenc_Force10BitAv1_ReturnsScaleCudaFilter()
    {
        // Arrange
        var encoder = new NvencEncoder();

        // Act
        string? filter = encoder.GetGpuFormatFilter(
            NvencSettings("AV1", new Dictionary<string, object>()), Force10);

        // Assert
        filter.Should().Be("scale_cuda=format=p010le");
    }

    [TestMethod]
    public void Nvenc_Force10BitH264_ReturnsNull()
    {
        // Arrange: H.264 только 8-битный, конвертировать нечего.
        var encoder = new NvencEncoder();

        // Act
        string? filter = encoder.GetGpuFormatFilter(
            NvencSettings("AVC / H.264", new Dictionary<string, object>()), Force10);

        // Assert
        filter.Should().BeNull("H.264 NVENC 10 бит не поддерживает");
    }

    [TestMethod]
    public void Nvenc_NoForce10Bit_ReturnsNull()
    {
        // Arrange
        var encoder = new NvencEncoder();

        // Act
        string? filter = encoder.GetGpuFormatFilter(
            NvencSettings("HEVC / H.265", new Dictionary<string, object>()), LosslessOff);

        // Assert
        filter.Should().BeNull("без force_10bit конвертация не нужна");
    }

    [TestMethod]
    public void Cpu_Force10Bit_ReturnsNull()
    {
        // Arrange: программный энкодер всё делает на CPU.
        var encoder = new CpuEncoder();
        var context = new EncoderSharedContext(IsLossless: false, Force10Bit: true, ContainerExtension: ".mkv", CodecName: "HEVC / H.265");

        // Act
        string? filter = encoder.GetGpuFormatFilter(
            new Dictionary<string, object> { { "cpu_codec", "HEVC / H.265" } }, context);

        // Assert
        filter.Should().BeNull("CPU-энкодеру GPU-фильтр не нужен");
    }

    // ---------- Уровень скрипта: вставка в команду ----------

    private VideoEncodingScript CreateScript()
    {
        var registry = new VideoEncoderRegistry(
            new List<IVideoEncoder> { new NvencEncoder(), new CpuEncoder() },
            _hardwareCacheMock.Object);
        return new VideoEncodingScript(
            _logService,
            _settingsManagerMock.Object,
            _pathManagerMock.Object,
            _ffmpegRunnerMock.Object,
            _mediaProbeServiceMock.Object,
            registry);
    }

    private static MediaStructure VideoStructure(string filePath)
    {
        var structure = new MediaStructure { FilePath = filePath, Duration = 60.0 };
        structure.Tracks.Add(new MediaTrack { TrackId = 0, TrackType = "video", Codec = "h264", Name = "Video" });
        return structure;
    }

    private void SetupProbe(MediaStructure structure)
    {
        _mediaProbeServiceMock.Setup(p => p.ProbeAsync(It.IsAny<string>())).ReturnsAsync(structure);
    }

    private List<(List<string> ExtraArgs, List<string>? InputArgs)> CaptureArgs(Func<List<string>, ProcessResult> reply)
    {
        var captured = new List<(List<string>, List<string>?)>();
        _ffmpegRunnerMock.Setup(r => r.RunAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<List<string>>(),
            It.IsAny<bool>(), It.IsAny<double>(), It.IsAny<Action<ProgressInfo>>(), It.IsAny<CancellationToken>(), It.IsAny<ProcessExecutionContext>()
        )).Callback<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, ctx) =>
            {
                captured.Add((new List<string>(extArgs), inArgs is null ? null : new List<string>(inArgs)));
                if (!string.IsNullOrEmpty(outP)) File.WriteAllText(outP, "dummy");
            }
        ).Returns<string, string, List<string>, List<string>, bool, double, Action<ProgressInfo>, CancellationToken, ProcessExecutionContext>(
            (inP, outP, extArgs, inArgs, ovr, dur, prog, ct, ctx) => Task.FromResult(reply(extArgs)));
        return captured;
    }

    [TestMethod]
    public async Task ExecuteSingleAsync_ScaleCudaProbed_EmitsGpuFilter()
    {
        // Arrange
        var script = CreateScript();
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        SetupProbe(VideoStructure(tempSourceFile));
        var captured = CaptureArgs(_ => MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "nvenc" },
            { "nvenc_codec", "HEVC / H.265" },
            { "lossless", false },
            { "force_10bit", true }
        };

        try
        {
            // Act
            ExecutionResult result = await script.ExecuteSingleAsync(
                tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            result.Status.Should().Be(ExecutionStatus.Succeeded);
            captured.Should().HaveCount(1);
            captured[0].ExtraArgs.Should().Contain("-vf", "конвертация обязана идти через цепочку фильтров");
            int vfIndex = captured[0].ExtraArgs.IndexOf("-vf");
            captured[0].ExtraArgs[vfIndex + 1].Should().Be("scale_cuda=format=p010le", "первым и единственным фильтром обязан быть GPU-фильтр");
            string joinedExtra = string.Join(" ", captured[0].ExtraArgs);
            joinedExtra.Should().NotContain("-pix_fmt", "при GPU-фильтре -pix_fmt запрещён: его хвостовой format-фильтр роняет склейку cuda→CPU");
            captured[0].InputArgs.Should().NotBeNull();
            string joinedInput = string.Join(" ", captured[0].InputArgs!);
            joinedInput.Should().Contain("-hwaccel_output_format cuda", "декодер обязан держать кадры на GPU");
            _logService.EventsById("scale_cuda.applied").Should().HaveCount(1);
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    [TestMethod]
    public async Task ExecuteSingleAsync_ScaleCudaNotProbed_OmitsGpuFilter()
    {
        // Arrange: проба не пройдена — действует прежний CPU-путь.
        _hardwareCacheMock.Setup(c => c.IsNvencScaleCudaSupported).Returns(false);
        var script = CreateScript();
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        SetupProbe(VideoStructure(tempSourceFile));
        var captured = CaptureArgs(_ => MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "nvenc" },
            { "nvenc_codec", "HEVC / H.265" },
            { "lossless", false },
            { "force_10bit", true }
        };

        try
        {
            // Act
            ExecutionResult result = await script.ExecuteSingleAsync(
                tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            result.Status.Should().Be(ExecutionStatus.Succeeded);
            captured.Should().HaveCount(1);
            string joined = string.Join(" ", captured[0].ExtraArgs);
            joined.Should().NotContain("scale_cuda", "без пробы GPU-фильтр запрещён");
            joined.Should().Contain("-pix_fmt p010le", "CPU-путь через -pix_fmt обязан сохраниться");
            string.Join(" ", captured[0].InputArgs ?? new List<string>()).Should().NotContain("hwaccel_output_format", "без GPU-фильтра входные аргументы не меняются");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    [TestMethod]
    public async Task ExecuteSingleAsync_ScaleCudaInitFails_RetriesOnCpu()
    {
        // Arrange: первая попытка падает на инициализации фильтра, вторая идёт CPU-путём.
        var script = CreateScript();
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        SetupProbe(VideoStructure(tempSourceFile));

        var context = ProcessExecutionContext.Create("test-tool");
        var gpuFailure = ProcessResult.Failed(
            context,
            "nonzero-exit",
            "Ошибка инициализации фильтров",
            outputTail: "Impossible to convert between the formats supported by the filter 'auto_scale_0' and 'Parsed_scale_cuda_0'");
        int call = 0;
        var captured = CaptureArgs(extArgs => ++call == 1 ? gpuFailure : MockBuilders.ProcessSucceeded());

        var settings = new Dictionary<string, object>
        {
            { "encoder", "nvenc" },
            { "nvenc_codec", "HEVC / H.265" },
            { "lossless", false },
            { "force_10bit", true }
        };

        try
        {
            // Act
            ExecutionResult result = await script.ExecuteSingleAsync(
                tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            result.Status.Should().Be(ExecutionStatus.Succeeded, "повтор CPU-путём обязан спасти задачу");
            captured.Should().HaveCount(2);
            string.Join(" ", captured[0].ExtraArgs).Should().Contain("scale_cuda", "первая попытка обязана идти GPU-путём");
            string firstJoined = string.Join(" ", captured[0].ExtraArgs);
            firstJoined.Should().NotContain("-pix_fmt", "первая попытка идёт без -pix_fmt");
            string secondJoined = string.Join(" ", captured[1].ExtraArgs);
            secondJoined.Should().NotContain("scale_cuda", "повтор обязан идти без GPU-фильтра");
            secondJoined.Should().Contain("-pix_fmt p010le", "повтор обязан вернуть -pix_fmt, иначе выйдет 8 бит вместо 10");
            string.Join(" ", captured[1].InputArgs ?? new List<string>()).Should().NotContain("hwaccel_output_format", "повтор идёт CPU-путём: требование держать кадры на GPU снимается");
            _logService.EventsById("scale_cuda.fallback_to_cpu").Should().HaveCount(1, "откат обязан фиксироваться в журнале");
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }

    [TestMethod]
    public async Task ExecuteSingleAsync_UnrelatedFailure_DoesNotRetry()
    {
        // Arrange: падение без упоминания scale_cuda — повтор запрещён.
        var script = CreateScript();
        string tempSourceFile = Path.GetTempFileName();
        string tempOutputDir = Path.GetDirectoryName(tempSourceFile) ?? AppContext.BaseDirectory;
        SetupProbe(VideoStructure(tempSourceFile));

        var context = ProcessExecutionContext.Create("test-tool");
        var failure = ProcessResult.Failed(context, "nonzero-exit", "Общая ошибка кодирования", outputTail: "Error opening output file");
        var captured = CaptureArgs(_ => failure);

        var settings = new Dictionary<string, object>
        {
            { "encoder", "nvenc" },
            { "nvenc_codec", "HEVC / H.265" },
            { "lossless", false },
            { "force_10bit", true }
        };

        try
        {
            // Act
            await script.ExecuteSingleAsync(
                tempSourceFile, settings, tempOutputDir, (idx, total, status, pct, fps, bit) => { }, 0, 1);

            // Assert
            captured.Should().HaveCount(1, "повтор разрешён только при отказе scale_cuda");
            _logService.EventsById("scale_cuda.fallback_to_cpu").Should().BeEmpty();
        }
        finally
        {
            if (File.Exists(tempSourceFile)) File.Delete(tempSourceFile);
        }
    }
}
