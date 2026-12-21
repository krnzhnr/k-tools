// -*- coding: utf-8 -*-
using System.Text.RegularExpressions;

using FluentAssertions;

using KTools_App.Tests.TestHelpers;

namespace KTools_App.Tests.Diagnostics;

/// <summary>
/// Формулировка опасных операций замены исходного файла (T-07..T-10).
/// Проверка читает production-код четырёх заменяющих скриптов, а не собственные
/// константы теста: собственный литерал всегда «проходит» сам и ничего не защищает.
/// </summary>
[TestClass]
public sealed class SourceReplacementWordingTests
{
    private const string SafeLabel = "Заменить исходный файл готовым результатом после успешной проверки";
    private const string SafeWarningTitle = "Замена исходного файла";
    private const string SafeWarningText =
        "Исходный файл заменяется готовым результатом только после успешной проверки. До подтверждения результата исходный файл сохраняется.";

    /// <summary>Опасные формулировки: обещают подмену/копирование оригинала до проверки.</summary>
    private static readonly string[] DangerousPhrases =
    {
        "Подменить оригинал",
        "скопировать оригинал и заменить",
        "оригинал финальным",
        "подмена оригинала",
        "заменить оригинал без проверки"
    };

    /// <summary>Скрипты, которые заменяют исходный файл готовым результатом.</summary>
    private static readonly string[] ReplacingScripts =
    {
        "MetadataCleanupScript.cs",
        "StreamManagementScript.cs",
        "StreamReplacementScript.cs",
        "VideoEncodingScript.cs"
    };

    /// <summary>Скрипты production-кода: каталог Scripts каждого проекта, где он есть.</summary>
    private static string[] FindProductionScripts() =>
        ProductionSourceProjects
            .EnumerateDirectory("Scripts", "*.cs", SearchOption.TopDirectoryOnly)
            .ToArray();

    private static string ReadScript(string script) =>
        File.ReadAllText(ProductionSourceProjects.FindFile(Path.Combine("Scripts", script)));

    /// <summary>
    /// Опасные формулировки не должны появляться ни в одном production-скрипте:
    /// раньше та же константа проверялась только сама с собой и не читала код.
    /// </summary>
    [TestMethod]
    public void SourceReplacement_ProductionScripts_ContainNoDangerousWording()
    {
        // Arrange
        string[] productionScripts = FindProductionScripts();

        // Act
        var offenders = productionScripts
            .Select(file => new { Name = Path.GetFileName(file), Text = File.ReadAllText(file) })
            .SelectMany(entry => DangerousPhrases
                .Where(phrase => entry.Text.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                .Select(phrase => $"{entry.Name}: «{phrase}»"))
            .ToList();

        // Assert
        productionScripts.Should().HaveCountGreaterThan(
            10,
            "скан должен охватывать реальные скрипты, иначе проверка вакуумна");
        offenders.Should().BeEmpty(
            "формулировки «Подменить оригинал» и «скопировать оригинал и заменить» обещают необратимое действие до проверки результата");
    }

    /// <summary>
    /// Каждый заменяющий скрипт обязан объявлять безопасную формулировку и
    /// предупреждение о сохранении исходника: без них опасная операция неподтверждена.
    /// </summary>
    [TestMethod]
    public void SourceReplacement_ReplacingScripts_DeclareSafeLabelAndWarning()
    {
        // Act / Assert
        ReplacingScripts.Should().HaveCount(4, "список заменяющих скриптов задаётся явно");
        foreach (string script in ReplacingScripts)
        {
            string source = ReadScript(script);
            source.Should().Contain(SafeLabel, "{0} обязан использовать безопасную формулировку", script);
            source.Should().Contain("requiresWarning: true", "{0} обязан показывать предупреждение", script);
            source.Should().Contain(SafeWarningTitle, "{0} обязан использовать понятный заголовок предупреждения", script);
            source.Should().Contain(SafeWarningText, "{0} обязан явно сообщать о сохранении исходника", script);
        }
    }

    /// <summary>
    /// Скрипт, объявляющий безопасную формулировку, обязан реально содержать её
    /// в production-коде, а не только в константе теста: самопроверка ловит
    /// подмену реализации заглушкой с тем же именем.
    /// </summary>
    [TestMethod]
    public void SourceReplacement_ProductionScripts_ActuallyContainSafeWarningText()
    {
        // Act
        int matched = ReplacingScripts
            .Where(script => Regex.IsMatch(
                ReadScript(script),
                "Исходный файл заменяется готовым результатом только после успешной проверки",
                RegexOptions.CultureInvariant))
            .Count();

        // Assert
        matched.Should().Be(
            ReplacingScripts.Length,
            "текст предупреждения о сохранении исходника обязан присутствовать в каждом заменяющем скрипте");
    }

    /// <summary>
    /// Сообщение о неудачной замене не должно утверждать, что подмена выполнена.
    /// </summary>
    [TestMethod]
    public void SourceReplacement_FailureMessages_DoNotPromiseSuccess()
    {
        // Act
        string[] offenders = ReplacingScripts
            .Where(script => ReadScript(script)
                .Contains("Не удалось подменить оригинал", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // Assert
        offenders.Should().BeEmpty(
            "сообщение о неудачной замене не должно утверждать, что подмена выполнена");
    }

    /// <summary>
    /// Прочие скрипты не должны вводить опасную формулировку вне списка заменяющих:
    /// это защита от регрессии при добавлении новых операций над исходником.
    /// </summary>
    [TestMethod]
    public void SourceReplacement_DangerousWording_NotIntroducedByOtherScripts()
    {
        // Arrange
        HashSet<string> replacing = new(ReplacingScripts, StringComparer.OrdinalIgnoreCase);

        // Act
        string[] offenders = FindProductionScripts()
            .Select(file => new { Name = Path.GetFileName(file), Text = File.ReadAllText(file) })
            .Where(entry => entry.Name is not null && !replacing.Contains(entry.Name!))
            .Where(entry => DangerousPhrases.Any(phrase =>
                entry.Text.Contains(phrase, StringComparison.OrdinalIgnoreCase)))
            .Select(entry => entry.Name!)
            .ToArray();

        // Assert
        offenders.Should().BeEmpty("опасная формулировка замены оригинала недопустима в любом скрипте");
    }
}
