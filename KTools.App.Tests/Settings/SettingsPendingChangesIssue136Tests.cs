// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using FluentAssertions;
using Moq;
using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.Services.Implementations;
using KTools_App.Tests.TestHelpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KTools_App.Tests.Settings;

/// <summary>
/// Проверки issue 136: очередь отложенных изменений обязана использовать
/// ту же регистронезависимую политику, что кэш и схема, иначе правки одного
/// параметра в разном регистре дают две отложенные записи вместо одной.
/// </summary>
[TestClass]
public class SettingsPendingChangesIssue136Tests
{
    private Mock<IPathManager> _pathManagerMock = null!;
    private RecordingLogService _logService = null!;
    private string _tempSettingsDir = null!;
    private readonly List<SettingsManager> _managers = new();

    [TestInitialize]
    public void Setup()
    {
        _logService = new RecordingLogService();
        _pathManagerMock = new Mock<IPathManager>();

        // Уникальная временная папка: тесты не влияют на реальные файлы.
        _tempSettingsDir = Path.Combine(Path.GetTempPath(), "KTools_Tests_136_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempSettingsDir);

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
                // Тест уже проверяет освобождение отдельно.
            }
        }

        _managers.Clear();

        if (Directory.Exists(_tempSettingsDir))
        {
            Directory.Delete(_tempSettingsDir, true);
        }
    }

    /// <summary>
    /// Проверяет, что две отложенные правки одного ключа в разном регистре
    /// сливаются в одну запись с последним значением.
    /// </summary>
    [TestMethod]
    public void SetSetting_SameKeyDifferentCase_CoalescesIntoSinglePendingChange()
    {
        // Arrange
        var manager = CreateManager();
        manager.SaveSettings();
        _logService.Clear();

        // Act — обе правки попадают в окно дебаунса и откладываются.
        PersistenceResult first = manager.SetSetting("General", "Theme", "Dark");
        PersistenceResult second = manager.SetSetting("General", "THEME", "Blue");
        WaitFor(() => HasSingleChangedWithValue("Blue"), 5000);

        // Assert
        first.IsPending.Should().BeTrue("первая правка откладывается в окне дебаунса");
        second.IsPending.Should().BeTrue("вторая правка откладывается в окне дебаунса");
        IReadOnlyList<RecordedLogEvent> changed = _logService.EventsById(SettingsEventIds.Changed);
        changed.Should().HaveCount(1, "один слот кэша даёт одну подтверждённую запись");
        changed[0].GetProperty<int>("Count").Should().Be(1);
        changed[0].GetProperty<string>("Value").Should().Be("Blue");
        changed[0].Message.Should().Contain("Blue");
    }

    /// <summary>
    /// Проверяет, что две отложенные правки в группах, различающихся только
    /// регистром, сливаются в одну запись.
    /// </summary>
    [TestMethod]
    public void SetSetting_SameGroupDifferentCase_CoalescesIntoSinglePendingChange()
    {
        // Arrange
        var manager = CreateManager();
        manager.SaveSettings();
        _logService.Clear();

        // Act
        PersistenceResult first = manager.SetSetting("General", "Theme", "Dark");
        PersistenceResult second = manager.SetSetting("GENERAL", "Theme", "Blue");
        WaitFor(() => HasSingleChangedWithValue("Blue"), 5000);

        // Assert
        first.IsPending.Should().BeTrue("первая правка откладывается в окне дебаунса");
        second.IsPending.Should().BeTrue("вторая правка откладывается в окне дебаунса");
        IReadOnlyList<RecordedLogEvent> changed = _logService.EventsById(SettingsEventIds.Changed);
        changed.Should().HaveCount(1, "один слот кэша даёт одну подтверждённую запись");
        changed[0].GetProperty<int>("Count").Should().Be(1);
        changed[0].GetProperty<string>("Value").Should().Be("Blue");
    }

    private bool HasSingleChangedWithValue(string value)
    {
        IReadOnlyList<RecordedLogEvent> changed = _logService.EventsById(SettingsEventIds.Changed);
        return changed.Count == 1 && Equals(changed[0].GetProperty<string>("Value"), value);
    }

    private static void WaitFor(Func<bool> condition, int timeoutMilliseconds)
    {
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (condition())
            {
                return;
            }

            Thread.Sleep(25);
        }
    }

    private SettingsManager CreateManager()
    {
        var manager = new SettingsManager(_logService, _pathManagerMock.Object);
        manager.InitializeAsync().GetAwaiter().GetResult();
        _managers.Add(manager);
        return manager;
    }
}
