// -*- coding: utf-8 -*-
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;

using KTools_App.Diagnostics;
using KTools_App.Services.Contracts;

namespace KTools_App.Core;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
    Fatal
}

public sealed partial class LogService : ILogService, IDisposable
{
    public const int SchemaVersion = 1;
    public const string ApplicationChannel = "app_diag";
    public const string ApplicationName = "KTools";
    public const int MaxEmergencyReports = 3;

    private const string DefaultSource = "System";
    internal const int LineBatchBytes = 128 * 1024;
    private const int BaseEventEstimate = 512;
    private const int LifecycleAccepting = 0;
    private const int LifecycleStopping = 1;
    private const int LifecycleDisposed = 2;

    private static readonly LogShutdownOptions ShutdownOptions = LogShutdownOptions.Default;

    private readonly LogServiceOptions _options;
    private readonly LogRedactor _redactor;
    private readonly LogFilePolicy _policy;
    private readonly EmergencyLogSink _emergency;
    private readonly LogSubscriberHub _subscriberHub;
    private readonly LogFileReader _fileReader;
    private readonly Channel<LogWorkItem> _queue;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _writerTask;
    private readonly Task _flusherTask;
    private readonly TaskCompletionSource<bool> _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _writerLock = new();
    private readonly object _stateLock = new();
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly int _processId = Environment.ProcessId;
    private readonly string _sessionText;
    private readonly DateTimeOffset _sessionStartUtc = DateTimeOffset.UtcNow;
    private readonly int _maxLineBytes;

    private Stream? _stream;
    private int _lineBatchCount;
    private long _writerBytes;
    private long _queuedBytes;
    private long _currentQueuedCount;
    private long _droppedCount;
    private long _writeErrorCount;
    private long _rotationErrorCount;
    private long _rejectedEventCount;
    private long _subscriberErrorCount;
    private long _subscriberDroppedCount;
    private long _disposeErrorCount;
    private long _readErrorCount;
    private long _emergencySuppressedCount;
    private long _flushScheduleFailureCount;
    private int _writerThreadId;
    private int _lastFlushTick = Environment.TickCount;
    private int _minLevelValue = (int)LogLevel.Debug;
    private int _lifecycleState;
    private int _disposeStarted;
    private int _writerStopping;
    private int _writerPoisoned;
    private bool _sessionStarted;
    private string _effectiveDirectory = string.Empty;
    private string _requestedDirectory = string.Empty;
    private readonly string _baseFileName = string.Empty;

    public LogService()
        : this(null)
    {
    }

