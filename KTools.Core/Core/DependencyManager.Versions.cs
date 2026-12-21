// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Security.Cryptography;

using KTools_App.Diagnostics;

namespace KTools_App.Core;

public partial class DependencyManager
{
    /// <summary>
    /// Общий бюджет времени на версионные пробы (запуски процессов) внутри одной
    /// проверки обновлений. Закэшированные ответы почти бесплатны и в бюджет не упираются.
    /// </summary>
    private static readonly TimeSpan VersionProbeBudget = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Группа настроек для персистентного кэша версий зависимостей.
    /// </summary>
    private const string VersionCacheGroup = "DependencyVersions";

    /// <summary>
    /// Сбрасывает закэшированную версию зависимости (память и диск):
    /// смена бинарника обязана инвалидировать прошлый опрос версии.
    /// </summary>
    /// <param name="key">Уникальный ключ зависимости.</param>
    private void InvalidateVersionCache(string key)
    {
        lock (_cachedVersions)
        {
            _cachedVersions.Remove(key);
            if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
            {
                _cachedVersions.Remove("qaac");
            }
        }

        InvalidatePersistentCachedVersion(key);
        if (key.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
        {
            InvalidatePersistentCachedVersion("qaac");
        }
    }

    /// <summary>
    /// Определяет и возвращает строку версии установленной зависимости.
    /// </summary>
    public async Task<string> GetInstalledVersionAsync(string key)
    {
        bool isQaac = key.Equals("qaac", StringComparison.OrdinalIgnoreCase);
        if (!isQaac && !IsInstalled(key)) return string.Empty;

        lock (_cachedVersions)
        {
            if (_cachedVersions.TryGetValue(key, out var cached) && !string.IsNullOrEmpty(cached))
            {
                return cached;
            }
        }

        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null && !isQaac) return string.Empty;

        string binaryPath = dep != null ? _pathManager.GetBinaryPath(dep.VerifyBinary) : string.Empty;
        if (!isQaac && !File.Exists(binaryPath)) return string.Empty;

        // Персистентный кэш версий: без запуска процессов, с инвалидацией при смене бинарника.
        // Закэшированное в памяти (_cachedVersions) проверено выше и не перезапрашивается.
        if (!isQaac && TryGetPersistentCachedVersion(key, binaryPath, out string persistedVersion))
        {
            lock (_cachedVersions) { _cachedVersions[key] = persistedVersion; }
            return persistedVersion;
        }

        return await QueryBinaryVersionAsync(key, binaryPath).ConfigureAwait(false);
    }

