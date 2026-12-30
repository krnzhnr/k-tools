// -*- coding: utf-8 -*-
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using KTools_App.Diagnostics;

namespace KTools_App.Core;

public sealed partial class LogService
{
    private readonly List<LogWorkItem> _batch = new(256);
    private readonly string _applicationVersion = ResolveApplicationVersion();

    private byte[]? _lineBatch;
    private Utf8JsonWriter? _json;
    private LogLineBuffer? _jsonBuffer;
    private long _sequence;

    private void Enqueue(LogEvent candidate, int estimate)
    {
        if (!ReserveQueueBytes(estimate))
        {
            DropEvent();
            return;
        }

        Interlocked.Increment(ref _currentQueuedCount);
        try
        {
            if (_queue.Writer.TryWrite(new LogWorkItem(LogWorkKind.Event, candidate, estimate, null)))
            {
                return;
            }
        }
        catch (Exception)
        {
        }

        Interlocked.Decrement(ref _currentQueuedCount);
        ReleaseQueueBytes(estimate);
        DropEvent();
    }

    private bool ReserveQueueBytes(int estimate)
    {
        long current = Interlocked.Read(ref _queuedBytes);
        while (true)
        {
            long next = current + estimate;
            if (next > _options.MaxQueuedBytes)
            {
                return false;
            }

            long actual = Interlocked.CompareExchange(ref _queuedBytes, next, current);
            if (actual == current)
            {
                return true;
            }

            current = actual;
        }
    }

    private void ReleaseQueueBytes(int estimate)
    {
        if (estimate > 0)
        {
            Interlocked.Add(ref _queuedBytes, -estimate);
        }
    }

    private void DropEvent()
    {
        Interlocked.Increment(ref _droppedCount);
    }

    private long NextSequence() => Interlocked.Increment(ref _sequence);

