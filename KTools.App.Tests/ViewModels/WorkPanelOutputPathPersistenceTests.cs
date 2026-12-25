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
/// Юнит-тесты закрепляемого выходного пути (ишью #42, per-script скоуп:
/// отдельный закреплённый путь для каждого скрипта, legacy-ключ — только миграция).
/// Хранение — напрямую через ISettingsManager (группа
/// <see cref="WorkPanelViewModel.DefaultOutputPathSettingsGroup"/>,
/// per-script ключи <see cref="WorkPanelViewModel.GetScriptOutputPathKey"/> и
/// <see cref="WorkPanelViewModel.GetScriptOutputPathPinnedKey"/>).
/// Закрепление управляется кнопкой-иголкой у поля ввода (IsOutputPathPinned);
/// глобальный переключатель «Запоминать выходные пути» упразднён, его legacy-ключ
/// читается только миграцией начального состояния пина.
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
    /// Ключ per-script закрепления скрипта по умолчанию.
    /// </summary>
    private static string PinnedSettingsKey =>
        WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.GetScriptOutputPathPinnedKey(StubScript.DefaultName);

    /// <summary>
    /// Ключ per-script пути второго скрипта.
    /// </summary>
    private static string OtherSettingsKey =>
        WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.GetScriptOutputPathKey(OtherScriptName);

    /// <summary>
    /// Ключ per-script закрепления второго скрипта.
    /// </summary>
    private static string OtherPinnedSettingsKey =>
        WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.GetScriptOutputPathPinnedKey(OtherScriptName);

    /// <summary>
    /// Legacy-ключ старого общего пути (только чтение при миграции).
    /// </summary>
    private static string LegacySettingsKey =>
        WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.DefaultOutputPathSettingsKey;

    /// <summary>
    /// Legacy-ключ старого глобального переключателя запоминания (только чтение при миграции пина).
    /// </summary>
    private static string LegacyRememberKey =>
        WorkPanelViewModel.DefaultOutputPathSettingsGroup + "/" + WorkPanelViewModel.LegacyRememberOutputPathsSettingsKey;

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
                if (value is null)
                {
                    store.Remove(group + "/" + key);
                }
                else
                {
                    store[group + "/" + key] = value;
                }

                return PersistenceResult.Succeeded(new[] { group + "/" + key });
            });
        mock.Setup(m => m.SetSetting(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns<string, string, bool>((group, key, value) =>
            {
                store[group + "/" + key] = value.ToString();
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
    /// Проверяет, что закрепление пишется в per-script ключ и путь сохраняется на диск.
    /// </summary>
    [TestMethod]
    public void IsOutputPathPinned_Enabled_PersistsPathAndPin()
    {
        // Arrange — существующая папка и пустое хранилище
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal);
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);
        var script = CreateScript(settingsMock.Object, log);
        vm.Initialize(script, new ObservableCollection<FileQueueItem>());

        // Act — путь выбран, затем включено закрепление
        vm.OutputPath = dir.RootPath;
        vm.IsOutputPathPinned = true;

        // Assert — значение сохранено в per-script ключ и флаг закрепления записан
        store.Should().ContainKey(SettingsKey, "закрепление обязано сохранять текущий путь в per-script ключ");
        store[SettingsKey].Should().Be(dir.RootPath);
        store[PinnedSettingsKey].Should().Be("True", "флаг закрепления пишется отдельным per-script ключом");
        script.SavedOutputPath.Should().Be(dir.RootPath, "память скрипта синхронизируется с путём");
    }

    /// <summary>
    /// Проверяет изоляцию путей: путь скрипта А не виден скрипту Б с другим именем,
    /// путь Б пишется в свой ключ и не трогает ключ А.
    /// </summary>
    [TestMethod]
    public void RestoreState_ScriptsWithDifferentNames_PathsAreIsolated()
    {
        // Arrange — у скрипта А закреплён сохранённый путь
        using var dirA = new TempDirectoryScope();
        using var dirB = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal);
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vmA = CreateViewModel(settingsMock.Object, log);
        vmA.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());
        vmA.OutputPath = dirA.RootPath;
        vmA.IsOutputPathPinned = true;
        vmA.OutputPath.Should().Be(dirA.RootPath, "предусловие: путь скрипта А сохранён");

        // Act — активация скрипта Б с другим именем на том же хранилище
        var vmB = CreateViewModel(settingsMock.Object, log);
        vmB.Initialize(CreateScript(settingsMock.Object, log, OtherScriptName), new ObservableCollection<FileQueueItem>());

        // Assert — чужой путь не подставляется
        vmB.OutputPath.Should().BeEmpty("путь скрипта А изолирован и не виден скрипту Б");

        // Act — скрипт Б выбирает свой путь и закрепляет
        vmB.OutputPath = dirB.RootPath;
        vmB.IsOutputPathPinned = true;

        // Assert — ключи независимы
        store[OtherSettingsKey].Should().Be(dirB.RootPath, "путь скрипта Б пишется в собственный ключ");
        store[SettingsKey].Should().Be(dirA.RootPath, "ключ скрипта А не тронут выбором скрипта Б");
        store[OtherPinnedSettingsKey].Should().Be("True", "флаг скрипта Б пишется в собственный ключ");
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

        // Assert — legacy-значение подхвачено: сохранённый путь означает закрепление (статус-кво)
        vm.OutputPath.Should().Be(dir.RootPath, "старое общее значение мигрирует в скрипт");
        vm.IsOutputPathPinned.Should().BeTrue("сохранённый путь на старой установке трактуется как закреплённый");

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

        // Assert — битый путь не подставляется, молча дефолт; закрепление при этом включено
        vm.OutputPath.Should().BeEmpty("несуществующий путь не подставляется, откат к папке исходников");
        vm.IsOutputPathPinned.Should().BeTrue("сохранённый путь означает закрепление даже при временно недоступной папке");
        store[SettingsKey].Should().Be(doomed, "временная недоступность папки не стирает сохранённое значение");
    }

    /// <summary>
    /// Проверяет, что очистка пути пользователем затирает сохранённое значение,
    /// снимает закрепление и не воскрешается.
    /// </summary>
    [TestMethod]
    public void OutputPath_ClearedByUser_ClearsPersistedValueAndPin()
    {
        // Arrange — путь закреплён и восстановлен
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [SettingsKey] = dir.RootPath,
            [PinnedSettingsKey] = "True"
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());
        vm.OutputPath.Should().Be(dir.RootPath, "предусловие: путь восстановлен из настроек");

        // Act — пользователь очистил поле
        vm.OutputPath = string.Empty;

        // Assert — сохранённое затёрто пустой записью, закрепление снято
        store[SettingsKey].Should().Be(string.Empty, "очистка пути затирает сохранённое значение пустой записью — маркером «явно очищено»");
        store[PinnedSettingsKey].Should().Be("False", "очистка поля снимает закрепление");
        vm.IsOutputPathPinned.Should().BeFalse("очистка поля снимает закрепление в модели");

        // Act — активация другого скрипта с «протухшей» памятью
        var staleScript = CreateScript(settingsMock.Object, log);
        staleScript.SavedOutputPath = dir.RootPath;
        var vm2 = CreateViewModel(settingsMock.Object, log);
        vm2.Initialize(staleScript, new ObservableCollection<FileQueueItem>());

        // Assert — очищенный путь не воскрешается из памяти скрипта
        vm2.OutputPath.Should().BeEmpty("очищенный путь не воскрешается при следующем заходе");
        vm2.IsOutputPathPinned.Should().BeFalse("снятое очисткой закрепление не воскрешается");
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
        vm.IsOutputPathPinned.Should().BeFalse("на новой установке закрепление выключено");
    }

    /// <summary>
    /// Закрепление выключено: смена пути не пишется в настройки, но живёт в памяти скрипта.
    /// </summary>
    [TestMethod]
    public void OutputPath_WhenUnpinned_DoesNotPersist()
    {
        // Arrange — закрепление выключено (явно)
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [PinnedSettingsKey] = "False"
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);
        var script = CreateScript(settingsMock.Object, log);
        vm.Initialize(script, new ObservableCollection<FileQueueItem>());

        // Act
        vm.OutputPath = dir.RootPath;

        // Assert — в настройки не пишем, внутрисессионная память работает
        store.Should().NotContainKey(SettingsKey, "без закрепления путь не сохраняется");
        script.SavedOutputPath.Should().Be(dir.RootPath, "внутрисессионная память скрипта остаётся");
    }

    /// <summary>
    /// Закрепление выключено: сохранённый ранее путь не подставляется при активации скрипта.
    /// </summary>
    [TestMethod]
    public void RestoreState_WhenUnpinned_IgnoresPersistedPath()
    {
        // Arrange — в настройках есть путь, но закрепление выключено
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [SettingsKey] = dir.RootPath,
            [PinnedSettingsKey] = "False"
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);

        // Act
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());

        // Assert — чистый дефолт, сохранённое не тронуто
        vm.OutputPath.Should().BeEmpty("без закрепления путь из настроек не восстанавливается");
        vm.IsOutputPathPinned.Should().BeFalse("предусловие: закрепление выключено");
        store[SettingsKey].Should().Be(dir.RootPath, "снятие закрепления не стирает ранее сохранённый путь");
    }

    /// <summary>
    /// Закрепление выключено: путь из памяти скрипта подставляется — пин
    /// управляет только записью на диск, внутрисессионное поведение от него
    /// не зависит.
    /// </summary>
    [TestMethod]
    public void RestoreState_WhenUnpinned_RestoresInMemoryPath()
    {
        // Arrange — в памяти скрипта остался путь, закрепление выключено
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [PinnedSettingsKey] = "False"
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var script = CreateScript(settingsMock.Object, log);
        script.SavedOutputPath = "C:/out/data";
        var vm = CreateViewModel(settingsMock.Object, log);

        // Act
        vm.Initialize(script, new ObservableCollection<FileQueueItem>());

        // Assert — путь живёт в рамках сессии независимо от пина
        vm.OutputPath.Should().Be("C:/out/data", "выключенный пин не отменяет внутрисессионный путь скрипта");
        script.SavedOutputPath.Should().Be("C:/out/data", "память скрипта сохраняется для следующих входов");
    }

    /// <summary>
    /// Переключение закрепления не трогает текущий путь: включение пина
    /// запоминает текущий путь на диск, снятие лишь прекращает запись.
    /// </summary>
    [TestMethod]
    public void IsOutputPathPinned_Toggled_KeepsCurrentOutputPath()
    {
        // Arrange — путь установлен без закрепления
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal);
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());
        vm.OutputPath = dir.RootPath;
        vm.OutputPath.Should().Be(dir.RootPath, "предусловие: путь выбран");
        store.Should().NotContainKey(SettingsKey, "предусловие: без пина путь не записан");

        // Act — пин включён: текущий путь сразу запоминается на диск
        vm.IsOutputPathPinned = true;

        // Assert
        store[SettingsKey].Should().Be(dir.RootPath, "включение закрепления записывает текущий путь");
        store[PinnedSettingsKey].Should().Be("True", "включение закрепления пишет флаг");

        // Act — пин снят: путь в поле остаётся, запись на диск прекращается
        vm.IsOutputPathPinned = false;

        // Assert
        vm.OutputPath.Should().Be(dir.RootPath, "снятие закрепления не стирает текущий путь");
        store[PinnedSettingsKey].Should().Be("False", "снятие закрепления пишет флаг false");
        store[SettingsKey].Should().Be(dir.RootPath, "снятие закрепления не стирает ранее записанный путь");
    }

    /// <summary>
    /// Миграция со старого глобального переключателя: явно выключенное значение
    /// переносится на пин скрипта — сохранённый путь не восстанавливается.
    /// </summary>
    [TestMethod]
    public void RestoreState_LegacyGlobalDisabled_MigratesPinOff()
    {
        // Arrange — старый глобальный переключатель явно выключен, путь сохранён
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [SettingsKey] = dir.RootPath,
            [LegacyRememberKey] = "False"
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);

        // Act
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());

        // Assert — пин выключен миграцией, путь не подставляется
        vm.IsOutputPathPinned.Should().BeFalse("явно выключенный глобальный переключатель мигрирует в выключенный пин");
        vm.OutputPath.Should().BeEmpty("при мигрированно выключенном пине путь из настроек не восстанавливается");
    }

    /// <summary>
    /// Миграция со старого глобального переключателя: явно включённое значение
    /// переносится на пин скрипта — сохранённый путь восстанавливается.
    /// </summary>
    [TestMethod]
    public void RestoreState_LegacyGlobalEnabled_MigratesPinOn()
    {
        // Arrange — старый глобальный переключатель явно включён, путь сохранён
        using var dir = new TempDirectoryScope();
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [SettingsKey] = dir.RootPath,
            [LegacyRememberKey] = "True"
        };
        var settingsMock = CreateStoreSettingsMock(store);
        var log = MockBuilders.CreateLogServiceMock().Object;
        var vm = CreateViewModel(settingsMock.Object, log);

        // Act
        vm.Initialize(CreateScript(settingsMock.Object, log), new ObservableCollection<FileQueueItem>());

        // Assert — пин включён миграцией, путь подставляется
        vm.IsOutputPathPinned.Should().BeTrue("явно включённый глобальный переключатель мигрирует в включённый пин");
        vm.OutputPath.Should().Be(dir.RootPath, "при мигрированно включённом пине путь восстанавливается");
    }
}
