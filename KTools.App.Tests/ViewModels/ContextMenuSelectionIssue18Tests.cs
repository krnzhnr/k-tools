// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using FluentAssertions;
using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.Services.Implementations;
using KTools_App.ViewModels;
using KTools_App.Tests.TestHelpers;

namespace KTools_App.Tests.ViewModels;

/// <summary>
/// Проверяет выбор отдельных пунктов контекстного меню (ишью #18):
/// фильтрация кодов, загрузка сохранённого выбора из группы Shell
/// и персистентность списка выбранных пунктов.
/// </summary>
[TestClass]
public class ContextMenuSelectionIssue18Tests
{
    [TestMethod]
    public void GetScriptCode_KnownName_ReturnsMappedCode()
    {
        // Act
        string code = ShellIntegration.GetScriptCode(AppConstants.ScriptMetadata.VideoProcessorName);

        // Assert
        code.Should().Be("video_encoding", "известное имя скрипта отображается в код пункта меню");
    }

    [TestMethod]
    public void GetScriptCode_UnknownName_FallsBackToSanitizedCode()
    {
        // Act
        string code = ShellIntegration.GetScriptCode("Моё имя");

        // Assert
        code.Should().Be("моё_имя", "неизвестное имя преобразуется резервным способом");
    }

    [TestMethod]
    public void ApplySelection_Null_ReturnsAllInOrder()
    {
        // Arrange
        var scripts = new List<(string Name, string Code)>
        {
            ("Один", "one"),
            ("Два", "two"),
        };

        // Act & Assert
        ShellIntegration.ApplySelection(scripts, null).Select(s => s.Code)
            .Should().Equal(["one", "two"], because: "без выбора показываются все пункты");
    }

    /// <summary>
    /// Проверяет, что пустой выбор означает «ни один пункт» (ишью #18):
    /// Register при этом снимает подразделы, а не регистрирует все.
    /// </summary>
    [TestMethod]
    public void ApplySelection_EmptySelection_ReturnsNoScripts()
    {
        // Arrange
        var scripts = new List<(string Name, string Code)>
        {
            ("Один", "one"),
            ("Два", "two"),
        };

        // Act
        var selected = ShellIntegration.ApplySelection(scripts, new List<string>());

        // Assert
        selected.Should().BeEmpty("пустой выбор означает отсутствие пунктов, а не все пункты");
    }

    [TestMethod]
    public void ApplySelection_Subset_ReturnsOnlyEnabledPreservingOrder()
    {
        // Arrange
        var scripts = new List<(string Name, string Code)>
        {
            ("Один", "one"),
            ("Два", "two"),
            ("Три", "three"),
        };

        // Act
        var selected = ShellIntegration.ApplySelection(scripts, new List<string> { "three", "one", "unknown" });

        // Assert
        selected.Select(s => s.Code).Should().Equal(
            ["one", "three"],
            because: "возвращаются только выбранные пункты в порядке реестра, неизвестные коды игнорируются");
    }

    [TestMethod]
    public void SettingsViewModel_Load_WithoutStoredSelection_EnablesAll()
    {
        // Arrange
        var registry = CreateRegistry("Скрипт А", "Скрипт Б");

        // Act
        var viewModel = CreateViewModel(registry, storedCodes: null);

        // Assert
        viewModel.ContextMenuScripts.Should().HaveCount(2, "список пунктов строится по реестру скриптов");
        viewModel.ContextMenuScripts.Select(i => i.IsEnabled).Should().BeEquivalentTo(
            new[] { true, true },
            "без сохранённого выбора все пункты включены");
        viewModel.ContextMenuScripts[0].Code.Should().Be(ShellIntegration.GetScriptCode("Скрипт А"));
    }

