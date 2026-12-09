// -*- coding: utf-8 -*-
using System.Collections.ObjectModel;

using FluentAssertions;

using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.Tests.TestHelpers;
using KTools_App.ViewModels;

using Moq;

namespace KTools_App.Tests.ViewModels;

/// <summary>
/// Дорожки очереди после возврата на кэшированную панель: источник отмены зондов
/// живёт столько же, сколько ViewModel, и не освобождается на Unloaded.
/// Погашенный CTS ронял добавление файла из CollectionChanged, и анализ дорожек
/// вставал навсегда — внешне «бесконечный анализ» без результата.
/// </summary>
[TestClass]
public class WorkPanelProbeAfterUnloadTests : IsolatedMessengerTestBase
{
    private Mock<IDialogService> _dialogMock = null!;
    private Mock<ISettingsManager> _settingsMock = null!;
    private Mock<ILogService> _logMock = null!;
    private Mock<IDependencyManager> _dependencyMock = null!;
    private Mock<IMediaProbeService> _probeMock = null!;

    /// <summary>
    /// Готовит моки, общие для проверок жизненного цикла зондов.
    /// </summary>
    [TestInitialize]
    public void Setup()
    {
        _dialogMock = MockBuilders.CreateDialogMock();
        _settingsMock = MockBuilders.CreateSettingsManagerMock();
        _logMock = MockBuilders.CreateLogServiceMock();
        _dependencyMock = MockBuilders.CreateDependencyManagerMock(allInstalled: true);
        _probeMock = MockBuilders.CreateMediaProbeMock();
    }

    /// <summary>
    /// Создаёт ViewModel панели и трекает подписки мессенджера.
    /// </summary>
    private WorkPanelViewModel CreateViewModel()
    {
        var vm = new WorkPanelViewModel(
            MockBuilders.CreateNavigationMock().Object,
            _dialogMock.Object,
            _settingsMock.Object,
            _logMock.Object,
            _dependencyMock.Object,
            _probeMock.Object,
            MockBuilders.CreateQueueExecutionService());
        MessengerIsolation.Track(vm);
        return vm;
    }

    /// <summary>
    /// Добавление файла после Unloaded и повторного входа: анализ обязан запуститься,
    /// а добавление — не бросить исключение из обработчика коллекции.
    /// </summary>
    [TestMethod]
    public void AddFile_AfterUnloadAndReentry_StartsProbeWithoutThrow()
    {
        // Arrange
        var vm = CreateViewModel();
        var script = new StubScript(
            _logMock.Object,
            _settingsMock.Object,
            MockBuilders.CreatePathManagerMock().Object);
        var files = new ObservableCollection<FileQueueItem>();
        vm.Initialize(script, files);

        var probeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _probeMock
            .Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string path, CancellationToken ct) =>
            {
                _ = path;
                _ = ct;
                probeStarted.TrySetResult(true);
                return Task.FromResult<MediaStructure?>(null);
            });

        // Выгрузка страницы (Unloaded зовёт Dispose) и повторный вход на кэшированную панель.
        vm.Dispose();
        vm.Initialize(script, files);

        // Act
        Action add = () => files.Add(new FileQueueItem(@"C:\media\a.mkv"));
        add.Should().NotThrow("источник отмены зондов обязан оставаться живым после Unloaded");

        // Assert
        probeStarted.Task.Wait(TimeSpan.FromSeconds(5))
            .Should().BeTrue("добавленный файл обязан уйти в фоновый анализ дорожек");
    }
}
