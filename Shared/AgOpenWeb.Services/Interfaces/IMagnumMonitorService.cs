// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models.Magnum;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Read-only bridge from the independent Magnum Monitor process into AgOpenWeb.
/// The implementation owns the IPC connection; UI code consumes snapshots only.
/// </summary>
public interface IMagnumMonitorService
{
    /// <summary>The most recently accepted snapshot, or null before the first valid packet.</summary>
    MagnumSnapshot? CurrentSnapshot { get; }

    /// <summary>Raised after a complete, validated snapshot has been accepted.</summary>
    event Action<MagnumSnapshot>? SnapshotUpdated;

    /// <summary>True while the IPC client is running.</summary>
    bool IsRunning { get; }

    /// <summary>Start listening for the Magnum Monitor service.</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>Stop listening and release the IPC connection.</summary>
    Task StopAsync(CancellationToken cancellationToken = default);
}
