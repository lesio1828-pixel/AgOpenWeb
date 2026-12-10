// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO.Pipes;
using System.IO.Ports;
using System.Text;
using System.Text.Json;

namespace MagnumMonitor.Service;

/// <summary>
/// Bridges the ESP32 USB serial stream to the local AgOpenWeb named-pipe client.
/// It does not interpret tractor measurements or issue tractor-control commands.
/// </summary>
internal sealed class MagnumMonitorWorker : BackgroundService
{
    private readonly ILogger<MagnumMonitorWorker> _logger;
    private readonly IConfiguration _configuration;

    public MagnumMonitorWorker(
        ILogger<MagnumMonitorWorker> logger,
        IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            _logger.LogError("Magnum Monitor bridge is Windows-only.");
            return;
        }

        var portName = _configuration["MagnumMonitor:SerialPort"]?.Trim();
        var baudRate = ReadInt("MagnumMonitor:BaudRate", 115200, 1200, 921600);
        var pipeName = _configuration["MagnumMonitor:PipeName"]?.Trim();
        if (string.IsNullOrWhiteSpace(pipeName))
            pipeName = "AgOpenWeb.MagnumMonitor.v1";

        var retrySeconds = ReadInt("MagnumMonitor:ReconnectDelaySeconds", 3, 1, 60);
        var maxLineLength = ReadInt("MagnumMonitor:MaxLineLength", 16384, 256, 16384);

        if (string.IsNullOrWhiteSpace(portName))
        {
            _logger.LogError(
                "No serial port configured. Set MagnumMonitor:SerialPort in appsettings.json; no COM port is assumed.");
            while (!stoppingToken.IsCancellationRequested)
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            return;
        }

        _logger.LogInformation(
            "Magnum Monitor bridge configured for {Port} at {BaudRate} baud; pipe {PipeName}.",
            portName, baudRate, pipeName);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunConnectionAsync(
                    portName, baudRate, pipeName, maxLineLength, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or ArgumentException
                or JsonException)
            {
                _logger.LogWarning(ex, "Magnum Monitor link failed; retrying in {DelaySeconds} seconds.",
                    retrySeconds);
            }

            if (!stoppingToken.IsCancellationRequested)
                await Task.Delay(TimeSpan.FromSeconds(retrySeconds), stoppingToken);
        }
    }

    private async Task RunConnectionAsync(
        string portName,
        int baudRate,
        string pipeName,
        int maxLineLength,
        CancellationToken cancellationToken)
    {
        using var serial = new SerialPort(portName, baudRate)
        {
            NewLine = "\n",
            ReadTimeout = 1000,
            WriteTimeout = 1000,
            DtrEnable = false,
            RtsEnable = false
        };
        serial.Open();

        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.Out,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        _logger.LogInformation("Waiting for AgOpenWeb to connect to pipe {PipeName}.", pipeName);
        await pipe.WaitForConnectionAsync(cancellationToken);

        using var reader = new StreamReader(
            serial.BaseStream,
            new UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);

        string? hello;
        using (var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            helloTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                hello = await ReadBoundedLineAsync(reader, maxLineLength, helloTimeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("Timed out waiting for the ESP32 hello frame.");
            }
        }

        if (hello is null || !IsValidHello(hello))
            throw new InvalidDataException("ESP32 did not provide a valid protocol-v1 hello frame.");

        await WriteLineAsync(pipe, hello, cancellationToken);
        _logger.LogInformation("ESP32 handshake accepted; forwarding telemetry to AgOpenWeb.");

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await ReadBoundedLineAsync(reader, maxLineLength, cancellationToken);
            if (line is null)
                throw new IOException("ESP32 serial stream closed.");

            if (line.Length == 0)
                continue;

            // The AgOpenWeb receiver remains authoritative for telemetry validation,
            // session matching, sequence ordering and measurement parsing.
            await WriteLineAsync(pipe, line, cancellationToken);
        }
    }

    private int ReadInt(string key, int fallback, int min, int max)
    {
        var raw = _configuration[key];
        if (!int.TryParse(raw, out var value) || value < min || value > max)
            return fallback;
        return value;
    }

    private static bool IsValidHello(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && ReadString(root, "type") == "hello"
                && root.TryGetProperty("protocolVersion", out var protocol)
                && protocol.TryGetInt32(out var version)
                && version == 1
                && HasText(root, "deviceId", 128)
                && HasText(root, "firmwareVersion", 64)
                && HasText(root, "sessionId", 128);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool HasText(JsonElement root, string name, int maxLength)
    {
        var value = ReadString(root, name);
        return !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength;
    }

    private static async Task<string?> ReadBoundedLineAsync(
        StreamReader reader,
        int maxLength,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var buffer = new char[1];

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, 1), cancellationToken);
            if (read == 0)
                return builder.Length == 0 ? null : builder.ToString();

            if (buffer[0] == '\n')
                return builder.ToString().TrimEnd('\r');

            if (builder.Length >= maxLength)
                throw new InvalidDataException("ESP32 serial frame exceeds the configured maximum length.");

            builder.Append(buffer[0]);
        }
    }

    private static async Task WriteLineAsync(
        Stream pipe,
        string line,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await pipe.WriteAsync(bytes, cancellationToken);
        await pipe.FlushAsync(cancellationToken);
    }
}
