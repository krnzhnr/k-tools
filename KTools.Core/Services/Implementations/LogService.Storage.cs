// -*- coding: utf-8 -*-
using System.Text;

using KTools_App.Diagnostics;

namespace KTools_App.Core;

public sealed partial class LogService
{
    private const int WriterBufferSize = 16 * 1024;

    private long _retentionAnchorBytes;
    private long _reportedDroppedCount;
    private int _emergencyBudget = MaxEmergencyReports;
    private int _retentionCheckTick = Environment.TickCount;
    private int _inErrorMarker;

    private bool RepairTrailingPartialLineNoLock()
    {
        try
        {
            string? path = CurrentLogFile;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            if (Directory.Exists(path))
            {
                return false;
            }

            if (!File.Exists(path))
            {
                return true;
            }

            using FileStream stream = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0)
            {
                return true;
            }

            long fileLength = stream.Length;
            long contentEnd = fileLength;
            bool hasTerminator = false;
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() == '\n')
            {
                hasTerminator = true;
                contentEnd--;
                if (contentEnd > 0)
                {
                    stream.Seek(contentEnd - 1, SeekOrigin.Begin);
                    if (stream.ReadByte() == '\r')
                    {
                        contentEnd--;
                    }
                }
            }

            long lineStart = FindPreviousNewline(stream, contentEnd);
            if (IsCompletePhysicalLine(stream, lineStart, contentEnd))
            {
                if (!hasTerminator)
                {
                    stream.Seek(0, SeekOrigin.End);
                    stream.WriteByte((byte)'\n');
                    stream.Flush();
                }

                return true;
            }

            stream.SetLength(lineStart);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool IsCompletePhysicalLine(FileStream stream, long start, long end)
    {
        long length = end - start;
        if (length <= 0 || length > _maxLineBytes || length > int.MaxValue)
        {
            return false;
        }

        byte[] bytes = new byte[(int)length];
        stream.Seek(start, SeekOrigin.Begin);
        int read = FillBuffer(stream, bytes, bytes.Length);
        if (read != bytes.Length)
        {
            return false;
        }

        string line = Encoding.UTF8.GetString(bytes, 0, read);
        return LogEventJson.TryParse(line) is not null;
    }

    private static long FindPreviousNewline(FileStream stream, long position)
    {
        byte[] buffer = new byte[4096];
        long cursor = position;
        while (cursor > 0)
        {
            int count = (int)Math.Min(buffer.Length, cursor);
            cursor -= count;
            stream.Seek(cursor, SeekOrigin.Begin);
            int read = FillBuffer(stream, buffer, count);
            for (int index = read - 1; index >= 0; index--)
            {
                if (buffer[index] == (byte)'\n')
                {
                    return cursor + index + 1;
                }
            }
        }

        return 0;
    }

    private bool EnsureWriterNoLock(bool reportFailure = true)
    {
        if (Volatile.Read(ref _writerStopping) != 0)
        {
            return false;
        }

        if (_stream is null && Volatile.Read(ref _writerPoisoned) != 0 && !RepairTrailingPartialLineNoLock())
        {
            Interlocked.Exchange(ref _writerPoisoned, 1);
            Interlocked.Exchange(ref _writerStopping, 1);
            RecordWriteFailure("Не удалось восстановить файл журнала после сбоя записи", null);
            return false;
        }

        if (_stream is not null)
        {
            if (Volatile.Read(ref _writerPoisoned) != 0)
            {
                bool closed = CloseWriterNoLock();
                bool repaired = RepairTrailingPartialLineNoLock();
                if (!closed || !repaired)
                {
                    Interlocked.Exchange(ref _writerPoisoned, 1);
                    Interlocked.Exchange(ref _writerStopping, 1);
                    RecordWriteFailure("Не удалось восстановить файл журнала после сбоя записи", null);
                }

                return false;
            }

            return true;
        }

        string directory;
        string baseName;
        lock (_stateLock)
        {
            directory = _effectiveDirectory;
            baseName = _baseFileName;
        }

        if (directory.Length == 0 || baseName.Length == 0)
        {
            if (reportFailure)
            {
                RecordWriteFailure("Каталог файла журнала недоступен: запись пропущена", null);
            }

            return false;
        }

        _sessionStarted = true;
        string path = Path.Combine(directory, baseName + LogFilePolicy.FileNameExtension);

        try
        {
            Directory.CreateDirectory(directory);
            long existing = SafeFileLength(path);
            if (existing >= _policy.RotationTriggerBytes)
            {
                string? rotated = _policy.Rotate(path, out string? rotateError);
                if (rotated is null || rotateError is not null)
                {
                    if (reportFailure)
                    {
                        Interlocked.Increment(ref _rotationErrorCount);
                        Interlocked.Increment(ref _writeErrorCount);
                        RecordWriteFailure("Не удалось ротировать переполненный файл журнала", null);
                    }

                    return false;
                }

                existing = SafeFileLength(path);
            }

            FileStream stream = new(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete,
                WriterBufferSize,
                FileOptions.SequentialScan);

            _stream = stream;
            Interlocked.Exchange(ref _writerPoisoned, 0);
            _writerBytes = existing;
            _lastFlushTick = Environment.TickCount;
            return true;
        }
        catch (Exception ex)
        {
            _stream = null;
            if (reportFailure)
            {
                RecordWriteFailure("Не удалось открыть файл журнала", ex);
            }

            return false;
        }
    }

