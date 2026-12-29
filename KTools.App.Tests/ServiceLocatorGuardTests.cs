// -*- coding: utf-8 -*-
using System.Text.RegularExpressions;

using FluentAssertions;

using KTools_App.Tests.TestHelpers;

namespace KTools_App.Tests;

/// <summary>
/// Сторож корня композиции (ишью #139, пункт B1 TECH_DEBT).
/// Прямое разрешение зависимостей через локатор допустимо только в корне
/// композиции (<c>App.xaml.cs</c>, <c>Program.cs</c>): страницы, контролы, окна,
/// ViewModels, сервисы, скрипты и инфраструктура обязаны получать зависимости
/// через конструктор или параметр навигации. Проверки сборки графа в Debug
/// (ValidateScopes) тоже зафиксированы здесь.
/// Все комментарии написаны на русском языке.
/// </summary>
[TestClass]
public class ServiceLocatorGuardTests
{
    private static readonly Regex LocatorPattern = new(
        @"(?:App\s*\.\s*Services|_serviceProvider|provider)\s*\.\s*Get(?:Required)?Service\s*<",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Проверяет, что прод-код вне корня композиции не обращается к локатору напрямую.
    /// </summary>
    [TestMethod]
    public void ServiceLocator_NonUiLayers_ContainNoDirectResolution()
    {
        // Arrange: исключение только для корня композиции.
        var offenders = new List<string>();

        foreach (string file in FindProductionSources())
        {
            string relative = Relative(file);
            if (IsCompositionRoot(relative))
            {
                continue;
            }

            string text = File.ReadAllText(file);
            if (LocatorPattern.IsMatch(text))
            {
                offenders.Add(relative);
            }
        }

        // Assert
        offenders.Should().BeEmpty(
            "локатор вне корня композиции запрещён (ишью 139): " +
            "зависимости передаются через конструктор или параметр навигации");
    }

    /// <summary>
    /// Проверяет, что ни одна ViewModel не разрешается через локатор.
    /// </summary>
    [TestMethod]
    public void ServiceLocator_ViewModels_ContainNoDirectResolution()
    {
        // Arrange
        var offenders = FindProductionSources()
            .Where(path => Relative(path).StartsWith(
                "ViewModels" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Where(path => LocatorPattern.IsMatch(File.ReadAllText(path)))
            .Select(Relative)
            .ToList();

        // Assert
        offenders.Should().BeEmpty(
            "ViewModel не обращается к корню композиции: зависимости только через конструктор (ишью 139)");
    }

    /// <summary>
    /// Проверяет, что диагностическая сборка валидирует граф зависимостей при построении.
    /// </summary>
    [TestMethod]
    public void ServiceLocator_DebugBuild_ValidatesScopes()
    {
        // Arrange
        string appXaml = ProductionSourceProjects.FindFile("App.xaml.cs");
        string text = File.ReadAllText(appXaml);

        // Act
        bool validates = Regex.IsMatch(
            text,
            @"ValidateScopes\s*=\s*true",
            RegexOptions.CultureInvariant);

        // Assert
        validates.Should().BeTrue(
            "граф DI в Debug обязан проверяться при построении (ValidateScopes, ишью 139)");
    }

    private static bool IsCompositionRoot(string relativePath)
    {
        return relativePath.Equals("App.xaml.cs", StringComparison.OrdinalIgnoreCase)
            || relativePath.Equals("Program.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> FindProductionSources()
    {
        // Скан охватывает оба проекта production-кода: KTools.App и KTools.Core.
        return ProductionSourceProjects.EnumerateSourceFiles()
            .Select(entry => entry.Path);
    }

    private static string Relative(string path)
    {
        return ProductionSourceProjects.Relative(path);
    }
}
