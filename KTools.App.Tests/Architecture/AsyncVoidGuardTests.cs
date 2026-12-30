// -*- coding: utf-8 -*-
using System.Text.RegularExpressions;

using FluentAssertions;

using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;
using KTools_App.Tests.TestHelpers;

namespace KTools_App.Tests.Architecture;

/// <summary>
/// Страж безопасных асинхронных обработчиков UI-событий: необработанное
/// исключение из <c>async void</c> роняет приложение, поэтому <c>async void</c>
/// допустим только в единой обёртке <see cref="KTools_App.UI.UiEventGuard"/>,
/// которая перехватывает исключение и пишет его в журнал, и в жизненном цикле
/// приложения (<c>App.OnLaunched</c>), где тело целиком обёрнуто в try/catch
/// с записью исключения в журнал через <c>WriteAppEvent</c>.
/// </summary>
[TestClass]
public sealed class AsyncVoidGuardTests
{
    private static readonly Regex AsyncVoidPattern = new(
        @"\basync\s+void\s+\w+\s*\(",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// В production-коде не должно быть <c>async void</c> вне единой обёртки
    /// и жизненного цикла приложения (<c>App.xaml.cs</c>: <c>OnLaunched</c> целиком
    /// в try/catch с записью исключения в журнал).
    /// </summary>
    [TestMethod]
    public void ProductionCode_AsyncVoid_OnlyAllowedInUiEventGuard()
    {
        // Arrange
        var offenders = new List<string>();

        foreach ((string path, string relative) in ProductionSourceProjects.EnumerateSourceFiles())
        {
            if (Path.GetFileName(relative).Equals("UiEventGuard.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // App.xaml.cs: OnLaunched — точка жизненного цикла WinUI, тело целиком
            // в try/catch (catch пишет исключение в журнал через WriteAppEvent).
            if (Path.GetFileName(relative).Equals("App.xaml.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (AsyncVoidPattern.IsMatch(File.ReadAllText(path)))
            {
                offenders.Add(relative);
            }
        }

        // Assert
        offenders.Should().BeEmpty(
            "обработчики UI-событий обязаны идти через UiEventGuard.Run, иначе исключение из async void роняет приложение");
    }

    /// <summary>
    /// Обёртка перехватывает исключение обработчика и пишет структурированное событие в журнал.
    /// </summary>
    [TestMethod]
    public void Run_HandlerThrows_LogsErrorWithoutEmbeddingExceptionMessage()
    {
        // Arrange
        var log = new RecordingLogService();
        var thrown = new InvalidOperationException("секретная причина");

        // Act
        KTools_App.UI.UiEventGuard.Run(log, "TestSource", () => throw thrown);

        // Assert
        RecordedLogEvent evt = log.Events.Should().ContainSingle().Subject;
        evt.EventId.Should().Be(KTools_App.UI.UiEventGuard.FailedEventId);
        evt.Level.Should().Be(LogLevel.Error);
        evt.Status.Should().Be(LogStatus.Failed);
        evt.Exception.Should().BeSameAs(thrown);
        evt.Message.Should().NotContain("секретная причина");
        evt.GetProperty<string>("ErrorCode").Should().Be("UI_EVENT_HANDLER_FAILED");
        evt.GetProperty<string>("Stage").Should().Be(nameof(Run_HandlerThrows_LogsErrorWithoutEmbeddingExceptionMessage));
    }

    /// <summary>
    /// Успешный обработчик не пишет ложных ошибок в журнал.
    /// </summary>
    [TestMethod]
    public void Run_HandlerSucceeds_DoesNotWriteErrorEvent()
    {
        // Arrange
        var log = new RecordingLogService();

        // Act
        KTools_App.UI.UiEventGuard.Run(log, "TestSource", () => Task.CompletedTask);

        // Assert
        log.Events.Should().BeEmpty();
    }
}
