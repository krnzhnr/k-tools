// -*- coding: utf-8 -*-
using System.Text.Json;

using FluentAssertions;

using KTools_App.Core;
using KTools_App.Encoders;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;
using KTools_App.Services.Implementations;
using KTools_App.Tests.TestHelpers;

using Moq;

namespace KTools_App.Tests;

/// <summary>
/// Нормализация настроек кодирования видео при холодном старте: схема по умолчанию
/// строится до завершения пробы NVENC и без учёта выбранного кодека, поэтому удаление
/// «лишних» ключей по ней стирало сохранённые параметры NVENC (включая режим
/// сплит-кодирования) и H.264 CPU. Проверяет, что допустимые ключи всех энкодеров
/// и кодеков сохраняются, а значения по умолчанию для них не навязываются.
/// Все комментарии выполнены на русском языке.
/// </summary>
[TestClass]
public class VideoEncodingSettingsNormalizationTests
{
    private Mock<IPathManager> _pathManagerMock = null!;
    private RecordingLogService _logService = null!;
    private string _tempSettingsDir = null!;
    private string _tempSettingsFile = null!;
    private readonly List<SettingsManager> _managers = new();

    [TestInitialize]
    public void Setup()
    {
        _logService = new RecordingLogService();
        _pathManagerMock = new Mock<IPathManager>();
        _tempSettingsDir = Path.Combine(Path.GetTempPath(), "KTools_VideoNormalize_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempSettingsDir);
        _tempSettingsFile = Path.Combine(_tempSettingsDir, "settings.json");
        _pathManagerMock.Setup(pm => pm.GetSettingsDirectory()).Returns(_tempSettingsDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (SettingsManager manager in _managers)
        {
            try
            {
                manager.Dispose();
            }
            catch (Exception)
            {
            }
        }

        _managers.Clear();

        if (Directory.Exists(_tempSettingsDir))
        {
            Directory.Delete(_tempSettingsDir, true);
        }
    }

    private static VideoEncodingScript CreateScript(
        IHardwareCapabilityCache hardwareCache,
        ISettingsManager settingsManager)
    {
        var encoders = new List<IVideoEncoder>
        {
            new NvencEncoder(),
            new CpuEncoder()
        };
        var registry = new VideoEncoderRegistry(encoders, hardwareCache);
        return new VideoEncodingScript(
            Mock.Of<ILogService>(),
            settingsManager,
            Mock.Of<IPathManager>(),
            Mock.Of<IFFmpegRunner>(),
            Mock.Of<IMediaProbeService>(),
            registry);
    }

    private static HashSet<string> CollectKeys(IReadOnlyList<SettingField> schema)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SettingField field in schema)
        {
            if (field is null || field.Type == SettingType.Subtitle)
            {
                continue;
            }

            keys.Add(field.Key);
            foreach (string childKey in CollectKeys(field.ChildFields))
            {
                keys.Add(childKey);
            }
        }

        return keys;
    }

    /// <summary>
    /// Проверяет, что схема нормализации содержит ключи NVENC, H.264 CPU и локального
    /// переименования даже тогда, когда проба оборудования ещё не подтвердила NVENC.
    /// </summary>
    [TestMethod]
    public void GetNormalizationSettingsSchema_BeforeNvencProbe_ContainsAllEncoderAndCodecKeys()
    {
        // Arrange: холодный старт — NVENC ещё недоступен, схема по умолчанию только CPU/HEVC.
        var hardwareCacheMock = new Mock<IHardwareCapabilityCache>();
        hardwareCacheMock.Setup(c => c.IsNvencSupported).Returns(false);
        VideoEncodingScript script = CreateScript(hardwareCacheMock.Object, Mock.Of<ISettingsManager>());

        // Act.
        HashSet<string> keys = CollectKeys(script.GetNormalizationSettingsSchema());

        // Assert.
        keys.Should().Contain(new[]
        {
            "nv_split_encode_mode",
            "nvenc_codec",
            "nvenc_rc",
            "nv_b_ref_mode",
            "x264_preset",
            "x264_rc",
            "x264_tune",
            "x265_preset",
            "LocalRenameOverride"
        });
        foreach (string key in CollectKeys(script.SettingsSchema))
        {
            keys.Should().Contain(key, "схема нормализации обязана включать схему по умолчанию");
        }
    }

