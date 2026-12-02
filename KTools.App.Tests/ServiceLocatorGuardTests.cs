// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KTools_App.Tests;

/// <summary>
/// Сторож корня композиции (ишью #139).
/// Прямое разрешение зависимостей через локатор допустимо только в корне
/// композиции (App.xaml.cs, ScriptRegistry) и в унаследованном UI-слое
/// (страницы и контролы, создаваемые навигацией WinUI, а не контейнером).
/// ViewModels, сервисы, скрипты и инфраструктура обязаны получать зависимости
/// только через конструктор. Проверки сборки графа в Debug (ValidateScopes)
/// тоже зафиксированы здесь.
/// Все комментарии написаны на русском языке.
/// </summary>
[TestClass]
public class ServiceLocatorGuardTests
{
    private static string AppSourceDirectory { get; } = ResolveAppSourceDirectory();

    private static readonly Regex LocatorPattern = new(
        @"(?:App\s*\.\s*Services|_serviceProvider|provider)\s*\.\s*Get(?:Required)?Service\s*<",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Проверяет, что слои без UI не обращаются к локатору напрямую.
    /// </summary>
    [TestMethod]
    public void ServiceLocator_NonUiLayers_ContainNoDirectResolution()
    {
        // Arrange: корень композиции и унаследованный UI-слой (ишью 139).
        // Страницы и контролы создаются фреймом навигации WinUI, а не DI-контейнером,
        // поэтому их прямые обращения зафиксированы как наследие, а не образец.
        // Новый код обязан использовать внедрение через конструктор.
        var offenders = new List<string>();

        foreach (string file in FindProductionSources())
        {
            string relative = Relative(file);
            if (IsCompositionRootOrLegacyUi(relative))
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
            "локатор вне корня композиции и UI-наследия запрещён (ишью 139): " +
            "зависимости передаются через конструктор");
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
        string appXaml = Path.Combine(AppSourceDirectory, "App.xaml.cs");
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

    private static bool IsCompositionRootOrLegacyUi(string relativePath)
    {
        if (relativePath.Equals("App.xaml.cs", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (relativePath.EndsWith(
            "Core" + Path.DirectorySeparatorChar + "ScriptRegistry.cs",
            StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (relativePath.StartsWith("UI" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string fileName = Path.GetFileName(relativePath);
        return fileName.Equals("MainPage.xaml.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("MainWindow.xaml.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> FindProductionSources()
    {
        return Directory.EnumerateFiles(AppSourceDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal);
    }

    private static string Relative(string path)
    {
        string root = Path.GetFullPath(AppSourceDirectory + Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(path);
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? full.Substring(root.Length)
            : Path.GetFileName(full);
    }

    private static string ResolveAppSourceDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "KTools.App");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "KTools.App.csproj")))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Каталог KTools.App не найден");
    }
}
