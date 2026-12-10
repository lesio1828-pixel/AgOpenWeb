// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models.Magnum;
using AgOpenWeb.Services.Interfaces;

namespace AgOpenWeb.Services.Magnum;

/// <summary>
/// Platform-neutral JSON-lines receiver. The host supplies a stream factory;
/// Windows can provide a NamedPipeClientStream while other platforms can omit
/// this service. One JSON object per line is expected.
/// </summary>
public sealed class MagnumMonitorClient : IMagnumMonitorService, IAsyncDisposable
{
    private const int MaxLineLength = 16 * 1024;
    private readonly Func<CancellationToken, Task<Stream>> _openStreamAsync;
    private readonly TimeSpan _retryDelay;
    private readonly object _stateLock = new();
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private MagnumSnapshot? _current;
    private string? _acceptedSession;
    private string? _acceptedDeviceId;
    private string? _acceptedFirmwareVersion;
    private long _lastSequence = -1;

    public MagnumMonitorClient(
        Func<CancellationToken, Task<Stream>> openStreamAsync,
        TimeSpan? retryDelay = null)
    {
        _openStreamAsync = openStreamAsync ?? throw new ArgumentNullException(nameof(openStreamAsync));
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(2);
        if (_retryDelay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retryDelay));
    }

    public MagnumSnapshot? CurrentSnapshot
    {
        get { lock (_stateLock) return _current; }
    }

    public event Action<MagnumSnapshot>? SnapshotUpdated;
    public bool IsRunning => _runTask is { IsCompleted: false };

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (IsRunning) return Task.CompletedTask;
            _runCts?.Dispose();
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _runTask = RunAsync(_runCts.Token);
            return Task.CompletedTask;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? task;
        lock (_stateLock)
        {
            _runCts?.Cancel();
            task = _runTask;
        }

        if (task is not null)
        {
            try { await task.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lock (_stateLock)
        {
            _runCts?.Dispose();
            _runCts = null;
            _runTask = null;
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var stream = await _openStreamAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(stream, new UTF8Encoding(false, true),
                    detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                // Each new pipe connection must begin with a valid hello handshake.
                var hello = await ReadBoundedLineAsync(reader, cancellationToken).ConfigureAwait(false);
                if (hello is null || !TryAcceptHandshake(hello))
                    throw new IOException("Magnum Monitor handshake is missing or invalid.");

                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await ReadBoundedLineAsync(reader, cancellationToken).ConfigureAwait(false);
                    if (line is null) break;
                    if (line.Length == 0) continue;
                    if (TryParseSnapshot(line, out var snapshot))
                        Publish(snapshot!);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (JsonException) { }
            catch (DecoderFallbackException) { }

            MarkDisconnected();
            if (!cancellationToken.IsCancellationRequested)
                await Task.Delay(_retryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<string?> ReadBoundedLineAsync(StreamReader reader, CancellationToken ct)
    {
        var builder = new StringBuilder();
        var one = new char[1];
        while (true)
        {
            int read = await reader.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0) return builder.Length == 0 ? null : builder.ToString();
            if (one[0] == '\\n') return builder.ToString().TrimEnd('\\r');
            if (builder.Length >= MaxLineLength)
                throw new IOException("Magnum Monitor frame exceeds the maximum length.");
            builder.Append(one[0]);
        }
    }

    private bool TryAcceptHandshake(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryString(root, "type", out var type)
                || !string.Equals(type, "hello", StringComparison.Ordinal)
                || !TryInt(root, "protocolVersion", out var protocolVersion)
                || protocolVersion != 1
                || !TryString(root, "deviceId", out var deviceId)
                || string.IsNullOrWhiteSpace(deviceId)
                || deviceId.Length > 128
                || !TryString(root, "firmwareVersion", out var firmwareVersion)
                || string.IsNullOrWhiteSpace(firmwareVersion)
                || firmwareVersion.Length > 64
                || !TryString(root, "sessionId", out var sessionId)
                || string.IsNullOrWhiteSpace(sessionId)
                || sessionId.Length > 128)
                return false;

            lock (_stateLock)
            {
                _acceptedSession = sessionId;
                _acceptedDeviceId = deviceId;
                _acceptedFirmwareVersion = firmwareVersion;
                _lastSequence = -1;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool TryParseSnapshot(string json, out MagnumSnapshot? snapshot)
    {
        snapshot = null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            // A malformed frame is discarded; it must not advance the sequence counter
            // or tear down an otherwise healthy serial/pipe connection.
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryInt(root, "version", out var version) || version != 1
                || !TryString(root, "sessionId", out var session)
                || string.IsNullOrWhiteSpace(session)
                || session.Length > 128
                || !TryLong(root, "sequence", out var sequence) || sequence < 0)
                return false;

            var measuredAt = TryDate(root, "measuredAtUtc", out var stamp)
                ? stamp
                : DateTimeOffset.UtcNow;

            // Build and validate the complete snapshot before accepting its sequence.
            // A partially parsed packet must never consume a sequence number.
            var candidate = new MagnumSnapshot
            {
                ProtocolVersion = version,
                SessionId = session,
                Sequence = sequence,
                MeasuredAtUtc = measuredAt,
                ReceivedAtUtc = DateTimeOffset.UtcNow,
                ConnectionState = MagnumConnectionState.Connected,
                EngineRpm = NullableNumber(root, "engineRpm"),
                EngineRpmStatus = Status(root, "engineRpmStatus"),
                EngineTemperatureC = NullableNumber(root, "engineTemp"),
                EngineTemperatureStatus = Status(root, "engineTempStatus"),
                BatteryVoltage = NullableNumber(root, "batteryVoltage"),
                BatteryVoltageStatus = Status(root, "batteryVoltageStatus"),
                FuelLevelPercent = NullableNumber(root, "fuelLevel"),
                FuelLevelStatus = Status(root, "fuelLevelStatus"),
                OilPressureSwitchOn = NullableBoolean(root, "oilPressureSwitch"),
                OilPressureSwitchStatus = Status(root, "oilPressureSwitchStatus"),
                TransmissionTemperatureC = NullableNumber(root, "transmissionTemp"),
                TransmissionTemperatureStatus = Status(root, "transmissionTempStatus")
            };

            lock (_stateLock)
            {
                // A new controller session is accepted only after the previous stream
                // has ended and MarkDisconnected has reset the session state.
                if (_acceptedSession is null
                    || !string.Equals(_acceptedSession, session, StringComparison.Ordinal)
                    || sequence <= _lastSequence)
                    return false;

                candidate = candidate with
                {
                    DeviceId = _acceptedDeviceId ?? string.Empty,
                    FirmwareVersion = _acceptedFirmwareVersion ?? string.Empty
                };
                _lastSequence = sequence;
            }

            snapshot = candidate;
            return true;
        }
    }

    private void Publish(MagnumSnapshot snapshot)
    {
        lock (_stateLock) _current = snapshot;
        try { SnapshotUpdated?.Invoke(snapshot); } catch { /* subscribers cannot stop telemetry */ }
    }

    private void MarkDisconnected()
    {
        MagnumSnapshot? changed = null;
        lock (_stateLock)
        {
            if (_current is not null && _current.ConnectionState != MagnumConnectionState.Disconnected)
            {
                changed = _current with { ConnectionState = MagnumConnectionState.Disconnected };
                _current = changed;
            }
            _acceptedSession = null;
            _acceptedDeviceId = null;
            _acceptedFirmwareVersion = null;
            _lastSequence = -1;
        }
        if (changed is not null)
        {
            try { SnapshotUpdated?.Invoke(changed); } catch { }
        }
    }

    private static bool TryInt(JsonElement e, string n, out int v)
    {
        v = 0;
        return e.TryGetProperty(n, out var p)
            && p.ValueKind == JsonValueKind.Number
            && p.TryGetInt32(out v);
    }

    private static bool TryLong(JsonElement e, string n, out long v)
    {
        v = 0;
        return e.TryGetProperty(n, out var p)
            && p.ValueKind == JsonValueKind.Number
            && p.TryGetInt64(out v);
    }
    private static bool TryString(JsonElement e, string n, out string v)
    {
        v = string.Empty;
        if (!e.TryGetProperty(n, out var p) || p.ValueKind != JsonValueKind.String) return false;
        v = p.GetString() ?? string.Empty;
        return true;
    }
    private static bool TryDate(JsonElement e, string n, out DateTimeOffset v)
    {
        v = default;
        return e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String
            && p.TryGetDateTimeOffset(out v);
    }
    private static double? NullableNumber(JsonElement e, string n) =>
        e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number
            && p.TryGetDouble(out var v) && double.IsFinite(v) ? v : null;
    private static bool? NullableBoolean(JsonElement e, string n) =>
        e.TryGetProperty(n, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean() : null;
    private static MagnumSensorStatus Status(JsonElement e, string n) =>
        e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String
            && Enum.TryParse<MagnumSensorStatus>(p.GetString(), true, out var status)
            ? status : MagnumSensorStatus.Unknown;
}
