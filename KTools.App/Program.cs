using System.Globalization;

using KTools_App.Core;
using KTools_App.Services.Contracts;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace KTools_App;

public static class Program
{
    public const string InstanceKey = "KToolsSingleInstanceKey";
    public const int SuccessExitCode = 0;
    public const int HandoffFailedExitCode = 1;
    public const string PendingArgsWriteStage = "pending_args_write";
    public const string ActivationDispatchStage = "activation_dispatch";
    public const string SingleInstanceStage = "single_instance";
    public const string TakeoverStage = "takeover";
    public const string PendingArgsWriteFailedCode = "pending-args-write-failed";
    public const string PendingArgsWriteExceptionCode = "pending-args-write-exception";
    public const string ActivationDispatchFailedCode = "activation-dispatch-failed";
    public const string SingleInstanceFailedCode = "single-instance-failed";
    public const string TakeoverTimeoutCode = "takeover-timeout";

    /// <summary>
    /// Аргумент командной строки, с которым неосновная копия запускает основную установку:
    /// новая копия ждёт освобождения single-instance ключа и занимает место первичного экземпляра.
    /// Парсером аргументов игнорируется (не является существующим путём).
    /// </summary>
    public const string TakeoverArgument = BuildInfo.TakeoverArgument;

    private static readonly TimeSpan TakeoverWaitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TakeoverPollInterval = TimeSpan.FromMilliseconds(250);

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            // Изоляция профиля настроек для смоук-прогона: --selftest* пишет
            // settings.json во временный каталог, пользовательский файл не трогается.
            if (args.Any(argument => argument.StartsWith("--selftest", StringComparison.OrdinalIgnoreCase)))
            {
                string selfTestDir = Path.Combine(
                    Path.GetTempPath(),
                    "KTools.SelfTest",
                    Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                Environment.SetEnvironmentVariable("KTOOLS_SELFTEST_SETTINGS_ROOT", selfTestDir);

                // Снимок настроек пользователя копируется во временный профиль
                // только на чтение: шаги проверяют реальные значения, а исходный
                // файл остаётся нетронутым. На чистом профиле копировать нечего —
                // самотест стартует от значений по умолчанию.
                try
                {
                    string userSettings = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "KTools",
                        "settings.json");
                    if (File.Exists(userSettings))
                    {
                        Directory.CreateDirectory(selfTestDir);
                        File.Copy(userSettings, Path.Combine(selfTestDir, "settings.json"), overwrite: true);
                    }
                }
                catch (Exception)
                {
                    // Снимок — необязательная подстраховка: без него самотест
                    // пройдёт по значениям по умолчанию во временном профиле.
                }
            }

            if (IsTakeoverRequested(args)
                && !WaitForPrimaryRelease(GetOtherInstanceCount, TakeoverWaitTimeout, TakeoverPollInterval))
            {
                ProgramDiagnostics.WriteFailure(TakeoverStage, null, TakeoverTimeoutCode);
                return HandoffFailedExitCode;
            }

            AppInstance instance = AppInstance.FindOrRegisterForKey(InstanceKey);
            if (instance.IsCurrent)
            {
                instance.Activated += OnInstanceActivated;
                StartApplication();
                return SuccessExitCode;
            }

            // Смоук-прогон (tools/smoke.py) не участвует в single-instance: иначе при
            // запущенном KTools он молча передал бы аргументы основному экземпляру
            // и завершился без отчёта.
            if (SelfTest.SelfTestRunner.IsRequested)
            {
                StartApplication();
                return SuccessExitCode;
            }

