// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO.Ports;
using System.Text;
using AgOpenWeb.Services.Magnum;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Desktop.Services;

/// <summary>
/// Optional USB serial adapter for Magnum Monitor. The port is deliberately explicit:
/// set AGOPENWEB_MAGNUM_PORT (for example COM4) rather than probing/opening arbitrary ports.
/// Wire format: newline-delimited JSON, 115200 baud, 8N1.
/// </summary>
internal sealed class MagnumSerialMonitorService : BackgroundService
{
    private const int BaudRate = 115200;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(8);

    private readonly MagnumTelemetryStore _store;
    private readonly ILogger<MagnumSerialMonitorService> _logger;
    private readonly string? _portName;

    public MagnumSerialMonitorService(
        MagnumTelemetryStore store,
        ILogger<MagnumSerialMonitorService> logger)
    {
        _store = store;
        _logger = logger;
        _portName = Environment.GetEnvironmentVariable("AGOPENWEB_MAGNUM_PORT");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(_portName))
        {
            _logger.LogInformation(
                "Magnum Monitor USB adapter is disabled. Set AGOPENWEB_MAGNUM_PORT to the adapter COM port to enable it.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReadPortAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Magnum Monitor connection on {Port} failed; retrying in {Delay}.",
                    _portName, ReconnectDelay);
            }

            try
            {
                await Task.Delay(ReconnectDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task ReadPortAsync(CancellationToken cancellationToken)
    {
        using var port = new SerialPort(_portName!, BaudRate, Parity.None, 8, StopBits.One)
        {
            Encoding = new UTF8Encoding(false),
            NewLine = "\n",
            ReadTimeout = 1000,
            WriteTimeout = 1000,
            DtrEnable = true
        };

        port.Open();
        _logger.LogInformation("Magnum Monitor adapter opened on {Port}.", _portName);

        port.WriteLine("{\"type\":\"hello\",\"device\":\"agopengps\",\"protocol\":1}");

        var deadline = DateTimeOffset.UtcNow + HandshakeTimeout;
        var handshakeCompleted = false;
        while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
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
                _logger.LogInformation("Magnum Monitor handshake completed on {Port}.", _portName);
                break;
            }
        }

        if (!handshakeCompleted)
            throw new TimeoutException("Magnum Monitor did not complete its protocol handshake.");

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await ReadLineAsync(port, cancellationToken).ConfigureAwait(false);
            if (line is null) continue;

            if (!MagnumTelemetryProtocol.TryParse(line, out var message, out var error))
            {
                _logger.LogDebug("Ignoring invalid Magnum Monitor message: {Reason}", error);
                continue;
            }

            if (message?.Type == MagnumMessageType.Telemetry && message.Telemetry is not null)
                _store.Add(message.Telemetry);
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
