// -*- coding: utf-8 -*-
using System.Xml.Linq;

using FluentAssertions;

namespace KTools_App.Tests.Architecture;

/// <summary>
/// Страж границы слоёв: KTools.Core — платформенно-нейтральная логика без WinUI
/// и Windows App SDK. Тесты фиксируют, что в Core не протекают UI-зависимости
/// ни через ссылки сборки, ни через файл проекта.
/// </summary>
[TestClass]
public sealed class CoreLayerTests
{
    /// <summary>
    /// Префиксы имён сборок и пакетов, недопустимых в KTools.Core.
    /// Проекция Windows SDK (Microsoft.Windows.SDK.NET) сюда намеренно не входит:
    /// она приходит из TargetFramework и содержит базовые Windows-типы, а не WinUI.
    /// Префикс Microsoft.UI покрывает Microsoft.UI.Xaml, Microsoft.UI.Windowing и др.
    /// </summary>
    private static readonly string[] ForbiddenPrefixes =
    [
        "Microsoft.WinUI",
        "Microsoft.UI",
        "Microsoft.WindowsAppSDK",
        "Microsoft.Windows.AppLifecycle",
        "Microsoft.Graphics.Win2D",
        "CommunityToolkit.WinUI"
    ];

    /// <summary>
    /// Сборка KTools.Core не должна ссылаться на WinUI/WinAppSDK-сборки.
    /// </summary>
    [TestMethod]
    public void ReferencedAssemblies_KToolsCore_ContainNoWinUiOrWinAppSdk()
    {
        // Arrange
        var coreAssembly = typeof(KTools_App.Core.AppConstants).Assembly;

        // Act
        string[] offenders = coreAssembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(IsForbidden)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Assert
        coreAssembly.GetName().Name.Should().Be("KTools.Core");
        offenders.Should().BeEmpty(
            "KTools.Core — слой логики без UI: ссылки на WinUI/WinAppSDK в нём запрещены");
    }

    /// <summary>
    /// Файл проекта KTools.Core не подключает WinUI/WinAppSDK-пакеты и не включает UseWinUI.
    /// </summary>
    [TestMethod]
    public void CoreProject_WinUiOrWinAppSdkReferences_UsesNone()
    {
        // Arrange
        string projectPath = FindCoreProjectFile();
        XDocument project = XDocument.Load(projectPath);

        // Act
        string[] forbiddenPackages = project.Descendants()
            .Where(element => element.Name.LocalName == "PackageReference")
            .Select(element => element.Attribute("Include")?.Value ?? element.Attribute("Update")?.Value ?? string.Empty)
            .Where(IsForbidden)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string[] useWinUi = project.Descendants()
            .Where(element => element.Name.LocalName == "UseWinUI")
            .Select(element => element.Value.Trim())
            .Where(value => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // Assert
        forbiddenPackages.Should().BeEmpty(
            "KTools.Core не подключает WinUI/WinAppSDK-пакеты, иначе логика снова зависит от UI-рантайма");
        useWinUi.Should().BeEmpty(
            "KTools.Core не включает UseWinUI: XAML-компилятор WinUI в проекте логики запрещён");
    }

    private static bool IsForbidden(string name) =>
        ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static string FindCoreProjectFile()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "KTools.Core", "KTools.Core.csproj");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException(
            "Не удалось найти KTools.Core/KTools.Core.csproj от " + AppContext.BaseDirectory);
    }
}