            return RunPrimaryInstanceHandoff(
                args,
                arguments => PendingArgsChannel.TryWrite(
                    PendingArgsChannel.ResolveDirectory(),
                    arguments,
                    out string? errorCode)
                    ? null
                    : errorCode ?? PendingArgsWriteFailedCode,
                () => RedirectActivationAsync(instance));
        }
        catch (Exception ex)
        {
            ProgramDiagnostics.WriteFailure(SingleInstanceStage, ex, SingleInstanceFailedCode);
            return HandoffFailedExitCode;
        }
    }

    /// <summary>
    /// Запускает цикл WinUI с контекстом синхронизации UI-диспетчера.
    /// </summary>
    private static void StartApplication()
    {
        Application.Start(p =>
        {
            DispatcherQueueSynchronizationContext context = new(
                DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
    }

    /// <summary>
    /// Проверяет, запрошен ли захват места первичного экземпляра (переход из неосновной копии).
    /// </summary>
    public static bool IsTakeoverRequested(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Any(a => string.Equals(a, TakeoverArgument, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Возвращает число других зарегистрированных экземпляров приложения.
    /// </summary>
    private static int GetOtherInstanceCount()
    {
        return AppInstance.GetInstances().Count;
    }

    /// <summary>
    /// Ждёт освобождения single-instance ключа завершающейся неосновной копией,
    /// чтобы занять место первичного экземпляра. Возвращает false по истечении таймаута.
    /// </summary>
    /// <param name="getOtherInstanceCount">Функция подсчёта чужих зарегистрированных экземпляров.</param>
    /// <param name="timeout">Максимальное время ожидания.</param>
    /// <param name="pollInterval">Интервал опроса.</param>
    public static bool WaitForPrimaryRelease(
        Func<int> getOtherInstanceCount,
        TimeSpan timeout,
        TimeSpan pollInterval)
    {
        ArgumentNullException.ThrowIfNull(getOtherInstanceCount);
        if (pollInterval <= TimeSpan.Zero)
        {
            pollInterval = TimeSpan.FromMilliseconds(1);
        }

        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            int others;
            try
            {
                others = getOtherInstanceCount();
            }
            catch (Exception ex)
            {
                ProgramDiagnostics.WriteFailure(TakeoverStage, ex, TakeoverTimeoutCode);
                return false;
            }

            if (others <= 0)
            {
                return true;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            Thread.Sleep(pollInterval);
        }
    }

    /// <summary>
    /// Передаёт аргументы основному экземпляру, выполняя рукопожатие асинхронно
    /// в цикле сообщений DispatcherQueue. Main остаётся синхронным ради [STAThread]:
    /// асинхронный Main теряет STA-апартамент, необходимый WinUI.
    /// </summary>
    private static int RunPrimaryInstanceHandoff(
        IReadOnlyList<string> args,
        Func<IReadOnlyList<string>, string?> writeArgs,
        Func<Task> redirectActivation)
    {
        int exitCode = HandoffFailedExitCode;
        DispatcherQueueController controller = DispatcherQueueController.CreateOnCurrentThread();
        DispatcherQueue queue = controller.DispatcherQueue;
        try
        {
            Task<int> handoff = ForwardToPrimaryInstanceAsync(args, writeArgs, redirectActivation);
            _ = handoff.ContinueWith(
                completed =>
                {
                    int code = completed.IsCompletedSuccessfully ? completed.Result : HandoffFailedExitCode;
                    queue.TryEnqueue(() =>
                    {
                        exitCode = code;
                        queue.EnqueueEventLoopExit();
                    });
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
            queue.RunEventLoop();
        }
        finally
        {
            controller.ShutdownQueue();
        }

        return exitCode;
    }

    public static async Task<int> ForwardToPrimaryInstanceAsync(
        IReadOnlyList<string> args,
        Func<IReadOnlyList<string>, string?> writeArgs,
        Func<Task> redirectActivation)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(writeArgs);
        ArgumentNullException.ThrowIfNull(redirectActivation);

        string? writeError;
        try
        {
            writeError = writeArgs(args);
        }
        catch (Exception ex)
        {
            ProgramDiagnostics.WriteFailure(PendingArgsWriteStage, ex, PendingArgsWriteExceptionCode);
            return HandoffFailedExitCode;
        }

        if (writeError is not null)
        {
            ProgramDiagnostics.WriteFailure(PendingArgsWriteStage, null, writeError);
            return HandoffFailedExitCode;
        }

        try
        {
            await redirectActivation();
            return SuccessExitCode;
        }
        catch (Exception ex)
        {
            ProgramDiagnostics.WriteFailure(ActivationDispatchStage, ex, ActivationDispatchFailedCode);
            return HandoffFailedExitCode;
        }
    }

    private static async Task RedirectActivationAsync(AppInstance instance)
    {
        AppActivationArguments activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
        await instance.RedirectActivationToAsync(activationArgs).AsTask();
    }

    private static void OnInstanceActivated(object? sender, AppActivationArguments args)
    {
        try
        {
            App.HandleActivation(args);
        }
        catch (Exception ex)
        {
            ProgramDiagnostics.WriteFailure(ActivationDispatchStage, ex, ActivationDispatchFailedCode);
        }
    }
}

public static class PendingArgsChannel
{
    public const string FileExtension = ".txt";
    public const string FileSearchPattern = "*" + FileExtension;
    public const int MaxRetainedFiles = 256;
    public const int MaxLineLength = 2048;
    public const int MaxLines = 512;
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    public static string ResolveDirectory()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(appData))
        {
            appData = Path.GetTempPath();
        }

        return Path.Combine(appData, "KTools", "PendingArgs");
    }

    public static bool TryWrite(string directory, IReadOnlyList<string> args, out string? errorCode)
    {
        errorCode = null;
        if (string.IsNullOrWhiteSpace(directory))
        {
            errorCode = "pending-args-directory-invalid";
            return false;
        }

        string staging = string.Empty;
        try
        {
            Directory.CreateDirectory(directory);
            Prune(directory, MaxAge, MaxRetainedFiles);
            string target = Path.Combine(directory, Guid.NewGuid().ToString("N") + FileExtension);
            staging = target + ".partial";
            using (StreamWriter writer = new(staging, append: false))
            {
                int written = 0;
                foreach (string arg in args)
                {
                    if (written >= MaxLines)
                    {
                        break;
                    }

                    writer.WriteLine(Bound(arg));
                    written++;
                }
            }

            File.Move(staging, target, overwrite: true);
            return true;
        }
        catch (Exception)
        {
            errorCode = "pending-args-write-failed";
            if (staging.Length > 0)
            {
                TryDelete(staging);
            }

            return false;
        }
    }

    public static IReadOnlyList<string> EnumeratePendingFiles(string directory, int maxFiles)
    {
        List<string> files = new();
        try
        {
            if (!Directory.Exists(directory))
            {
                return files;
            }

            FileInfo[] candidates = new DirectoryInfo(directory)
                .GetFiles(FileSearchPattern)
                .OrderBy(static file => file.LastWriteTimeUtc)
                .Take(Math.Max(1, maxFiles))
                .ToArray();
            foreach (FileInfo file in candidates)
            {
                if (IsExpired(file))
                {
                    TryDelete(file.FullName);
                    continue;
                }

                files.Add(file.FullName);
            }
        }
        catch (Exception)
        {
            return files;
        }

        return files;
    }

    public static int Prune(string directory, TimeSpan maxAge, int maxFiles)
    {
        int deleted = 0;
        try
        {
            if (!Directory.Exists(directory))
            {
                return 0;
            }

            FileInfo[] files = new DirectoryInfo(directory)
                .GetFiles(FileSearchPattern)
                .OrderBy(static file => file.LastWriteTimeUtc)
                .ToArray();
            int keep = Math.Max(1, maxFiles);
            for (int index = 0; index < files.Length; index++)
            {
                bool expired = maxAge > TimeSpan.Zero && DateTime.UtcNow - files[index].LastWriteTimeUtc > maxAge;
                bool overflow = index < files.Length - keep;
                if (!expired && !overflow)
                {
                    continue;
                }

                if (TryDelete(files[index].FullName))
                {
                    deleted++;
                }
            }
        }
        catch (Exception)
        {
            return deleted;
        }

        return deleted;
    }

    public static bool TryDelete(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsExpired(FileInfo file)
    {
        try
        {
            return MaxAge > TimeSpan.Zero && DateTime.UtcNow - file.LastWriteTimeUtc > MaxAge;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static string Bound(string? value)
    {
        string text = value ?? string.Empty;
        return text.Length <= MaxLineLength ? text : text[..MaxLineLength];
    }
}
