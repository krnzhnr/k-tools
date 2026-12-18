// -*- coding: utf-8 -*-
using System.Buffers;

namespace KTools_App.Core;

/// <summary>
/// Приёмник байтов сериализатора, пишущий прямо в общий буфер строк файла:
/// между JSON-строками не создаётся ни строки UTF-16, ни отдельного буфера.
/// </summary>
internal sealed class LogLineBuffer : IBufferWriter<byte>
{
    private readonly LogService _owner;
    private int _lineStart;

    public LogLineBuffer(LogService owner) => _owner = owner;

    public void BeginLine() => _lineStart = _owner.LineBatchCount;

    public int EndLine() => _owner.LineBatchCount - _lineStart;

    public void Advance(int count) => _owner.LineBatchCount += count;

    public Memory<byte> GetMemory(int sizeHint)
    {
        EnsureCapacity(sizeHint);
        return new Memory<byte>(_owner.LineBatch!, _owner.LineBatchCount, _owner.LineBatch!.Length - _owner.LineBatchCount);
    }

    public Span<byte> GetSpan(int sizeHint)
    {
        EnsureCapacity(sizeHint);
        return new Span<byte>(_owner.LineBatch!, _owner.LineBatchCount, _owner.LineBatch!.Length - _owner.LineBatchCount);
    }

    public void Clear() => _owner.LineBatchCount = 0;

    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint < 1)
        {
            sizeHint = 1;
        }

        byte[]? batch = _owner.LineBatch;
        if (batch is null)
        {
            batch = new byte[LogService.LineBatchBytes];
            _owner.LineBatch = batch;
        }

        if (batch.Length - _owner.LineBatchCount >= sizeHint)
        {
            return;
        }

        int required = _owner.LineBatchCount + sizeHint;
        Array.Resize(ref batch, Math.Max(batch.Length * 2, required));
        _owner.LineBatch = batch;
    }
}
