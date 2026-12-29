// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Diagnostics;
using AgOpenWeb.Models.Magnum;

namespace AgOpenWeb.Services.Magnum;

/// <summary>
/// Thread-safe, bounded in-memory telemetry snapshot with a persistent CSV history
/// and an engine-runtime counter based only on consecutive fresh RPM samples.
/// </summary>
public sealed class MagnumTelemetryStore : IDisposable
{
    public const int DefaultCapacity = 600;
    private const int EngineRunningRpmThreshold = 500;
    private const long MaximumCsvBytes = 10L * 1024L * 1024L;
    private const string CsvHeader = "timestamp_utc,rpm,engine_temp_c,battery_v,fuel_pct,oil_switch,transmission_temp_c";

    private readonly object _sync = new();
    private readonly Queue<MagnumTelemetry> _history;
    private readonly int _capacity;
    private readonly string _dataDirectory;
    private readonly string _csvPath;
    private readonly string _engineHoursPath;
    private MagnumTelemetry? _latest;
    private long? _latestSampleTimestamp;
    private double _engineHours;
    private DateTimeOffset? _previousEngineSampleUtc;
    private bool _previousEngineWasRunning;
    private DateTimeOffset _lastEngineHoursSaveUtc = DateTimeOffset.UtcNow;
    private string? _persistenceError;

    public MagnumTelemetryStore(int capacity = DefaultCapacity, string? dataDirectory = null)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be at least one.");

