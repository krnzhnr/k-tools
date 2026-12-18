// -*- coding: utf-8 -*-
namespace KTools_App.Tests.TestHelpers;

/// <summary>
/// Корни проектов production-кода (KTools.App и KTools.Core) для тестов, читающих
/// исходники по относительным путям. После разделения решения на проекты часть файлов
/// переехала в KTools.Core, поэтому поиск файла и сканирование идут по обоим корням:
/// файлы, оставшиеся в KTools.App, находятся как раньше, а перенесённые — в KTools.Core.
/// </summary>
public static class ProductionSourceProjects
{
    /// <summary>Имена проектов, в которых живёт production-код.</summary>
    private static readonly string[] ProjectNames = ["KTools.App", "KTools.Core"];

    /// <summary>Каталоги проектов production-кода, найденные подъёмом от каталога тестовой сборки.</summary>
    public static IReadOnlyList<string> Roots { get; } = FindRoots();

    /// <summary>
    /// Находит файл по относительному пути внутри одного из проектов production-кода.
    /// </summary>
    /// <param name="relativePath">Путь файла относительно корня проекта.</param>
    /// <returns>Полный путь к существующему файлу.</returns>
    public static string FindFile(string relativePath)
    {
        foreach (string root in Roots)
        {
            string candidate = Path.Combine(root, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(
            "Не удалось найти файл '" + relativePath + "' ни в одном из проектов production-кода (" +
            string.Join(", ", ProjectNames) + ")",
            relativePath);
    }

    /// <summary>
    /// Перечисляет файлы по маске в каталоге относительно корня проекта; каталог,
    /// отсутствующий в проекте, пропускается. Если каталог есть в обоих проектах,
    /// возвращаются файлы обоих, чтобы область сканирования не сужалась.
    /// </summary>
    /// <param name="relativeDirectory">Каталог относительно корня проекта.</param>
    /// <param name="searchPattern">Маска файлов.</param>
    /// <param name="option">Глубина обхода каталога.</param>
    /// <returns>Полные пути найденных файлов.</returns>
    public static IEnumerable<string> EnumerateDirectory(
        string relativeDirectory,
        string searchPattern,
        SearchOption option)
    {
        List<string> files = new();
        foreach (string root in Roots)
        {
            string directory = Path.Combine(root, relativeDirectory);
            if (Directory.Exists(directory))
            {
                files.AddRange(Directory.GetFiles(directory, searchPattern, option));
            }
        }

        return files;
    }

    /// <summary>
    /// Перечисляет все .cs-файлы production-кода обоих проектов, исключая obj/bin,
    /// в детерминированном порядке.
    /// </summary>
    /// <returns>Пары «полный путь — путь относительно корня проекта».</returns>
    public static IEnumerable<(string Path, string Relative)> EnumerateSourceFiles()
    {
        List<(string Path, string Relative)> result = new();
        foreach (string root in Roots)
        {
            foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                bool inBuildOutput =
                    file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (!inBuildOutput)
                {
                    result.Add((file, Path.GetRelativePath(root, file)));
                }
            }
        }

        return result
            .OrderBy(entry => entry.Path, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Путь файла относительно корня его проекта (для сообщений об нарушениях).
    /// Если файл вне известных проектов, возвращается только имя файла.
    /// </summary>
    /// <param name="fullPath">Полный путь к файлу.</param>
    /// <returns>Относительный путь или имя файла.</returns>
    public static string Relative(string fullPath)
    {
        string full = Path.GetFullPath(fullPath);
        foreach (string root in Roots)
        {
            string prefix = Path.GetFullPath(root + Path.DirectorySeparatorChar);
            if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return full.Substring(prefix.Length);
            }
        }

        return Path.GetFileName(full);
    }

    private static string[] FindRoots()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            List<string> found = new();
            foreach (string name in ProjectNames)
            {
                string candidate = Path.Combine(directory.FullName, name);
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, name + ".csproj")))
                {
                    found.Add(candidate);
                }
            }

            if (found.Count == ProjectNames.Length)
            {
                return found.ToArray();
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "Не удалось найти каталоги проектов KTools.App и KTools.Core от " + AppContext.BaseDirectory);
    }
}