    public LogService(LogServiceOptions? options)
    {
        _options = (options ?? new LogServiceOptions()).Clone().Normalize();
        _redactor = new LogRedactor(_options);
        _policy = new LogFilePolicy(_options);
        _emergency = new EmergencyLogSink(_options.EmergencyDirectory, _options);
        _subscriberHub = new LogSubscriberHub(this, ReportSubscriberFailure, ReportSubscriberDrop);
        _baseFileName = _policy.BuildBaseName(_sessionStartUtc, _processId, _sessionId);
        _sessionText = _sessionId.ToString("D", CultureInfo.InvariantCulture);
        _maxLineBytes = ComputeMaxLineBytes(_options);
        _fileReader = new LogFileReader(
            _options,
            _policy,
            _redactor,
            _maxLineBytes,
            GetSessionPaths,
            Prepare,
            ValidateConditionalSchemaForRead,
            CreateReadRejectedEvent,
            () => Interlocked.Increment(ref _readErrorCount));
        _queue = Channel.CreateBounded<LogWorkItem>(new BoundedChannelOptions(_options.QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        InitializeLogFile(_options.CustomLogDirectory);
        _writerTask = Task.Factory.StartNew(
            WriterLoop,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        _flusherTask = Task.Factory.StartNew(
            FlusherLoop,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public event EventHandler<LogEvent>? LogReceived
    {
        add
        {
            if (value is null)
            {
                return;
            }

            try
            {
                if (!IsAccepting())
                {
                    return;
                }

                _subscriberHub.Add(value, _options.SubscriberQueueCapacity, _options.MaxQueuedBytes / 4);
            }
            catch (Exception)
            {
            }
        }
        remove
        {
            if (value is null)
            {
                return;
            }

            try
            {
                _subscriberHub.Remove(value);
            }
            catch (Exception)
            {
            }
        }
    }

    public LogLevel MinLevel
    {
        get => (LogLevel)Volatile.Read(ref _minLevelValue);
        set => Volatile.Write(ref _minLevelValue, Math.Clamp((int)value, (int)LogLevel.Debug, (int)LogLevel.Fatal));
    }

    public string? EffectiveLogDirectory
    {
        get
        {
            lock (_stateLock)
            {
                return _effectiveDirectory.Length == 0 ? null : _effectiveDirectory;
            }
        }
    }

    public string? CurrentLogFile
    {
        get
        {
            lock (_stateLock)
            {
                return _effectiveDirectory.Length == 0 || _baseFileName.Length == 0
                    ? null
                    : Path.Combine(_effectiveDirectory, _baseFileName + LogFilePolicy.FileNameExtension);
            }
        }
    }

    public Guid SessionId => _sessionId;

    public LogServiceStatus Status => new(
        MinLevel,
        Interlocked.Read(ref _currentQueuedCount),
        Interlocked.Read(ref _queuedBytes),
        Interlocked.Read(ref _droppedCount),
        Interlocked.Read(ref _writeErrorCount),
        Interlocked.Read(ref _rotationErrorCount),
        Interlocked.Read(ref _rejectedEventCount),
        Interlocked.Read(ref _subscriberErrorCount),
        Interlocked.Read(ref _subscriberDroppedCount),
        Interlocked.Read(ref _disposeErrorCount),
        Interlocked.Read(ref _readErrorCount))
    {
        EmergencyWritten = _emergency.WrittenCount,
        EmergencyDropped = _emergency.DroppedCount,
        EmergencySuppressed = Interlocked.Read(ref _emergencySuppressedCount),
        FlushScheduleFailures = Interlocked.Read(ref _flushScheduleFailureCount)
    };

    public long QueuedEventCount => Interlocked.Read(ref _currentQueuedCount);

    public long QueuedEventBytes => Interlocked.Read(ref _queuedBytes);

    public long DroppedEventCount => Interlocked.Read(ref _droppedCount);

    public long WriteErrorCount => Interlocked.Read(ref _writeErrorCount);

    public long RotationErrorCount => Interlocked.Read(ref _rotationErrorCount);

    public long RejectedEventCount => Interlocked.Read(ref _rejectedEventCount);

    public long SubscriberErrorCount => Interlocked.Read(ref _subscriberErrorCount);

    public long SubscriberDroppedCount => Interlocked.Read(ref _subscriberDroppedCount);

    public long DisposeErrorCount => Interlocked.Read(ref _disposeErrorCount);

    public long ReadErrorCount => Interlocked.Read(ref _readErrorCount);

    /// <summary>
    /// Общий буфер строк файла; доступ к нему из LogLineBuffer.
    /// </summary>
    internal byte[]? LineBatch
    {
        get => _lineBatch;
        set => _lineBatch = value;
    }

    /// <summary>
    /// Текущая заполненная длина буфера строк; доступ к ней из LogLineBuffer.
    /// </summary>
    internal int LineBatchCount
    {
        get => _lineBatchCount;
        set => _lineBatchCount = value;
    }

    public void InitializeLogFile()
    {
        InitializeLogFile(null);
    }

    public void InitializeLogFile(string? customLogDir)
    {
        if (!IsAccepting())
        {
            return;
        }

        try
        {
            string? rejection = null;
            lock (_stateLock)
            {
                if (customLogDir is not null)
                {
                    _requestedDirectory = customLogDir;
                }

                if (_sessionStarted)
                {
                    return;
                }

                string requested = _requestedDirectory;
                if (string.IsNullOrWhiteSpace(requested))
                {
                    requested = _options.CustomLogDirectory ?? string.Empty;
                }

                string? resolved = _policy.ResolveDirectory(requested, out rejection);
                if (resolved is null)
                {
                    _effectiveDirectory = string.Empty;
                }
                else
                {
                    _effectiveDirectory = resolved;
                    ApplyRetentionInternal();
                }
            }

            if (rejection is not null && _effectiveDirectory.Length > 0)
            {
                RecordWriteFailure("Каталог логов недоступен, применён резервный путь", null);
            }
        }
        catch (Exception ex)
        {
            RecordWriteFailure("Не удалось инициализировать каталог логов", ex);
        }
    }

    public void Write(LogEvent logEvent)
    {
        if (logEvent is null)
        {
            return;
        }

        try
        {
            if ((int)logEvent.Level < Volatile.Read(ref _minLevelValue))
            {
                return;
            }

            LogEvent candidate = Normalize(logEvent);
            int estimate = EstimateEventBytes(candidate);

            if (!IsAccepting() || estimate > _options.MaxQueuedBytes)
            {
                DropEvent();
                return;
            }

            Enqueue(candidate, estimate);
        }
        catch (Exception ex)
        {
            try
            {
                RecordWriteFailure("Не удалось поставить событие в очередь журнала", ex);
            }
            catch (Exception)
            {
            }
        }
    }

    public void Write(
        string eventId,
        LogLevel level,
        LogStatus status,
        string message,
        Exception? exception = null,
        string source = DefaultSource,
        LogContext? context = null,
        IReadOnlyDictionary<string, object?>? properties = null)
    {
        try
        {
            Write(BuildEvent(eventId, level, status, message, exception, source, context, properties));
        }
        catch (Exception)
        {
            WriteLegacyFallback(level, status, source);
        }
    }

    public void Flush()
    {
        if (!Flush(ShutdownOptions.FlushTimeout))
        {
            Interlocked.Increment(ref _writeErrorCount);
        }
    }

    public bool Flush(TimeSpan timeout)
    {
        TimeSpan effective = timeout <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : timeout;
        try
        {
            if (!IsAccepting())
            {
                return false;
            }

            if (Environment.CurrentManagedThreadId == _writerThreadId)
            {
                bool markerPersisted = PersistDroppedMarker();
                return markerPersisted & FlushWriter();
            }

            TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            LogWorkItem probe = new(LogWorkKind.Flush, null, 0, completion);
            Stopwatch deadline = Stopwatch.StartNew();

            while (true)
            {
                if (_queue.Writer.TryWrite(probe))
                {
                    return WaitForCompletion(completion, Remaining(deadline, effective));
                }

                if (!IsAccepting())
                {
                    return false;
                }

                if (deadline.Elapsed >= effective)
                {
                    completion.TrySetResult(false);
                    return false;
                }

                Thread.Sleep(2);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool ClearCurrentLog()
    {
        try
        {
            if (!IsAccepting())
            {
                return false;
            }

            if (Environment.CurrentManagedThreadId == _writerThreadId)
            {
                return ClearPersisted();
            }

            TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            LogWorkItem request = new(LogWorkKind.Clear, null, 0, completion);
            Stopwatch deadline = Stopwatch.StartNew();
            TimeSpan effective = ShutdownOptions.FlushTimeout;

            while (!_queue.Writer.TryWrite(request))
            {
                if (!IsAccepting())
                {
                    return false;
                }

                if (deadline.Elapsed >= effective)
                {
                    return false;
                }

                Thread.Sleep(2);
            }

            return WaitForCompletion(completion, Remaining(deadline, effective));
        }
        catch (Exception)
        {
            return false;
        }
    }

    public string ReadCurrentLog()
    {
        try
        {
            if (!PrepareForRead())
            {
                return string.Empty;
            }

            return _fileReader.ReadCurrentLog();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public IReadOnlyList<LogEvent> ReadRecentEvents(int maxCount)
    {
        try
        {
            if (maxCount <= 0 || !PrepareForRead())
            {
                return new List<LogEvent>();
            }

            return _fileReader.ReadRecentEvents(maxCount);
        }
        catch (Exception)
        {
            return new List<LogEvent>();
        }
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposeStarted, 1, 0) != 0)
        {
            WaitForDisposeCompletion();
            return;
        }

        bool onWriterThread = Environment.CurrentManagedThreadId == _writerThreadId;
        try
        {
            // Сброс перед завершением: таймаут Flush сам по себе не ошибка Dispose —
            // очередь добирается через TryComplete ниже; DisposeError учитывает
            // только итоговую потерю (незавершённый дренаж, незакрытый писатель,
            // несохранённый маркер потерь). Иначе медленный диск давал бы ложный
            // DisposeError даже при полном сохранении краш-событий.
            if (!onWriterThread)
            {
                Flush(ShutdownOptions.FlushTimeout);
            }

            Interlocked.CompareExchange(ref _lifecycleState, LifecycleStopping, LifecycleAccepting);
            try
            {
                if (!_queue.Writer.TryComplete())
                {
                    Interlocked.Increment(ref _disposeErrorCount);
                }
            }
            catch (Exception ex)
            {
                RecordDisposeError(ex);
            }

            try
            {
                _shutdown.Cancel();
            }
            catch (Exception ex)
            {
                RecordDisposeError(ex);
            }

            DisposeSubscribers();
            if (!onWriterThread)
            {
                WaitBounded(_writerTask, ShutdownOptions.DisposeDrainTimeout);
            }

            EnsureDroppedMarkerPersisted();
            TryCloseWriterBestEffort();
            if (!onWriterThread)
            {
                WaitBounded(_flusherTask, ShutdownOptions.DisposeDrainTimeout);
            }

            try
            {
                _shutdown.Dispose();
            }
            catch (Exception ex)
            {
                RecordDisposeError(ex);
            }
        }
        catch (Exception ex)
        {
            RecordDisposeError(ex);
        }
        finally
        {
            Interlocked.Exchange(ref _lifecycleState, LifecycleDisposed);
            _disposeCompletion.TrySetResult(true);
        }
    }

    private static string BuildLegacyEventId(string? source, LogLevel level)
    {
        try
        {
            return LogEvent.LegacyEventIdPrefix + LogRedactor.CompactSafeToken(source) + "." + LevelToken(level);
        }
        catch (Exception)
        {
            return LogEvent.LegacyEventIdPrefix + "unknown.info";
        }
    }

    public static int EstimateEventBytes(LogEvent logEvent)
    {
        if (logEvent is null)
        {
            return BaseEventEstimate;
        }

        long estimate = BaseEventEstimate;
        estimate += Size(logEvent.Message);
        estimate += Size(logEvent.EventId);
        estimate += Size(logEvent.Source);
        estimate += Size(logEvent.OperationId);
        estimate += Size(logEvent.ItemId);
        estimate += Size(logEvent.ProcessId);
        estimate += Size(logEvent.Tool);
        estimate += Size(logEvent.ToolVersion);
        estimate += Size(logEvent.Input);
        estimate += Size(logEvent.Output);
        estimate += Size(logEvent.StatusCode);
        estimate += Size(logEvent.ErrorCode);

        if (logEvent.Pid.HasValue) estimate += 16;
        if (logEvent.Attempt.HasValue) estimate += 8;
        if (logEvent.ExitCode.HasValue) estimate += 16;
        if (logEvent.DurationMs.HasValue) estimate += 24;

        try
        {
            if (logEvent.Properties is LogPropertyCollection snapshot)
            {
                LogPropertyCollection.Enumerator entries = snapshot.GetEnumerator();
                while (entries.MoveNext())
                {
                    KeyValuePair<string, object?> pair = entries.Current;
                    estimate += Size(pair.Key) + 8 + SizeOfValue(pair.Value);
                }
            }
            else if (logEvent.Properties is not null)
            {
                foreach (KeyValuePair<string, object?> pair in logEvent.Properties)
                {
                    estimate += Size(pair.Key) + 8 + SizeOfValue(pair.Value);
                }
            }

            if (logEvent.Exception is not null)
            {
                foreach (ExceptionInfo node in logEvent.Exception.EnumerateChain())
                {
                    estimate += 128 + Size(node.Type) + Size(node.Message) + Size(node.StackTrace);
                }
            }
        }
        catch (Exception)
        {
            estimate += 4096;
        }

        return (int)Math.Min(estimate, int.MaxValue);
    }

    private static int ComputeMaxLineBytes(LogServiceOptions options)
    {
        long payload = (long)options.MaxMessageLength + options.MaxPropertiesLength + (2L * options.MaxDetailLength) + 8192;
        long bound = Math.Max(4L * payload, 256L * 1024);
        return (int)Math.Min(bound, 64L * 1024 * 1024);
    }

    private static int Size(string? value) => value is null ? 0 : (value.Length * 2) + 8;

    private static int SizeOfValue(object? value) => value switch
    {
        null => 8,
        string text => (text.Length * 2) + 8,
        bool => 8,
        int or long or short or byte => 24,
        double or float or decimal => 32,
        _ => 64
    };

    private static string LevelToken(LogLevel level)
    {
        return level switch
        {
            LogLevel.Debug => "debug",
            LogLevel.Info => "info",
            LogLevel.Warning => "warning",
            LogLevel.Error => "error",
            LogLevel.Fatal => "fatal",
            _ => "info"
        };
    }

    private static TimeSpan Remaining(Stopwatch deadline, TimeSpan effective)
    {
        TimeSpan left = effective - deadline.Elapsed;
        return left <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : left;
    }

    private static bool WaitForCompletion(TaskCompletionSource<bool> completion, TimeSpan timeout)
    {
        // C2: синхронное ожидание оставлено намеренно — это контракт синхронных
        // Flush/ClearCurrentLog: вызывающий ждёт подтверждения фонового писателя
        // журнала в пределах таймаута. Асинхронного двойника у контракта нет.
        if (!completion.Task.Wait(timeout))
        {
            return false;
        }

        try
        {
            return completion.Task.Result;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool IsAccepting() => Volatile.Read(ref _lifecycleState) == LifecycleAccepting;

    /// <summary>
    /// Возвращает нормализованную версию приложения (часть AssemblyInformationalVersion до '+').
    /// Единый источник версии для журнала и стартового события app.started.
    /// Делегирует чтение в <see cref="AppVersion"/>: класс находится в том же
    /// пространстве имён Core, дополнительный using не требуется.
    /// </summary>
    /// <returns>Версия приложения или 0.0.0 при недоступности.</returns>
    public static string ResolveApplicationVersion()
    {
        return AppVersion.Resolve();
    }

    private void WriteLegacyFallback(LogLevel level, LogStatus status, string source)
    {
        try
        {
            Write(new LogEvent
            {
                EventId = BuildLegacyEventId(source, level),
                Level = level,
                Status = status,
                Source = LogEventMarkerNames.LogSource,
                Message = string.Empty
            });
        }
        catch (Exception)
        {
        }
    }

    private LogEvent BuildEvent(
        string eventId,
        LogLevel level,
        LogStatus status,
        string message,
        Exception? exception,
        string source,
        LogContext? context,
        IReadOnlyDictionary<string, object?>? properties)
    {
        ExceptionInfo? info = null;
        try
        {
            if (exception is not null)
            {
                info = ExceptionInfo.FromException(exception, _options.MaxExceptionDepth);
            }
        }
        catch (Exception)
        {
            info = null;
        }

        Dictionary<string, object?>? merged = null;
        try
        {
            if (context is not null && !context.IsEmpty)
            {
                merged = new Dictionary<string, object?>(context.ToProperties(), StringComparer.Ordinal);
            }
        }
        catch (Exception)
        {
            merged = null;
        }

        if (properties is not null)
        {
            Dictionary<string, object?> snapshot = new(StringComparer.Ordinal);
            try
            {
                foreach (KeyValuePair<string, object?> pair in properties)
                {
                    if (pair.Key is not null)
                    {
                        snapshot[pair.Key] = pair.Value;
                    }
                }
            }
            catch (Exception)
            {
                snapshot.Clear();
                snapshot[LogEventMarkerNames.UnlistedSnapshot] = LogRedactor.RedactedMarker;
            }

            merged ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> pair in snapshot)
            {
                merged[pair.Key] = pair.Value;
            }
        }

        return new LogEvent
        {
            EventId = eventId ?? string.Empty,
            Level = level,
            Status = status,
            Source = source ?? DefaultSource,
            Message = message ?? string.Empty,
            Properties = merged is null || merged.Count == 0 ? LogEvent.EmptyProperties : merged,
            Exception = info,
            OperationId = SafeResolve(context, static item => item.ResolveOperationId()),
            ItemId = SafeResolve(context, static item => item.ResolveItemId()),
            ProcessId = SafeResolve(context, static item => item.ResolveProcessId()),
            Attempt = SafeResolve(context, static item => item.ResolveAttempt()),
            Tool = SafeResolve(context, static item => item.ResolveTool())
        };
    }
}
