// -*- coding: utf-8 -*-
using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.Messaging;

using FluentAssertions;

using KTools_App.Core;
using KTools_App.Services.Contracts;
using KTools_App.Tests.TestHelpers;
using KTools_App.ViewModels;

using Moq;

namespace KTools_App.Tests.ViewModels;

/// <summary>
/// Юнит-тесты запоминаемого выходного пути (ишью #42, поскриптовый скоуп:
/// отдельный запоминаемый путь для каждого скрипта, legacy-ключ — только миграция).
/// Хранение — напрямую через ISettingsManager (группа
/// <see cref="WorkPanelViewModel.DefaultOutputPathSettingsGroup"/>,
/// per-script ключ <see cref="WorkPanelViewModel.GetScriptOutputPathKey"/>),
/// без типизированных свойств (файлы настроек заняты другим агентом).
/// Все комментарии выполнены на русском языке.
/// </summary>
[TestClass]
public class WorkPanelOutputPathPersistenceTests : IsolatedMessengerTestBase
{
    /// <summary>
    /// Имя второго скрипта для проверки изоляции путей.
    /// </summary>
    private const string OtherScriptName = "Другой скрипт";

    /// <summary>
    /// Ключ per-script пути скрипта по умолчанию.
    /// </summary>
    private static string SettingsKey =>
        WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.GetScriptOutputPathKey(StubScript.DefaultName);

    /// <summary>
    /// Ключ per-script пути второго скрипта.
    /// </summary>
    private static string OtherSettingsKey =>
        WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.GetScriptOutputPathKey(OtherScriptName);

    /// <summary>
    /// Legacy-ключ старого общего пути (только чтение при миграции).
    /// </summary>
    private static string LegacySettingsKey =>
        WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.DefaultOutputPathSettingsKey;

    /// <summary>
    /// Создаёт мок настроек со словарным хранилищем строковых значений.
    /// Несохранённые ключи возвращают переданное значение по умолчанию (как настоящий менеджер).
    /// </summary>
    private static Mock<ISettingsManager> CreateStoreSettingsMock(Dictionary<string, object?> store)
    {
        var mock = new Mock<ISettingsManager>(MockBehavior.Loose);
        mock.Setup(m => m.GetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns<string, string, string>((group, key, @default) =>
                store.TryGetValue(group + "/" + key, out object? raw) ? raw as string ?? @default : @default);
        mock.Setup(m => m.GetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns<string, string, bool>((group, key, @default) =>
                store.TryGetValue(group + "/" + key, out object? raw) && raw is bool flag ? flag : @default);
        mock.Setup(m => m.SetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns<string, string, string>((group, key, value) =>
            {
                store[group + "/" + key] = value;
                return PersistenceResult.Succeeded(new[] { group + "/" + key });
            });
        mock.SetupProperty(m => m.UseAutoSubfolder, false);
        mock.SetupProperty(m => m.DefaultOutputSubfolder, string.Empty);
        return mock;
    }

    private static WorkPanelViewModel CreateViewModel(ISettingsManager settings, ILogService log)
    {
        var vm = new WorkPanelViewModel(
            MockBuilders.CreateNavigationMock().Object,
            MockBuilders.CreateDialogMock().Object,
            settings,
            log,
            MockBuilders.CreateDependencyManagerMock(allInstalled: true).Object,
            MockBuilders.CreateMediaProbeMock().Object,
            MockBuilders.CreateQueueExecutionService());
        MessengerIsolation.Track(vm);
        return vm;
    }

    private static StubScript CreateScript(ISettingsManager settings, ILogService log, string? name = null)
    {
        return new StubScript(log, settings, MockBuilders.CreatePathManagerMock().Object, name: name);
    }

    /// <summary>
    /// Проверяет, что смена выходного пути сохраняется в per-script ключ настроек.
    /// </summary>
    [TestMethod]
    public void OutputPath_ExistingFolderSet_PersistsToSettings()
    {
        // Arrange — существующая папка и пустое хранилище
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal);
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);
        var script = CreateScript(settingsMock.Object, log);
        vm.Initialize(script, new ObservableCollection<FileQueueItem>());

        // Act — смена пути (единая точка для Обзор/перетаскивание/ручной ввод)
        vm.OutputPath = dir.RootPath;

        // Assert — значение сохранено в per-script ключ и синхронизировано с памятью скрипта
        store.Should().ContainKey(SettingsKey, "смена выходного пути обязана сохраняться в per-script ключ");
        store[SettingsKey].Should().Be(dir.RootPath);
        script.SavedOutputPath.Should().Be(dir.RootPath, "память скрипта синхронизируется с путём");
    }

    /// <summary>
    /// Проверяет изоляцию путей: путь скрипта А не виден скрипту Б с другим именем,
    /// путь Б пишется в свой ключ и не трогает ключ А.
    /// </summary>
    [TestMethod]
    public void RestoreState_ScriptsWithDifferentNames_PathsAreIsolated()
    {
        // Arrange — у скрипта А сохранён существующий путь
        using var dirA = new TempDirectoryScope();
        using var dirB = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal);
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vmA = CreateViewModel(settingsMock.Object, log);
        vmA.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());
        vmA.OutputPath = dirA.RootPath;
        vmA.OutputPath.Should().Be(dirA.RootPath, "предусловие: путь скрипта А сохранён");

