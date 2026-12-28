// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Magnum;

namespace AgOpenWeb.Services.Magnum;

/// <summary>
/// Thread-safe, bounded in-memory store for validated Magnum telemetry samples.
/// Transport and UI layers can share this store without depending on serial-port APIs.
/// </summary>
public sealed class MagnumTelemetryStore
{
    public const int DefaultCapacity = 600;

    private readonly object _sync = new();
    private readonly Queue<MagnumTelemetry> _history;
    private readonly int _capacity;
    private MagnumTelemetry? _latest;

    public MagnumTelemetryStore(int capacity = DefaultCapacity)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be at least one.");

        _capacity = capacity;
        _history = new Queue<MagnumTelemetry>(capacity);
    }

    /// <summary>The most recently accepted sample, or null before the first sample.</summary>
    public MagnumTelemetry? Latest
    {
        get
        {
            lock (_sync)
                return _latest;
        }
    }

    /// <summary>Number of samples currently retained in the history.</summary>
    public int Count
    {
        get
        {
            lock (_sync)
                return _history.Count;
        }
    }

    /// <summary>Adds a sample and discards the oldest sample when capacity is reached.</summary>
    public void Add(MagnumTelemetry sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        lock (_sync)
        {
            _latest = sample;
            _history.Enqueue(sample);
            while (_history.Count > _capacity)
                _history.Dequeue();
        }
    }

    /// <summary>Returns a stable oldest-to-newest copy of the retained samples.</summary>
    public IReadOnlyList<MagnumTelemetry> GetHistory()
    {
        lock (_sync)
            return _history.ToArray();
    }

    /// <summary>Clears the retained samples and latest-value snapshot.</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _history.Clear();
            _latest = null;
        }
    }
}
