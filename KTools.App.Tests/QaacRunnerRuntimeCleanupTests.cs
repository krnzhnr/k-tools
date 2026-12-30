// -*- coding: utf-8 -*-
using System.Reflection;

using FluentAssertions;

using KTools_App.Infrastructure;
using KTools_App.Tests.TestHelpers;

namespace KTools_App.Tests;

/// <summary>
/// Проверки временного окружения QAAC: одна фиксированная папка на пользователя,
/// уборка при выходе из процесса, уборка осиротевших папок прошлых запусков
/// и отсутствие пустых папок после неудачной подготовки.
/// Класс помечен DoNotParallelize: тесты работают со статическим кэшем QaacRunner и общим Temp.
/// Все комментарии на русском языке.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QaacRunnerRuntimeCleanupTests
{
    private static readonly string RuntimeDirectory = Path.Combine(Path.GetTempPath(), "KTools_Qaac_runtime");
    private readonly List<string> _pathsToDelete = new();

    [TestCleanup]
    public void Cleanup()
    {
        QaacRunner.ReleaseCachedRuntime();
        if (Directory.Exists(RuntimeDirectory))
        {
            Directory.Delete(RuntimeDirectory, true);
        }

        foreach (string path in _pathsToDelete)
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }

        _pathsToDelete.Clear();
    }

    [TestMethod]
    public void PrepareRuntime_Called_UsesFixedDirectoryAndReleaseRemovesIt()
    {
        // Arrange
        string sourceDir = CreateSourceDirectory();
        string qaacPath = Path.Combine(sourceDir, "qaac64.exe");
        File.WriteAllText(qaacPath, "binary");
        string qtDir = Path.Combine(sourceDir, "QTfiles64");
        Directory.CreateDirectory(qtDir);
        File.WriteAllText(Path.Combine(qtDir, "CoreAudioToolbox.dll"), "dll");
        File.WriteAllText(Path.Combine(qtDir, "extra.dll"), "dll");

        QaacRunner runner = CreateRunner();

        // Остаток аварийного запуска: папка уже есть и содержит бинарь прежней версии.
        Directory.CreateDirectory(RuntimeDirectory);
        File.WriteAllText(Path.Combine(RuntimeDirectory, "old.dll"), "stale");

        // Act: первая подготовка создаёт окружение, вторая переиспользует тот же путь.
        (string tempDir, string tempQaacPath) = InvokePrepareRuntime(runner, qaacPath);
        (string secondTempDir, _) = InvokePrepareRuntime(runner, qaacPath);

        // Assert
        tempDir.Should().Be(RuntimeDirectory, "папка окружения должна быть одна и с фиксированным именем");
        secondTempDir.Should().Be(tempDir, "повторный вызов должен переиспользовать кэш");
        File.Exists(tempQaacPath).Should().BeTrue("копия qaac64.exe обязана лежать во временном окружении");
        File.Exists(Path.Combine(tempDir, "old.dll")).Should().BeFalse("остатки прошлого запуска не переиспользуются");
        File.Exists(Path.Combine(tempDir, "CoreAudioToolbox.dll")).Should().BeTrue("библиотеки Apple копируются вместе с кодировщиком");
        File.Exists(Path.Combine(tempDir, "extra.dll")).Should().BeTrue();

        // Act: уборка при выходе из процесса.
        QaacRunner.ReleaseCachedRuntime();

        // Assert
        Directory.Exists(RuntimeDirectory).Should().BeFalse("после ReleaseCachedRuntime папка окружения не должна оставаться в Temp");
    }

    [TestMethod]
    public void CleanupStaleRuntimeDirectories_Called_RemovesOnlyOldPrefixedDirectories()
    {
        // Arrange
        string oldPrefixed = CreateTempDirectory("KTools_Qaac_" + Guid.NewGuid().ToString("N"), TimeSpan.FromDays(-2));
        string recentPrefixed = CreateTempDirectory("KTools_Qaac_" + Guid.NewGuid().ToString("N"), TimeSpan.Zero);
        string oldForeign = CreateTempDirectory("KTools_Other_" + Guid.NewGuid().ToString("N"), TimeSpan.FromDays(-2));
        Directory.CreateDirectory(RuntimeDirectory);
        Directory.SetLastWriteTimeUtc(RuntimeDirectory, DateTime.UtcNow.AddDays(-2));

        // Act
        QaacRunner.CleanupStaleRuntimeDirectories();

        // Assert
        Directory.Exists(oldPrefixed).Should().BeFalse("старая папка нашего окружения — мусор прошлых запусков");
        Directory.Exists(recentPrefixed).Should().BeTrue("свежую папку может держать параллельный процесс");
        Directory.Exists(oldForeign).Should().BeTrue("чужие папки в Temp не трогаем");
        Directory.Exists(RuntimeDirectory).Should().BeTrue("фиксированная папка текущего окружения не удаляется уборкой");
    }

    [TestMethod]
    public void PrepareRuntime_MissingQaac_LeavesNoEmptyRuntimeDirectory()
    {
        // Arrange
        string sourceDir = CreateTempDirectory("KTools_Qaac_src_" + Guid.NewGuid().ToString("N"), TimeSpan.Zero);
        string missingQaac = Path.Combine(sourceDir, "qaac64.exe");
        QaacRunner runner = CreateRunner();

        // Act: копирование падает, метод уходит в фоллбэк на оригинальную папку.
        (string tempDir, string tempQaacPath) = InvokePrepareRuntime(runner, missingQaac);

        // Assert
        tempDir.Should().Be(sourceDir, "при сбое подготовки используется оригинальная папка");
        tempQaacPath.Should().Be(missingQaac);
        Directory.Exists(RuntimeDirectory).Should().BeFalse("пустая папка окружения после сбоя не должна оставаться в Temp");
    }

    private static QaacRunner CreateRunner()
    {
        return new QaacRunner(MockBuilders.CreateLogServiceMock().Object, MockBuilders.CreatePathManagerMock().Object);
    }

    private static (string TempDir, string TempQaacPath) InvokePrepareRuntime(QaacRunner runner, string qaacPath)
    {
        MethodInfo? method = typeof(QaacRunner).GetMethod("PrepareRuntime", BindingFlags.NonPublic | BindingFlags.Instance);
        method.Should().NotBeNull("метод подготовки окружения обязан существовать");

        object?[] arguments =
        {
            qaacPath,
            ProcessExecutionContext.NewOperation("qaac64"),
            null,
            null
        };
        method!.Invoke(runner, arguments);
        return ((string)arguments[2]!, (string)arguments[3]!);
    }

    private string CreateSourceDirectory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "KTools_Qaac_src_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _pathsToDelete.Add(dir);
        return dir;
    }

    private string CreateTempDirectory(string name, TimeSpan ageOffset)
    {
        string dir = Path.Combine(Path.GetTempPath(), name);
        Directory.CreateDirectory(dir);
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow + ageOffset);
        _pathsToDelete.Add(dir);
        return dir;
    }
}
