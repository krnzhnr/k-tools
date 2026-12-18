// -*- coding: utf-8 -*-
namespace KTools_App.Core;

/// <summary>
/// Сведения о сборке приложения, не зависящие от WinUI-слоя:
/// признак диагностической сборки и аргумент командной строки захвата первичного экземпляра.
/// </summary>
public static class BuildInfo
{
    /// <summary>
    /// Признак диагностической сборки, в которой по умолчанию включается уровень Debug.
    /// </summary>
    public static bool IsDiagnosticBuild =>
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>
    /// Аргумент командной строки, с которым неосновная копия запускает основную установку:
    /// новая копия ждёт освобождения single-instance ключа и занимает место первичного экземпляра.
    /// Парсером аргументов игнорируется (не является существующим путём).
    /// </summary>
    public const string TakeoverArgument = "--takeover";
}
