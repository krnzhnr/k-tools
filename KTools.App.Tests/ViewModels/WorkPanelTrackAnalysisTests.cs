// -*- coding: utf-8 -*-
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

using FluentAssertions;

using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.Tests.Chaos;
using KTools_App.Tests.TestHelpers;
using KTools_App.ViewModels;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Moq;

namespace KTools_App.Tests.ViewModels;

/// <summary>
/// Проверяет жизненный цикл фонового анализа дорожек очереди: анализ принадлежит
/// модели представления, переживает переключение вкладок рабочей панели, не
/// размножается повторной инициализацией и всегда завершает состояние ожидания
/// в панели «Дорожки».
/// </summary>
[TestClass]
public sealed class WorkPanelTrackAnalysisTests : IsolatedMessengerTestBase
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
        _probeMock = new Mock<IMediaProbeService>();
    }

    private WorkPanelViewModel CreateViewModel()
    {
        var viewModel = new WorkPanelViewModel(
            _navigationMock.Object,
            _dialogMock.Object,
            _settingsMock.Object,
            _logMock.Object,
            _dependencyMock.Object,
            _probeMock.Object,
            MockBuilders.CreateQueueExecutionService());
        MessengerIsolation.Track(viewModel);
        return viewModel;
    }

    private StubScript CreateScript(string name = StubScript.DefaultName)
    {
        return new StubScript(
            _logMock.Object,
            _settingsMock.Object,
            MockBuilders.CreatePathManagerMock().Object,
            useCustomWidget: true,
            name: name);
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

    private static MediaStructure CreateStructure(string path)
    {
        var structure = new MediaStructure { FilePath = path, Duration = 60 };
        structure.Tracks.Add(new MediaTrack
        {
            TrackId = 0,
            TrackType = "video",
            Codec = "h264",
            Resolution = "1920x1080"
        });
        return structure;
    }

    /// <summary>
    /// Добавленный в очередь файл обязан уходить в фоновый анализ сразу:
    /// панель «Дорожки» ждёт MediaInfo, а список файлов может быть скрыт
    /// переключением вкладки в момент добавления.
    /// </summary>
    [TestMethod]
    public async Task AddFile_FileAddedToQueue_FillsMediaInfoFromBackgroundProbe()
    {
        // Arrange
        _probeMock
            .Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => CreateStructure(path));
        var viewModel = CreateViewModel();
        ObservableCollection<FileQueueItem> files = CreateFiles();
        viewModel.Initialize(CreateScript(), files);
        var added = new FileQueueItem(@"C:\media\added.mkv");

        // Act
        files.Add(added);

        // Assert
        (await TestAsyncHelpers.WaitForAsync(() => added.MediaInfo != null))
            .Should().BeTrue("фоновый анализ добавленного файла обязан заполнить MediaInfo");
        added.MediaInfo!.Tracks.Should().HaveCount(1);
    }

    /// <summary>
    /// Неудачный зонд (сервис вернул null без исключения) обязан закрыть ожидание:
    /// иначе панель «Дорожки» вечно показывает «Выполняется фоновый анализ».
    /// </summary>
    [TestMethod]
    public async Task Probe_ReturnsNoStructure_EmptyMediaInfoEndsWaiting()
    {
        // Arrange
        _probeMock
            .Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MediaStructure?)null);
        var viewModel = CreateViewModel();
        ObservableCollection<FileQueueItem> files = CreateFiles(@"C:\media\broken.mkv");

        // Act
        viewModel.Initialize(CreateScript(), files);

        // Assert
        FileQueueItem item = files[0];
        (await TestAsyncHelpers.WaitForAsync(() => item.MediaInfo != null))
            .Should().BeTrue("пустой результат анализа тоже завершает ожидание панели дорожек");
        item.MediaInfo!.Tracks.Should().BeEmpty();
    }

    /// <summary>
    /// Повторная инициализация той же панели (возврат с экрана журнала) не должна
    /// перезапускать незавершённый зонд: иначе на каждый файл множатся процессы
    /// ffprobe/mkvmerge, а результаты отменённого зонда теряются.
    /// </summary>
    [TestMethod]
    public async Task Initialize_SameScriptAndQueueWhileProbePending_ProbesOnlyOnce()
    {
        // Arrange
        var gate = new TaskCompletionSource<MediaStructure?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        CancellationToken firstToken;
        var tokens = new List<CancellationToken>();
        _probeMock
            .Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((_, token) =>
            {
                lock (tokens)
                {
                    tokens.Add(token);
                }

                Interlocked.Increment(ref calls);
            })
            .Returns(gate.Task);
        var viewModel = CreateViewModel();
        StubScript script = CreateScript();
        ObservableCollection<FileQueueItem> files = CreateFiles(@"C:\media\one.mkv");
        viewModel.Initialize(script, files);
        (await TestAsyncHelpers.WaitForAsync(() => Volatile.Read(ref calls) == 1))
            .Should().BeTrue("первый зонд запущен");

        lock (tokens)
        {
            firstToken = tokens[0];
        }

        // Act
        viewModel.Initialize(script, files);

        // Assert
        firstToken.IsCancellationRequested.Should().BeFalse(
            "переинициализация той же очереди не отменяет уже идущий анализ");

        gate.SetResult(CreateStructure(files[0].FilePath));
        (await TestAsyncHelpers.WaitForAsync(() => files[0].MediaInfo != null))
            .Should().BeTrue("результат пережившего инициализацию зонда доходит до очереди");
        Volatile.Read(ref calls).Should().Be(1,
            "незавершённый зонд переживает возврат на экран и не запускается вторым процессом");
    }

    /// <summary>
    /// Смена скрипта — смена контекста: зонды прежней очереди обязаны отменяться,
    /// чтобы не держать процессы и не писать в чужую коллекцию файлов.
    /// </summary>
    [TestMethod]
    public async Task Initialize_OtherScript_CancelsPendingProbe()
    {
        // Arrange
        var gate = new TaskCompletionSource<MediaStructure?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new List<CancellationToken>();
        _probeMock
            .Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((_, token) =>
            {
                lock (tokens)
                {
                    tokens.Add(token);
                }
            })
            .Returns(gate.Task);
        var viewModel = CreateViewModel();
        viewModel.Initialize(CreateScript("Первый скрипт"), CreateFiles(@"C:\media\a.mkv"));
        (await TestAsyncHelpers.WaitForAsync(() =>
        {
            lock (tokens)
            {
                return tokens.Count == 1;
            }
        })).Should().BeTrue("зонд первого скрипта запущен");

        // Act
        viewModel.Initialize(CreateScript("Второй скрипт"), CreateFiles(@"C:\media\b.mkv"));

        // Assert
        lock (tokens)
        {
            tokens[0].IsCancellationRequested.Should().BeTrue(
                "при смене скрипта незавершённые зонды прежней очереди отменяются");
        }

        gate.SetResult(null);
    }

    /// <summary>
    /// Возврат к скрипту, зонды которого были отменены сменой контекста, обязан
    /// запустить анализ заново: иначе файл остаётся без структуры, а панель
    /// «Дорожки» — без дорожек, хотя анализа уже никто не выполняет.
    /// </summary>
    [TestMethod]
    public async Task Initialize_ReturnToScriptAfterCancel_ProbesFileAgain()
    {
        // Arrange
        var gate = new TaskCompletionSource<MediaStructure?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _probeMock
            .Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((_, _) => Interlocked.Increment(ref calls))
            .Returns(gate.Task);
        var viewModel = CreateViewModel();
        StubScript firstScript = CreateScript("Первый скрипт");
        ObservableCollection<FileQueueItem> firstFiles = CreateFiles(@"C:\media\a.mkv");
        viewModel.Initialize(firstScript, firstFiles);
        (await TestAsyncHelpers.WaitForAsync(() => Volatile.Read(ref calls) == 1))
            .Should().BeTrue("зонд первого скрипта запущен");

        // Act — уход на другой скрипт отменяет зонд, возврат обязан запустить его снова.
        viewModel.Initialize(CreateScript("Второй скрипт"), CreateFiles(@"C:\media\b.mkv"));
        viewModel.Initialize(firstScript, firstFiles);

        // Assert
        (await TestAsyncHelpers.WaitForAsync(() => Volatile.Read(ref calls) >= 3))
            .Should().BeTrue("после возврата зонд отменённого контекста повторяется");
        gate.SetResult(CreateStructure(@"C:\media\a.mkv"));
        (await TestAsyncHelpers.WaitForAsync(() => firstFiles[0].MediaInfo != null))
            .Should().BeTrue("повторный зонд доводит анализ до структуры дорожек");
        Volatile.Read(ref calls).Should().Be(3,
            "на файл запускается ровно один зонд на контекст: без размножения процессов");
    }

    /// <summary>
    /// Разовый сбой зонда не приговор: повторный вход на экран пробует анализ снова,
    /// иначе файл навсегда остаётся без дорожек до перезапуска приложения.
    /// </summary>
    [TestMethod]
    public async Task Initialize_AfterFailedProbe_RetriesAndFillsTracks()
    {
        // Arrange
        int calls = 0;
        _probeMock
            .Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) =>
                Interlocked.Increment(ref calls) == 1 ? null : CreateStructure(path));
        var viewModel = CreateViewModel();
        StubScript script = CreateScript();
        ObservableCollection<FileQueueItem> files = CreateFiles(@"C:\media\flaky.mkv");
        viewModel.Initialize(script, files);
        (await TestAsyncHelpers.WaitForAsync(() => files[0].MediaInfo != null))
            .Should().BeTrue("сбой зонда завершает ожидание пустой структурой");
        files[0].MediaInfo!.Tracks.Should().BeEmpty();

        // Act — повторный вход на экран скрипта.
        viewModel.Initialize(script, files);

        // Assert
        (await TestAsyncHelpers.WaitForAsync(() => files[0].MediaInfo!.Tracks.Count > 0))
            .Should().BeTrue("повторный вход запускает анализ файла после разового сбоя");
        Volatile.Read(ref calls).Should().Be(2);
    }

    /// <summary>
    /// Повторные сбои не обрывают попытки: анализ возобновляется при каждом входе
    /// на экран, пока не даст структуру. Признак сбоя снимает только успех.
    /// </summary>
    [TestMethod]
    public async Task Initialize_FailedProbeTwice_KeepsRetryingUntilStructureArrives()
    {
        // Arrange
        var secondAttempt = new TaskCompletionSource<MediaStructure?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _probeMock
            .Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string path, CancellationToken _) => Interlocked.Increment(ref calls) switch
            {
                1 => Task.FromResult<MediaStructure?>(null),
                2 => secondAttempt.Task,
                _ => Task.FromResult<MediaStructure?>(CreateStructure(path))
            });
        var viewModel = CreateViewModel();
        StubScript script = CreateScript();
        ObservableCollection<FileQueueItem> files = CreateFiles(@"C:\media\flaky.mkv");

        // Act и проверка первого сбоя.
        viewModel.Initialize(script, files);
        (await TestAsyncHelpers.WaitForAsync(() => files[0].MediaInfo != null))
            .Should().BeTrue("первый сбой завершает ожидание пустой структурой");

        // Второй вход — второй сбой.
        viewModel.Initialize(script, files);
        (await TestAsyncHelpers.WaitForAsync(() => Volatile.Read(ref calls) == 2))
            .Should().BeTrue("повторный вход запускает анализ заново");
        secondAttempt.SetResult(null);
        await Task.Delay(50);

        // Третий вход — успех.
        viewModel.Initialize(script, files);

        // Assert
        (await TestAsyncHelpers.WaitForAsync(() => files[0].MediaInfo!.Tracks.Count > 0))
            .Should().BeTrue("признак сбоя снимается только успешным анализом, попытки продолжаются");
        Volatile.Read(ref calls).Should().Be(3);
    }

    /// <summary>
    /// Пустой результат зонда не должен затирать структуру, которую уже записал
    /// другой владелец анализа: дорожки пропадали бы из панели без повтора.
    /// </summary>
    [TestMethod]
    public async Task Probe_ReturnsNoStructureAfterStructureFilled_KeepsTracks()
    {
        // Arrange
        var gate = new TaskCompletionSource<MediaStructure?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _probeMock
            .Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(gate.Task);
        var viewModel = CreateViewModel();
        ObservableCollection<FileQueueItem> files = CreateFiles(@"C:\media\shared.mkv");
        viewModel.Initialize(CreateScript(), files);
        FileQueueItem item = files[0];
        MediaStructure foreign = CreateStructure(item.FilePath);
        item.MediaInfo = foreign;

        // Act
        gate.SetResult(null);

        // Assert
        await Task.Delay(100);
        item.MediaInfo.Should().BeSameAs(foreign,
            "пустой результат собственного зонда не затирает уже полученную структуру");
    }

    /// <summary>
    /// Ссылка скачивания ещё не файл: её анализ бессмыслен и порождал бы ошибки в журнале.
    /// </summary>
    [TestMethod]
    public async Task AddFile_DownloadLink_DoesNotStartAnalysis()
    {
        // Arrange
        var viewModel = CreateViewModel();
        ObservableCollection<FileQueueItem> files = CreateFiles();
        viewModel.Initialize(CreateScript(), files);

        // Act
        files.Add(new FileQueueItem("https://example.com/video"));

        // Assert
        await Task.Delay(100);
        _probeMock.Verify(
            p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "ссылку скачивания зондировать нечем");
    }
}
