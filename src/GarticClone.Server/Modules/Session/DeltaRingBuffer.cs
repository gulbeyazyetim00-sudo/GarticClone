using System;
using System.Collections.Generic;

namespace GarticClone.Server.Modules.Session;

public sealed record DeltaEntry(uint Seq, byte[] Payload);

public sealed record CatchUpResult(
    bool FullSnapshotIncluded,
    string? KeyframeSnapshotBase64,
    uint SnapshotSeq,
    uint LatestSeq,
    IReadOnlyList<DeltaItemDto> MissedDeltas);

public sealed class DeltaRingBuffer
{
    private readonly object _lock = new();
    private readonly DeltaEntry?[] _buffer;
    private readonly int _capacity;
    private readonly int _maxBytes;

    private int _head;
    private int _count;
    private int _totalBytes;
    private uint _currentSeq;
    private bool _hasStrokeStartSinceClear;

    private string? _keyframeSnapshotBase64;
    private uint _snapshotSeq;

    public DeltaRingBuffer(int capacity = 500, int maxBytes = int.MaxValue)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _capacity = capacity;
        _maxBytes = maxBytes;
        _buffer = new DeltaEntry?[capacity];
    }

    public uint CurrentSeq
    {
        get { lock (_lock) return _currentSeq; }
    }

    public int TotalBytes
    {
        get { lock (_lock) return _totalBytes; }
    }

    public bool HasStrokeStartSinceClear
    {
        get { lock (_lock) return _hasStrokeStartSinceClear; }
    }

    public uint Append(byte[] payload)
    {
        TryAppend(payload, isStrokeStart: false, isClear: false, out uint seq);
        return seq;
    }

    //Byte limitini (1 MiB) kontrol ederek paketi ekler.
    //isClear == true ise önce tamponu temizler, sonra temizleme paketini ekler.
    public bool TryAppend(byte[] payload, bool isStrokeStart, bool isClear, out uint seq)
    {
        lock (_lock)
        {
            if (isClear)
            {
                Array.Clear(_buffer, 0, _buffer.Length);
                _head = 0;
                _count = 0;
                _totalBytes = 0;
                _hasStrokeStartSinceClear = false;
            }

            int evictedBytes = (_count == _capacity && _buffer[_head] is not null)
                ? _buffer[_head]!.Payload.Length
                : 0;

            if (_totalBytes - evictedBytes + payload.Length > _maxBytes)
            {
                seq = _currentSeq;
                return false;
            }

            _currentSeq++;
            _buffer[_head] = new DeltaEntry(_currentSeq, payload);
            _head = (_head + 1) % _capacity;
            if (_count < _capacity) _count++;
            _totalBytes = _totalBytes - evictedBytes + payload.Length;

            if (isStrokeStart)
                _hasStrokeStartSinceClear = true;

            seq = _currentSeq;
            return true;
        }
    }

    public void SaveKeyframe(string snapshotBase64)
    {
        lock (_lock)
        {
            _keyframeSnapshotBase64 = snapshotBase64;
            _snapshotSeq = _currentSeq;
        }
    }

    public IReadOnlyList<DeltaEntry> GetEntriesAfter(uint afterSeq)
    {
        lock (_lock)
        {
            var result = new List<DeltaEntry>();
            int start = (_head - _count + _capacity) % _capacity;
            for (int i = 0; i < _count; i++)
            {
                var entry = _buffer[(start + i) % _capacity];
                if (entry is not null && entry.Seq > afterSeq)
                    result.Add(entry);
            }
            return result;
        }
    }

    public CatchUpResult GetCatchUp(uint lastAckSeq)
    {
        lock (_lock)
        {
            uint oldestSeq = GetOldestSeqUnsafe();
            bool needsFullSnapshot = lastAckSeq == 0 || (_count > 0 && lastAckSeq < oldestSeq - 1);

            uint replayFromSeq = needsFullSnapshot ? _snapshotSeq : lastAckSeq;
            var missed = new List<DeltaItemDto>();

            int start = (_head - _count + _capacity) % _capacity;
            for (int i = 0; i < _count; i++)
            {
                var entry = _buffer[(start + i) % _capacity];
                if (entry is not null && entry.Seq > replayFromSeq)
                {
                    missed.Add(new DeltaItemDto(entry.Seq, Convert.ToBase64String(entry.Payload)));
                }
            }

            return new CatchUpResult(
                FullSnapshotIncluded: needsFullSnapshot,
                KeyframeSnapshotBase64: needsFullSnapshot ? _keyframeSnapshotBase64 : null,
                SnapshotSeq: _snapshotSeq,
                LatestSeq: _currentSeq,
                MissedDeltas: missed);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_buffer, 0, _buffer.Length);
            _head = 0;
            _count = 0;
            _totalBytes = 0;
            _hasStrokeStartSinceClear = false;
            _keyframeSnapshotBase64 = null;
            _snapshotSeq = _currentSeq;
        }
    }

    private uint GetOldestSeqUnsafe()
    {
        if (_count == 0) return _currentSeq;
        int oldestIndex = (_head - _count + _capacity) % _capacity;
        return _buffer[oldestIndex]?.Seq ?? _currentSeq;
    }
}