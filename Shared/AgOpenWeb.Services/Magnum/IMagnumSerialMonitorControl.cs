// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Services.Magnum;

/// <summary>Desktop-only control surface for selecting the USB serial adapter.</summary>
public interface IMagnumSerialMonitorControl
{
    IReadOnlyList<string> GetAvailablePorts();
    string? SelectedPort { get; }
    bool IsConnected { get; }
    string? LastError { get; }
    bool TrySelectPort(string? portName, out string? error);
}
