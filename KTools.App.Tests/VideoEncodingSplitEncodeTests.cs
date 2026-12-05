// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FluentAssertions;
using KTools_App.Encoders;
using KTools_App.Encoders.Capabilities;

namespace KTools_App.Tests;

/// <summary>
/// Проверки сплит-кодирования NVENC (-split_encode_mode): отображение настройки
/// в аргументы для HEVC и AV1, отсутствие флага у H.264, поведение в lossless.
/// Реальная принимаемость флагов проверена кодированием на FFmpeg 9.0 (RTX 5070 Ti).
/// Все комментарии написаны на русском языке.
/// </summary>
[TestClass]
public class VideoEncodingSplitEncodeTests
{
    private static readonly EncoderSharedContext Mkv = new(IsLossless: false, Force10Bit: false, ContainerExtension: ".mkv");
    private static readonly EncoderSharedContext LosslessMkv = new(IsLossless: true, Force10Bit: false, ContainerExtension: ".mkv");

    [TestMethod]
    [DataRow("HEVC / H.265", "auto")]
    [DataRow("HEVC / H.265", "disabled")]
    [DataRow("HEVC / H.265", "forced")]
    [DataRow("HEVC / H.265", "2")]
    [DataRow("HEVC / H.265", "3")]
    [DataRow("HEVC / H.265", "4")]
    [DataRow("AV1", "auto")]
    [DataRow("AV1", "disabled")]
    [DataRow("AV1", "forced")]
    [DataRow("AV1", "2")]
    [DataRow("AV1", "3")]
    [DataRow("AV1", "4")]
    public void Nvenc_SplitEncodeModes_MapToFlag(string codec, string mode)
    {
        // Arrange
        var encoder = new NvencEncoder();
        var settings = NvencSettings(codec, new Dictionary<string, object> { { "nv_split_encode_mode", mode } });

        // Act
        var args = encoder.BuildEncoderArguments(settings, Mkv);

        // Assert
        args.Should().ContainInOrder(new[] { "-split_encode_mode", mode }, $"кодек {codec}, режим {mode}");
    }

    [TestMethod]
    public void NvencH264_OmitsSplitEncodeFlag()
    {
        // Arrange: H.264 драйвер флаг игнорирует, поэтому не передаём даже явно заданный.
        var encoder = new NvencEncoder();
        var settings = NvencSettings("AVC / H.264", new Dictionary<string, object> { { "nv_split_encode_mode", "forced" } });

        // Act
        var args = encoder.BuildEncoderArguments(settings, Mkv);

        // Assert
        args.Should().NotContain("-split_encode_mode", "H.264 NVENC сплит-кодирование не поддерживает");
    }

    [TestMethod]
    public void Nvenc_SplitEncodeDefault_IsAuto()
    {
        // Arrange
        var encoder = new NvencEncoder();

        // Act & Assert: пустые настройки обязаны давать дефолт auto, как схема.
        foreach (string codec in new[] { "HEVC / H.265", "AV1" })
        {
            var args = encoder.BuildEncoderArguments(NvencSettings(codec, new Dictionary<string, object>()), Mkv);
            args.Should().ContainInOrder(new[] { "-split_encode_mode", "auto" }, $"дефолт сплита потерян ({codec})");
        }
    }

    [TestMethod]
    public void Nvenc_Lossless_KeepsSplitEncode()
    {
        // Arrange: сплит обслуживает параллелизм движков, а не rate control,
        // связка lossless и split проверена реальным кодированием.
        var encoder = new NvencEncoder();
        var settings = NvencSettings("HEVC / H.265", new Dictionary<string, object> { { "nv_split_encode_mode", "forced" } });

        // Act
        var args = encoder.BuildEncoderArguments(settings, LosslessMkv);

        // Assert
        args.Should().ContainInOrder(new[] { "-split_encode_mode", "forced" }, "lossless не должен гасить сплит");
    }

    [TestMethod]
    public void Nvenc_UnknownSplitMode_NormalizesToAuto()
    {
        // Arrange
        var encoder = new NvencEncoder();
        var settings = NvencSettings("HEVC / H.265", new Dictionary<string, object> { { "nv_split_encode_mode", " turbo " } });

        // Act
        var args = encoder.BuildEncoderArguments(settings, Mkv);

        // Assert
        args.Should().ContainInOrder(new[] { "-split_encode_mode", "auto" }, "неизвестный режим обязан нормализоваться");
    }

    [TestMethod]
    public void GetCodecSettings_SplitEncode_VisiblePerCodec()
    {
        // Arrange & Act & Assert: поле есть у HEVC и AV1, отсутствует у H.264.
        new NvencHevcCapabilities().GetCodecSettings()
            .FirstOrDefault(f => f.Key == "nv_split_encode_mode").Should().NotBeNull("HEVC обязан показывать сплит");
        new NvencAv1Capabilities().GetCodecSettings()
            .FirstOrDefault(f => f.Key == "nv_split_encode_mode").Should().NotBeNull("AV1 обязан показывать сплит");
        new NvencH264Capabilities().GetCodecSettings()
            .FirstOrDefault(f => f.Key == "nv_split_encode_mode").Should().BeNull("H.264 сплит не поддерживает");
    }

    [TestMethod]
    public void GetCodecSettings_SplitEncode_DefaultMatchesCli()
    {
        // Arrange & Act & Assert: схема и командная строка обязаны использовать один дефолт.
        INvencCodecCapabilities[] capabilities = { new NvencHevcCapabilities(), new NvencAv1Capabilities() };
        foreach (var cap in capabilities)
        {
            string? uiDefault = cap.GetCodecSettings().Find(f => f.Key == "nv_split_encode_mode")?.DefaultValue as string;
            uiDefault.Should().Be("auto", $"схема обязана отдавать auto ({cap.CodecName})");
        }
    }

    [TestMethod]
    public void Nvenc_CapabilitySplitFlags_MatchHardwareReality()
    {
        // Arrange & Act & Assert
        new NvencHevcCapabilities().SupportsSplitEncode.Should().BeTrue();
        new NvencAv1Capabilities().SupportsSplitEncode.Should().BeTrue();
        new NvencH264Capabilities().SupportsSplitEncode.Should().BeFalse("h264_nvenc флаг игнорирует");
    }

    private static Dictionary<string, object> NvencSettings(string codec, Dictionary<string, object> extra)
    {
        var settings = new Dictionary<string, object> { { "nvenc_codec", codec } };
        foreach (var kv in extra)
        {
            settings[kv.Key] = kv.Value;
        }
        return settings;
    }
}