    private bool RotateNoLock(bool writeErrorMarker)
    {
        if (!FlushWriterNoLock(writeErrorMarker))
        {
            Interlocked.Increment(ref _rotationErrorCount);
            return false;
        }

        if (!CloseWriterNoLock())
        {
            Interlocked.Increment(ref _rotationErrorCount);
            HandleWriteFailureNoLock("Ошибка закрытия файла журнала при ротации", null, writeErrorMarker);
            return false;
        }

        _writerBytes = 0;

        string? live = CurrentLogFile;
        if (string.IsNullOrEmpty(live))
        {
            Interlocked.Increment(ref _rotationErrorCount);
            RecordWriteFailure("Ротация невозможна: путь файла журнала неизвестен", null);
            return false;
        }

        string? error;
        string? result = _policy.Rotate(live, out error);
        if (result is null || error is not null)
        {
            Interlocked.Increment(ref _rotationErrorCount);
            if (writeErrorMarker)
            {
                RecordWriteFailure("Не удалось выполнить ротацию файла журнала", null);
                WriteErrorMarker(LogEventMarkerNames.RotationFailure);
            }

            return false;
        }

        ApplyRetentionInternal();
        return true;
    }

    private void ApplyRetentionInternal()
    {
        string directory = _effectiveDirectory;
        if (directory.Length == 0)
        {
            return;
        }

        _policy.ApplyRetention(directory, CurrentLogFile);
        _retentionAnchorBytes = _writerBytes;
    }

    /// <summary>
    /// Суммарный бюджет каталога проверяется не только на ротации: живой файл растёт
    /// между ротациями, и без промежуточной проверки каталог мог бы превысить
    /// MaxDirectoryBytes на величину, набранную после последнего прохода retention.
    /// Проверка выполняется по факту накопленной после последнего прохода половины
    /// порога ротации и не чаще, чем раз в интервал периодического сброса: иначе
    /// обход каталога выполнялся бы на каждой записи и подписывал файл сам у себя.
    /// </summary>
    private void ApplyRetentionIfBudgetAged()
    {
        long step = _policy.RotationTriggerBytes / 2;
        if (step <= 0 || _writerBytes < _retentionAnchorBytes + step)
        {
            return;
        }

        int now = Environment.TickCount;
        if (now - _retentionCheckTick < _options.FlushIntervalMilliseconds)
        {
            return;
        }

        _retentionCheckTick = now;
        ApplyRetentionInternal();
    }

    private bool PersistDroppedMarker()
    {
        long dropped = Interlocked.Read(ref _droppedCount);
        if (dropped <= Interlocked.Read(ref _reportedDroppedCount))
        {
            return true;
        }

        if (!_options.WriteFileEvents)
        {
            Interlocked.Exchange(ref _reportedDroppedCount, dropped);
            return true;
        }

        LogEvent marker = new()
        {
            EventId = LogEventMarkerNames.DroppedMarker,
            Level = LogLevel.Warning,
            Status = LogStatus.PartiallySucceeded,
            Source = LogEventMarkerNames.LogSource,
            SessionId = _sessionId,
            TimestampUtc = DateTimeOffset.UtcNow,
            Sequence = NextSequence(),
            Message = "События журнала отброшены из-за переполнения очереди записи",
            Properties = LogPropertyCollection.Create(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["DroppedCount"] = dropped,
                ["Reason"] = "QUEUE_OVERFLOW",
                ["Total"] = _options.QueueCapacity
            })
        };

