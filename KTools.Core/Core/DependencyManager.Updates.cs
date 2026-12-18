// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Text.Json;

using KTools_App.Diagnostics;

namespace KTools_App.Core;

public partial class DependencyManager
{
    /// <summary>
    /// Короткий таймаут фоновых сетевых проверок обновлений. Общий _httpClient
    /// не перенастраивается, чтобы не ломать длинные скачивания архивов.
    /// </summary>
    private const int UpdateCheckHttpTimeoutSeconds = 10;

    /// <summary>
    /// Выполняет фоновую проверку обновлений всех зависимостей (yt-dlp, FFmpeg, MKVToolNix, eac3to) раз в сутки.
    /// </summary>
    public async Task CheckAllDependencyUpdatesAsync(bool force = false)
    {
        try
        {
            string lastCheckStr = _settingsManager.GetSetting("Updates", "LastDepsCheckTime", string.Empty) ?? string.Empty;
            if (!force && DateTime.TryParse(lastCheckStr, out DateTime lastCheckTime))
            {
                if (DateTime.UtcNow - lastCheckTime < TimeSpan.FromDays(1))
                {
                    _logService.Write(
                        "dependency.update_check.throttled",
                        LogLevel.Debug,
                        LogStatus.Skipped,
                        "Проверка обновлений всех зависимостей выполнялась менее 24 часов назад, проверка пропущена",
                        source: SourceName,
                        properties: LogProps
                            .Create("ElapsedMs", 24.0 * 60.0 * 60.0 * 1000.0)
                            .With("Group", "AllDependencies"));
                    return;
                }
            }

            _logService.Write(
                "dependency.update_check.started",
                LogLevel.Debug,
                LogStatus.Running,
                "Запущена фоновая проверка обновлений всех зависимостей",
                source: SourceName,
                properties: LogProps.Create("Group", "AllDependencies"));

            // Проверки yt-dlp и Whisper уважают собственный 24-часовой троттлинг:
            // force:true сюда приходит только при ручной проверке со страницы «Компоненты».
            // 1. Проверяем обновления yt-dlp
            await CheckAndUpdateYtDlpAsync(force: force);

            // 1.1. Проверяем обновления Whisper
            await CheckAndUpdateWhisperAsync(force: force);

            // 2. Проверяем остальной набор зависимостей из релиза deps-v1 на GitHub.
            // Короткий таймаут на запрос: общий _httpClient не трогаем, чтобы не ломать скачивания.
            using var updateCheckTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(UpdateCheckHttpTimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/krnzhnr/k-tools/releases/tags/deps-v1");
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.ParseAdd("KTools-DependencyManager-WinUI3");

            using var response = await TrySendUpdateCheckAsync(request, updateCheckTimeout.Token, "deps");
            if (response == null)
            {
                // Тихий пропуск при офлайне, таймауте или ограничении частоты:
                // метка времени не обновляется, повторная попытка будет при следующем запуске.
                return;
            }

            if (response.IsSuccessStatusCode)
            {
                string json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("body", out var bodyProp))
                {
                    string body = bodyProp.GetString() ?? string.Empty;
                    var match = System.Text.RegularExpressions.Regex.Match(body, @"```json:versions\s*(\{[\s\S]*?\})\s*```");
                    if (match.Success)
                    {
                        string jsonVersions = match.Groups[1].Value;
                        using var verDoc = JsonDocument.Parse(jsonVersions);
                        var remoteVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var prop in verDoc.RootElement.EnumerateObject())
                        {
                            string key = prop.Name;
                            string remoteVersion = string.Empty;

                            if (prop.Value.ValueKind == JsonValueKind.String)
                            {
                                remoteVersion = prop.Value.GetString() ?? string.Empty;
                            }
                            else if (prop.Value.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in prop.Value.EnumerateArray())
                                {
                                    if (item.ValueKind == JsonValueKind.String)
                                    {
                                        remoteVersion = item.GetString() ?? string.Empty;
                                        break;
                                    }
                                }
                            }

                            if (!string.IsNullOrEmpty(remoteVersion))
                            {
                                remoteVersions[key] = remoteVersion;
                            }
                        }

                        // Версионные пробы идут строго последовательно (без веера процессов),
                        // с общим бюджетом времени; закэшированное не перезапрашивается.
                        var versionProbeWatch = Stopwatch.StartNew();

                        // Проверяем FFmpeg и QAAC раздельно (ишью 54): обновление доступно,
                        // если отличается версия соответствующего компонента
                        bool ffmpegInstalled = IsInstalled("ffmpeg");
                        bool qaacInstalled = IsInstalled("qaac");
                        if (ffmpegInstalled || qaacInstalled)
                        {
                            bool ffmpegUpdate = false;
                            if (ffmpegInstalled)
                            {
                                string localFfmpegVer = (await GetInstalledVersionWithinBudgetAsync("ffmpeg", versionProbeWatch)).TrimStart('v', 'V').Trim();
                                if (remoteVersions.TryGetValue("ffmpeg", out var remoteFfmpeg) &&
                                    !string.IsNullOrEmpty(localFfmpegVer))
                                {
                                    string cleanRemoteFfmpeg = remoteFfmpeg.TrimStart('v', 'V').Trim();
                                    if (!cleanRemoteFfmpeg.Equals(localFfmpegVer, StringComparison.OrdinalIgnoreCase))
                                    {
                                        ffmpegUpdate = true;
                                        _logService.Write(
                                        "dependency.update.available",
                                        LogLevel.Info,
                                        LogStatus.Changed,
                                        $"Обнаружена новая версия FFmpeg: удалённая {LogRedactor.CompactSafeToken(remoteFfmpeg)}, локальная {LogRedactor.CompactSafeToken(localFfmpegVer)}",
                                        source: SourceName,
                                        properties: LogProps
                                            .Create("Key", "ffmpeg")
                                            .With("Version", LogRedactor.CompactSafeToken(remoteFfmpeg)));
                                    }
                                }
                            }

                            bool qaacUpdate = false;
                            if (qaacInstalled)
                            {
                                string localQaacVer = (await GetInstalledVersionWithinBudgetAsync("qaac", versionProbeWatch)).TrimStart('v', 'V').Trim();
                                if (remoteVersions.TryGetValue("qaac", out var remoteQaac) &&
                                    !string.IsNullOrEmpty(localQaacVer))
                                {
                                    string cleanRemoteQaac = remoteQaac.TrimStart('v', 'V').Trim();
                                    if (!cleanRemoteQaac.Equals(localQaacVer, StringComparison.OrdinalIgnoreCase))
                                    {
                                        qaacUpdate = true;
                                        _logService.Write(
                                            "dependency.update.available",
                                            LogLevel.Info,
                                            LogStatus.Changed,
                                            $"Обнаружена новая версия QAAC: удалённая {LogRedactor.CompactSafeToken(remoteQaac)}, локальная {LogRedactor.CompactSafeToken(localQaacVer)}",
                                            source: SourceName,
                                            properties: LogProps
                                                .Create("Key", "qaac")
                                                .With("Version", LogRedactor.CompactSafeToken(remoteQaac)));
                                    }
                                }
                            }

                            lock (_updatesAvailable)
                            {
                                _updatesAvailable["ffmpeg"] = ffmpegUpdate;
                                _updatesAvailable["qaac"] = qaacUpdate;
                            }
                            StatusChanged?.Invoke("ffmpeg", GetStatus("ffmpeg"));
                            StatusChanged?.Invoke("qaac", GetStatus("qaac"));
                        }

                        // Проверяем остальные зависимости из манифеста
                        foreach (var kvp in remoteVersions)
                        {
                            string depKey = kvp.Key;
                            if (depKey.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase) ||
                                depKey.Equals("qaac", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            if (!IsInstalled(depKey))
                            {
                                continue;
                            }

                            string localVer = (await GetInstalledVersionWithinBudgetAsync(depKey, versionProbeWatch)).TrimStart('v', 'V').Trim();
                            string remoteVer = kvp.Value.TrimStart('v', 'V').Trim();
                            bool hasUpdate = !string.IsNullOrEmpty(localVer) &&
                                !remoteVer.Equals(localVer, StringComparison.OrdinalIgnoreCase);

                            lock (_updatesAvailable)
                            {
                                _updatesAvailable[depKey] = hasUpdate;
                            }

                            if (hasUpdate)
                            {
                                _logService.Write(
                                "dependency.update.available",
                                LogLevel.Info,
                                LogStatus.Changed,
                                $"Для зависимости '{depKey}' доступна новая версия: удалённая {LogRedactor.CompactSafeToken(kvp.Value)}, локальная {LogRedactor.CompactSafeToken(localVer)}",
                                source: SourceName,
                                properties: LogProps
                                    .Create("Key", LogRedactor.CompactSafeToken(depKey))
                                    .With("Version", LogRedactor.CompactSafeToken(kvp.Value)));
                            }
                            StatusChanged?.Invoke(depKey, GetStatus(depKey));
                        }
                    }
                }
            }

            _settingsManager.SetSetting("Updates", "LastDepsCheckTime", DateTime.UtcNow.ToString("o"));
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.update_check_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Ошибка при фоновой проверке обновлений зависимостей",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Stage", "dependency_update_check")
                    .With("ErrorCode", "DEPENDENCY_UPDATE_CHECK_FAILED")
                    .With("Retryable", true));
        }
    }

    /// <summary>
    /// Отправляет фоновый запрос проверки обновлений с коротким таймаутом.
    /// При офлайне, таймауте или ограничении частоты тихо возвращает null без ретраев
    /// (повторные попытки остаются на политике Polly у HttpClient и следующем запуске).
    /// Неуспешные ответы, не связанные с доступностью сети, возвращаются вызывающему
    /// коду для штатной обработки.
    /// </summary>
    /// <returns>Ответ сервиса либо null, если запрос тихо пропущен.</returns>
    private async Task<HttpResponseMessage?> TrySendUpdateCheckAsync(
        HttpRequestMessage request,
        CancellationToken timeoutToken,
        string key)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, timeoutToken);
        }
        catch (OperationCanceledException ex) when (timeoutToken.IsCancellationRequested)
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений пропущена: превышен короткий таймаут сетевого запроса",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("Reason", "Timeout"));
            return null;
        }
        catch (HttpRequestException ex)
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений пропущена: сеть недоступна",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("Reason", "Offline"));
            return null;
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.update_check_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Ошибка при фоновой проверке обновлений зависимостей",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Stage", "dependency_update_check")
                    .With("ErrorCode", "DEPENDENCY_UPDATE_CHECK_FAILED")
                    .With("Retryable", true));
            return null;
        }

        if (response.StatusCode == (System.Net.HttpStatusCode)429 || IsUpdateCheckRateLimited(response))
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений пропущена: сервис ограничил частоту запросов",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(key))
                    .With("StatusCode", ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .With("Reason", "RateLimited"));
            response.Dispose();
            return null;
        }

        return response;
    }

    /// <summary>
    /// Проверяет, ответил ли сервис признаком исчерпания лимита частоты запросов GitHub API.
    /// </summary>
    private static bool IsUpdateCheckRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.Forbidden)
        {
            return false;
        }

        if (!response.Headers.TryGetValues("X-RateLimit-Remaining", out var values))
        {
            return false;
        }

        return values.Any(v => v.Trim() == "0");
    }

    /// <summary>
    /// Выполняет проверку обновлений для утилиты yt-dlp раз в сутки и обновляет её при необходимости.
    /// </summary>
    public async Task CheckAndUpdateYtDlpAsync(bool force = false)
    {
        // Если утилита yt-dlp не установлена, автообновление не требуется
        if (!IsInstalled("yt-dlp"))
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений yt-dlp пропущена: утилита не установлена",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("Reason", "NotInstalled"));
            return;
        }

        try
        {
            // Проверяем время последней успешной проверки
            string lastCheckStr = _settingsManager.GetSetting("Updates", "LastYtDlpCheckTime", string.Empty) ?? string.Empty;
            if (!force && DateTime.TryParse(lastCheckStr, out DateTime lastCheckTime))
            {
                if (DateTime.UtcNow - lastCheckTime < TimeSpan.FromDays(1))
                {
                    _logService.Write(
                        "dependency.update_check.throttled",
                        LogLevel.Debug,
                        LogStatus.Skipped,
                        "Проверка обновлений yt-dlp выполнялась менее 24 часов назад, проверка пропущена",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", "yt-dlp")
                            .With("ElapsedMs", 24.0 * 60.0 * 60.0 * 1000.0));
                    return;
                }
            }

            _logService.Write(
                "dependency.update_check.started",
                LogLevel.Debug,
                LogStatus.Running,
                "Запущена фоновая проверка обновлений yt-dlp",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("HostLabel", "api.github.com"));

            // Выполняем GET-запрос к GitHub API для получения последнего релиза.
            // Короткий таймаут: при офлайне, таймауте или ограничении частоты запрос тихо пропускается.
            using var ytdlpTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(UpdateCheckHttpTimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/yt-dlp/yt-dlp-nightly-builds/releases/latest");
            // GitHub API требует User-Agent
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.ParseAdd("KTools-DependencyManager-WinUI3");

            using var response = await TrySendUpdateCheckAsync(request, ytdlpTimeout.Token, "yt-dlp");
            if (response == null)
            {
                // Тихий пропуск: метка времени не обновляется, повтор будет при следующем запуске.
                return;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logService.Write(
                    "dependency.update_check.http_failed",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Данные о релизе yt-dlp не получены",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "yt-dlp")
                        .With("StatusCode", ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture))
                        .With("HostLabel", "api.github.com")
                        .With("ErrorCode", "UPDATE_CHECK_HTTP_FAILED"));
                return;
            }

            string json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tag_name", out var tagProp))
            {
                _logService.Write(
                    "dependency.update_check.malformed_response",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "В ответе сервиса релизов yt-dlp отсутствует идентификатор версии",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "yt-dlp")
                        .With("ErrorCode", "UPDATE_CHECK_MALFORMED"));
                return;
            }

            string latestTag = tagProp.GetString() ?? string.Empty;
            if (string.IsNullOrEmpty(latestTag))
            {
                _logService.Write(
                    "dependency.update_check.empty_tag",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Идентификатор последней версии yt-dlp пуст",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "yt-dlp")
                        .With("ErrorCode", "UPDATE_CHECK_EMPTY_TAG"));
                return;
            }

            // Запоминаем время текущей проверки
            _settingsManager.SetSetting("Updates", "LastYtDlpCheckTime", DateTime.UtcNow.ToString("o"));

            string localVersion = _settingsManager.GetSetting("Updates", "YtDlpInstalledVersion", string.Empty) ?? string.Empty;
            _logService.Write(
                "dependency.update_check.completed",
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Проверка обновлений yt-dlp завершена: доступна {LogRedactor.CompactSafeToken(latestTag)}, установлена {LogRedactor.CompactSafeToken(localVersion)}",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("Version", LogRedactor.CompactSafeToken(latestTag)));

            if (latestTag.Equals(localVersion, StringComparison.OrdinalIgnoreCase))
            {
                lock (_updatesAvailable) { _updatesAvailable["yt-dlp"] = false; }
                _logService.Write(
                    "dependency.update.up_to_date",
                    LogLevel.Debug,
                    LogStatus.Skipped,
                    "Установлена актуальная версия yt-dlp, обновление не требуется",
                    source: SourceName,
                    properties: LogProps.Create("Key", "yt-dlp"));
                return;
            }

            // Если версии не совпадают, фиксируем наличие обновления и запускаем установку/обновление
            lock (_updatesAvailable) { _updatesAvailable["yt-dlp"] = true; }
            _logService.Write(
                "dependency.update.install_started",
                LogLevel.Info,
                LogStatus.Running,
                $"Запущено автоматическое обновление yt-dlp до версии {LogRedactor.CompactSafeToken(latestTag)}",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("Version", LogRedactor.CompactSafeToken(latestTag)));

            // Запускаем асинхронную установку
            await InstallDependencyAsync("yt-dlp");

            // Если установка завершилась успехом, сохраняем новую версию в настройки
            if (IsInstalled("yt-dlp"))
            {
                lock (_updatesAvailable) { _updatesAvailable["yt-dlp"] = false; }
                _settingsManager.SetSetting("Updates", "YtDlpInstalledVersion", latestTag);
                _logService.Write(
                    "dependency.update.completed",
                    LogLevel.Info,
                    LogStatus.Succeeded,
                    $"yt-dlp обновлён до версии {LogRedactor.CompactSafeToken(latestTag)}",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "yt-dlp")
                        .With("Version", LogRedactor.CompactSafeToken(latestTag))
                        .With("Verified", true));
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.ytdlp_update_check_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Исключение при проверке обновлений yt-dlp",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", "yt-dlp")
                    .With("HostLabel", "api.github.com")
                    .With("ErrorCode", "YT_DLP_UPDATE_CHECK_FAILED"));
        }
    }

    /// <summary>
    /// Выполняет фоновую проверку обновлений whisper.cpp и обновляет установленные рантаймы при обнаружении новой версии на GitHub.
    /// </summary>
    /// <param name="force">Принудительно запустить проверку без учёта 24-часового интервала.</param>
    public async Task CheckAndUpdateWhisperAsync(bool force = false)
    {
        // Проверяем, установлен ли хотя бы один рантайм Whisper
        bool anyWhisperInstalled = IsInstalled("whisper_cpu") || IsInstalled("whisper_cuda");
        if (!anyWhisperInstalled)
        {
            _logService.Write(
                "dependency.update_check.skipped",
                LogLevel.Debug,
                LogStatus.Skipped,
                "Проверка обновлений Whisper пропущена: ни один рантайм не установлен",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("Reason", "NotInstalled"));
            return;
        }

        try
        {
            string lastCheckStr = _settingsManager.GetSetting("Updates", "LastWhisperCheckTime", string.Empty) ?? string.Empty;
            if (!force && DateTime.TryParse(lastCheckStr, out DateTime lastCheckTime))
            {
                if (DateTime.UtcNow - lastCheckTime < TimeSpan.FromDays(1))
                {
                    _logService.Write(
                        "dependency.update_check.throttled",
                        LogLevel.Debug,
                        LogStatus.Skipped,
                        "Проверка обновлений Whisper выполнялась менее 24 часов назад, проверка пропущена",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", "whisper")
                            .With("ElapsedMs", 24.0 * 60.0 * 60.0 * 1000.0));
                    return;
                }
            }

            _logService.Write(
                "dependency.update_check.started",
                LogLevel.Debug,
                LogStatus.Running,
                "Запущена проверка обновлений Whisper",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("HostLabel", "api.github.com"));

            // Ищем последний релиз в ggml-org/whisper.cpp, содержащий бинарные сборки
            var (latestTag, latestAssets) = await FindLatestWhisperReleaseWithAssetsAsync();
            if (string.IsNullOrEmpty(latestTag))
            {
                _logService.Write(
                    "dependency.update_check.no_assets",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Релиз Whisper с доступными бинарными сборками не определён",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "whisper")
                        .With("ErrorCode", "UPDATE_CHECK_NO_ASSETS"));
                return;
            }

            _settingsManager.SetSetting("Updates", "LastWhisperCheckTime", DateTime.UtcNow.ToString("o"));
            string localVersion = _settingsManager.GetSetting("Updates", "WhisperInstalledVersion", string.Empty) ?? string.Empty;
            _logService.Write(
                "dependency.update_check.completed",
                LogLevel.Debug,
                LogStatus.Succeeded,
                $"Проверка обновлений Whisper завершена: доступна {LogRedactor.CompactSafeToken(latestTag)}, установлена {LogRedactor.CompactSafeToken(localVersion)}",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("Version", LogRedactor.CompactSafeToken(latestTag)));

            if (latestTag.Equals(localVersion, StringComparison.OrdinalIgnoreCase))
            {
                lock (_updatesAvailable)
                {
                    _updatesAvailable["whisper_cpu"] = false;
                    _updatesAvailable["whisper_cuda"] = false;
                }
                _logService.Write(
                    "dependency.update.up_to_date",
                    LogLevel.Debug,
                    LogStatus.Skipped,
                    "Установлена актуальная версия Whisper, обновление не требуется",
                    source: SourceName,
                    properties: LogProps.Create("Key", "whisper"));
                return;
            }

            // Обновляем те рантаймы, которые установлены
            string[] whisperKeys = new[] { "whisper_cpu", "whisper_cuda" };
            foreach (var wKey in whisperKeys)
            {
                if (IsInstalled(wKey))
                {
                    // Ишью 84: перед скачиванием освежаем пин хеша из digest свежего релиза,
                    // чтобы сверка проверяла именно новое содержимое, а не старый релиз.
                    RefreshRegistrySha256FromAssets(wKey, latestAssets);
                    lock (_updatesAvailable) { _updatesAvailable[wKey] = true; }
                    _logService.Write(
                        "dependency.update.install_started",
                        LogLevel.Info,
                        LogStatus.Running,
                        $"Запущено обновление рантайма Whisper '{wKey}' до версии {LogRedactor.CompactSafeToken(latestTag)}",
                        source: SourceName,
                        properties: LogProps
                            .Create("Key", LogRedactor.CompactSafeToken(wKey))
                            .With("Version", LogRedactor.CompactSafeToken(latestTag)));
                    await InstallDependencyAsync(wKey);
                    lock (_updatesAvailable) { _updatesAvailable[wKey] = false; }
                }
            }

            _settingsManager.SetSetting("Updates", "WhisperInstalledVersion", latestTag);
            _logService.Write(
                "dependency.update.completed",
                LogLevel.Info,
                LogStatus.Succeeded,
                $"Рантаймы Whisper обновлены до версии {LogRedactor.CompactSafeToken(latestTag)}",
                source: SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("Version", LogRedactor.CompactSafeToken(latestTag))
                    .With("Verified", true));
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.whisper_update_check_failed",
                LogLevel.Error,
                LogStatus.Failed,
                "Исключение при проверке обновлений Whisper",
                ex,
                "DependencyManager",
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("HostLabel", "api.github.com")
                    .With("ErrorCode", "WHISPER_UPDATE_CHECK_FAILED"));
        }
    }

    /// <summary>
    /// Динамически находит релиз Whisper на GitHub, в котором прикреплены скомпилированные бинарные архивы.
    /// </summary>
    private async Task<(string Tag, JsonElement? AssetsArray)> FindLatestWhisperReleaseWithAssetsAsync()
    {
        try
        {
            using var whisperTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(UpdateCheckHttpTimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/ggml-org/whisper.cpp/releases?per_page=10");
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.ParseAdd("KTools-DependencyManager-WinUI3");

            using var response = await TrySendUpdateCheckAsync(request, whisperTimeout.Token, "whisper");
            if (response == null)
            {
                // Тихий пропуск при офлайне, таймауте или ограничении частоты.
                return (string.Empty, null);
            }

            if (!response.IsSuccessStatusCode)
            {
                _logService.Write(
                    "dependency.update_check.http_failed",
                    LogLevel.Warning,
                    LogStatus.Failed,
                    "Список релизов Whisper не получен",
                    source: SourceName,
                    properties: LogProps
                        .Create("Key", "whisper")
                        .With("StatusCode", ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture))
                        .With("HostLabel", "api.github.com")
                        .With("ErrorCode", "UPDATE_CHECK_HTTP_FAILED"));
                return (string.Empty, null);
            }

            string json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (string.Empty, null);
            }

            foreach (var releaseEl in doc.RootElement.EnumerateArray())
            {
                if (releaseEl.TryGetProperty("assets", out var assetsProp) &&
                    assetsProp.ValueKind == JsonValueKind.Array &&
                    assetsProp.GetArrayLength() > 0)
                {
                    string tag = releaseEl.TryGetProperty("tag_name", out var tProp) ? (tProp.GetString() ?? string.Empty) : string.Empty;
                    if (!string.IsNullOrEmpty(tag))
                    {
                        // Клонируем элемент ассетов для безопасного возврата из using-блока JsonDocument
                        return (tag, assetsProp.Clone());
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logService.Write(
                "dependency.update_check.releases_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                "Список релизов Whisper с бинарными сборками получить не удалось",
                ex,
                SourceName,
                properties: LogProps
                    .Create("Key", "whisper")
                    .With("HostLabel", "api.github.com")
                    .With("ErrorCode", "WHISPER_RELEASE_LOOKUP_FAILED"));
        }

        return (string.Empty, null);
    }

    /// <summary>
    /// Освежает пин SHA-256 записи реестра из digest свежего релиза апстрима (ишью 84).
    /// Имя ассета обязано совпадать с <see cref="DependencyInfo.ArchiveName"/>, иначе пин не трогается.
    /// </summary>
    /// <param name="key">Ключ зависимости в реестре.</param>
    /// <param name="assets">Клонированный массив ассетов релиза GitHub (может быть null).</param>
    private void RefreshRegistrySha256FromAssets(string key, JsonElement? assets)
    {
        if (assets is not { ValueKind: JsonValueKind.Array } assetsArray)
        {
            return;
        }

        var dep = _registry.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (dep == null || string.IsNullOrWhiteSpace(dep.ArchiveName))
        {
            return;
        }

        foreach (var asset in assetsArray.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out var nameProp)
                ? (nameProp.GetString() ?? string.Empty)
                : string.Empty;
            if (!string.Equals(name, dep.ArchiveName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string digest = asset.TryGetProperty("digest", out var digestProp)
                ? (digestProp.GetString() ?? string.Empty)
                : string.Empty;
            const string prefix = "sha256:";
            if (digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                digest = digest[prefix.Length..];
            }

            digest = digest.Trim();
            if (string.IsNullOrWhiteSpace(digest))
            {
                return;
            }

            dep.Sha256 = digest;
            _logService.Write(
                "dependency.hash.repinned",
                LogLevel.Debug,
                LogStatus.Changed,
                $"Пин хеша зависимости '{dep.Key}' освежён из свежего релиза апстрима",
                source: SourceName,
                properties: LogProps
                    .Create("Key", LogRedactor.CompactSafeToken(dep.Key))
                    .With("FileName", LogProps.FileName(dep.ArchiveName))
                    .With("Fingerprint", LogProps.Fingerprint(digest)));
            return;
        }
    }

    /// <summary>
    /// Разрешает прямую ссылку на скачивание архива Whisper из самого свежего подходящего релиза.
    /// Если запрос завершается ошибкой или ассет не найден, возвращает исходный fallbackUrl.
    /// </summary>
    private async Task<string> ResolveWhisperDownloadUrlAsync(string key, string archiveName, string fallbackUrl)
    {
        try
        {
            var (tag, assets) = await FindLatestWhisperReleaseWithAssetsAsync();
            if (assets.HasValue && assets.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.Value.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? string.Empty) : string.Empty;
                    if (string.Equals(name, archiveName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (asset.TryGetProperty("browser_download_url", out var urlProp))
                        {
                            string resolved = urlProp.GetString() ?? string.Empty;
                            if (!string.IsNullOrEmpty(resolved))
                            {
                                _logService.Write(
                                    "dependency.archive_url.resolved",
                                    LogLevel.Debug,
                                    LogStatus.Succeeded,
                                    $"Адрес загрузки архива зависимости '{LogRedactor.CompactSafeToken(key)}' определён для релиза {LogRedactor.CompactSafeToken(tag)}",
                                    source: SourceName,
                                    properties: LogProps
                                        .Create("Key", LogRedactor.CompactSafeToken(key))
                                        .With("FileName", LogProps.FileName(archiveName))
                                        .With("Version", LogRedactor.CompactSafeToken(tag))
                                        .With("HostLabel", SafeHostLabel(resolved)));
                                return resolved;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logService.Write("dependency.url_resolve_failed", LogLevel.Warning, LogStatus.Skipped, $"Не удалось динамически разрешить адрес загрузки для '{key}', используется значение по умолчанию", ex, "DependencyManager");
        }

        return fallbackUrl;
    }

    private static string SafeHostLabel(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "unknown";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host))
        {
            return "unknown";
        }

        return LogRedactor.CompactSafeToken(uri.Host);
    }
}