        // Act — активация скрипта Б с другим именем на том же хранилище
        var vmB = CreateViewModel(settingsMock.Object, log);
        vmB.Initialize(CreateScript(settingsMock.Object, log, OtherScriptName), new ObservableCollection<FileQueueItem>());

        // Assert — чужой путь не подставляется
        vmB.OutputPath.Should().BeEmpty("путь скрипта А изолирован и не виден скрипту Б");

        // Act — скрипт Б выбирает свой путь
        vmB.OutputPath = dirB.RootPath;

        // Assert — ключи независимы
        store[OtherSettingsKey].Should().Be(dirB.RootPath, "путь скрипта Б пишется в собственный ключ");
        store[SettingsKey].Should().Be(dirA.RootPath, "ключ скрипта А не тронут выбором скрипта Б");
    }

    /// <summary>
    /// Проверяет миграцию: при наличии только legacy-ключа старое общее значение
    /// подхватывается скриптом; смена пути пишет per-script ключ, legacy не тронут.
    /// </summary>
    [TestMethod]
    public void RestoreState_OnlyLegacyKeyExists_MigratesAndWritesPerScriptKey()
    {
        // Arrange — в хранилище только старое общее значение
        using var dir = new TempDirectoryScope();
        string second = Path.Combine(dir.RootPath, "Второй");
        Directory.CreateDirectory(second);
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [LegacySettingsKey] = dir.RootPath
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);

        // Act — активация скрипта
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());

        // Assert — legacy-значение подхвачено
        vm.OutputPath.Should().Be(dir.RootPath, "старое общее значение мигрирует в скрипт");

        // Act — смена пути
        vm.OutputPath = second;

        // Assert — дальше путь живёт в per-script ключе, legacy не перезаписывается
        store[SettingsKey].Should().Be(second, "смена пути пишет per-script ключ");
        store[LegacySettingsKey].Should().Be(dir.RootPath, "миграция не трогает legacy-ключ");
    }

    /// <summary>
    /// Проверяет, что несохранённой папки (удалена, сеть недоступна) путь откатывается к дефолту.
    /// </summary>
    [TestMethod]
    public void RestoreState_PersistedFolderDeleted_FallsBackToDefault()
    {
        // Arrange — в настройках лежит путь удалённой папки
        using var dir = new TempDirectoryScope();
        string doomed = Path.Combine(dir.RootPath, "Удалённая");
        Directory.CreateDirectory(doomed);
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [SettingsKey] = doomed
        };
        Directory.Delete(doomed);
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);

        // Act
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());

        // Assert — битый путь не подставляется, молча дефолт
        vm.OutputPath.Should().BeEmpty("несуществующий путь не подставляется, откат к папке исходников");
        store[SettingsKey].Should().Be(doomed, "временная недоступность папки не стирает сохранённое значение");
    }

    /// <summary>
    /// Проверяет, что очистка пути пользователем затирает сохранённое значение и не воскрешается.
    /// </summary>
    [TestMethod]
    public void OutputPath_ClearedByUser_ClearsPersistedValue()
    {
        // Arrange — путь сохранён и восстановлен
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [SettingsKey] = dir.RootPath
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());
        vm.OutputPath.Should().Be(dir.RootPath, "предусловие: путь восстановлен из настроек");

        // Act — пользователь очистил поле
        vm.OutputPath = string.Empty;

        // Assert — сохранённое затёрто
        store[SettingsKey].Should().Be(string.Empty, "очистка пути затирает сохранённое значение");

        // Act — активация другого скрипта с «протухшей» памятью
        var staleScript = CreateScript(settingsMock.Object, log);
        staleScript.SavedOutputPath = dir.RootPath;
        var vm2 = CreateViewModel(settingsMock.Object, log);
        vm2.Initialize(staleScript, new ObservableCollection<FileQueueItem>());

        // Assert — очищенный путь не воскрешается из памяти скрипта
        vm2.OutputPath.Should().BeEmpty("очищенный путь не воскрешается при следующем заходе");
    }

    /// <summary>
    /// Проверяет, что без записи в настройках (первый запуск) действует прежнее поведение в памяти.
    /// </summary>
    [TestMethod]
    public void RestoreState_NoPersistedValue_KeepsInMemorySavedPath()
    {
        // Arrange — в настройках записи нет, в памяти скрипта путь есть
        var store = new Dictionary<string, object?>(StringComparer.Ordinal);
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var script = CreateScript(settingsMock.Object, log);
        script.SavedOutputPath = "C:\\output\\results";
        var vm = CreateViewModel(settingsMock.Object, log);

        // Act
        vm.Initialize(script, new ObservableCollection<FileQueueItem>());

        // Assert — поведение в памяти сохранено для обратной совместимости
        vm.OutputPath.Should().Be("C:\\output\\results", "без записи в настройках действует прежнее поведение в памяти");
    }

    /// <summary>
    /// Запоминание выключено: смена пути не пишется в настройки, но живёт в памяти скрипта.
    /// </summary>
    [TestMethod]
    public void OutputPath_WhenRememberingDisabled_DoesNotPersist()
    {
        // Arrange — тогл «Запоминать выходные пути» выключен
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.RememberOutputPathsSettingsKey] = false
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);
        var script = CreateScript(settingsMock.Object, log);
        vm.Initialize(script, new ObservableCollection<FileQueueItem>());

        // Act
        vm.OutputPath = dir.RootPath;

        // Assert — в настройки не пишем, внутрисессионная память работает
        store.Should().NotContainKey(SettingsKey, "при выключенном тогле путь не сохраняется");
        script.SavedOutputPath.Should().Be(dir.RootPath, "внутрисессионная память скрипта остаётся");
    }

    /// <summary>
    /// Запоминание выключено: сохранённый ранее путь не подставляется при активации скрипта.
    /// </summary>
    [TestMethod]
    public void RestoreState_WhenRememberingDisabled_IgnoresPersistedPath()
    {
        // Arrange — в настройках есть путь, но тогл выключен
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [SettingsKey] = dir.RootPath,
            [WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.RememberOutputPathsSettingsKey] = false
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);

        // Act
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());

        // Assert — чистый дефолт, сохранённое не тронуто
        vm.OutputPath.Should().BeEmpty("при выключенном тогле путь из настроек не восстанавливается");
        store[SettingsKey].Should().Be(dir.RootPath, "выключение тогла не стирает ранее сохранённый путь");
    }

    /// <summary>
    /// Запоминание выключено: путь из памяти скрипта подставляется — тогл
    /// управляет только записью на диск, внутрисессионное поведение от него
    /// не зависит.
    /// </summary>
    [TestMethod]
    public void RestoreState_WhenRememberingDisabled_RestoresInMemoryPath()
    {
        // Arrange — в памяти скрипта остался путь, тогл выключен
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.RememberOutputPathsSettingsKey] = false
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var script = CreateScript(settingsMock.Object, log);
        script.SavedOutputPath = "C:/out/data";
        var vm = CreateViewModel(settingsMock.Object, log);

        // Act
        vm.Initialize(script, new ObservableCollection<FileQueueItem>());

        // Assert — путь живёт в рамках сессии независимо от тогла
        vm.OutputPath.Should().Be("C:/out/data", "выключенный тогл не отменяет внутрисессионный путь скрипта");
        script.SavedOutputPath.Should().Be("C:/out/data", "память скрипта сохраняется для следующих входов");
    }

    /// <summary>
    /// Переключение тогла не трогает текущий путь: выключение лишь прекращает
    /// запись на диск, включение запоминает текущий путь.
    /// </summary>
    [TestMethod]
    public void RememberingDisabledMessage_KeepsCurrentOutputPath()
    {
        // Arrange — запоминание включено, путь установлен
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal);
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());
        vm.OutputPath = dir.RootPath;
        vm.OutputPath.Should().Be(dir.RootPath, "предусловие: путь выбран");

        // Act — тогл выключен (значение записано, затем приходит уведомление)
        store[WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.RememberOutputPathsSettingsKey] = false;
        CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default
            .Send(new OutputPathRememberingChangedMessage(false));

        // Assert — путь в поле остаётся, файлы идут туда до выхода из сессии
        vm.OutputPath.Should().Be(dir.RootPath, "выключение запоминания не стирает текущий путь");

        // Act — тогл включён: текущий путь сразу запоминается на диск
        store[WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.RememberOutputPathsSettingsKey] = true;
        CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default
            .Send(new OutputPathRememberingChangedMessage(true));

        // Assert
        store[SettingsKey].Should().Be(dir.RootPath, "включение запоминания записывает текущий путь");
    }
}
