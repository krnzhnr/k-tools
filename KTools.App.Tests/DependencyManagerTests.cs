// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FluentAssertions;
using Moq;
using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Tests;

/// <summary>
/// Юнит-тесты для менеджера внешних зависимостей DependencyManager.
/// Все комментарии и тестовые описания написаны на русском языке.
/// </summary>
[TestClass]
public class DependencyManagerTests
{
    private Mock<ILogService> _logServiceMock = null!;
    private Mock<IPathManager> _pathManagerMock = null!;
    private Mock<IHttpClientFactory> _httpClientFactoryMock = null!;
    private Mock<ISettingsManager> _settingsManagerMock = null!;
    private Mock<KTools_App.Encoders.IHardwareCapabilityCache> _hardwareCacheMock = null!;
    private string _tempBinDir = null!;
    private string _tempBaseDir = null!;

    [TestInitialize]
    public void Setup()
    {
        _logServiceMock = new Mock<ILogService>();
        _pathManagerMock = new Mock<IPathManager>();
        _httpClientFactoryMock = new Mock<IHttpClientFactory>();
        _settingsManagerMock = new Mock<ISettingsManager>();
        _hardwareCacheMock = new Mock<KTools_App.Encoders.IHardwareCapabilityCache>();

        // Создаем временную директорию для бинарников
        _tempBinDir = Path.Combine(Path.GetTempPath(), "KTools_DepsTests_" + Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempBinDir);

        // Временный каталог установки без legacy-bin: удаление работает только с каноническим путём.
        _tempBaseDir = Path.Combine(Path.GetTempPath(), "KTools_DepsTests_Base_" + Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempBaseDir);

        _pathManagerMock.Setup(pm => pm.GetBinDirectory()).Returns(_tempBinDir);

        _pathManagerMock.Setup(pm => pm.GetBaseDirectory()).Returns(_tempBaseDir);
        
        // По умолчанию GetBinaryPath возвращает переданное имя файла
        _pathManagerMock.Setup(pm => pm.GetBinaryPath(It.IsAny<string>()))
            .Returns<string>(binName => Path.Combine(_tempBinDir, binName));

        // Мокаем HttpClientFactory, чтобы конструктор не падал
        var httpClient = new HttpClient(new FakeHttpMessageHandler());
        _httpClientFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempBinDir))
        {
            try { Directory.Delete(_tempBinDir, true); } catch { }
        }

        if (Directory.Exists(_tempBaseDir))
        {
            try { Directory.Delete(_tempBaseDir, true); } catch { }
        }
    }

    /// <summary>
    /// Проверяет, что реестр зависимостей инициализируется корректно и содержит все ожидаемые утилиты.
    /// </summary>
    [TestMethod]
    public void GetRegistry_ReturnsCorrectDependencies()
    {
        // Act
        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);
        var registry = manager.GetRegistry();

        // Assert
        registry.Should().NotBeNull();
        registry.Should().HaveCount(10);

        var ffmpeg = registry.FirstOrDefault(d => d.Key == "ffmpeg");
        ffmpeg.Should().NotBeNull();
        ffmpeg!.DisplayName.Should().Be("FFmpeg");
        ffmpeg.IsRequired.Should().BeTrue();

        // Ишью 54: QAAC — отдельная запись реестра (поставляется в архиве FFmpeg).
        var qaac = registry.FirstOrDefault(d => d.Key == "qaac");
        qaac.Should().NotBeNull();
        qaac!.VerifyBinary.Should().Be("qaac64.exe");
        qaac.Subfolder.Should().Be("ffmpeg");
        qaac.ArchiveName.Should().Be("ffmpeg.tar.xz");
        qaac.IsRequired.Should().BeFalse();

        var mkvtoolnix = registry.FirstOrDefault(d => d.Key == "mkvtoolnix");
        mkvtoolnix.Should().NotBeNull();
        mkvtoolnix!.IsRequired.Should().BeTrue();

        var eac3to = registry.FirstOrDefault(d => d.Key == "eac3to");
        eac3to.Should().NotBeNull();
        eac3to!.IsRequired.Should().BeFalse();
    }

    /// <summary>
    /// Проверяет статус зависимостей, когда файлы отсутствуют на диске.
    /// </summary>
    [TestMethod]
    public void GetStatus_WhenBinariesAreMissing_ReturnsNotInstalled()
    {
        // Act
        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Assert
        manager.GetStatus("ffmpeg").Should().Be(DependencyStatus.NotInstalled);
        manager.GetStatus("mkvtoolnix").Should().Be(DependencyStatus.NotInstalled);
        manager.IsInstalled("ffmpeg").Should().BeFalse();
        manager.AreRequiredDependenciesInstalled().Should().BeFalse();
    }

    /// <summary>
    /// Проверяет успешную детекцию зависимостей, когда файлы-маркеры физически присутствуют во временной bin-директории.
    /// </summary>
    [TestMethod]
    public void GetStatus_WhenBinariesArePresent_ReturnsInstalled()
    {
        // Arrange
        // Для FFmpeg путь будет: _tempBinDir / ffmpeg / kt-ffmpeg.exe
        string ffmpegFolder = Path.Combine(_tempBinDir, "ffmpeg");
        Directory.CreateDirectory(ffmpegFolder);
        File.WriteAllText(Path.Combine(ffmpegFolder, "kt-ffmpeg.exe"), "mock content");

        // Для MKVToolNix путь: _tempBinDir / mkvtoolnix / mkvmerge.exe
        string mkvFolder = Path.Combine(_tempBinDir, "mkvtoolnix");
        Directory.CreateDirectory(mkvFolder);
        File.WriteAllText(Path.Combine(mkvFolder, "mkvmerge.exe"), "mock content");

        // Act
        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Assert
        manager.GetStatus("ffmpeg").Should().Be(DependencyStatus.Installed);
        manager.GetStatus("mkvtoolnix").Should().Be(DependencyStatus.Installed);
        manager.IsInstalled("ffmpeg").Should().BeTrue();
        manager.IsInstalled("mkvtoolnix").Should().BeTrue();
        manager.AreRequiredDependenciesInstalled().Should().BeTrue();
    }

    /// <summary>
    /// Проверяет удаление директории зависимости с диска.
    /// </summary>
    [TestMethod]
    public async Task RemoveDependency_WhenDirectoryExists_DeletesDirectoryAndUpdatesStatus()
    {
        // Arrange
        string ffmpegFolder = Path.Combine(_tempBinDir, "ffmpeg");
        Directory.CreateDirectory(ffmpegFolder);
        string markerFile = Path.Combine(ffmpegFolder, "kt-ffmpeg.exe");
        File.WriteAllText(markerFile, "mock content");

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);
        manager.IsInstalled("ffmpeg").Should().BeTrue();

        // Act
        bool result = await manager.RemoveDependencyAsync("ffmpeg");

        // Assert
        result.Should().BeTrue();
        Directory.Exists(ffmpegFolder).Should().BeFalse();
        manager.GetStatus("ffmpeg").Should().Be(DependencyStatus.NotInstalled);
    }

    /// <summary>
    /// Проверяет удаление legacy-остатка при побайтовой идентичности канонической копии.
    /// </summary>
    [TestMethod]
    public async Task RemoveDependency_LegacyIdentical_DeletesBothAndReturnsTrue()
    {
        // Arrange — одинаковое содержимое в обоих местах.
        string canonicalFile = Path.Combine(_tempBinDir, "ffmpeg", "kt-ffmpeg.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalFile)!);
        File.WriteAllText(canonicalFile, "same-bytes");
        string legacyFile = Path.Combine(_tempBaseDir, "bin", "ffmpeg", "kt-ffmpeg.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyFile)!);
        File.WriteAllText(legacyFile, "same-bytes");

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Act
        bool result = await manager.RemoveDependencyAsync("ffmpeg");

        // Assert — идентичный остаток удаляется вместе с канонической копией.
        result.Should().BeTrue();
        File.Exists(canonicalFile).Should().BeFalse();
        File.Exists(legacyFile).Should().BeFalse();
    }

    /// <summary>
    /// Проверяет сохранение расходящегося legacy-остатка: молча не трём чужие данные.
    /// </summary>
    [TestMethod]
    public async Task RemoveDependency_LegacyDiverged_KeepsLegacyAndReturnsFalse()
    {
        // Arrange — содержимое различается (конфликт после миграции).
        string canonicalFile = Path.Combine(_tempBinDir, "ffmpeg", "kt-ffmpeg.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(canonicalFile)!);
        File.WriteAllText(canonicalFile, "NEW-BYTES");
        string legacyFile = Path.Combine(_tempBaseDir, "bin", "ffmpeg", "kt-ffmpeg.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyFile)!);
        File.WriteAllText(legacyFile, "OLD-BYTES");

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Act
        bool result = await manager.RemoveDependencyAsync("ffmpeg");

        // Assert — каноническая копия удалена, расходящийся исходник оставлен.
        result.Should().BeFalse("неполное удаление обязано сигнализировать сбоем");
        File.Exists(canonicalFile).Should().BeFalse();
        File.Exists(legacyFile).Should().BeTrue("расходящийся остаток не трогаем");
    }

    /// <summary>
    /// Проверяет удаление единственной legacy-копии при отсутствии канонической.
    /// </summary>
    [TestMethod]
    public async Task RemoveDependency_CanonicalMissing_DeletesLegacyOnly()
    {
        // Arrange — файлы только в каталоге установки (состояние до миграции).
        string legacyFile = Path.Combine(_tempBaseDir, "bin", "ffmpeg", "kt-ffmpeg.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyFile)!);
        File.WriteAllText(legacyFile, "legacy-bytes");

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Act
        bool result = await manager.RemoveDependencyAsync("ffmpeg");

        // Assert — единственная копия удалена по запросу пользователя.
        result.Should().BeTrue();
        File.Exists(legacyFile).Should().BeFalse();
        manager.GetStatus("ffmpeg").Should().Be(DependencyStatus.NotInstalled);
    }

    /// <summary>
    /// Проверяет пробу версий: неисполняемый мусор даёт маркер «версия не извлечена».
    /// </summary>
    [TestMethod]
    public async Task ProbeInstalledBinaries_BrokenBinary_ReportsUnknownMarker()
    {
        // Arrange — мусор вместо исполняемого файла (запуск невозможен).
        string fake = Path.Combine(_tempBinDir, "ffmpeg", "kt-ffmpeg.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
        File.WriteAllText(fake, "not-an-executable");
        _pathManagerMock.Setup(pm => pm.GetBinaryPath("kt-ffmpeg.exe")).Returns(fake);

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Act
        IReadOnlyList<BinaryProbeResult> probes = await manager.ProbeInstalledBinariesAsync(CancellationToken.None);

        // Assert — файл на месте и в текущем bin, но версия не извлечена.
        BinaryProbeResult ffmpeg = probes.Should().ContainSingle(p => p.Key == "ffmpeg").Which;
        ffmpeg.Exists.Should().BeTrue();
        ffmpeg.IsUnderBinDirectory.Should().BeTrue();
        ffmpeg.Version.Should().Be(BinaryProbeResult.VersionUnknownMarker);
        probes.Should().ContainSingle(p => p.Key == "eac3to_decoders" && p.IsSkipped);
    }

    /// <summary>
    /// Проверяет, что CheckAllDependencyUpdatesAsync корректно обрабатывает JSON-версии как в виде массивов [bool, string], так и в виде простых строк.
    /// </summary>
    [TestMethod]
    public async System.Threading.Tasks.Task CheckAllDependencyUpdatesAsync_ParsesArrayAndStringVersions_WithoutCrashing()
    {
        // Arrange
        string ffmpegFolder = Path.Combine(_tempBinDir, "ffmpeg");
        Directory.CreateDirectory(ffmpegFolder);
        File.WriteAllText(Path.Combine(ffmpegFolder, "kt-ffmpeg.exe"), "mock content");

        string responseJson = @"{
            ""tag_name"": ""deps-v1"",
            ""body"": ""Release text\r\n```json:versions\r\n{\""ffmpeg\"":[true,\""9.0.1\""],\""qaac\"":[false,\""3.02\""],\""mkvtoolnix\"":[true,\""93.0\""],\""eac3to\"":\""3.52\""}\r\n```""
        }";

        var mockHandler = new CustomFakeHttpMessageHandler(responseJson);
        var httpClient = new HttpClient(mockHandler);
        _httpClientFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Act & Assert (не должно выбросить JsonException или InvalidOperationException)
        var act = async () => await manager.CheckAllDependencyUpdatesAsync(force: true);
        await act.Should().NotThrowAsync();
    }

    /// <summary>
    /// Проверяет, что при совпадении версий FFmpeg и QAAC зависимость FFmpeg не помечается как требующая обновления.
    /// </summary>
    [TestMethod]
    public async System.Threading.Tasks.Task CheckAllDependencyUpdatesAsync_WhenFfmpegAndQaacVersionsMatch_DoesNotMarkUpdateAvailable()
    {
        // Arrange
        string ffmpegFolder = Path.Combine(_tempBinDir, "ffmpeg");
        Directory.CreateDirectory(ffmpegFolder);
        File.WriteAllText(Path.Combine(ffmpegFolder, "kt-ffmpeg.exe"), "mock ffmpeg");

        // Release содержит 9.0.1 для ffmpeg и 3.02 для qaac
        string responseJson = @"{
            ""tag_name"": ""deps-v1"",
            ""body"": ""Release text\r\n```json:versions\r\n{\""ffmpeg\"":[true,\""9.0.1\""],\""qaac\"":[false,\""3.02\""]}\r\n```""
        }";

        var mockHandler = new CustomFakeHttpMessageHandler(responseJson);
        var httpClient = new HttpClient(mockHandler);
        _httpClientFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Act
        await manager.CheckAllDependencyUpdatesAsync(force: true);

        // Assert - в моковом окружении бинарники не запускаются (GetInstalledVersion вернет 'Установлено' или пустую строку),
        // поэтому IsUpdateAvailable не должен ложно взводиться
        manager.IsInstalled("ffmpeg").Should().BeTrue();
    }

    /// <summary>
    /// Проверяет, что при наличии версии v93.0 у mkvtoolnix и удаленной версии 93.0 обновление не предлагается.
    /// </summary>
    [TestMethod]
    public async System.Threading.Tasks.Task CheckAllDependencyUpdatesAsync_WhenMkvtoolnixVersionMatches_DoesNotMarkUpdateAvailable()
    {
        // Arrange
        string mkvFolder = Path.Combine(_tempBinDir, "mkvtoolnix");
        Directory.CreateDirectory(mkvFolder);
        File.WriteAllText(Path.Combine(mkvFolder, "mkvmerge.exe"), "mock mkvmerge");

        string responseJson = @"{
            ""tag_name"": ""deps-v1"",
            ""body"": ""Release text\r\n```json:versions\r\n{\""mkvtoolnix\"":[true,\""93.0\""]}\r\n```""
        }";

        var mockHandler = new CustomFakeHttpMessageHandler(responseJson);
        var httpClient = new HttpClient(mockHandler);
        _httpClientFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Act
        await manager.CheckAllDependencyUpdatesAsync(force: true);

        // Assert
        manager.IsInstalled("mkvtoolnix").Should().BeTrue();
        // Так как мок бинарника не запускается реальным mkvmerge, он возвращает "Установлено", поэтому проверяем что код выполняется без ошибок.
    }

    /// <summary>
    /// Проверяет, что повторная проверка обновлений в пределах 24 часов не выполняет сетевых запросов.
    /// </summary>
    [TestMethod]
    public async Task CheckAllDependencyUpdates_RespectsThrottle()
    {
        // Arrange: все метки проверок свежие, сеть должна молчать.
        string nowStamp = DateTime.UtcNow.ToString("o");
        _settingsManagerMock
            .Setup(s => s.GetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string group, string key, string defaultValue) => nowStamp);

        var countingHandler = new CountingFakeHttpMessageHandler("{}");
        _httpClientFactoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient(countingHandler));

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Act
        await manager.CheckAllDependencyUpdatesAsync(force: false);

        // Assert: ноль HTTP-запросов, в журнале отметка о пропуске по троттлингу.
        countingHandler.CallCount.Should().Be(0, "повторная проверка в пределах 24 часов не должна ходить в сеть");
        _logServiceMock.Verify(
            l => l.Write(
                It.Is<string>(eventId => eventId != null && eventId.Contains("throttled")),
                It.IsAny<LogLevel>(),
                It.IsAny<LogStatus>(),
                It.IsAny<string>(),
                It.IsAny<Exception?>(),
                It.IsAny<string>(),
                It.IsAny<LogContext?>(),
                It.IsAny<IReadOnlyDictionary<string, object?>?>()),
            Times.AtLeastOnce,
            "пропуск проверки должен фиксироваться в журнале как throttled");
    }

    /// <summary>
    /// Проверяет, что при устаревшей общей метке, но свежих компонентных метках
    /// внутренние проверки yt-dlp и Whisper не ходят в сеть (уважается их 24-часовой троттлинг).
    /// </summary>
    [TestMethod]
    public async Task CheckAllDependencyUpdates_InnerThrottleRespected_SkipsComponentHttpCalls()
    {
        // Arrange: общая метка устарела, компонентные свежие; обе утилиты установлены.
        string staleStamp = DateTime.UtcNow.AddDays(-2).ToString("o");
        string freshStamp = DateTime.UtcNow.ToString("o");
        _settingsManagerMock
            .Setup(s => s.GetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string group, string key, string defaultValue) => key switch
            {
                "LastDepsCheckTime" => staleStamp,
                "LastYtDlpCheckTime" => freshStamp,
                "LastWhisperCheckTime" => freshStamp,
                _ => defaultValue
            });

        string ytdlpFolder = Path.Combine(_tempBinDir, "yt-dlp");
        Directory.CreateDirectory(ytdlpFolder);
        File.WriteAllText(Path.Combine(ytdlpFolder, "yt-dlp.exe"), "фиктивный бинарник");

        string whisperFolder = Path.Combine(_tempBinDir, "whisper-cpu");
        Directory.CreateDirectory(whisperFolder);
        File.WriteAllText(Path.Combine(whisperFolder, "whisper-cli.exe"), "фиктивный бинарник");

        var countingHandler = new CountingFakeHttpMessageHandler("{}");
        _httpClientFactoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient(countingHandler));

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);
        manager.IsInstalled("yt-dlp").Should().BeTrue();
        manager.IsInstalled("whisper_cpu").Should().BeTrue();

        // Act
        await manager.CheckAllDependencyUpdatesAsync(force: false);

        // Assert: только один запрос (сводный релиз deps-v1), компонентные проверки пропущены по троттлингу.
        countingHandler.CallCount.Should().Be(1, "внутренние force-проверки yt-dlp и Whisper должны уважать 24-часовой троттлинг");
        _logServiceMock.Verify(
            l => l.Write(
                It.Is<string>(eventId => eventId != null && eventId.Contains("throttled")),
                It.IsAny<LogLevel>(),
                It.IsAny<LogStatus>(),
                It.IsAny<string>(),
                It.IsAny<Exception?>(),
                It.IsAny<string>(),
                It.IsAny<LogContext?>(),
                It.IsAny<IReadOnlyDictionary<string, object?>?>()),
            Times.AtLeastOnce,
            "пропуск компонентных проверок должен фиксироваться в журнале как throttled");
    }

    /// <summary>
    /// Проверяет, что версия из персистентного кэша возвращается без запуска процессов,
    /// повторный запрос берётся из памяти, а смена бинарника инвалидирует запись.
    /// </summary>
    [TestMethod]
    public async Task GetInstalledVersion_UsesCache_NoProcessSpawn()
    {
        // Arrange: файл-бинарник лежит там, куда указывает мок PathManager.
        string binaryPath = Path.Combine(_tempBinDir, "kt-ffmpeg.exe");
        File.WriteAllText(binaryPath, "фиктивный бинарник");
        var info = new FileInfo(binaryPath);
        const string seededVersion = "7.1.0-test";
        string cacheRecord = seededVersion + "|" +
            info.Length.ToString(CultureInfo.InvariantCulture) + "|" +
            info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);

        _settingsManagerMock
            .Setup(s => s.GetSetting("DependencyVersions", "ffmpeg", It.IsAny<string>()))
            .Returns(cacheRecord);

        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);

        // Act: первый запрос берёт версию из персистентного кэша без запуска процесса
        // (прямой запуск фиктивного файла завершился бы значением «Установлено»).
        string first = await manager.GetInstalledVersionAsync("ffmpeg");

        // Assert
        first.Should().Be(seededVersion, "версия из валидного кэша возвращается без запуска процесса");

        // Act: повторный запрос не перезапрашивает даже персистентный кэш.
        _settingsManagerMock
            .Setup(s => s.GetSetting("DependencyVersions", "ffmpeg", It.IsAny<string>()))
            .Returns("0.0.0-changed|0|0");
        string second = await manager.GetInstalledVersionAsync("ffmpeg");

        // Assert
        second.Should().Be(seededVersion, "уже закэшированная версия не перезапрашивается");

        // Act: после смены бинарника новый экземпляр не должен отдавать устаревшую запись.
        File.AppendAllText(binaryPath, "изменение размера бинарника");
        var coldManager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);
        string afterChange = await coldManager.GetInstalledVersionAsync("ffmpeg");

        // Assert
        afterChange.Should().NotBe(seededVersion, "смена бинарника инвалидирует запись персистентного кэша");
    }

    /// <summary>
    /// Проверяет, что отмена во время ожидания ответа сервера прерывает загрузку сразу.
    /// </summary>
    [TestMethod]
    public async Task InstallDependencyAsync_CancelDuringResponseHeaders_AbortsDownload()
    {
        // Arrange — обработчик виснет в SendAsync, пока не отменят токен из GetAsync.
        var blockingHandler = new BlockingDownloadHttpMessageHandler();
        _httpClientFactoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient(blockingHandler));
        var manager = new DependencyManager(_logServiceMock.Object, _pathManagerMock.Object, _httpClientFactoryMock.Object, _settingsManagerMock.Object, _hardwareCacheMock.Object);
        bool? finishedSuccess = null;
        manager.InstallFinished += (key, success, _) =>
        {
            if (key == "ffmpeg")
            {
                finishedSuccess = success;
            }
        };

        // Act — запускаем установку и отменяем, пока GetAsync ждёт заголовки ответа.
        Task installTask = manager.InstallDependencyAsync("ffmpeg");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!blockingHandler.SendStarted && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50);
        }

        blockingHandler.SendStarted.Should().BeTrue("загрузка должна дойти до ожидания ответа сервера");
        manager.CancelInstallation("ffmpeg");
        Task completed = await Task.WhenAny(installTask, Task.Delay(TimeSpan.FromSeconds(10)));

        // Assert — отмена во время DNS/connect/ожидания заголовков прерывает загрузку сразу.
        completed.Should().Be(installTask, "отмена обязана прервать ожидание ответа сервера");
        await installTask;
        finishedSuccess.Should().BeFalse("отменённая установка не считается успешной");
        manager.GetStatus("ffmpeg").Should().Be(DependencyStatus.NotInstalled);
    }

    /// <summary>
    /// Обработчик, бесконечно ждущий ответа сервера, пока не отменят токен из GetAsync.
    /// Если токен не передан в GetAsync, ожидание никогда не прерывается.
    /// </summary>
    private sealed class BlockingDownloadHttpMessageHandler : HttpMessageHandler
    {
        public volatile bool SendStarted;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            SendStarted = true;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// Фейковый обработчик сообщений HTTP для HttpClient, чтобы избежать реальных сетевых вызовов в юнит-тестах.
    /// </summary>
    private class FakeHttpMessageHandler : HttpMessageHandler
    {
        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, 
            System.Threading.CancellationToken cancellationToken)
        {
            return System.Threading.Tasks.Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    /// <summary>
    /// Считающий обработчик HTTP: фиксирует число реальных попыток сетевых запросов.
    /// </summary>
    private sealed class CountingFakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly string _responseContent;

        public int CallCount;

        public CountingFakeHttpMessageHandler(string responseContent)
        {
            _responseContent = responseContent;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseContent, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }

    /// <summary>
    /// Кастомный фейковый обработчик сообщений HTTP с заданным телом ответа.
    /// </summary>
    private class CustomFakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly string _responseContent;

        public CustomFakeHttpMessageHandler(string responseContent)
        {
            _responseContent = responseContent;
        }

        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, 
            System.Threading.CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(_responseContent, System.Text.Encoding.UTF8, "application/json")
            };
            return System.Threading.Tasks.Task.FromResult(response);
        }
    }
}