    /// <summary>
    /// Ключи инструментов с известным форматом вывода версии: для них проверка
    /// миграции требует непустой извлечённой версии, остальные достаточно
    /// подтвердить наличием файла по новому пути.
    /// </summary>
    private static readonly HashSet<string> VersionExpectedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ffmpeg", "mkvtoolnix", "eac3to", "node", "yt-dlp", "qaac"
    };

    /// <summary>
    /// Опрашивает версии всех зарегистрированных бинарных зависимостей по текущим путям,
    /// в обход кэшей версий. Используется проверкой миграции (ишью 46): доказывает, что
    /// запросы версий идут по новым путям, а не по остаткам в каталоге установки.
    /// Процессы запускаются с тем же жёстким таймаутом, что и в обычном опросе версий.
    /// </summary>
    /// <param name="cancellationToken">Токен отмены (проверяется между опросами).</param>
    /// <returns>Результат опроса по каждой записи реестра.</returns>
    public async Task<IReadOnlyList<BinaryProbeResult>> ProbeInstalledBinariesAsync(CancellationToken cancellationToken = default)
    {
        List<BinaryProbeResult> results = new(_registry.Count);
        string binDir = BinDir;
        foreach (DependencyInfo dep in _registry)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Декодеры eac3to — системный DirectShow-фильтр без исполняемого файла: пропускаем.
            if (dep.Key.Equals("eac3to_decoders", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(BinaryProbeResult.Skipped(dep.Key, "системный компонент без исполняемого файла"));
                continue;
            }

            bool versionExpected = VersionExpectedKeys.Contains(dep.Key);
            string binaryPath = string.Empty;
            bool exists = false;
            try
            {
                binaryPath = _pathManager.GetBinaryPath(dep.VerifyBinary);
                exists = !string.IsNullOrEmpty(binaryPath) && File.Exists(binaryPath);
            }
            catch (Exception ex)
            {
                results.Add(new BinaryProbeResult(dep.Key, dep.Subfolder, dep.VerifyBinary, binaryPath, false, string.Empty, versionExpected, false, ex.GetType().Name));
                continue;
            }

            string version = string.Empty;
            string error = string.Empty;
            if (exists && versionExpected)
            {
                try
                {
                    // Тот же опрос, что показывает вкладка «Компоненты», но мимо всех кэшей:
                    // персистентный кэш мог остаться валидным после перемещения (метки времени
                    // файла сохраняются), и только живой опрос доказывает новый путь.
                    // Инструменты без известного формата версии (dee, whisper) не запускаем:
                    // запускать неизвестный бинарник без аргументов ради проверки нельзя,
                    // для них достаточно наличия файла по новому пути.
                    version = await QueryBinaryVersionAsync(dep.Key, binaryPath).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // QueryBinaryVersionAsync исключений не бросает (гасит внутри),
                    // ветка — страховка от будущих изменений.
                    error = ex.GetType().Name;
                }
            }
            else if (exists)
            {
                error = "опрос версии не выполняется для этого инструмента";
            }

            bool underBin = exists && IsUnderDirectory(binaryPath, binDir);
            results.Add(new BinaryProbeResult(dep.Key, dep.Subfolder, dep.VerifyBinary, binaryPath, exists, version, versionExpected, underBin, error));
        }

        return results;
    }

    /// <summary>
    /// Проверяет, лежит ли путь внутри указанного каталога (регистр не важен).
    /// </summary>
    /// <param name="path">Проверяемый путь.</param>
    /// <param name="directory">Каталог-контейнер.</param>
    /// <returns>True, если путь находится внутри каталога.</returns>
    private static bool IsUnderDirectory(string path, string directory)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            string fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Сравнивает два пути после нормализации (регистр и концевые разделители не важны).
    /// </summary>
    /// <returns>True, если пути указывают на один каталог.</returns>
    private static bool PathsEqual(string first, string second)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Проверяет, что каждый файл исходного дерева имеет побайтово идентичную копию
    /// по тому же относительному пути в целевом дереве. Несовпадение размера —
    /// гарантированное различие без чтения содержимого; совпадение размера
    /// подтверждается только хэшем (метки времени доказательством не являются).
    /// </summary>
    /// <returns>True, если всё содержимое источника идентично есть в назначении.</returns>
    private static bool TreesIdentical(string sourceRoot, string destRoot)
    {
        try
        {
            foreach (string sourceFile in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(sourceRoot, sourceFile);
                string destFile = Path.Combine(destRoot, relative);

                FileInfo a = new(sourceFile);
                FileInfo b = new(destFile);
                if (!b.Exists || a.Length != b.Length || !FilesContentEqual(sourceFile, destFile))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Побайтовое сравнение двух файлов по SHA256.
    /// </summary>
    private static bool FilesContentEqual(string first, string second)
    {
        try
        {
            using var hasher = SHA256.Create();
            using var a = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
            byte[] hashA = hasher.ComputeHash(a);
            using var b = new FileStream(second, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
            byte[] hashB = SHA256.HashData(b);
            return CryptographicOperations.FixedTimeEquals(hashA, hashB);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Запрашивает версию зависимости у её исполняемого файла (живой опрос без кэшей).
    /// Общая логика с GetInstalledVersionAsync: те же ветки и аргументы запуска.
    /// При сбое возвращает "Установлено" (как и обычный опрос); вызывающий код
    /// проверки миграции трактует такое значение как непройденную пробу.
    /// </summary>
    /// <param name="key">Ключ зависимости.</param>
    /// <param name="binaryPath">Разрешённый путь к исполняемому файлу.</param>
    /// <returns>Строка версии или "Установлено" при сбое извлечения.</returns>
    private async Task<string> QueryBinaryVersionAsync(string key, string binaryPath)
    {
        bool isQaac = key.Equals("qaac", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (key.Equals("yt-dlp", StringComparison.OrdinalIgnoreCase))
            {
                string ver = _settingsManager.GetSetting("Updates", "YtDlpInstalledVersion", "Nightly") ?? "Nightly";
                lock (_cachedVersions) { _cachedVersions[key] = ver; }
                return ver;
            }

            if (key.Equals("node", StringComparison.OrdinalIgnoreCase))
            {
                var vi = FileVersionInfo.GetVersionInfo(binaryPath);
                string ver = string.IsNullOrEmpty(vi.FileVersion) ? "v22.11.0" : $"v{vi.FileVersion}";
                lock (_cachedVersions) { _cachedVersions[key] = ver; }
                SavePersistentCachedVersion(key, binaryPath, ver);
                // Ленивая проверка актуальности (раньше была в IsBinaryPresent и утяжеляла конструктор):
                // устаревшая версия помечается как неустановленная, чтобы страница «Компоненты» предложила обновление.
                if (vi.FileMajorPart < 22)
                {
                    _logService.Write(
                        "dependency.node.outdated",
                        LogLevel.Warning,
                        LogStatus.Skipped,
                        $"Обнаружена устаревшая версия Node.js ({LogRedactor.CompactSafeToken(vi.FileVersion)}), требуется обновление до v22",
                        source: SourceName,
                        properties: LogProps
                            .Create("Tool", "node")
                            .With("Version", LogRedactor.CompactSafeToken(vi.FileVersion))
                            .With("ErrorCode", "DEPENDENCY_OUTDATED"));
                    SetStatus(key, DependencyStatus.NotInstalled);
                }
                return ver;
            }

            // Для qaac вызываем qaac64.exe --check
            if (isQaac)
            {
                string qaacPath = _pathManager.GetBinaryPath("qaac64.exe");
                if (!File.Exists(qaacPath)) return string.Empty;

                if (TryGetPersistentCachedVersion(key, qaacPath, out string persistedQaac))
                {
                    lock (_cachedVersions) { _cachedVersions[key] = persistedQaac; }
                    return persistedQaac;
                }

                string qLine = await ReadFirstOutputLineAsync(qaacPath, "--check");

                var qMatch = System.Text.RegularExpressions.Regex.Match(qLine, @"qaac\s+(\d+\.\d+(\.\d+)?)");
                string qResult = qMatch.Success ? qMatch.Groups[1].Value : (qLine.Length > 20 ? qLine.Substring(0, 20) : qLine);
                if (!string.IsNullOrEmpty(qResult))
                {
                    lock (_cachedVersions) { _cachedVersions[key] = qResult; }
                    SavePersistentCachedVersion(key, qaacPath, qResult);
                }
                return qResult;
            }

            // Для FFmpeg, MKVToolNix, eac3to вызываем исполняемый файл и извлекаем версию из первой строки вывода
            // Для eac3to обязательно передаем -log=nul для подавления создания eac3to.log
            string args = key switch
            {
                "ffmpeg" => "-version",
                "mkvtoolnix" => "-V",
                "eac3to" => "-log=nul",
                _ => string.Empty
            };

            string line = await ReadFirstOutputLineAsync(binaryPath, args);

            var match = System.Text.RegularExpressions.Regex.Match(line, @"v?(\d+(\.\d+)+)");
            string result = match.Success ? match.Groups[1].Value : (line.Length > 20 ? line.Substring(0, 20) : line);
            result = result.TrimStart('v', 'V').Trim();
            if (!string.IsNullOrEmpty(result))
            {
                lock (_cachedVersions) { _cachedVersions[key] = result; }
                SavePersistentCachedVersion(key, binaryPath, result);
            }
            return result;
        }
        catch (Exception ex)
        {
            _logService.Write("dependency.version_extract_failed", LogLevel.Warning, LogStatus.Skipped, $"Не удалось извлечь версию зависимости '{key}'", ex, "DependencyManager");
            return BinaryProbeResult.VersionUnknownMarker;
        }
    }

    /// <summary>
    /// Возвращает версию зависимости, если общий бюджет версионных проб не исчерпан.
    /// При исчерпании бюджета тихо возвращает пустую строку без запуска процессов.
    /// Вызывающий код уже трактует пустую версию как «сравнение невозможно»,
    /// поэтому ложных флагов обновления не возникает.
    /// </summary>
    private async Task<string> GetInstalledVersionWithinBudgetAsync(string key, Stopwatch versionProbeWatch)
    {
        if (versionProbeWatch.Elapsed >= VersionProbeBudget)
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Версионная проба пропущена: исчерпан общий бюджет времени на проверки",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("Reason", "VersionBudgetExceeded"));
            return string.Empty;
        }

        return await GetInstalledVersionAsync(key);
    }

    /// <summary>
    /// Нормализует ключ зависимости для персистентного кэша версий.
    /// </summary>
    private static string NormalizeVersionCacheKey(string key) =>
        key.Trim().ToLowerInvariant();

    /// <summary>
    /// Пытается взять версию из персистентного кэша без запуска процессов.
    /// Запись считается действительной, только если бинарник на месте, а его размер
    /// и время изменения совпадают с сохранёнными (инвалидация при смене бинарника).
    /// </summary>
    private bool TryGetPersistentCachedVersion(string key, string binaryPath, out string version)
    {
        version = string.Empty;
        try
        {
            if (string.IsNullOrEmpty(binaryPath) || !File.Exists(binaryPath))
            {
                return false;
            }

            string raw = _settingsManager.GetSetting(VersionCacheGroup, NormalizeVersionCacheKey(key), string.Empty) ?? string.Empty;
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }

            string[] parts = raw.Split('|');
            if (parts.Length != 3 || string.IsNullOrEmpty(parts[0]))
            {
                return false;
            }

            var info = new FileInfo(binaryPath);
            if (!parts[1].Equals(info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return false;
            }

            if (!parts[2].Equals(info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return false;
            }

            version = parts[0];
            return true;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.version_cache.read_failed",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Не удалось прочитать версию зависимости из персистентного кэша",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("ErrorCode", "VERSION_CACHE_READ_FAILED"));
            return false;
        }
    }

    /// <summary>
    /// Сохраняет версию в персистентный кэш вместе со слепком бинарника
    /// (размер и время изменения) для последующей инвалидации при его смене.
    /// Запись на диск не дёргается, если значение не изменилось.
    /// </summary>
    private void SavePersistentCachedVersion(string key, string binaryPath, string version)
    {
        try
        {
            if (string.IsNullOrEmpty(binaryPath) || !File.Exists(binaryPath) || string.IsNullOrEmpty(version))
            {
                return;
            }

            string cacheKey = NormalizeVersionCacheKey(key);
            var info = new FileInfo(binaryPath);
            string raw = version + "|" +
                info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" +
                info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);

            string current = _settingsManager.GetSetting(VersionCacheGroup, cacheKey, string.Empty) ?? string.Empty;
            if (current.Equals(raw, StringComparison.Ordinal))
            {
                return;
            }

            _settingsManager.SetSetting(VersionCacheGroup, cacheKey, raw);
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.version_cache.store_failed",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Не удалось сохранить версию зависимости в персистентный кэш",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("ErrorCode", "VERSION_CACHE_STORE_FAILED"));
        }
    }

    /// <summary>
    /// Сбрасывает персистентную запись версии (после установки или удаления зависимости).
    /// </summary>
    private void InvalidatePersistentCachedVersion(string key)
    {
        try
        {
            _settingsManager.SetSetting(VersionCacheGroup, NormalizeVersionCacheKey(key), string.Empty);
        }
        catch
        {
            // Игнорируем: слепок бинарника всё равно инвалидирует устаревшую запись.
        }
    }

    /// <summary>
    /// Запускает процесс, параллельно читает stdout и stderr и возвращает первую строку вывода
    /// (stdout либо stderr, если stdout пуст). При зависании процесс снимается по таймауту.
    /// </summary>
    private static async Task<string> ReadFirstOutputLineAsync(string fileName, string arguments)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        if (!process.HasExited)
        {
            try { process.Kill(true); }
            catch { /* Игнорируем ошибки Kill */ }
        }

        // Чтение потоков также ограничиваем по времени: после Kill процесс-потомок
        // может удерживать дескриптор, и ожидание ReadToEndAsync длилось бы вечно.
        string stdout = await ReadToEndWithTimeoutAsync(stdoutTask);
        string stderr = await ReadToEndWithTimeoutAsync(stderrTask);

        string line = stdout.Length > 0 ? stdout.Split('\n')[0].TrimEnd('\r') : string.Empty;
        if (string.IsNullOrWhiteSpace(line) && stderr.Length > 0)
        {
            line = stderr.Split('\n')[0].TrimEnd('\r');
        }
        return line;
    }

    /// <summary>
    /// Ожидает завершения асинхронного чтения потока с жестким таймаутом,
    /// не блокируя вызывающий поток.
    /// </summary>
    private static async Task<string> ReadToEndWithTimeoutAsync(Task<string> readTask)
    {
        if (readTask.IsCompleted)
        {
            try { return await readTask; }
            catch { return string.Empty; }
        }

        try
        {
            // WaitAsync вместо WhenAny+Delay: таймер не продолжает жить после завершения операции (CA2027).
            return await readTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Игнорируем: возвращаем пустой вывод
        }

        return string.Empty;
    }
}
