// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Services.Magnum;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Desktop.Services;

/// <summary>Starts and stops the Magnum Monitor IPC receiver with the Desktop host.</summary>
internal sealed class MagnumMonitorHostedService : IHostedService
{
    private readonly MagnumMonitorClient _client;
    private readonly ILogger<MagnumMonitorHostedService> _logger;

    public MagnumMonitorHostedService(
        MagnumMonitorClient client,
        ILogger<MagnumMonitorHostedService> logger)
    {
        _client = client;
        _logger = logger;
        _client.SnapshotUpdated += OnSnapshotUpdated;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting Magnum Monitor named-pipe receiver.");
        return _client.StartAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping Magnum Monitor named-pipe receiver.");
        await _client.StopAsync(cancellationToken).ConfigureAwait(false);
        _client.SnapshotUpdated -= OnSnapshotUpdated;
    }

    private void OnSnapshotUpdated(AgOpenWeb.Models.Magnum.MagnumSnapshot snapshot)
    {
        if (snapshot.ConnectionState == AgOpenWeb.Models.Magnum.MagnumConnectionState.Disconnected)
            _logger.LogWarning("Magnum Monitor pipe disconnected.");
        else
            _logger.LogDebug("Magnum Monitor telemetry received (sequence {Sequence}).", snapshot.Sequence);
    }
}
