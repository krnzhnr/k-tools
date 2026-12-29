// -*- coding: utf-8 -*-
using FluentAssertions;

using KTools_App.Core;

namespace KTools_App.Tests.Core;

/// <summary>
/// Сторож единого каталога скриптов: каждый скрипт KTools.Core обязан быть
/// перечислен в <see cref="ScriptCatalog"/>, иначе он не попадёт ни в DI, ни в реестр.
/// </summary>
[TestClass]
public sealed class ScriptCatalogTests
{
    /// <summary>
    /// Каталог перечисляет все конкретные скрипты Core без дублей,
    /// а ScriptCount выводится из каталога.
    /// </summary>
    [TestMethod]
    public void ScriptCatalog_MatchesAllCoreScriptsAndScriptCount()
    {
        // Arrange
        Type[] concreteScripts = typeof(AbstractScript).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(AbstractScript).IsAssignableFrom(t))
            .ToArray();

        // Assert
        ScriptCatalog.ScriptTypes.Should().OnlyHaveUniqueItems(
            "тип скрипта обязан встречаться в каталоге один раз");
        ScriptCatalog.ScriptTypes.Should().BeEquivalentTo(concreteScripts,
            "каталог обязан перечислять все конкретные скрипты Core, иначе новый скрипт не зарегистрируется");
        AppConstants.ScriptCount.Should().Be(ScriptCatalog.ScriptTypes.Count,
            "ScriptCount выводится из каталога");
    }
}
