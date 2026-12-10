// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AgOpenWeb.Services;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Headland;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using AgOpenWeb.Services.Tool;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Logging;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.Tram;
using AgOpenWeb.ViewModels;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Desktop.Services;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.Services.Magnum;

namespace AgOpenWeb.Desktop.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAgOpenWebServices(this IServiceCollection services)
    {
        // Configure structured logging
        services.AddLogging(builder =>
        {
            builder.AddConsole();
            builder.AddDebug();
            builder.AddProvider(new InMemoryLoggerProvider());
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        // The services every head registers the same way (BackendServices, in Shared); what
        // follows is this platform's own.
        services.AddBackendServices();

        services.AddSingleton<ILocalNetworkInfoProvider, SystemLocalNetworkInfoProvider>();
        // One watcher for network changes; UDP, NTRIP and the bug report outbox subscribe (#385).
        services.AddSingleton<AgOpenWeb.Services.Network.INetworkWatcher, AgOpenWeb.Services.Network.NetworkWatcher>();

        // ISOBUS virtual terminal for the VT card; not registered while it is switched off
        // (FeatureSwitches): no terminal, no gateway browsing, and the cards never show.
        if (AgOpenWeb.Models.FeatureSwitches.VirtualTerminal)
            services.AddSingleton<IVirtualTerminalService, AgOpenWeb.VirtualTerminal.VirtualTerminalService>();

        // Battery service — per-platform reader (Windows P/Invoke, macOS pmset,
        // Linux /sys/class/power_supply). Reports Unavailable on machines with
        // no battery so the strip icon hides itself.
        services.AddSingleton<IBatteryService, AgOpenWeb.Desktop.Services.DesktopBatteryService>();

        // Magnum Monitor is an optional, read-only Windows named-pipe telemetry source.
        // Keep the pipe implementation in the Desktop head; shared services stay portable.
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<AgOpenWeb.Desktop.Services.MagnumMonitorPipeClientFactory>();
            services.AddSingleton(sp =>
                sp.GetRequiredService<AgOpenWeb.Desktop.Services.MagnumMonitorPipeClientFactory>()
                    .CreateClient());
            services.AddSingleton<IMagnumMonitorService>(sp =>
                sp.GetRequiredService<MagnumMonitorClient>());
            services.AddHostedService<AgOpenWeb.Desktop.Services.MagnumMonitorHostedService>();
        }

        return services;
    }

    /// <summary>
    /// Wire up services that need cross-references after the container is built.
    /// Call this after building the service provider.
    /// </summary>
    public static void WireUpServices(this IServiceProvider serviceProvider)
    {
        // Wire AutoSteerService into UdpCommunicationService for zero-copy GPS processing
        var udpService = serviceProvider.GetRequiredService<IUdpCommunicationService>() as UdpCommunicationService;
        var autoSteerService = serviceProvider.GetRequiredService<IAutoSteerService>();

        udpService?.SetAutoSteerService(autoSteerService);
    }
}