        lock (_writerLock)
        {
            LineWriteResult result = AppendLineNoLock(marker, false);
            if (result == LineWriteResult.Written)
            {
                DrainLineBatch(force: true);
                FlushStreamNoLock(false);
                Interlocked.Exchange(ref _reportedDroppedCount, dropped);
                return true;
            }

            if (result == LineWriteResult.Oversized)
            {
                Interlocked.Increment(ref _writeErrorCount);
                RecordEmergency("Маркер переполнения превышает лимит файла журнала", null);
            }
            else
            {
                HandleMarkerFailure(null);
            }

            return false;
        }
    }

    private void WriteErrorMarker(string eventId)
    {
        if (!_options.WriteFileEvents || Interlocked.CompareExchange(ref _inErrorMarker, 1, 0) != 0)
        {
            return;
        }

        Exception? failure = null;
        try
        {
            LogEvent marker = new()
            {
                EventId = _redactor.SanitizeEventId(eventId, LogEventMarkerNames.RejectedEvent),
                Level = LogLevel.Error,
                Status = LogStatus.Failed,
                Source = LogEventMarkerNames.LogSource,
                SessionId = _sessionId,
                TimestampUtc = DateTimeOffset.UtcNow,
                Sequence = NextSequence(),
                Message = "Ошибка файлового канала журнала",
                ErrorCode = "FILE_CHANNEL_FAILURE",
                Properties = LogPropertyCollection.Create(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ErrorCode"] = "FILE_CHANNEL_FAILURE",
                    ["Stage"] = LogRedactor.CompactSafeToken(eventId)
                })
            };

            lock (_writerLock)
            {
                if (Volatile.Read(ref _writerPoisoned) != 0)
                {
                    bool closed = CloseWriterNoLock();
                    bool repaired = RepairTrailingPartialLineNoLock();
                    if (!closed || !repaired)
                    {
                        Interlocked.Exchange(ref _writerPoisoned, 1);
                        Interlocked.Exchange(ref _writerStopping, 1);
                        failure = new IOException("Error marker could not be prepared");
                    }
                }

                if (failure is null)
                {
                    LineWriteResult result = AppendLineNoLock(marker, false);
                    if (result == LineWriteResult.Written)
                    {
                        DrainLineBatch(force: true);
                        if (!FlushStreamNoLock(false))
                        {
                            failure = new IOException("Error marker was not written");
                        }
                    }
                    else
                    {
                        failure = new IOException("Error marker was not written");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            if (failure is not null)
            {
                HandleMarkerFailure(failure);
            }

            Interlocked.Exchange(ref _inErrorMarker, 0);
        }
    }

    private void Publish(LogEvent logEvent, int estimatedBytes)
    {
        _subscriberHub.Publish(logEvent, estimatedBytes);
    }

    private void ReportSubscriberFailure()
    {
        Interlocked.Increment(ref _subscriberErrorCount);
    }

    private void ReportSubscriberDrop()
    {
        Interlocked.Increment(ref _subscriberDroppedCount);
    }

    private (string Directory, string BaseName) GetSessionPaths()
    {
        lock (_stateLock)
        {
            return (_effectiveDirectory, _baseFileName);
        }
    }

    private bool PrepareForRead()
    {
        if (!IsAccepting())
        {
            return _writerTask.IsCompleted;
        }

        bool flushed = Flush(ShutdownOptions.FlushTimeout);
        if (flushed || Environment.CurrentManagedThreadId == _writerThreadId)
        {
            return true;
        }

        Interlocked.Increment(ref _writeErrorCount);
        return false;
    }

    private bool ClearPersisted()
    {
        lock (_writerLock)
        {
            return ClearPersistedNoLock();
        }
    }

    private bool ClearPersistedNoLock()
    {
        if (!FlushWriterNoLock())
        {
            return false;
        }

        string directory;
        string baseName;
        lock (_stateLock)
        {
            directory = _effectiveDirectory;
            baseName = _baseFileName;
        }

        if (!CloseWriterNoLock())
        {
            HandleWriteFailureNoLock("Ошибка закрытия файла журнала при очистке", null, false);
            return false;
        }

        _writerBytes = 0;
        if (directory.Length == 0 || baseName.Length == 0)
        {
            return false;
        }

        bool success = true;
        try
        {
            IReadOnlyList<string> files = _policy.EnumerateSessionFiles(directory, baseName, out bool completed);
            if (!completed)
            {
                RecordWriteFailure("Не удалось получить список файлов сессии для очистки", null);
                return false;
            }

            foreach (string file in files)
            {
                if (!TryDeleteFile(file))
                {
                    success = false;
                }
            }

            string live = Path.Combine(directory, baseName + LogFilePolicy.FileNameExtension);
            if (File.Exists(live))
            {
                using FileStream stream = new(live, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.SetLength(0);
            }
        }
        catch (Exception ex)
        {
            RecordWriteFailure("Не удалось очистить текущий файл журнала", ex);
            return false;
        }

        return success;
    }

    private bool FlushWriter()
    {
        lock (_writerLock)
        {
            return FlushWriterNoLock();
        }
    }

    private bool FlushWriterNoLock(bool reportFailure = true)
    {
        Stream? stream = _stream;
        if (stream is null)
        {
            _lineBatchCount = 0;
            return Volatile.Read(ref _writerStopping) == 0;
        }

        try
        {
            if (!WriteLineBatchNoLock())
            {
                return false;
            }

            stream.Flush();
            _lastFlushTick = Environment.TickCount;

            return true;
        }
        catch (Exception ex)
        {
            HandleWriteFailureNoLock("Не удалось сбросить буфер файла журнала", ex, reportFailure);
            return false;
        }
    }

    private bool FlushStreamNoLock(bool reportFailure)
    {
        Stream? stream = _stream;
        if (stream is null)
        {
            return Volatile.Read(ref _writerStopping) == 0;
        }

        try
        {
            stream.Flush();
            _lastFlushTick = Environment.TickCount;
            return true;
        }
        catch (Exception ex)
        {
            HandleWriteFailureNoLock("Не удалось сбросить буфер файла журнала", ex, reportFailure);
            return false;
        }
    }

    private bool CloseWriter()
    {
        lock (_writerLock)
        {
            return CloseWriterNoLock();
        }
    }

    private bool CloseWriterNoLock()
    {
        Stream? stream = _stream;
        _stream = null;
        if (stream is null)
        {
            _lineBatchCount = 0;
            return true;
        }

        bool success = true;
        try
        {
            if (WriteLineBatchNoLock())
            {
                stream.Flush();
            }
            else
            {
                success = false;
            }
        }
        catch (Exception ex)
        {
            success = false;
            RecordDisposeError(ex);
        }

        try
        {
            stream.Dispose();
        }
        catch (Exception ex)
        {
            success = false;
            RecordDisposeError(ex);
        }

        _lineBatchCount = 0;
        Interlocked.Exchange(ref _writerPoisoned, success ? 0 : 1);
        return success;
    }

    private void DisposeSubscribers()
    {
        if (Environment.CurrentManagedThreadId == _writerThreadId)
        {
            _subscriberHub.CompleteWithoutWait();
            return;
        }

        _subscriberHub.CompleteAndWait(
            ShutdownOptions.SubscriberDrainTimeout,
            () => Interlocked.Increment(ref _disposeErrorCount),
            RecordDisposeError);
    }

    private void RecordDisposeError(Exception? exception)
    {
        Interlocked.Increment(ref _disposeErrorCount);
        if (exception is not null)
        {
            RecordEmergency("Ошибка освобождения ресурса журнала", null);
        }
    }

    private void RecordWriteFailure(string reason, Exception? exception)
    {
        Interlocked.Increment(ref _writeErrorCount);
        RecordEmergency(reason, exception);
    }

    private void RecordEmergency(string reason, Exception? exception)
    {
        if (Interlocked.Decrement(ref _emergencyBudget) < 0)
        {
            Interlocked.Increment(ref _emergencySuppressedCount);
            return;
        }

        try
        {
            _emergency.Write(
                _redactor.RedactToken(reason),
                exception,
                LogEventMarkerNames.LogSource,
                "log-" + Guid.NewGuid().ToString("N"),
                _sessionId,
                LogLevel.Error);
        }
        catch (Exception)
        {
        }
    }

    private void EnsureDroppedMarkerPersisted()
    {
        try
        {
            if (Interlocked.Read(ref _droppedCount) <= Interlocked.Read(ref _reportedDroppedCount))
            {
                return;
            }

            if (!PersistDroppedMarker())
            {
                Interlocked.Increment(ref _disposeErrorCount);
            }
        }
        catch (Exception ex)
        {
            RecordDisposeError(ex);
        }
    }

    private static int FillBuffer(FileStream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int read = stream.Read(buffer, total, count - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static long SafeFileLength(string path)
    {
        try
        {
            FileInfo info = new(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool TryCloseWriterBestEffort()
    {
        bool entered = Monitor.TryEnter(_writerLock, ShutdownOptions.DisposeDrainTimeout);
        if (!entered)
        {
            Interlocked.Exchange(ref _writerStopping, 1);
            Interlocked.Increment(ref _disposeErrorCount);
            return false;
        }

        try
        {
            Interlocked.Exchange(ref _writerStopping, 1);
            bool closed = CloseWriterNoLock();
            if (!closed)
            {
                HandleWriteFailureNoLock("Ошибка закрытия файла журнала", null, false);
            }

            return closed;
        }
        finally
        {
            Monitor.Exit(_writerLock);
        }
    }

    private void WaitForDisposeCompletion()
    {
        try
        {
            if (!_disposeCompletion.Task.Wait(ShutdownOptions.DisposeDrainTimeout))
            {
                Interlocked.Increment(ref _disposeErrorCount);
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _disposeErrorCount);
        }
    }

    private void WaitBounded(Task task, TimeSpan timeout)
    {
        try
        {
            if (!task.Wait(timeout))
            {
                Interlocked.Increment(ref _disposeErrorCount);
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _disposeErrorCount);
        }
    }
}
