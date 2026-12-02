// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.Services.Implementations;
using KTools_App.Tests.TestHelpers;

namespace KTools_App.Tests.ViewModels;

/// <summary>
/// Юнит-тесты единственного источника правды о выполнении очередей (ишью #121).
/// Сессии, отсоединение элементов и отмена зондов живут в сервисе,
/// ViewModel только проецирует это состояние в UI.
/// Все комментарии написаны на русском языке.
/// </summary>
[TestClass]
public class QueueExecutionServiceTests
{
    private static StubScript CreateScript()
    {
        return new StubScript(
            MockBuilders.CreateLogServiceMock().Object,
            MockBuilders.CreateSettingsManagerMock().Object,
            MockBuilders.CreatePathManagerMock().Object);
    }

    private static List<FileQueueItem> CreateFiles(params string[] paths)
    {
        var files = new List<FileQueueItem>();
        foreach (string path in paths)
        {
            files.Add(new FileQueueItem(path));
        }

        return files;
    }

    /// <summary>
    /// Проверяет, что созданная сессия регистрируется и прогресс обнуляется.
    /// </summary>
    [TestMethod]
    public void CreateSession_ValidArgs_RegistersSessionWithZeroedProgress()
    {
        // Arrange
        var service = new QueueExecutionService(MockBuilders.CreateMediaProbeMock().Object);
        var script = CreateScript();
        var files = CreateFiles("a.mkv", "b.mkv");

        // Act
        QueueExecutionSession session = service.CreateSession(script, files);

        // Assert
        service.TryGetSession(script, out QueueExecutionSession? found).Should().BeTrue();
        found.Should().BeSameAs(session);
        session.FilesProgress.Should().BeEquivalentTo(new Dictionary<int, double> { [0] = 0.0, [1] = 0.0 });
    }

    /// <summary>
    /// Проверяет, что повторный запуск того же скрипта заменяет сессию.
    /// </summary>
    [TestMethod]
    public void CreateSession_SameScriptTwice_ReplacesSession()
    {
        // Arrange
        var service = new QueueExecutionService(MockBuilders.CreateMediaProbeMock().Object);
        var script = CreateScript();

        // Act
        QueueExecutionSession first = service.CreateSession(script, CreateFiles("a.mkv"));
        QueueExecutionSession second = service.CreateSession(script, CreateFiles("a.mkv", "b.mkv"));

        // Assert
        second.Should().NotBeSameAs(first);
        service.TryGetSession(script, out QueueExecutionSession? found).Should().BeTrue();
        found.Should().BeSameAs(second);
    }

    /// <summary>
    /// Проверяет, что неизменный состав файлов переиспользует сессию для корреляции.
    /// </summary>
    [TestMethod]
    public void EnsureSession_SameFileCount_ReturnsExisting()
    {
        // Arrange
        var service = new QueueExecutionService(MockBuilders.CreateMediaProbeMock().Object);
        var script = CreateScript();
        QueueExecutionSession created = service.CreateSession(script, CreateFiles("a.mkv"));

        // Act
        QueueExecutionSession ensured = service.EnsureSession(script, CreateFiles("x.mkv"));

        // Assert
        ensured.Should().BeSameAs(created);
    }

    /// <summary>
    /// Проверяет, что изменившийся состав файлов пересоздаёт сессию.
    /// </summary>
    [TestMethod]
    public void EnsureSession_ChangedFileCount_CreatesNew()
    {
        // Arrange
        var service = new QueueExecutionService(MockBuilders.CreateMediaProbeMock().Object);
        var script = CreateScript();
        QueueExecutionSession created = service.CreateSession(script, CreateFiles("a.mkv"));

        // Act
        QueueExecutionSession ensured = service.EnsureSession(script, CreateFiles("a.mkv", "b.mkv"));

        // Assert
        ensured.Should().NotBeSameAs(created);
    }

    /// <summary>
    /// Проверяет, что отсоединение помечает элемент, гасит его токены и отменяет зонд.
    /// </summary>
    [TestMethod]
    public void DetachItem_ActiveItem_MarksDetachedAndCancelsProbe()
    {
        // Arrange
        var probeMock = MockBuilders.CreateMediaProbeMock();
        var service = new QueueExecutionService(probeMock.Object);
        var script = CreateScript();
        var files = CreateFiles("a.mkv");
        service.CreateSession(script, files);

        // Act
        service.DetachItem(files[0]);

        // Assert
        service.IsDetached(files[0]).Should().BeTrue("элемент удалён во время обработки");
        probeMock.Verify(p => p.CancelProbe("a.mkv"), Times.Once, "зонд удалённого элемента отменяется сразу");
    }

    /// <summary>
    /// Проверяет, что повторное добавление снимает отметку отсоединения.
    /// </summary>
    [TestMethod]
    public void Reattach_AfterDetach_ClearsFlag()
    {
        // Arrange
        var service = new QueueExecutionService(MockBuilders.CreateMediaProbeMock().Object);
        var script = CreateScript();
        var files = CreateFiles("a.mkv");
        service.CreateSession(script, files);
        service.DetachItem(files[0]);

        // Act
        service.Reattach(files[0]);

        // Assert
        service.IsDetached(files[0]).Should().BeFalse();
    }

    /// <summary>
    /// Проверяет, что чистка оставляет отсоединёнными только отсутствующие в живой коллекции.
    /// </summary>
    [TestMethod]
    public void PruneDetached_MixedAlive_RemovesAliveOnly()
    {
        // Arrange
        var service = new QueueExecutionService(MockBuilders.CreateMediaProbeMock().Object);
        var script = CreateScript();
        var files = CreateFiles("a.mkv", "b.mkv");
        service.CreateSession(script, files);
        service.DetachItem(files[0]);
        service.DetachItem(files[1]);

        // Act
        service.PruneDetached(new[] { files[0] });

        // Assert
        service.IsDetached(files[0]).Should().BeFalse("живой элемент снят с отсоединения");
        service.IsDetached(files[1]).Should().BeTrue();
    }

    /// <summary>
    /// Проверяет, что финал сессии снимает отметку со всех её файлов.
    /// </summary>
    [TestMethod]
    public void ClearSessionDetached_FinishedSession_ClearsAll()
    {
        // Arrange
        var service = new QueueExecutionService(MockBuilders.CreateMediaProbeMock().Object);
        var script = CreateScript();
        var files = CreateFiles("a.mkv", "b.mkv");
        QueueExecutionSession session = service.CreateSession(script, files);
        service.DetachItem(files[0]);
        service.DetachItem(files[1]);

        // Act
        service.ClearSessionDetached(session);

        // Assert
        service.IsDetached(files[0]).Should().BeFalse();
        service.IsDetached(files[1]).Should().BeFalse();
    }

    /// <summary>
    /// Проверяет снятие сессии с регистрации.
    /// </summary>
    [TestMethod]
    public void RemoveSession_Existing_Unregisters()
    {
        // Arrange
        var service = new QueueExecutionService(MockBuilders.CreateMediaProbeMock().Object);
        var script = CreateScript();
        service.CreateSession(script, CreateFiles("a.mkv"));

        // Act
        bool removed = service.RemoveSession(script);

        // Assert
        removed.Should().BeTrue();
        service.TryGetSession(script, out _).Should().BeFalse();
    }

    /// <summary>
    /// Проверяет защиту конструктора от пустой зависимости.
    /// </summary>
    [TestMethod]
    public void Constructor_NullProbe_Throws()
    {
        // Act
        Action act = () => new QueueExecutionService(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }
}
