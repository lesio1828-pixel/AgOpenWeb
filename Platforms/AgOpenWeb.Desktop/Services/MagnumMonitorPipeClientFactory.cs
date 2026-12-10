// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using System.IO.Pipes;
using AgOpenWeb.Services.Magnum;

namespace AgOpenWeb.Desktop.Services;

/// <summary>
/// Opens the local Magnum Monitor IPC pipe. The shared receiver remains platform-neutral;
/// only this Desktop adapter knows about Windows named pipes.
/// </summary>
internal sealed class MagnumMonitorPipeClientFactory
{
    internal const string DefaultPipeName = "AgOpenWeb.MagnumMonitor.v1";

    private readonly string _pipeName;

    public MagnumMonitorPipeClientFactory(string? pipeName = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
    }

    public MagnumMonitorClient CreateClient() =>
        new(OpenStreamAsync, retryDelay: TimeSpan.FromSeconds(2));

    private async Task<Stream> OpenStreamAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(
            serverName: ".",
            pipeName: _pipeName,
            direction: PipeDirection.In,
            options: PipeOptions.Asynchronous);

        try
        {
            await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