    /// <summary>
    /// Проверяет, что поставщик значений по умолчанию передаёт расширенный список ключей,
    /// но не добавляет в поля значений по умолчанию недоступные при холодном старте поля NVENC.
    /// </summary>
    [TestMethod]
    public void GetScriptDefaults_BeforeNvencProbe_PassesKnownKeysWithoutMaterializingNvencDefaults()
    {
        // Arrange.
        var hardwareCacheMock = new Mock<IHardwareCapabilityCache>();
        hardwareCacheMock.Setup(c => c.IsNvencSupported).Returns(false);
        VideoEncodingScript script = CreateScript(hardwareCacheMock.Object, Mock.Of<ISettingsManager>());
        var provider = new ScriptRegistrySettingsDefaultsProvider(new List<AbstractScript> { script });

        // Act.
        IReadOnlyList<ScriptSettingsDefaults> defaults = provider.GetScriptDefaults();

        // Assert.
        ScriptSettingsDefaults scriptDefaults = defaults.Should().ContainSingle().Subject;
        scriptDefaults.KnownKeys.Should().Contain("nv_split_encode_mode");
        scriptDefaults.KnownKeys.Should().Contain("x264_preset");
        scriptDefaults.Fields.Should().NotContain(
            field => field.Key == "nv_split_encode_mode",
            "значения по умолчанию не должны создавать ключи недоступного энкодера");
    }

    /// <summary>
    /// Воспроизводит жалобу пользователя: выбранный режим сплит-кодирования (и другие
    /// параметры NVENC и H.264 CPU) не исчезает после запуска приложения с холодной
    /// пробой оборудования и переживает повторный запуск.
    /// </summary>
    [TestMethod]
    public void InitializeDefaults_BeforeNvencProbe_PreservesSavedNvencAndCpuH264Settings()
    {
        // Arrange: в файле сохранены параметры NVENC (сплит forced), H.264 CPU и локальное переименование.
        var hardwareCacheMock = new Mock<IHardwareCapabilityCache>();
        hardwareCacheMock.Setup(c => c.IsNvencSupported).Returns(false);
        SettingsManager manager = CreateManager();
        VideoEncodingScript script = CreateScript(hardwareCacheMock.Object, manager);
        string group = manager.GetSafeGroupName(script.Name);
        var initial = new Dictionary<string, object>
        {
            [group] = new Dictionary<string, object>
            {
                ["nv_split_encode_mode"] = "forced",
                ["nvenc_codec"] = "AV1",
                ["x264_preset"] = "fast",
                ["LocalRenameOverride"] = true
            }
        };
        File.WriteAllText(_tempSettingsFile, JsonSerializer.Serialize(initial));
        manager.InitializeAsync().GetAwaiter().GetResult();
        var provider = new ScriptRegistrySettingsDefaultsProvider(new List<AbstractScript> { script });

        // Act: нормализация на холодном старте.
        PersistenceResult result = manager.InitializeDefaults(provider);

        // Assert: значения сохранены, нормализация ничего не удалила.
        result.IsSuccess.Should().BeTrue();
        result.Persisted.Should().BeTrue();
        manager.GetSetting(group, "nv_split_encode_mode", string.Empty).Should().Be("forced");
        manager.GetSetting(group, "nvenc_codec", string.Empty).Should().Be("AV1");
        manager.GetSetting(group, "x264_preset", string.Empty).Should().Be("fast");
        manager.GetSetting(group, "LocalRenameOverride", false).Should().BeTrue();
        _logService.EventsById(SettingsEventIds.Normalized).Should().BeEmpty(
            "сохранённые параметры динамических схем не являются устаревшими ключами");
        File.ReadAllText(_tempSettingsFile).Should().Contain("nv_split_encode_mode");

        // Act: повторный запуск (новый менеджер читает файл с диска и снова нормализует).
        manager.Dispose();
        SettingsManager restarted = CreateManager();
        restarted.InitializeAsync().GetAwaiter().GetResult();
        VideoEncodingScript restartedScript = CreateScript(hardwareCacheMock.Object, restarted);
        PersistenceResult secondResult = restarted.InitializeDefaults(
            new ScriptRegistrySettingsDefaultsProvider(new List<AbstractScript> { restartedScript }));

        // Assert: выбор пережил перезапуск.
        secondResult.IsSuccess.Should().BeTrue();
        restarted.GetSetting(group, "nv_split_encode_mode", string.Empty).Should().Be("forced");
        restarted.GetSetting(group, "x264_preset", string.Empty).Should().Be("fast");
    }

    private SettingsManager CreateManager()
    {
        var manager = new SettingsManager(_logService, _pathManagerMock.Object);
        _managers.Add(manager);
        return manager;
    }
}
