// -*- coding: utf-8 -*-
using System;

using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Windows.UI;
using Windows.UI.ViewManagement;

using KTools_App.UI;

namespace KTools_App.Tests;

/// <summary>
/// Проверки палитры GPU-графика анализа битрейта (ишью 102):
/// обычный режим — фирменная неоновая гамма, High Contrast — только системные цвета.
/// Все комментарии выполнены на русском языке в соответствии с требованиями.
/// </summary>
[TestClass]
public class BitrateGraphPaletteTests
{
    private static Color FailingSystemColor(UIColorType type)
    {
        throw new InvalidOperationException($"Системный цвет {type} в обычном режиме не запрашивается.");
    }

    [TestMethod]
    public void Resolve_NormalMode_DoesNotTouchSystemColors()
    {
        // Act: обычный режим не должен обращаться к системным цветам.
        var palette = BitrateGraphPalette.Resolve(false, FailingSystemColor);

        // Assert: фирменная неоновая гамма на тёмной подложке.
        palette.Background.Should().Be(Color.FromArgb(255, 16, 18, 22));
        palette.Bar.Should().Be(Color.FromArgb(255, 0, 229, 255));
        palette.Trend.Should().Be(Color.FromArgb(240, 255, 52, 64));
    }

    [TestMethod]
    public void Resolve_HighContrast_UsesOnlySystemColors()
    {
        // Arrange: системные цвета контрастной темы.
        var system = new System.Collections.Generic.Dictionary<UIColorType, Color>
        {
            [UIColorType.Background] = Color.FromArgb(255, 0, 0, 0),
            [UIColorType.Foreground] = Color.FromArgb(255, 255, 255, 255),
            [UIColorType.Accent] = Color.FromArgb(255, 255, 196, 0),
            [UIColorType.Complement] = Color.FromArgb(255, 0, 255, 255),
        };

        // Act.
        var palette = BitrateGraphPalette.Resolve(true, type => system[type]);

        // Assert: фон и текст — системные, неон отсутствует.
        palette.Background.Should().Be(system[UIColorType.Background]);
        palette.Text.Should().Be(system[UIColorType.Foreground]);
        palette.ValueText.Should().Be(system[UIColorType.Foreground]);
        palette.Hover.Should().Be(system[UIColorType.Foreground]);
        palette.Bar.Should().Be(system[UIColorType.Accent]);
        palette.Trend.Should().Be(system[UIColorType.Complement]);
        palette.Background.Should().NotBe(Color.FromArgb(255, 16, 18, 22));
        palette.Bar.Should().NotBe(Color.FromArgb(255, 0, 229, 255));
    }

    [TestMethod]
    public void Resolve_HighContrast_OpaqueTextAndBars()
    {
        // Arrange.
        var system = new System.Collections.Generic.Dictionary<UIColorType, Color>
        {
            [UIColorType.Background] = Color.FromArgb(255, 255, 255, 255),
            [UIColorType.Foreground] = Color.FromArgb(255, 0, 0, 0),
            [UIColorType.Accent] = Color.FromArgb(255, 0, 120, 215),
            [UIColorType.Complement] = Color.FromArgb(255, 128, 0, 128),
        };

        // Act.
        var palette = BitrateGraphPalette.Resolve(true, type => system[type]);

        // Assert: текст и столбики сплошные — контраст к фону максимальный.
        palette.Text.A.Should().Be(255);
        palette.ValueText.A.Should().Be(255);
        palette.Bar.A.Should().Be(255);
        palette.Background.A.Should().Be(255);
    }

    [TestMethod]
    public void Resolve_Modes_Differ()
    {
        // Arrange.
        var system = new System.Collections.Generic.Dictionary<UIColorType, Color>
        {
            [UIColorType.Background] = Color.FromArgb(255, 0, 0, 0),
            [UIColorType.Foreground] = Color.FromArgb(255, 255, 255, 255),
            [UIColorType.Accent] = Color.FromArgb(255, 255, 196, 0),
            [UIColorType.Complement] = Color.FromArgb(255, 0, 255, 255),
        };

        // Act.
        var normal = BitrateGraphPalette.Resolve(false, FailingSystemColor);
        var contrast = BitrateGraphPalette.Resolve(true, type => system[type]);

        // Assert.
        contrast.Should().NotBe(normal, "контрастная палитра обязана отличаться от неоновой");
    }
}