    /// <summary>
    /// Проверяет, что сохранённый пустой выбор выключает все пункты (ишью #18):
    /// пустой список хранится как есть и означает «ни один пункт», а не «все».
    /// </summary>
    [TestMethod]
    public void SettingsViewModel_Load_WithEmptySelection_DisablesAll()
    {
        // Arrange
        var registry = CreateRegistry("Скрипт А", "Скрипт Б");

        // Act
        var viewModel = CreateViewModel(registry, new List<string>());

        // Assert
        viewModel.ContextMenuScripts.Should().HaveCount(2, "список пунктов строится по реестру скриптов");
        viewModel.ContextMenuScripts.Select(i => i.IsEnabled).Should().BeEquivalentTo(
            new[] { false, false },
            because: "пустой выбор выключает все пункты");
    }

    [TestMethod]
    public void SettingsViewModel_Load_WithStoredSubset_ChecksOnlyEnabled()
    {
        // Arrange
        var registry = CreateRegistry("Скрипт А", "Скрипт Б");
        var stored = new List<string> { ShellIntegration.GetScriptCode("Скрипт Б") };

        // Act
        var viewModel = CreateViewModel(registry, stored);

        // Assert
        viewModel.ContextMenuScripts[0].IsEnabled.Should().BeFalse("невыбранный пункт выключен");
        viewModel.ContextMenuScripts[1].IsEnabled.Should().BeTrue("сохранённый пункт включён");
    }

    [TestMethod]
    public void SettingsManager_ShellGroup_PersistsScriptCodes()
    {
        // Arrange: настоящий менеджер во временной папке, реестр не затрагивается.
        string tempDir = Path.Combine(Path.GetTempPath(), "KTools_Tests_18_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var pathManagerMock = new Mock<IPathManager>();
        pathManagerMock.Setup(pm => pm.GetSettingsDirectory()).Returns(tempDir);
        var logService = new RecordingLogService();
        var manager = new SettingsManager(logService, pathManagerMock.Object);
        manager.InitializeAsync().GetAwaiter().GetResult();

        try
        {
            var codes = new List<string> { "video_encoding", "audio_encoding" };

            // Act
            manager.SetSetting("Shell", "ContextMenuScripts", codes);
            List<string>? restored = manager.GetSetting("Shell", "ContextMenuScripts", (List<string>?)null);

            // Assert
            restored.Should().BeEquivalentTo(codes, "выбор пунктов хранится в группе Shell");
        }
        finally
        {
            manager.Dispose();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private static Mock<IScriptRegistry> CreateRegistry(params string[] names)
    {
        var logMock = new Mock<ILogService>();
        var settingsMock = MockBuilders.CreateSettingsManagerMock();
        var pathMock = MockBuilders.CreatePathManagerMock();
        var scripts = names
            .Select(name => (AbstractScript)new StubScript(logMock.Object, settingsMock.Object, pathMock.Object, name: name))
            .ToList();
        var registry = new Mock<IScriptRegistry>();
        registry.SetupGet(r => r.Scripts).Returns(scripts);
        return registry;
    }

    private static SettingsViewModel CreateViewModel(Mock<IScriptRegistry> registry, List<string>? storedCodes)
    {
        Mock<ISettingsManager> settingsMock = MockBuilders.CreateSettingsManagerMock();
        settingsMock.SetupGet(m => m.Theme).Returns("Dark");
        settingsMock.SetupGet(m => m.BackdropType).Returns("Mica");
        if (storedCodes is not null)
        {
            List<string> codes = storedCodes;
            settingsMock
                .Setup(m => m.GetSetting("Shell", "ContextMenuScripts", It.IsAny<List<string>>()))
                .Returns(codes);
        }
        return new SettingsViewModel(
            settingsMock.Object,
            Mock.Of<IDialogService>(),
            Mock.Of<IUpdateService>(),
            Mock.Of<ILogService>(),
            MockBuilders.CreatePathManagerMock().Object,
            registry.Object,
            Mock.Of<IDependencyManager>(),
            Mock.Of<IInstallLocationService>());
    }
}