    private void WriterLoop()
    {
        _writerThreadId = Environment.CurrentManagedThreadId;
        try
        {
            // C2: синхронное ожидание оставлено намеренно — WriterLoop работает
            // на выделенном фоновом потоке писателя (не UI), ждёт элементы канала
            // до shutdown-токена и синхронно закрывает файл в finally-пути.
            ChannelReader<LogWorkItem> reader = _queue.Reader;
            while (reader.WaitToReadAsync(_shutdown.Token).AsTask().GetAwaiter().GetResult())
            {
                DrainBatch(reader);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            DrainBatch(_queue.Reader);
            if (!CloseWriter())
            {
                lock (_writerLock)
                {
                    HandleWriteFailureNoLock("Ошибка закрытия файла журнала", null, false);
                }
            }
        }
    }

    /// <summary>
    /// Забирает из очереди всю доступную пачку и обрабатывает её одним проходом:
    /// последовательность, сериализация, доставка подписчикам и файловая запись
    /// выполняются пакетами, а не по одному событию. Порядок по <c>Sequence</c>,
    /// порядок элементов Flush/Clear и все счётчики сохраняются.
    /// </summary>
    private void DrainBatch(ChannelReader<LogWorkItem> reader)
    {
        List<LogWorkItem> batch = _batch;
        batch.Clear();
        while (reader.TryRead(out LogWorkItem? item))
        {
            DequeueAccounting(item);
            batch.Add(item);
            if (batch.Count >= 4096)
            {
                break;
            }
        }

        if (batch.Count == 0)
        {
            return;
        }

        ProcessBatch(batch);
        batch.Clear();
    }

    /// <summary>
    /// Обрабатывает батч одним проходом: каждому событию сразу после присвоения
    /// <c>Sequence</c> и сериализации в общий буфер строк отдаётся доставка подписчикам,
    /// и только после этого буфер дописывается на диск. Подписчик (вкладка «Логи»)
    /// поэтому не ждёт ни файловой записи, ни файловой системы: ожидание диска
    /// остаётся только у самого последнего события батча.
    /// Порядок доставки совпадает с порядком присвоения <c>Sequence</c> и с порядком
    /// строк в файле, потому что всё три действия выполняются в одном цикле
    /// на единственном потоке записи.
    /// </summary>
    private void ProcessBatch(List<LogWorkItem> batch)
    {
        int count = batch.Count;

        try
        {
            PersistDroppedMarker();
        }
        catch (Exception ex)
        {
            RecordWriteFailure("Не удалось записать маркер потерь очереди журнала", ex);
        }

        try
        {
            for (int position = 0; position < count; position++)
            {
                ProcessWorkItem(batch[position]);
            }
        }
        finally
        {
            try
            {
                DrainLineBatch();
            }
            catch (Exception ex)
            {
                RecordWriteFailure("Не удалось сбросить буфер строк журнала", ex);
            }

            try
            {
                PersistDroppedMarker();
            }
            catch (Exception ex)
            {
                RecordWriteFailure("Не удалось записать маркер потерь очереди журнала", ex);
            }
        }
    }

    /// <summary>
    /// Обрабатывает один элемент батча под собственным try/catch: отказ одного события
    /// (нехватка памяти при расширении буфера строк, сбой сериализации) больше не
    /// уничтожает остаток батча — потеря учитывается счётчиком, остальные события
    /// продолжают доходить до файла и подписчиков, а ожидающие Flush/Clear всегда
    /// получают завершение. Номер <c>Sequence</c> расходуется до попытки записи,
    /// поэтому дыра возможна, но она никогда не молчаливая: на каждый потерянный элемент
    /// приходится маркер <c>log.queue.dropped</c> со счётчиком потерь.
    /// </summary>
    private void ProcessWorkItem(LogWorkItem item)
    {
        if (item.Kind == LogWorkKind.Flush)
        {
            bool flushed;
            try
            {
                flushed = PersistDroppedMarker() & FlushWriter();
            }
            catch (Exception ex)
            {
                RecordWriteFailure("Не удалось выполнить сброс файла журнала по требованию Flush", ex);
                flushed = false;
            }

            item.Completion?.TrySetResult(flushed);
            return;
        }

        if (item.Kind == LogWorkKind.Clear)
        {
            bool cleared;
            try
            {
                cleared = ClearPersisted();
            }
            catch (Exception ex)
            {
                RecordWriteFailure("Не удалось очистить файлы журнала по требованию Clear", ex);
                cleared = false;
            }

            item.Completion?.TrySetResult(cleared);
            return;
        }

        LogEvent? logEvent = item.Event;
        if (logEvent is null)
        {
            return;
        }

        LogEvent? sequenced = null;
        try
        {
            sequenced = logEvent with { Sequence = NextSequence() };
            AppendSerializedLine(sequenced);
        }
        catch (Exception ex)
        {
            sequenced = null;
            DropEvent();
            RecordWriteFailure("Не удалось обработать событие журнала", ex);
        }

        if (sequenced is null)
        {
            return;
        }

        try
        {
            Publish(sequenced, item.EstimatedBytes);
        }
        catch (Exception ex)
        {
            DropEvent();
            RecordWriteFailure("Не удалось доставить событие журнала подписчикам", ex);
        }
    }

    private void DequeueAccounting(LogWorkItem item)
    {
        if (item.Kind != LogWorkKind.Event)
        {
            return;
        }

        ReleaseQueueBytes(item.EstimatedBytes);
        Interlocked.Decrement(ref _currentQueuedCount);
    }

    /// <summary>
    /// Периодический сброс не является критичным для целостности журнала: сбой одной
    /// постановки Flush-запроса учитывается счётчиком и цикл продолжает работу, иначе
    /// flusher погибал бы навсегда и последующие сбросы не выполнялись бы до конца процесса.
    /// </summary>
    private void FlusherLoop()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                if (WaitForShutdown(_options.FlushIntervalMilliseconds))
                {
                    return;
                }

                bool scheduled;
                try
                {
                    scheduled = _queue.Writer.TryWrite(new LogWorkItem(LogWorkKind.Flush, null, 0, null));
                }
                catch (Exception)
                {
                    return;
                }

                if (!scheduled)
                {
                    Interlocked.Increment(ref _flushScheduleFailureCount);
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private bool WaitForShutdown(int milliseconds)
    {
        try
        {
            return _shutdown.Token.WaitHandle.WaitOne(milliseconds);
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// Проверка структуры и redaction за один проход: раньше это были два последовательных
    /// вызова с двумя копиями <see cref="LogEvent"/>, теперь создаётся ровно один.
    /// </summary>
    private LogEvent Normalize(LogEvent logEvent)
    {
        string? rejection = ValidateStructure(logEvent);
        if (rejection is null)
        {
            return Prepare(
                logEvent,
                string.IsNullOrWhiteSpace(logEvent.EventId)
                    ? BuildLegacyEventId(logEvent.Source, logEvent.Level)
                    : logEvent.EventId!,
                resetSequence: true);
        }

        Interlocked.Increment(ref _rejectedEventCount);
        return Prepare(CreateRejectedEvent(logEvent, rejection), LogEventMarkerNames.RejectedEvent, resetSequence: true);
    }

    private LogEvent Prepare(LogEvent logEvent) =>
        Prepare(logEvent, logEvent.EventId ?? string.Empty, resetSequence: false);

    private LogEvent Prepare(LogEvent logEvent, string candidateEventId, bool resetSequence)
    {
        bool degraded = false;
        string message;
        IReadOnlyDictionary<string, object?> properties;
        ExceptionInfo? exceptionInfo;
        string eventId;
        string source;

        try
        {
            message = _redactor.RedactMessage(logEvent.Message);
        }
        catch (Exception)
        {
            message = LogRedactor.RedactedMarker;
            degraded = true;
        }

        try
        {
            properties = _redactor.RedactProperties(logEvent.Properties);
        }
        catch (Exception)
        {
            properties = LogEvent.EmptyProperties;
            degraded = true;
        }

        try
        {
            exceptionInfo = _redactor.RedactException(logEvent.Exception);
            properties = AddExceptionTruncationMarkers(properties, exceptionInfo);
        }
        catch (Exception)
        {
            exceptionInfo = null;
            degraded = true;
        }

        try
        {
            eventId = _redactor.SanitizeEventId(candidateEventId, LogEventMarkerNames.RejectedEvent);
        }
        catch (Exception)
        {
            eventId = LogRedactor.UnknownIdentifier;
            degraded = true;
        }

        try
        {
            source = _redactor.SanitizeIdentifier(logEvent.Source);
        }
        catch (Exception)
        {
            source = LogRedactor.UnknownIdentifier;
            degraded = true;
        }

        if (degraded)
        {
            return new LogEvent
            {
                TimestampUtc = logEvent.TimestampUtc == default ? _sessionStartUtc : logEvent.TimestampUtc,
                Sequence = 0,
                SessionId = _sessionId,
                EventId = LogEventMarkerNames.RejectedEvent,
                Level = LogLevel.Warning,
                Status = LogStatus.PartiallySucceeded,
                Source = LogEventMarkerNames.LogSource,
                Message = LogRedactor.RedactedMarker,
                Properties = LogEvent.EmptyProperties,
                Exception = null,
                ErrorCode = "REDACTION_FAILED"
            };
        }

        return new LogEvent
        {
            TimestampUtc = logEvent.TimestampUtc == default
                ? DateTimeOffset.UtcNow
                : logEvent.TimestampUtc.ToUniversalTime(),
            Sequence = resetSequence ? 0 : logEvent.Sequence,
            SessionId = _sessionId,
            EventId = eventId,
            Level = logEvent.Level,
            Status = logEvent.Status,
            Source = source,
            OperationId = SafeIdentifier(logEvent.OperationId),
            ItemId = SafeIdentifier(logEvent.ItemId),
            ProcessId = SafeIdentifier(logEvent.ProcessId),
            Pid = logEvent.Pid,
            Attempt = logEvent.Attempt,
            Message = message,
            Properties = properties,
            Exception = exceptionInfo,
            Tool = SafeIdentifier(logEvent.Tool),
            ToolVersion = SafeIdentifier(logEvent.ToolVersion),
            ExitCode = logEvent.ExitCode,
            DurationMs = logEvent.DurationMs,
            Input = SafeToken(logEvent.Input),
            Output = SafeToken(logEvent.Output),
            StatusCode = SafeIdentifier(logEvent.StatusCode),
            ErrorCode = SafeIdentifier(logEvent.ErrorCode)
        };
    }

    private static IReadOnlyDictionary<string, object?> AddExceptionTruncationMarkers(
        IReadOnlyDictionary<string, object?> properties,
        ExceptionInfo? exception)
    {
        if (exception is null || !exception.ExceptionTruncated)
        {
            return properties;
        }

        return LogPropertyCollection.WithEntries(
            properties,
            LogEventMarkerNames.ExceptionTruncated,
            true,
            LogEventMarkerNames.OriginalExceptionCount,
            exception.OriginalChainLength,
            LogEventMarkerNames.KeptExceptionCount,
            exception.KeptChainLength);
    }

    private string? SafeIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            string safe = _redactor.SanitizeIdentifier(value);
            return safe == LogRedactor.UnknownIdentifier ? null : safe;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string? SafeToken(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return _redactor.RedactToken(value);
        }
        catch (Exception)
        {
            return LogRedactor.RedactedMarker;
        }
    }

    /// <summary>
    /// Сериализует событие прямо в общий буфер строк и дописывает его одной записью
    /// на пачку событий вместо одной записи (и одной строки UTF-16) на событие.
    /// </summary>
    private void AppendSerializedLine(LogEvent logEvent)
    {
        if (!_options.WriteFileEvents)
        {
            return;
        }

        lock (_writerLock)
        {
            LineWriteResult result = AppendLineNoLock(logEvent, true);
            if (result == LineWriteResult.Oversized)
            {
                AppendOversizedMarkerNoLock();
            }
        }
    }

    private LineWriteResult AppendLineNoLock(LogEvent logEvent, bool writeErrorMarker)
    {
        int start = _lineBatchCount;
        int lineBytes;
        try
        {
            lineBytes = SerializeIntoLineBatch(logEvent);
        }
        catch (Exception ex)
        {
            _lineBatchCount = start;
            RecordWriteFailure("Не удалось сериализовать событие журнала", ex);
            return LineWriteResult.Failed;
        }

        if (lineBytes + 1 > _options.MaxFileBytes)
        {
            _lineBatchCount = start;
            return LineWriteResult.Oversized;
        }

        if (!PrepareRotationNoLock(_lineBatchCount - start + lineBytes + 1, writeErrorMarker))
        {
            _lineBatchCount = start;
            return LineWriteResult.Failed;
        }

        if (EnsureLineBatchCapacityNoLock(lineBytes + 1))
        {
            _lineBatchCount = start;
            return LineWriteResult.Failed;
        }

        _lineBatch[_lineBatchCount++] = (byte)'\n';
        _writerBytes += lineBytes + 1;

        if (_lineBatchCount >= LineBatchBytes)
        {
            WriteLineBatchNoLock();
            ApplyRetentionIfBudgetAged();
        }

        return LineWriteResult.Written;
    }

    private void AppendOversizedMarkerNoLock()
    {
        LogEvent marker = CreateOversizedEventMarker();
        int start = _lineBatchCount;
        SerializeIntoLineBatch(marker);
        bool ready = _lineBatchCount - start + 1 <= _options.MaxFileBytes
            && !EnsureLineBatchCapacityNoLock(1)
            && PrepareRotationNoLock(_lineBatchCount + 1, true);

        if (!ready)
        {
            _lineBatchCount = start;
            DropEvent();
            RecordWriteFailure("Маркер отклонения oversized-события не записан", null);
            return;
        }

        int length = _lineBatchCount - start + 1;
        _lineBatch[_lineBatchCount++] = (byte)'\n';
        _writerBytes += length;

        WriteLineBatchNoLock();
    }

    /// <summary>
    /// Гарантирует, что в буфер строк можно дописать <paramref name="pending"/> байт:
    /// при необходимости сбрасывает накопленное, при достижении порога ротирует файл
    /// и открывает новый сегмент.
    /// </summary>
    private bool PrepareRotationNoLock(int pending, bool writeErrorMarker)
    {
        if (_stream is null && !EnsureWriterNoLock(writeErrorMarker))
        {
            return false;
        }

        if (_stream is null)
        {
            return false;
        }

        if (_writerBytes <= 0 || _writerBytes + pending <= _policy.RotationTriggerBytes)
        {
            return true;
        }

        if (!WriteLineBatchNoLock() || !RotateNoLock(writeErrorMarker))
        {
            return false;
        }

        return EnsureWriterNoLock(writeErrorMarker);
    }

    private int SerializeIntoLineBatch(LogEvent logEvent)
    {
        if (_options.FileFormat == LogFileFormat.Jsonl)
        {
            _jsonBuffer ??= new LogLineBuffer(this);
            _json ??= new Utf8JsonWriter(_jsonBuffer, LogEventJson.WriterOptions);
            _jsonBuffer.BeginLine();
            _json.Reset(_jsonBuffer);
            LogEventJson.WriteEvent(_json, logEvent, _applicationVersion, _sessionText);
            _json.Flush();
            return _jsonBuffer.EndLine();
        }

        return FormatTextIntoLineBatch(logEvent);
    }

    private int FormatTextIntoLineBatch(LogEvent logEvent)
    {
        _jsonBuffer ??= new LogLineBuffer(this);
        string line = LogEvent.Format(logEvent, includeDetail: true);
        int byteCount = Encoding.UTF8.GetByteCount(line);
        _jsonBuffer.BeginLine();
        Span<byte> span = _jsonBuffer.GetSpan(byteCount);
        int written = Encoding.UTF8.GetBytes(line, span);
        _jsonBuffer.Advance(written);
        return _jsonBuffer.EndLine();
    }

    private bool EnsureLineBatchCapacityNoLock(int required)
    {
        byte[]? batch = _lineBatch;
        if (batch is null)
        {
            batch = new byte[LineBatchBytes];
            _lineBatch = batch;
        }

        if (batch.Length - _lineBatchCount >= required)
        {
            return false;
        }

        if (batch.Length > int.MaxValue - required)
        {
            HandleWriteFailureNoLock("Строка журнала не помещается в буфер записи", null, true);
            return true;
        }

        Array.Resize(ref batch, Math.Max(batch.Length * 2, _lineBatchCount + required));
        _lineBatch = batch;
        return false;
    }

    /// <summary>
    /// Сбрасывает накопленные строки в файл одной операцией записи.
    /// </summary>
    private bool WriteLineBatchNoLock()
    {
        Stream? stream = _stream;
        if (stream is null)
        {
            _lineBatchCount = 0;
            return Volatile.Read(ref _writerStopping) == 0;
        }

        if (_lineBatchCount == 0)
        {
            return true;
        }

        int count = _lineBatchCount;
        byte[]? buffer = _lineBatch;
        if (buffer is null)
        {
            _lineBatchCount = 0;
            return Volatile.Read(ref _writerStopping) == 0;
        }

        try
        {
            stream.Write(buffer, 0, count);
            _lineBatchCount = 0;

            return true;
        }
        catch (Exception ex)
        {
            _lineBatchCount = 0;
            HandleWriteFailureNoLock("Ошибка записи события журнала", ex, true);
            return false;
        }
    }

    /// <summary>
    /// Сбрасывает буфер строк в файл и в файловую систему.
    /// </summary>
    private void DrainLineBatch(bool force = false)
    {
        if (_lineBatchCount == 0)
        {
            return;
        }

        if (!force && _lineBatchCount < LineBatchBytes && Environment.TickCount - _lastFlushTick < _options.FlushIntervalMilliseconds)
        {
            return;
        }

        WriteLineBatchNoLock();
        _lastFlushTick = Environment.TickCount;
    }

    private LogEvent CreateOversizedEventMarker()
    {
        return new LogEvent
        {
            EventId = LogEventMarkerNames.RejectedEvent,
            Level = LogLevel.Warning,
            Status = LogStatus.Failed,
            Source = LogEventMarkerNames.LogSource,
            SessionId = _sessionId,
            TimestampUtc = DateTimeOffset.UtcNow,
            Sequence = NextSequence(),
            Message = "Событие журнала отклонено из-за превышения размера файла",
            ErrorCode = "LINE_TOO_LARGE",
            Properties = LogPropertyCollection.Create(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ErrorCode"] = "LINE_TOO_LARGE"
            })
        };
    }

    private void HandleWriteFailureNoLock(string reason, Exception? exception, bool writeErrorMarker)
    {
        bool closed = CloseWriterNoLock();
        bool repaired = RepairTrailingPartialLineNoLock();
        if (!closed || !repaired)
        {
            Interlocked.Exchange(ref _writerPoisoned, 1);
            Interlocked.Exchange(ref _writerStopping, 1);
        }

        RecordWriteFailure(reason, exception);
        if (writeErrorMarker && Volatile.Read(ref _writerStopping) == 0)
        {
            WriteErrorMarker(LogEventMarkerNames.WriteFailure);
        }
    }

    private void HandleMarkerFailure(Exception? exception)
    {
        bool closed = CloseWriterNoLock();
        bool repaired = RepairTrailingPartialLineNoLock();
        if (!closed || !repaired)
        {
            Interlocked.Exchange(ref _writerStopping, 1);
        }

        Interlocked.Exchange(ref _writerPoisoned, 1);
        Interlocked.Increment(ref _writeErrorCount);
        RecordEmergency("Ошибка записи маркера файлового канала журнала", exception);
    }
}
