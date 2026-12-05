// -*- coding: utf-8 -*-
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FluentAssertions;
using KTools_App.Encoders;
using KTools_App.Encoders.Capabilities;

namespace KTools_App.Tests;

/// <summary>
/// Проверки по-кодековой шкалы QP в режиме constqp: у HEVC и H.264 шкала 0–51,
/// у AV1 — qindex 0–255, общей шкалы нет (значение уходит в драйвер как есть:
/// в исходниках FFmpeg для AV1 qmax = 255 против 51 у остальных, без пересчёта).
/// Грубое соответствие ×4 измерено на тестовом материале 1440p
/// (AV1 ~95 ≈ HEVC 24, AV1 ~120 ≈ HEVC 28 по PSNR), но на реальном контенте
/// расходится — зафиксировано, что AV1 100 слабее HEVC 24.
/// Все комментарии написаны на русском языке.
/// </summary>
[TestClass]
public class VideoEncodingQpScaleTests
{
    private static readonly EncoderSharedContext Mkv = new(IsLossless: false, Force10Bit: false, ContainerExtension: ".mkv");

    [TestMethod]
    [DataRow("HEVC / H.265", 51)]
    [DataRow("AVC / H.264", 51)]
    [DataRow("AV1", 255)]
    public void GetCodecSettings_QpMaximum_MatchesEncoderScale(string codecName, int expectedMaximum)
    {
        // Arrange
        INvencCodecCapabilities capabilities = codecName switch
        {
            "HEVC / H.265" => new NvencHevcCapabilities(),
            "AVC / H.264" => new NvencH264Capabilities(),
            _ => new NvencAv1Capabilities()
        };

        // Act
        var field = capabilities.GetCodecSettings().FirstOrDefault(f => f.Key == "v_qp");

        // Assert
        field.Should().NotBeNull($"поле QP обязано существовать ({codecName})");
        field!.Maximum.Should().Be(expectedMaximum, $"верхняя граница QP потеряна ({codecName})");
        field.Minimum.Should().Be(0, $"нижняя граница QP потеряна ({codecName})");
    }

    [TestMethod]
    public void GetCodecSettings_QpComment_MentionsOwnScale()
    {
        // Arrange & Act & Assert: подсказка обязана называть шкалу своего кодека.
        string hevcComment = new NvencHevcCapabilities().GetCodecSettings().First(f => f.Key == "v_qp").Comment;
        hevcComment.Should().Contain("0–51", "подсказка HEVC обязана называть свою шкалу");

        string av1Comment = new NvencAv1Capabilities().GetCodecSettings().First(f => f.Key == "v_qp").Comment;
        av1Comment.Should().Contain("0–255", "подсказка AV1 обязана называть шкалу qindex");
        av1Comment.Should().Contain("×4", "подсказка AV1 обязана предупреждать о несовпадении шкал");
    }

    [TestMethod]
    public void NvencAv1_ConstQpHighValue_PassesToCli()
    {
        // Arrange: значение 200 валидно для qindex, но отвергалось бы лимитом 51.
        var encoder = new NvencEncoder();
        var settings = new Dictionary<string, object>
        {
            { "nvenc_codec", "AV1" },
            { "nvenc_rc", "constqp" },
            { "v_qp", 200 }
        };

        // Act
        var args = encoder.BuildEncoderArguments(settings, Mkv);

        // Assert
        args.Should().ContainInOrder(new[] { "-rc", "constqp" });
        args.Should().ContainInOrder(new[] { "-qp", "200" }, "верх шкалы AV1 обязан доходить до команды");
    }

    [TestMethod]
    public void NvencHevc_ConstQpStandardValue_PassesToCli()
    {
        // Arrange
        var encoder = new NvencEncoder();
        var settings = new Dictionary<string, object>
        {
            { "nvenc_codec", "HEVC / H.265" },
            { "nvenc_rc", "constqp" },
            { "v_qp", 23 }
        };

        // Act
        var args = encoder.BuildEncoderArguments(settings, Mkv);

        // Assert
        args.Should().ContainInOrder(new[] { "-qp", "23" });
    }

    [TestMethod]
    [DataRow("HEVC / H.265", 100, "51", "старый QP от AV1 обязан ужаться в шкалу HEVC")]
    [DataRow("HEVC / H.265", -5, "0", "отрицательный QP обязан ужаться в ноль")]
    [DataRow("AVC / H.264", 90, "51", "старый QP от AV1 обязан ужаться в шкалу H.264")]
    [DataRow("AV1", 300, "255", "QP выше qindex обязан ужаться в 255")]
    [DataRow("AV1", 90, "90", "валидный QP внутри шкалы не трогается")]
    public void Nvenc_ConstQpOutOfRange_ClampsToCodecScale(string codec, int qp, string expected, string because)
    {
        // Arrange
        var encoder = new NvencEncoder();
        var settings = new Dictionary<string, object>
        {
            { "nvenc_codec", codec },
            { "nvenc_rc", "constqp" },
            { "v_qp", qp }
        };

        // Act
        var args = encoder.BuildEncoderArguments(settings, Mkv);

        // Assert
        args.Should().ContainInOrder(new[] { "-qp", expected }, because);
    }
}