        _capacity = capacity;
        _history = new Queue<MagnumTelemetry>(capacity);
        _dataDirectory = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AgOpenWeb", "MagnumMonitor");
        _csvPath = Path.Combine(_dataDirectory, "MagnumMonitorTelemetry.csv");
        _engineHoursPath = Path.Combine(_dataDirectory, "MagnumMonitorEngineHours.txt");
        LoadEngineHours();
        LoadRecentHistory();
    }

    /// <summary>The most recently accepted sample, or null before the first live sample.</summary>
    public MagnumTelemetry? Latest
    {
        get { lock (_sync) return _latest; }
    }

    /// <summary>Monotonic age of the latest sample; null when no sample has been received.</summary>
    public double? LatestAgeMilliseconds
    {
        get
        {
            lock (_sync)
                return _latestSampleTimestamp.HasValue
                    ? Stopwatch.GetElapsedTime(_latestSampleTimestamp.Value).TotalMilliseconds
                    : null;
        }
    }

    /// <summary>Whether the latest sample is fresh, independent of system clock adjustments.</summary>
    public bool IsLatestFresh(TimeSpan maximumAge)
    {
        if (maximumAge < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumAge));

        lock (_sync)
            return _latestSampleTimestamp.HasValue &&
                   Stopwatch.GetElapsedTime(_latestSampleTimestamp.Value) <= maximumAge;
    }

    public double EngineHours
    {
        get { lock (_sync) return _engineHours; }
    }

    public string? PersistenceError
    {
        get { lock (_sync) return _persistenceError; }
    }

    public string CsvPath => _csvPath;

    /// <summary>Number of samples currently retained in memory.</summary>
    public int Count
    {
        get { lock (_sync) return _history.Count; }
    }

    /// <summary>Adds a validated sample, updates runtime, and appends the persistent CSV log.</summary>
    public void Add(MagnumTelemetry sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        lock (_sync)
        {
            _latest = sample;
            _latestSampleTimestamp = Stopwatch.GetTimestamp();
            _history.Enqueue(sample);
            while (_history.Count > _capacity)
                _history.Dequeue();

            UpdateEngineHours(sample);
            AppendCsv(sample);
        }
    }

    /// <summary>Returns a stable oldest-to-newest copy of the retained samples.</summary>
    public IReadOnlyList<MagnumTelemetry> GetHistory()
    {
        lock (_sync)
            return _history.ToArray();
    }

    /// <summary>Returns a consistent copy of the persisted CSV history for export.</summary>
    public string ExportCsv()
    {
        lock (_sync)
        {
            try
            {
                return File.Exists(_csvPath) ? File.ReadAllText(_csvPath) : CsvHeader + Environment.NewLine;
            }
            catch (Exception ex)
            {
                _persistenceError = ex.Message;
                return CsvHeader + Environment.NewLine;
            }
        }
    }

    /// <summary>Flushes the accumulated engine runtime when the host is shutting down.</summary>
    public void Dispose()
    {
        lock (_sync)
            SaveEngineHours();
    }

    /// <summary>Clears the live snapshot when the selected adapter changes; persisted history and hours remain.</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _history.Clear();
            _latest = null;
            _latestSampleTimestamp = null;
            _previousEngineSampleUtc = null;
            _previousEngineWasRunning = false;
        }
    }

    private void UpdateEngineHours(MagnumTelemetry sample)
    {
        var running = sample.EngineRpm is >= EngineRunningRpmThreshold;
        if (_previousEngineSampleUtc.HasValue && _previousEngineWasRunning && running)
        {
            var seconds = (sample.ReceivedAtUtc - _previousEngineSampleUtc.Value).TotalSeconds;
            // Do not infer runtime across missing or delayed telemetry.
            if (seconds > 0 && seconds <= 3.0)
                _engineHours += seconds / 3600.0;
        }

        _previousEngineSampleUtc = sample.ReceivedAtUtc;
        _previousEngineWasRunning = running;

        if ((DateTimeOffset.UtcNow - _lastEngineHoursSaveUtc).TotalMinutes >= 1)
            SaveEngineHours();
    }

    private void AppendCsv(MagnumTelemetry sample)
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            if (!File.Exists(_csvPath) || new FileInfo(_csvPath).Length == 0)
                File.WriteAllText(_csvPath, CsvHeader + Environment.NewLine);

            if (new FileInfo(_csvPath).Length > MaximumCsvBytes)
            {
                var previousPath = _csvPath + ".previous";
                File.Copy(_csvPath, previousPath, overwrite: true);
                File.WriteAllText(_csvPath, CsvHeader + Environment.NewLine);
            }

            var line = string.Join(",",
                sample.ReceivedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                sample.EngineRpm?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                sample.EngineTemperatureC?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty,
                sample.BatteryVoltage?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty,
                sample.FuelLevelPercent?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty,
                sample.OilPressureSwitchOn?.ToString() ?? string.Empty,
                sample.TransmissionTemperatureC?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty);
            File.AppendAllText(_csvPath, line + Environment.NewLine);
            _persistenceError = null;
        }
        catch (Exception ex)
        {
            _persistenceError = ex.Message;
        }
    }

    private void LoadEngineHours()
    {
        try
        {
            if (!File.Exists(_engineHoursPath))
                return;

            if (double.TryParse(File.ReadAllText(_engineHoursPath), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var stored) &&
                double.IsFinite(stored) && stored >= 0)
                _engineHours = stored;
        }
        catch (Exception ex)
        {
            _persistenceError = ex.Message;
        }
    }

    private void SaveEngineHours()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            File.WriteAllText(_engineHoursPath, _engineHours.ToString("R", CultureInfo.InvariantCulture));
            _lastEngineHoursSaveUtc = DateTimeOffset.UtcNow;
            _persistenceError = null;
        }
        catch (Exception ex)
        {
            _persistenceError = ex.Message;
        }
    }

    private void LoadRecentHistory()
    {
        try
        {
            if (!File.Exists(_csvPath))
                return;

            foreach (var line in File.ReadLines(_csvPath).Skip(1).TakeLast(_capacity))
            {
                var fields = line.Split(',');
                if (fields.Length != 7 ||
                    !DateTimeOffset.TryParse(fields[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
                    continue;

                int? rpm = int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRpm) ? parsedRpm : null;
                double? engineTemp = ParseNullable(fields[2]);
                double? battery = ParseNullable(fields[3]);
                double? fuel = ParseNullable(fields[4]);
                bool? oil = bool.TryParse(fields[5], out var parsedOil) ? parsedOil : null;
                double? transmissionTemp = ParseNullable(fields[6]);
                _history.Enqueue(new MagnumTelemetry(rpm, engineTemp, battery, fuel, oil, transmissionTemp, timestamp));
            }
        }
        catch (Exception ex)
        {
            _persistenceError = ex.Message;
        }
    }

    private static double? ParseNullable(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
        double.IsFinite(parsed) ? parsed : null;
}
