// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using MagnumMonitor.Service;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "AgOpenWeb Magnum Monitor";
});
builder.Services.AddHostedService<MagnumMonitorWorker>();

await builder.Build().RunAsync();
