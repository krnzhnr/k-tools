// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using FluentAssertions;
using KTools_App.Core;
using KTools_App.Models;
using KTools_App.Services.Contracts;
using KTools_App.Tests.TestHelpers;
using KTools_App.ViewModels;
using ExecutionContext = KTools_App.Models.ExecutionContext;

namespace KTools_App.Tests.ViewModels;

/// <summary>
/// Проверяет пер-операционное хранение прогресса (ишью #123):
/// итог живой сессии принадлежит её OperationId, а SaveState при уходе
/// со страницы не перезаписывает его устаревшим значением панели.
/// </summary>
[TestClass]
public class WorkPanelSaveStateIssue123Tests : IsolatedMessengerTestBase
{
    private Mock<INavigationService> _navigationMock = null!;
    private Mock<IDialogService> _dialogMock = null!;
    private Mock<ISettingsManager> _settingsMock = null!;
    private Mock<ILogService> _logMock = null!;
    private Mock<IDependencyManager> _dependencyMock = null!;
    private Mock<IMediaProbeService> _probeMock = null!;

    [TestInitialize]
    public void Setup()
    {
        _navigationMock = MockBuilders.CreateNavigationMock();
        _dialogMock = MockBuilders.CreateDialogMock();
        _settingsMock = MockBuilders.CreateSettingsManagerMock();
        _logMock = MockBuilders.CreateLogServiceMock();
        _dependencyMock = MockBuilders.CreateDependencyManagerMock(allInstalled: true);
        _probeMock = MockBuilders.CreateMediaProbeMock();
    }

    private WorkPanelViewModel CreateViewModel()
    {
        var vm = new WorkPanelViewModel(
            _navigationMock.Object,
            _dialogMock.Object,
            _settingsMock.Object,
            _logMock.Object,
            _dependencyMock.Object,
            _probeMock.Object,
            MockBuilders.CreateQueueExecutionService());
        MessengerIsolation.Track(vm);
        return vm;
    }

    private StubScript CreateScript()
    {
        var script = new StubScript(
            _logMock.Object,
            _settingsMock.Object,
            MockBuilders.CreatePathManagerMock().Object);
        script.ExecuteHandler = (file, settings, context) =>
            Task.FromResult(ExecutionResult.Succeeded(context, $"Готово: {file}"));
        return script;
    }

    private static ObservableCollection<FileQueueItem> CreateFiles(params string[] paths)
    {
        var files = new ObservableCollection<FileQueueItem>();
        foreach (string path in paths)
        {
            files.Add(new FileQueueItem(path));
        }

        return files;
    }

    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Проверяет, что SaveState не затирает прогресс живой сессии устаревшим
    /// (чужим) значением панели: окно между снятием флага обработки и
    /// финализацией сессии, итог которой ещё не зафиксирован.
    /// </summary>
    [TestMethod]
    public async Task SaveState_LiveSession_StaleUiValue_DoesNotOverwriteSessionProgress()
    {
        // Arrange: сессия сообщает 50% и ждёт — жива, терминального результата нет.
        var halfReported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = CreateScript();
        script.ProgressHandler = (callback, index, total) =>
        {
            callback(index, total, "Половина очереди", 50.0);
            halfReported.TrySetResult(true);
        };
        script.ExecuteHandler = async (file, settings, context) =>
        {
            await release.Task;
            return ExecutionResult.Succeeded(context, $"Готово: {file}");
        };
        var vm = CreateViewModel();
        vm.Initialize(script, CreateFiles("C:\\media\\one.mkv"));
        Task runTask = vm.StartExecutionCommand.ExecuteAsync(null);
        await halfReported.Task.WaitAsync(SyncTimeout);
        script.SavedGlobalProgress.Should().Be(50.0, "живая сессия ведёт сохранённый прогресс по своему OperationId");

        // Окно гонки: флаг обработки уже снят, но сессия ещё не финализирована.
        script.IsProcessing = false;
        vm.GlobalProgressValue = 999.0;
        vm.StatusText = "Чужой статус";

        try
        {
            // Act: уход со страницы.
            vm.SaveState();

            // Assert: прогресс живой сессии не затёрт значением панели.
            script.SavedGlobalProgress.Should().Be(50.0,
                "SaveState не перезаписывает прогресс живой сессии устаревшим значением панели");
        }
        finally
        {
            release.TrySetResult(true);
        }

        await runTask.WaitAsync(SyncTimeout);
        script.SavedGlobalProgress.Should().Be(100.0, "завершённая сессия доводит сохранённый прогресс до итога");
    }

    /// <summary>
    /// Проверяет, что без живой сессии SaveState по-прежнему отражает
    /// состояние панели (поведение до внедрения сессий не меняется).
    /// </summary>
    [TestMethod]
    public void SaveState_WithoutSession_PersistsPanelState()
    {
        // Arrange: скрипт ни разу не запускался, сессия отсутствует.
        var script = CreateScript();
        var vm = CreateViewModel();
        vm.Initialize(script, CreateFiles("C:\\media\\one.mkv"));
        script.SavedGlobalProgress.Should().Be(0.0, "без запуска сохранённый прогресс нулевой");

        // Act
        vm.SaveState();

        // Assert
        script.SavedGlobalProgress.Should().Be(vm.GlobalProgressValue, "без сессии состояние панели отражается в скрипте");
        script.SavedStatusText.Should().Be(vm.StatusText, "без сессии статус панели отражается в скрипте");
    }
}
