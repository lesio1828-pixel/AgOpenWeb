// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using AgOpenWeb.Services.Magnum;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Desktop.Services;

/// <summary>
/// Optional USB serial adapter for Magnum Monitor. The port is selected explicitly
/// in the module (or with AGOPENWEB_MAGNUM_PORT). Wire format: newline-delimited JSON,
/// 115200 baud, 8N1.
/// </summary>
internal sealed class MagnumSerialMonitorService : BackgroundService, IMagnumSerialMonitorControl
{
    private const int BaudRate = 115200;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(8);

    private readonly object _sync = new();
    private readonly MagnumTelemetryStore _store;
    private readonly ILogger<MagnumSerialMonitorService> _logger;
    private string? _portName;
    private CancellationTokenSource? _activeConnection;
    private bool _handshakeComplete;
    private string? _lastError;

    public MagnumSerialMonitorService(
        MagnumTelemetryStore store,
        ILogger<MagnumSerialMonitorService> logger)
    {
        _store = store;
        _logger = logger;
        var configuredPort = NormalizePort(Environment.GetEnvironmentVariable("AGOPENWEB_MAGNUM_PORT"));
        _portName = configuredPort ?? LoadPreferredPort();
    }

    public string? SelectedPort
    {
        get { lock (_sync) return _portName; }
    }

    public bool IsConnected
    {
        get { lock (_sync) return _handshakeComplete; }
    }

    public string? LastError
    {
        get { lock (_sync) return _lastError; }
    }

    public IReadOnlyList<string> GetAvailablePorts()
    {
        try
        {
            return SerialPort.GetPortNames()
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to enumerate Magnum Monitor serial ports.");
            return Array.Empty<string>();
        }
    }

    public bool TrySelectPort(string? portName, out string? error)
    {
        error = null;
        var normalized = NormalizePort(portName);
        if (normalized is not null)
        {
            var available = GetAvailablePorts();
            var match = available.FirstOrDefault(x =>
                string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = $"Port {normalized} nie jest obecnie dostępny.";
                return false;
            }
            normalized = match;
        }

        lock (_sync)
        {
            if (string.Equals(_portName, normalized, StringComparison.OrdinalIgnoreCase))
                return true;

            _portName = normalized;
            _handshakeComplete = false;
            _lastError = null;
            SavePreferredPort(normalized);
            _store.Clear();
            _activeConnection?.Cancel();
        }

        return true;
    }

    private static string? NormalizePort(string? portName) =>
        string.IsNullOrWhiteSpace(portName) ? null : portName.Trim();

    private static string PortSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgOpenWeb", "MagnumMonitorPort.txt");

    private string? LoadPreferredPort()
    {
        try { return File.Exists(PortSettingsPath) ? NormalizePort(File.ReadAllText(PortSettingsPath)) : null; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to load the preferred Magnum Monitor port.");
            return null;
        }
    }

    private void SavePreferredPort(string? portName)
    {
        try
        {
            var directory = Path.GetDirectoryName(PortSettingsPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            if (portName is null)
            {
                if (File.Exists(PortSettingsPath)) File.Delete(PortSettingsPath);
            }
            else File.WriteAllText(PortSettingsPath, portName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to save the preferred Magnum Monitor port.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            string? portName;
            CancellationTokenSource? connection = null;
            lock (_sync)
            {
                portName = _portName;
                if (portName is not null)
                {
                    connection = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    _activeConnection = connection;
                }
            }

            if (portName is null || connection is null)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                continue;
            }

            bool connectionCancelled;
            try
            {
                await ReadPortAsync(portName, connection.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (connection.IsCancellationRequested)
            {
                // A user selected another port or disconnected the adapter.
            }
            catch (Exception ex)
            {
                lock (_sync) _lastError = ex.Message;
                _logger.LogWarning(ex, "Magnum Monitor connection on {Port} failed; retrying in {Delay}.",
                    portName, ReconnectDelay);
            }
            finally
            {
                connectionCancelled = connection.IsCancellationRequested;
                lock (_sync)
                {
                    _handshakeComplete = false;
                    if (ReferenceEquals(_activeConnection, connection))
                        _activeConnection = null;
                }
                connection.Dispose();
            }

            if (stoppingToken.IsCancellationRequested)
                break;

            // A port change should take effect immediately; a lost connection is retried
            // more slowly to avoid hammering a missing or unplugged adapter.
            if (!connectionCancelled)
            {
                try { await Task.Delay(ReconnectDelay, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
    }

    private async Task ReadPortAsync(string portName, CancellationToken cancellationToken)
    {
        using var port = new SerialPort(portName, BaudRate, Parity.None, 8, StopBits.One)
        {
            Encoding = new UTF8Encoding(false),
            NewLine = "\n",
            ReadTimeout = 1000,
            WriteTimeout = 1000,
            DtrEnable = false,
            RtsEnable = false
        };

        port.Open();
        _logger.LogInformation("Magnum Monitor adapter opened on {Port}.", portName);
        port.WriteLine("{\"type\":\"hello\",\"device\":\"agopengps\",\"protocol\":1}");

        var handshakeStartedTimestamp = Stopwatch.GetTimestamp();
        var handshakeCompleted = false;
        while (Stopwatch.GetElapsedTime(handshakeStartedTimestamp) < HandshakeTimeout &&
               !cancellationToken.IsCancellationRequested)
        {
            var line = await ReadLineAsync(port, cancellationToken).ConfigureAwait(false);
            if (line is null) continue;
            if (!MagnumTelemetryProtocol.TryParse(line, out var message, out var error))
            {
                _logger.LogDebug("Ignoring invalid Magnum Monitor message during handshake: {Reason}", error);
                continue;
            }

            if (message?.Type == MagnumMessageType.Hello &&
                message.Device == "magnum-monitor" && message.Protocol == 1)
            {
                handshakeCompleted = true;
                lock (_sync)
                {
                    _handshakeComplete = true;
                    _lastError = null;
                }
                _logger.LogInformation("Magnum Monitor handshake completed on {Port}.", portName);
                break;
            }
        }

        if (!handshakeCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Magnum Monitor did not complete its protocol handshake.");
        }

        // Start the watchdog at handshake completion so a silent adapter cannot
        // remain marked connected forever before its first telemetry frame.
        var lastTelemetryTimestamp = Stopwatch.GetTimestamp();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await ReadLineAsync(port, cancellationToken).ConfigureAwait(false);
            if (Stopwatch.GetElapsedTime(lastTelemetryTimestamp) > TimeSpan.FromSeconds(10))
                throw new TimeoutException("Brak telemetrii z adaptera przez ponad 10 sekund.");
            if (line is null) continue;

            if (!MagnumTelemetryProtocol.TryParse(line, out var message, out var error))
            {
                _logger.LogDebug("Ignoring invalid Magnum Monitor message: {Reason}", error);
                continue;
            }

            if (message?.Type == MagnumMessageType.Telemetry && message.Telemetry is not null)
            {
                lastTelemetryTimestamp = Stopwatch.GetTimestamp();
                _store.Add(message.Telemetry);
            }
        }
    }

    private static async Task<string?> ReadLineAsync(SerialPort port, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => port.ReadLine(), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }
}
