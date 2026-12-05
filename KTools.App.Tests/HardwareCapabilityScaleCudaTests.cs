// -*- coding: utf-8 -*-
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using KTools_App.Core;
using KTools_App.Encoders;
using KTools_App.Services.Contracts;

namespace KTools_App.Tests;

/// <summary>
/// Проверки пробы scale_cuda в кэше аппаратных возможностей:
/// опрос при наличии NVENC, пропуск без него, чтение нового формата кэша
/// и добор пробы поверх кэша старого формата без полного переопроса.
/// Все комментарии написаны на русском языке.
/// </summary>
[TestClass]
public class HardwareCapabilityScaleCudaTests
{
    private Mock<IFFmpegRunner> _runnerMock = null!;
    private Mock<ILogService> _logServiceMock = null!;
    private Mock<IPathManager> _pathManagerMock = null!;
    private string _tempDir = null!;
    private string _cacheFile = null!;
    private string _ffmpegVersion = "9.0";
    private string _driverVersion = "621.24";
    private string _deviceFingerprint = "NVIDIA GeForce RTX 5070 Ti";

    [TestInitialize]
    public void Setup()
    {
        _runnerMock = new Mock<IFFmpegRunner>();
        _logServiceMock = new Mock<ILogService>();
        _pathManagerMock = new Mock<IPathManager>();
        _tempDir = Path.Combine(Path.GetTempPath(), "KTools_ScaleCudaTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _cacheFile = Path.Combine(_tempDir, "nvenc-capabilities.json");
        _pathManagerMock.Setup(pm => pm.GetSettingsDirectory()).Returns(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
        }
    }

    private HardwareCapabilityCache CreateCache()
    {
        return new HardwareCapabilityCache(
            _runnerMock.Object,
            _logServiceMock.Object,
            _pathManagerMock.Object,
            ffmpegVersionProvider: () => _ffmpegVersion,
            driverVersionProvider: () => _driverVersion,
            deviceFingerprintProvider: () => _deviceFingerprint,
            cacheFilePath: _cacheFile);
    }

    private void WriteCacheFile(bool nvenc, bool? scaleCuda)
    {
        using var stream = File.Create(_cacheFile);
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteBoolean("Nvenc", nvenc);
        writer.WriteBoolean("TemporalAq", true);
        writer.WriteBoolean("Av1", true);
        if (scaleCuda.HasValue)
        {
            writer.WriteBoolean("ScaleCuda", scaleCuda.Value);
        }
        writer.WriteString("FfmpegVersion", _ffmpegVersion);
        writer.WriteString("DriverVersion", _driverVersion);
        writer.WriteString("DeviceFingerprint", _deviceFingerprint);
        writer.WriteString("Timestamp", DateTimeOffset.UtcNow);
        writer.WriteEndObject();
    }

    [TestMethod]
    public async Task InitializeAsync_ScaleCudaProbeSuccess_CachedAndPersisted()
    {
        // Arrange
        _runnerMock.Setup(r => r.CheckNvencSupportAsync()).ReturnsAsync(true);
        _runnerMock.Setup(r => r.CheckNvencTemporalAqSupportAsync()).ReturnsAsync(true);
        _runnerMock.Setup(r => r.CheckNvencAv1SupportAsync()).ReturnsAsync(true);
        _runnerMock.Setup(r => r.CheckScaleCudaSupportAsync()).ReturnsAsync(true);
        var cache = CreateCache();

        // Act
        await cache.InitializeAsync();

        // Assert
        cache.IsNvencScaleCudaSupported.Should().BeTrue();
        _runnerMock.Verify(r => r.CheckScaleCudaSupportAsync(), Times.Once);
        string content = File.ReadAllText(_cacheFile);
        content.Should().Contain("\"ScaleCuda\":true", "проба обязана сохраняться на диск");
    }

    [TestMethod]
    public async Task InitializeAsync_ScaleCudaProbeFailed_FallsBackToFalse()
    {
        // Arrange
        _runnerMock.Setup(r => r.CheckNvencSupportAsync()).ReturnsAsync(true);
        _runnerMock.Setup(r => r.CheckNvencTemporalAqSupportAsync()).ReturnsAsync(true);
        _runnerMock.Setup(r => r.CheckNvencAv1SupportAsync()).ReturnsAsync(true);
        _runnerMock.Setup(r => r.CheckScaleCudaSupportAsync()).ReturnsAsync(false);
        var cache = CreateCache();

        // Act
        await cache.InitializeAsync();

        // Assert
        cache.IsNvencScaleCudaSupported.Should().BeFalse("без scale_cuda конвертация идёт на CPU");
    }

    [TestMethod]
    public async Task InitializeAsync_NvencUnsupported_SkipsScaleCudaProbe()
    {
        // Arrange
        _runnerMock.Setup(r => r.CheckNvencSupportAsync()).ReturnsAsync(false);
        var cache = CreateCache();

        // Act
        await cache.InitializeAsync();

        // Assert
        cache.IsNvencScaleCudaSupported.Should().BeFalse();
        _runnerMock.Verify(r => r.CheckScaleCudaSupportAsync(), Times.Never, "без NVENC пробовать CUDA-цепочку нечего");
    }

    [TestMethod]
    public async Task InitializeAsync_OldFormatCache_BackfillsScaleCudaOnly()
    {
        // Arrange: кэш старого формата без поля ScaleCuda, версии совпадают.
        WriteCacheFile(nvenc: true, scaleCuda: null);
        _runnerMock.Setup(r => r.CheckNvencSupportAsync()).ReturnsAsync(true);
        _runnerMock.Setup(r => r.CheckScaleCudaSupportAsync()).ReturnsAsync(true);
        var cache = CreateCache();

        // Act
        await cache.InitializeAsync();

        // Assert: старые значения взяты из кэша, добрана только новая проба.
        cache.IsNvencSupported.Should().BeTrue();
        cache.IsNvencScaleCudaSupported.Should().BeTrue();
        _runnerMock.Verify(r => r.CheckNvencSupportAsync(), Times.Never, "валидные значения переопрашивать нельзя");
        _runnerMock.Verify(r => r.CheckScaleCudaSupportAsync(), Times.Once);
        File.ReadAllText(_cacheFile).Should().Contain("\"ScaleCuda\":true", "добраная проба обязана сохраниться");
    }

    [TestMethod]
    public async Task InitializeAsync_NewFormatCacheHit_NoProbes()
    {
        // Arrange
        WriteCacheFile(nvenc: true, scaleCuda: false);
        _runnerMock.Setup(r => r.CheckNvencSupportAsync()).ReturnsAsync(true);
        _runnerMock.Setup(r => r.CheckScaleCudaSupportAsync()).ReturnsAsync(true);
        var cache = CreateCache();

        // Act
        await cache.InitializeAsync();

        // Assert
        cache.IsNvencScaleCudaSupported.Should().BeFalse("значение из кэша обязано побеждать живую пробу");
        _runnerMock.Verify(r => r.CheckNvencSupportAsync(), Times.Never);
        _runnerMock.Verify(r => r.CheckScaleCudaSupportAsync(), Times.Never);
    }
}
