// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// Embeds a minimal web host inside the running app and streams the map feed over a
// raw binary WebSocket (no SignalR). The host passes in the live ApplicationState
// (the DI singleton the pipeline writes to) and the other services it needs.
//
// The transport is SimpleWebServer (a pure-BCL TcpListener host), NOT Kestrel:
// ASP.NET Core has no iOS runtime pack (publish fails with NETSDK1082), so Kestrel
// can't ship on iOS. SimpleWebServer runs anywhere .NET runs, including under iOS
// AOT. The hub, WireCodec, and projectors are transport-agnostic and unchanged —
// only this host's shell swapped from a Kestrel WebApplication to SimpleWebServer,
// and the ASP.NET DI container to direct construction.

using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using SkiaSharp;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;

namespace AgOpenWeb.RemoteServer;

public sealed class RemoteServerHost
{
    private SimpleWebServer? _server;
    private WebSocketHub? _ws;
    private MapBroadcaster? _broadcaster;

    /// <summary>The TCP port the server is bound on (set by StartAsync). For the launcher
    /// UI's "browse to …" readout.</summary>
    public int Port { get; private set; } = 5174;

    /// <summary>Number of connected browser clients — drives the launcher's live status.</summary>
    public int ClientCount => _ws?.ClientCount ?? 0;

    /// <summary>How each browser draws the map, for the bug report dump's <c>system_info.txt</c>.</summary>
    public string ClientDiagnosticsSummary() => _ws?.DiagnosticsSummary() ?? "";

    /// <summary>The 10 Hz broadcaster (null before <see cref="StartAsync"/>).</summary>
    public MapBroadcaster? Broadcaster => _broadcaster;

    /// <summary>False (set before <see cref="StartAsync"/>): the 10 Hz loop stays off and
    /// nothing is broadcast until <see cref="MapBroadcaster.BroadcastOnceAsync"/> is called.
    /// The host-loop budget (HostLoopBudgetTests) runs the ticks itself to count their cost.</summary>
    public bool BroadcastLoop { get; set; } = true;

    /// <summary>
    /// Broadcast a one-shot alert sound to every connected client. The host never
    /// plays audio itself (it may be a headless box with no speaker); the operator's
    /// device plays the .wav. No-op before the server has started or with no clients.
    /// </summary>
    public void PlaySound(AgOpenWeb.Services.Interfaces.SoundEffect effect)
        => _ = _ws?.BroadcastAsync(WireCodec.EncodeSound((byte)effect));

    /// <summary>Send the Config frame again on the next tick even if nothing changed, so a
    /// box holding a refused value shows the one that was kept.</summary>
    public void ResendConfig() => _broadcaster?.ResendConfig();

    /// <summary>Broadcast a one-shot notification (a refusal or failure, #109) to every
    /// connected client.</summary>
    public void ShowToast(string message)
        => _ = _ws?.BroadcastAsync(WireCodec.EncodeToast(message));

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _heldToasts = new();

    /// <summary>As <see cref="ShowToast"/>, but kept for the first screen that connects when none
    /// is (a profile with a refused setting read at startup, #1098): the operator is told once.</summary>
    public void ShowToastOrHold(string message)
    {
        if (ClientCount > 0) ShowToast(message);
        else _heldToasts.Enqueue(message);
    }

    private IReadOnlyList<byte[]> TakeHeldToasts()
    {
        var frames = new List<byte[]>();
        while (_heldToasts.TryDequeue(out var message)) frames.Add(WireCodec.EncodeToast(message));
        return frames;
    }

    /// <summary>List the Import folder for the pickers, in the background (<c>import.scan</c>);
    /// a new listing goes out in the next FieldOps frame.</summary>
    public void RequestImportScan() => _broadcaster?.Projector.ImportScan.Request();

    /// <summary>Broadcast a module hardware message (PGN 221, #110).</summary>
    public void ShowHardwareMessage(string text, int seconds, bool warning)
        => _ = _ws?.BroadcastAsync(WireCodec.EncodeHardwareMessage(text, seconds, warning));

    /// <summary>The VT card's frames for a client that just connected: its link state, the
    /// pictures and the latest screen. Empty when the build has no terminal.</summary>
    public Func<IReadOnlyList<byte[]>>? VtSeedProvider
    {
        get => _broadcaster?.VtSeedProvider;
        set { _vtSeedProvider = value; if (_broadcaster is not null) _broadcaster.VtSeedProvider = value; }
    }
    private Func<IReadOnlyList<byte[]>>? _vtSeedProvider;

    /// <summary>The VT card's frames to send since the last broadcast tick, in order (drained:
    /// each call returns them once). Null or empty when there are none.</summary>
    public Func<IReadOnlyList<byte[]>?>? VtFramesProvider
    {
        get => _broadcaster?.VtFramesProvider;
        set { _vtFramesProvider = value; if (_broadcaster is not null) _broadcaster.VtFramesProvider = value; }
    }
    private Func<IReadOnlyList<byte[]>?>? _vtFramesProvider;

    /// <summary>Broadcast the Drive In pick list (#109). The browser that pressed Drive In
    /// shows it.</summary>
    public void ShowDrivePick(IReadOnlyList<FieldEntryDto> fields)
        => _ = _ws?.BroadcastAsync(WireCodec.EncodeDrivePick(fields));

    /// <summary>Host-supplied projector for the pending confirm/error dialog (#109).
    /// Read every broadcast tick. Set after <see cref="StartAsync"/>.</summary>
    public Func<PromptDto?>? PromptProvider
    {
        get => _broadcaster?.PromptProvider;
        set { _promptProvider = value; if (_broadcaster is not null) _broadcaster.PromptProvider = value; }
    }
    private Func<PromptDto?>? _promptProvider;

    // Satellite tile fetch (Phase MT — Draw boundary on map). Keyless Bing aerial
    // tiles via the Virtual Earth quadkey endpoint (same source as native's
    // BoundaryMapDialog). Proxied through the host so the browser draws them into the
    // CanvasKit map without CORS taint; cached in memory.
    private static readonly System.Net.Http.HttpClient _tileHttp =
        new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _tileCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _geoportalOrthoTileCache = new();

    /// <summary>Fetches a GUGiK standard orthophoto WMTS tile in EPSG:3857.</summary>
    internal static async System.Threading.Tasks.Task<byte[]?> FetchGeoportalOrthoTileAsync(int z, int x, int y)
    {
        string key = $"{z}/{x}/{y}";
        if (_geoportalOrthoTileCache.TryGetValue(key, out var cached)) return cached;
        try
        {
            string url = "https://mapy.geoportal.gov.pl/wss/service/PZGIK/ORTO/WMTS/StandardResolution"
                + "?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0"
                + "&LAYER=ORTOFOTOMAPA&STYLE=default&FORMAT=image/jpeg"
                + "&TILEMATRIXSET=EPSG:3857"
                + $"&TILEMATRIX=EPSG:3857:{z}&TILEROW={y}&TILECOL={x}";
            using var response = await _tileHttp.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (bytes.Length < 100 || !bytes.AsSpan(0, 2).SequenceEqual(new byte[] { 0xFF, 0xD8 }))
                return null; // Reject WMTS XML exception documents instead of caching them as images.
            if (_geoportalOrthoTileCache.Count > 1024) _geoportalOrthoTileCache.Clear();
            _geoportalOrthoTileCache[key] = bytes;
            return bytes;
        }
        catch { return null; }
    }

    /// <summary>What Bing said about one tile.</summary>
    internal enum TileReply { Tile, NoTile, Failed }

    // MD5 of the 1033-byte "no imagery" JPEG Bing serves (HTTP 200) where it has no tile,
    // in case a reply ignores &n=z (which asks for an empty body instead).
    private const string PlaceholderTileMd5 = "C13269481C73DE6E18589F9FBC3BDF7E";

    /// <summary>
    /// Sort a tile reply. Bing answers a missing tile with 200 plus <c>X-VE-Tile-Info: no-tile</c>
    /// and an empty body (or the placeholder JPEG). Anything that isn't a 200 is a failure
    /// (rate limit, gateway, a weak cab link) — worth asking again, never "no tile".
    /// </summary>
    internal static TileReply ClassifyTileReply(bool success, bool noTileHeader, byte[]? body)
    {
        if (!success || body is null) return TileReply.Failed;
        if (noTileHeader || body.Length == 0) return TileReply.NoTile;
        return Convert.ToHexString(MD5.HashData(body)) == PlaceholderTileMd5 ? TileReply.NoTile : TileReply.Tile;
    }

    /// <summary>A Bing aerial tile, or null where Bing has none or the fetch failed.</summary>
    public static async System.Threading.Tasks.Task<byte[]?> FetchSatTileAsync(string quadkey) =>
        (await FetchSatTileReplyAsync(quadkey).ConfigureAwait(false)).Bytes;

    /// <summary>
    /// Fetch a Bing aerial tile through the cache. Tiles and "no tile" answers are cached
    /// ("no tile" as an empty entry); failures are not, so the next request tries again.
    /// </summary>
    internal static async System.Threading.Tasks.Task<(TileReply Reply, byte[]? Bytes)> FetchSatTileReplyAsync(string quadkey)
    {
        if (_tileCache.TryGetValue(quadkey, out var cached))
            return cached.Length == 0 ? (TileReply.NoTile, null) : (TileReply.Tile, cached);
        TileReply reply;
        byte[]? bytes = null;
        try
        {
            using var response = await _tileHttp.GetAsync(
                $"https://ecn.t0.tiles.virtualearth.net/tiles/a{quadkey}.jpeg?g=587&n=z").ConfigureAwait(false);
            bool noTile = response.Headers.TryGetValues("X-VE-Tile-Info", out var info)
                && info.Any(v => v.Equals("no-tile", StringComparison.OrdinalIgnoreCase));
            if (response.IsSuccessStatusCode)
                bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            reply = ClassifyTileReply(response.IsSuccessStatusCode, noTile, bytes);
        }
        catch { return (TileReply.Failed, null); }
        if (reply == TileReply.Failed) return (reply, null);
        if (_tileCache.Count > 1024) _tileCache.Clear();
        _tileCache[quadkey] = reply == TileReply.Tile ? bytes! : Array.Empty<byte>();
        return reply == TileReply.Tile ? (reply, bytes) : (reply, null);
    }

    /// <summary>Host-supplied projector for the live Steer Wizard — returns a WizardDto
    /// while the remote wizard is open, else null. Read every broadcast tick. Set after
    /// <see cref="StartAsync"/> (it needs the MainWindow VM).</summary>
    public Func<WizardDto?>? WizardProvider
    {
        get => _broadcaster?.WizardProvider;
        set { _wizardProvider = value; if (_broadcaster is not null) _broadcaster.WizardProvider = value; }
    }
    private Func<WizardDto?>? _wizardProvider;

    /// <summary>Host-supplied projector for the Recorded Path panel (VM-owned UI state).
    /// Read every broadcast tick, re-sent on change. Set after <see cref="StartAsync"/>.</summary>
    public Func<RecordedPathDto?>? RecordedPathProvider
    {
        get => _broadcaster?.RecordedPathProvider;
        set { _recordedPathProvider = value; if (_broadcaster is not null) _broadcaster.RecordedPathProvider = value; }
    }
    private Func<RecordedPathDto?>? _recordedPathProvider;

    /// <summary>Host-supplied projector for the Boundary panel (menu list + drive-around
    /// recording). Read every broadcast tick, re-sent on change. Set after StartAsync.</summary>
    public Func<BoundaryDto?>? BoundaryProvider
    {
        get => _broadcaster?.BoundaryProvider;
        set { _boundaryProvider = value; if (_broadcaster is not null) _broadcaster.BoundaryProvider = value; }
    }
    private Func<BoundaryDto?>? _boundaryProvider;

    /// <summary>Host-supplied persisted web-camera view (pitch radians, zoom px/m).
    /// Read once per connection and sent in the seed so the client restores its last
    /// tilt+zoom (issue #35). Set after <see cref="StartAsync"/>.</summary>
    public Func<(double Pitch, double Zoom, int CameraMode)?>? ViewPrefsProvider
    {
        get => _broadcaster?.ViewPrefsProvider;
        set { _viewPrefsProvider = value; if (_broadcaster is not null) _broadcaster.ViewPrefsProvider = value; }
    }
    private Func<(double Pitch, double Zoom, int CameraMode)?>? _viewPrefsProvider;

    /// <summary>Host-supplied projector for the Field Builder Headland-tab segment list
    /// (VM-owned, rides the Scene frame). Set after <see cref="StartAsync"/>.</summary>
    /// <summary>Heading chart source: GPS fix-to-fix and IMU-corrected heading (#111).</summary>
    public Func<(double Gps, double Imu)>? HeadingChartProvider
    {
        get => _broadcaster?.Projector.HeadingChartProvider;
        set { _headingChartProvider = value; if (_broadcaster is not null) _broadcaster.Projector.HeadingChartProvider = value; }
    }
    private Func<(double Gps, double Imu)>? _headingChartProvider;

    /// <summary>GPS source for the status frame: sentence type and whether Dual GPS is
    /// on without a dual-antenna heading (#157).</summary>
    public Func<(string Sentence, bool DualHeadingMissing)>? GpsSourceProvider
    {
        get => _broadcaster?.Projector.GpsSourceProvider;
        set { _gpsSourceProvider = value; if (_broadcaster is not null) _broadcaster.Projector.GpsSourceProvider = value; }
    }
    private Func<(string Sentence, bool DualHeadingMissing)>? _gpsSourceProvider;

    /// <summary>The ISOBUS task controller's heartbeat for the status frame (#312); null
    /// while none is heard.</summary>
    public Func<IsobusDto?>? IsobusProvider
    {
        get => _broadcaster?.Projector.IsobusProvider;
        set { _isobusProvider = value; if (_broadcaster is not null) _broadcaster.Projector.IsobusProvider = value; }
    }
    private Func<IsobusDto?>? _isobusProvider;

    /// <summary>The field data card's numbers for the status frame (#321); null with no
    /// field open.</summary>
    public Func<FieldDataDto?>? FieldDataProvider
    {
        get => _broadcaster?.Projector.FieldDataProvider;
        set { _fieldDataProvider = value; if (_broadcaster is not null) _broadcaster.Projector.FieldDataProvider = value; }
    }
    private Func<FieldDataDto?>? _fieldDataProvider;

    /// <summary>GPS values for the System Data card (Network IO → GPS).</summary>
    public Func<SystemDataDto?>? SystemDataProvider
    {
        get => _broadcaster?.Projector.SystemDataProvider;
        set { _systemDataProvider = value; if (_broadcaster is not null) _broadcaster.Projector.SystemDataProvider = value; }
    }
    private Func<SystemDataDto?>? _systemDataProvider;

    /// <summary>How each stream from the modules arrives (gaps, bursts).</summary>
    public Func<IReadOnlyList<DataStreamDto>?>? DataQualityProvider
    {
        get => _broadcaster?.Projector.DataQualityProvider;
        set { _dataQualityProvider = value; if (_broadcaster is not null) _broadcaster.Projector.DataQualityProvider = value; }
    }
    private Func<IReadOnlyList<DataStreamDto>?>? _dataQualityProvider;

    /// <summary>The control loop's delivered rate, its target and its worst gap in the last
    /// second (Hz, Hz, ms): the dev overlay's TICK readout and the bug report dump.</summary>
    public Func<(double Hz, double TargetHz, double WorstMs, bool Stalled)>? ControlLoopProvider
    {
        get => _broadcaster?.Projector.ControlLoopProvider;
        set { _controlLoopProvider = value; if (_broadcaster is not null) _broadcaster.Projector.ControlLoopProvider = value; }
    }
    private Func<(double Hz, double TargetHz, double WorstMs, bool Stalled)>? _controlLoopProvider;

    public Func<IReadOnlyList<HeadlandSegInfoDto>>? HeadlandSegsProvider
    {
        get => _broadcaster?.Projector.HeadlandSegsProvider;
        set { _headlandSegsProvider = value; if (_broadcaster is not null) _broadcaster.Projector.HeadlandSegsProvider = value; }
    }
    private Func<IReadOnlyList<HeadlandSegInfoDto>>? _headlandSegsProvider;

    public Func<bool>? HeadlandCanUndoProvider
    {
        get => _broadcaster?.Projector.HeadlandCanUndoProvider;
        set { _headlandCanUndoProvider = value; if (_broadcaster is not null) _broadcaster.Projector.HeadlandCanUndoProvider = value; }
    }
    private Func<bool>? _headlandCanUndoProvider;

    /// <summary>Host-supplied projector for the generated tram lines (rides the Scene frame).
    /// Set after <see cref="StartAsync"/>.</summary>
    public Func<IReadOnlyList<IReadOnlyList<Vec2Dto>>>? TramLinesProvider
    {
        get => _broadcaster?.Projector.TramLinesProvider;
        set { _tramLinesProvider = value; if (_broadcaster is not null) _broadcaster.Projector.TramLinesProvider = value; }
    }
    private Func<IReadOnlyList<IReadOnlyList<Vec2Dto>>>? _tramLinesProvider;

    /// <summary>
    /// Host-supplied handler for client commands (command id → action). Invoked
    /// off the UI thread; the host marshals known ids to the UI thread and ignores
    /// the rest (the allowlist is the safety boundary). Safe to set before or
    /// after <see cref="StartAsync"/>.
    /// </summary>
    public Action<string, string>? CommandHandler
    {
        get => _ws?.CommandHandler;
        set { _commandHandler = value; if (_ws is not null) _ws.CommandHandler = value; }
    }
    private Action<string, string>? _commandHandler;

    /// <summary>Lines for the app's log about the browsers: arriving, leaving and why, a deadman
    /// with the state of the link, what each page saw of itself (<see cref="WebSocketHub.Log"/>).
    /// Set before <see cref="StartAsync"/>, so the first browser is logged too.</summary>
    public Action<string>? BrowserLog { get; set; }

    /// <summary>True for a command id that needs control — honored only while the
    /// sending client holds fresh control authority.</summary>
    public Func<string, bool>? IsRestrictedCommand
    {
        get => _ws?.IsRestrictedCommand;
        set { _isRestricted = value; if (_ws is not null) _ws.IsRestrictedCommand = value; }
    }
    private Func<string, bool>? _isRestricted;

    /// <summary>Raised (off the UI thread) when actuation authority is taken/lost —
    /// (held, holderName). The host drives the native "remote control active" banner.</summary>
    public Action<bool, string>? AuthorityChangedHandler { get; set; }

    private ControlAuthority? _authority;

    /// <summary>The work a screen lost by accident left on has ended (ControlLossGrace): its kept seat is free for
    /// any screen (<see cref="ControlAuthority.FreeKeptSeat"/>).</summary>
    public void FreeKeptSeat() => _authority?.FreeKeptSeat();

    /// <summary>Raised when authority is lost involuntarily (disconnect / deadman).
    /// The host reverts what the remote actuated (Phase 3). Arg = reason.</summary>
    public Action<string>? FailsafeHandler { get; set; }

    /// <param name="state">The live DI ApplicationState the app/pipeline updates.</param>
    /// <param name="port">Bound on 0.0.0.0 so LAN clients (tablets) can connect.</param>
    public async Task StartAsync(ApplicationState state, ICoverageMapService coverage,
        ISectionControlService sections, IToolPositionService tool,
        AgOpenWeb.Models.Configuration.ConfigurationStore config,
        IJobService jobs, IConfigurationService configService, IAutoSteerService autoSteer,
        ISmartWasCalibrationService smartWas, IUdpCommunicationService udp,
        INtripProfileService ntripProfiles, IFieldService fields, ISettingsService settings,
        IVehicleProfileService vehicleProfiles, IPersistentStateService persist,
        INtripClientService? ntrip = null, int port = 5174)
    {
        Port = port;

        // Direct construction — no ASP.NET DI container. (The old Kestrel host
        // registered these as singletons and resolved them; the ctors are unchanged,
        // the mapping is 1:1.)
        var authority = _authority = new ControlAuthority();
        var sceneProjector = new SceneProjector(state, sections, tool, config, coverage, jobs,
            configService, autoSteer, smartWas, udp, ntripProfiles, fields, settings,
            vehicleProfiles, persist, ntrip);
        var coverageProjector = new CoverageProjector(coverage);
        _ws = new WebSocketHub(authority) { Log = BrowserLog };
        _broadcaster = new MapBroadcaster(_ws, sceneProjector, coverage, coverageProjector, authority);

        // Hook the WS hub for inbound commands + apply any providers/handlers set
        // before start (identical wiring to the old host).
        _ws.CommandHandler = _commandHandler;
        _ws.IsRestrictedCommand = _isRestricted;
        _ws.CommandAccepted = sceneProjector.OnCommand;
        _broadcaster.WizardProvider = _wizardProvider;
        _broadcaster.PromptProvider = _promptProvider;
        _broadcaster.VtSeedProvider = _vtSeedProvider;
        _broadcaster.HeldToastsProvider = TakeHeldToasts;
        _broadcaster.VtFramesProvider = _vtFramesProvider;
        _broadcaster.RecordedPathProvider = _recordedPathProvider;
        _broadcaster.BoundaryProvider = _boundaryProvider;
        _broadcaster.ViewPrefsProvider = _viewPrefsProvider;
        _broadcaster.Projector.HeadlandSegsProvider = _headlandSegsProvider;
        _broadcaster.Projector.HeadlandCanUndoProvider = _headlandCanUndoProvider;
        _broadcaster.Projector.HeadingChartProvider = _headingChartProvider;
        _broadcaster.Projector.GpsSourceProvider = _gpsSourceProvider;
        _broadcaster.Projector.IsobusProvider = _isobusProvider;
        _broadcaster.Projector.FieldDataProvider = _fieldDataProvider;
        _broadcaster.Projector.SystemDataProvider = _systemDataProvider;
        _broadcaster.Projector.DataQualityProvider = _dataQualityProvider;
        _broadcaster.Projector.ControlLoopProvider = _controlLoopProvider;
        _broadcaster.Projector.TramLinesProvider = _tramLinesProvider;

        // Control authority → broadcast state to clients + drive the native banner;
        // involuntary loss → failsafe.
        authority.Changed += st =>
        {
            _ = _ws.BroadcastAsync(WireCodec.EncodeControlState(st));
            AuthorityChangedHandler?.Invoke(st.Held, st.HolderName);
        };
        authority.Revoked += reason => FailsafeHandler?.Invoke(reason);
        // The seat kept for a lost screen is free: tell the screens, so one may take it (not a change of holder).
        authority.SeatFreed += st => _ = _ws.BroadcastAsync(WireCodec.EncodeControlState(st));

        // A command from a screen without control is dropped (#397). Tell that screen, and
        // send the settings again so a box edited there shows the host's value, not the
        // one typed (an edit on an observer looked saved).
        _ws.CommandRefused = (conn, id, tell) =>
        {
            if (id == "config.set") _broadcaster.ResendConfig();
            if (tell)
                _ws.SendTo(conn, WireCodec.EncodeToast(authority.Snapshot().Held
                    ? "This screen is view only: another screen has control"
                    : "This screen has no control: nothing was changed"));
        };

        var server = new SimpleWebServer(port);


        // ULDK parcel lookup: convert the map tap to WGS84, fetch the parcel outer ring,
        // then return local E/N points for the existing boundary.fromMapPoints command.
        server.MapPost("/api/geoportal/identify", 256, async req =>
        {
            try
            {
                using var doc = JsonDocument.Parse(req.Body);
                // A request may identify a parcel either from a map tap (local E/N)
                // or from the live GPS fix (WGS84 latitude/longitude).
                double gpsLat = 0, gpsLon = 0;
                bool hasGps = doc.RootElement.TryGetProperty("lat", out var latEl)
                    && doc.RootElement.TryGetProperty("lon", out var lonEl)
                    && latEl.TryGetDouble(out gpsLat) && lonEl.TryGetDouble(out gpsLon)
                    && double.IsFinite(gpsLat) && double.IsFinite(gpsLon)
                    && Math.Abs(gpsLat) <= 90 && Math.Abs(gpsLon) <= 180;
                double e = 0, n = 0;
                if (!hasGps && (!doc.RootElement.TryGetProperty("e", out var ev)
                    || !doc.RootElement.TryGetProperty("n", out var nv)
                    || !ev.TryGetDouble(out e) || !nv.TryGetDouble(out n)
                    || !double.IsFinite(e) || !double.IsFinite(n)
                    || Math.Abs(e) > 100000 || Math.Abs(n) > 100000))
                    return GeoportalError(400, "Invalid map or GPS position");

                const double geoportalOriginLat = 52.7568;
                const double geoportalOriginLon = 22.1236;
                var fieldOriginValid = double.IsFinite(state.Field.OriginLatitude)
                    && double.IsFinite(state.Field.OriginLongitude)
                    && state.Field.OriginLatitude >= 49.0 && state.Field.OriginLatitude <= 55.0
                    && state.Field.OriginLongitude >= 14.0 && state.Field.OriginLongitude <= 24.0;
                // The browser map uses the origin published by SceneProjector. Do not
                // reuse state.Field.LocalPlane here: it can be stale or have a different
                // origin from the one used to render the map, sending the tap to another
                // country/parcel. Build one zero-drift plane from the exact map origin and
                // use it for BOTH map-tap conversion and returned boundary coordinates.
                var mapOrigin = new AgOpenWeb.Models.Wgs84(
                    fieldOriginValid ? state.Field.OriginLatitude : geoportalOriginLat,
                    fieldOriginValid ? state.Field.OriginLongitude : geoportalOriginLon);
                var mapTapPlane = new AgOpenWeb.Models.LocalPlane(
                    mapOrigin, new AgOpenWeb.Models.SharedFieldProperties());
                var plane = mapTapPlane;
                var tap = hasGps
                    ? new Wgs84(gpsLat, gpsLon)
                    : mapTapPlane.ConvertGeoCoordToWgs84(new GeoCoord(n, e));
                // ULDK's cadastral geometry is returned in EPSG:2180 (PUWG 1992),
                // even when the query point is supplied in EPSG:4326. Query in the
                // service's native CRS and explicitly parse/transform the returned
                // geometry instead of treating metre coordinates as longitude/latitude.
                var queryPoint = Wgs84ToPuwg1992(tap.Latitude, tap.Longitude);
                string coordinates = queryPoint.Easting.ToString("R", CultureInfo.InvariantCulture) + ","
                    + queryPoint.Northing.ToString("R", CultureInfo.InvariantCulture);
                async Task<string> FetchUldk(string xy)
                {
                    string url = "https://uldk.gugik.gov.pl/?request=GetParcelByXY&xy="
                        + Uri.EscapeDataString(xy + ",2180") + "&srid=2180&result=geom_wkt";
                    using var response = await _uldkHttp.GetAsync(url).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException("ULDK service returned HTTP " + (int)response.StatusCode);
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
                List<(double X, double Y)> ring = new();
                var failures = new List<string>(1);
                string body;
                try
                {
                    body = await FetchUldk(coordinates).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    failures.Add(coordinates + " => " + ex.Message);
                    body = string.Empty;
                }
                if (body.Length > 0)
                {

                    var lines = body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0 || !int.TryParse(lines[0].Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int status))
                    {
                        string responseText = body.Trim().Replace('\r', ' ').Replace('\n', ' ');
                        if (responseText.Length > 180) responseText = responseText[..180];
                        failures.Add(coordinates + " => unrecognized response: " + responseText);
                        continue;
                    }
                    if (status != 0)
                    {
                        string detail = string.Join(" ", lines.Skip(1)).Trim();
                        if (detail.Length > 120) detail = detail[..120];
                        failures.Add(coordinates + " => status " + status.ToString(CultureInfo.InvariantCulture)
                            + (detail.Length > 0 ? ": " + detail : string.Empty));
                        continue;
                    }
                    if (lines.Length < 2)
                    {
                        failures.Add(coordinates + " => status 0, geometry missing");
                        continue;
                    }

                    var candidateRing = ParseUldkOuterRing(string.Join(" ", lines.Skip(1)));
                    if (candidateRing.Count < 3)
                        failures.Add(coordinates + " => invalid EPSG:2180 parcel geometry");
                    else
                        ring = candidateRing;
                }
                if (ring.Count < 3)
                {
                    string detail = string.Join("; ", failures);
                    if (detail.Length > 420) detail = detail[..420];
                    bool notFound = body.StartsWith("-1", StringComparison.Ordinal);
                    return GeoportalError(notFound ? 404 : 502,
                        "ULDK EPSG:2180 lookup failed: " + detail);
                }

                var points = ring.Select(p =>
                {
                    var wgs84 = Puwg1992ToWgs84(p.X, p.Y);
                    var local = plane.ConvertWgs84ToGeoCoord(new Wgs84(wgs84.Latitude, wgs84.Longitude));
                    return new { e = local.Easting, n = local.Northing };
                }).ToList();
                if (points.Count > 2500)
                    points = Enumerable.Range(0, 2500).Select(i => points[i * points.Count / 2500]).ToList();
                return SimpleWebServer.Response.Text(JsonSerializer.Serialize(new { points }),
                    "application/json", new[] { ("Cache-Control", "no-store") });
            }
            catch (JsonException) { return GeoportalError(400, "Invalid request data"); }
            catch (TaskCanceledException) { return GeoportalError(504, "ULDK request timed out"); }
            catch (Exception ex) { return GeoportalError(502, "Parcel lookup failed: " + ex.Message); }
        });

        // The /ws receive loop's token is linked to the server's shutdown inside
        // SimpleWebServer, so StopAsync cancels connected browsers promptly.
        server.MapWebSocket("/ws", (socket, from, ct) => _ws.HandleAsync(socket, ct, from));

        // The UI bundle (HTML + JS) ships inside the app and changes with every build, and
        // the server is in-process on localhost — so there's no value in caching it, and a
        // stale copy in the WebView's HTTP cache silently runs old code after an app update.
        // Force a fresh fetch every load.
        var noStore = new[] { ("Cache-Control", "no-store") };
        server.MapGet("/", () => SimpleWebServer.Response.Text(ReadAsset("index.html"), "text/html", noStore));
        server.MapGet("/transport.js", () => SimpleWebServer.Response.Text(ReadAsset("transport.js"), "text/javascript", noStore));
        // The client's scripts and styles, one file per feature (Docs/WEB_CLIENT.md).
        // Filename-only (no path traversal); unknown names 404.
        server.MapGetPrefix("/js/", file => ClientFile(file, ".js", "js.", "text/javascript", noStore));
        server.MapGetPrefix("/css/", file => ClientFile(file, ".css", "css.", "text/css", noStore));
        // Translations (#143): the loader, and one JSON file per language (en.json is the
        // source Weblate reads). Filename-only (no path traversal); unknown names 404.
        server.MapGet("/i18n.js", () => SimpleWebServer.Response.Text(ReadAsset("i18n.js"), "text/javascript", noStore));
        server.MapGetPrefix("/i18n/", file =>
        {
            if (file.Contains('/') || file.Contains('\\') || file.Contains("..")
                || !file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return SimpleWebServer.Response.NotFound;
            try { return SimpleWebServer.Response.Text(ReadAsset("i18n." + file), "application/json", noStore); }
            catch (FileNotFoundException) { return SimpleWebServer.Response.NotFound; }
        });
        // PWA manifest — lets "Add to home screen" launch fullscreen (no browser chrome).
        server.MapGet("/manifest.webmanifest", () => SimpleWebServer.Response.Text(ReadAsset("manifest.webmanifest"), "application/manifest+json"));

        // CanvasKit (WASM Skia) — bundled locally for offline in-cab use. The wasm is
        // served as application/wasm so the browser can streaming-compile it.
        server.MapGet("/vendor/canvaskit.js", () => SimpleWebServer.Response.Text(ReadAsset("vendor.canvaskit.js"), "text/javascript"));
        server.MapGet("/vendor/canvaskit.wasm", () => SimpleWebServer.Response.Bytes(ReadAssetBytes("vendor.canvaskit.wasm"), "application/wasm"));

        // Right-nav toolbar icons (PNG/GIF), embedded from wwwroot/icons. Filename-only
        // (no path traversal); unknown names 404.
        server.MapGetPrefix("/icons/", file =>
        {
            if (file.Contains('/') || file.Contains('\\') || file.Contains(".."))
                return SimpleWebServer.Response.NotFound;
            var mime = file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ? "image/gif" : "image/png";
            try { return SimpleWebServer.Response.Bytes(ReadAssetBytes("icons." + file), mime); }
            catch (FileNotFoundException) { return SimpleWebServer.Response.NotFound; }
        });

        // Alert sounds (.wav), embedded from wwwroot/sounds. The client preloads and
        // plays these on a SOUND message — host-side audio was removed (a headless
        // box has no speaker). Filename-only (no path traversal); unknown names 404.
        server.MapGetPrefix("/sounds/", file =>
        {
            if (file.Contains('/') || file.Contains('\\') || file.Contains(".."))
                return SimpleWebServer.Response.NotFound;
            try { return SimpleWebServer.Response.Bytes(ReadAssetBytes("sounds." + file), "audio/wav"); }
            catch (FileNotFoundException) { return SimpleWebServer.Response.NotFound; }
        });

        // Field background imagery. Served DOWNSCALED for the web: native composites
        // are huge (tens of MB) and an iOS WKWebView <img>/CanvasKit decode of that
        // OOMs — so big PNGs are decoded in THIS (app) process (which already decodes
        // them for the native map) and re-encoded as a capped JPEG. Small images pass
        // through untouched. The client cache-busts with ?v=<version> on field change.
        server.MapGet("/backpic.png", () =>
        {
            var im = state.Field.Imagery;
            if (im is null) return SimpleWebServer.Response.NotFound;
            var web = GetBackpicForWeb(im.Path);
            return web is { } w ? SimpleWebServer.Response.Bytes(w.Bytes, w.ContentType)
                                 : SimpleWebServer.Response.NotFound;
        });

        // GUGiK national orthophoto WMTS proxy. XYZ coordinates use the service's
        // EPSG:3857 tile matrix, matching the map renderer's Web Mercator tile grid.
        server.MapGetPrefix("/geotile/", async tile =>
        {
            var parts = tile.Split('/');
            if (parts.Length != 3
                || !int.TryParse(parts[0], out int z)
                || !int.TryParse(parts[1], out int x)
                || !int.TryParse(parts[2], out int y)
                || z is < 0 or > 22
                || x < 0 || y < 0 || x >= (1 << z) || y >= (1 << z))
                return SimpleWebServer.Response.NotFound;

            var bytes = await FetchGeoportalOrthoTileAsync(z, x, y).ConfigureAwait(false);
            if (bytes is null)
                return new SimpleWebServer.Response(502, "text/plain", "Geoportal orthophoto tile fetch failed"u8.ToArray());
            return SimpleWebServer.Response.Bytes(bytes, "image/jpeg",
                new[] { ("Cache-Control", "public, max-age=604800") });
        });

        // Bug report zips, as a download: the report is made on the host, and this is how it
        // reaches the device in the user's hand, where the browser saves it to Downloads.
        // Filename-only (no path traversal), and only the reports the app wrote.
        server.MapGetPrefix("/bugreports/", file =>
        {
            var path = BugReportZip(file);
            if (path is null) return SimpleWebServer.Response.NotFound;
            return SimpleWebServer.Response.Bytes(File.ReadAllBytes(path), "application/zip",
                // No filename in the header: the browser takes it from the URL, which carries
                // non-ASCII titles intact.
                new[] { ("Content-Disposition", "attachment"), ("Cache-Control", "no-store") });
        });

        // Screenshots and files added to a report (the body is the file). Only the screen
        // holding control may change a report, like every other change (observers change
        // nothing, #397); the client sends its connection id. The files stay in the dump.
        server.MapPost("/bugreports/attach", (int)AgOpenWeb.Services.BugReport.BugReportAttachments.MaxFileBytes + 1024,
            req => Task.FromResult(ChangeReport(req, authority, (path, name) =>
                AgOpenWeb.Services.BugReport.BugReportAttachments.Add(path, name, req.Body))));
        server.MapPost("/bugreports/detach", 0,
            req => Task.FromResult(ChangeReport(req, authority, (path, name) =>
                (AgOpenWeb.Services.BugReport.BugReportAttachments.Refusal.None,
                 AgOpenWeb.Services.BugReport.BugReportAttachments.Remove(path, name)))));

        await server.StartAsync().ConfigureAwait(false);
        _broadcaster.Start(BroadcastLoop);
        _server = server;
    }

    // A bug report the app wrote: filename only (no path traversal), bugreport_*.zip, present.
    private static string? BugReportZip(string file)
    {
        if (file.Contains('/') || file.Contains('\\') || file.Contains("..")
            || !file.StartsWith("bugreport_", StringComparison.Ordinal)
            || !file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return null;
        var path = Path.Combine(AgOpenWeb.Services.AppDataRoot.Documents, "BugReports", file);
        return File.Exists(path) ? path : null;
    }

    // POST /bugreports/attach|detach?zip=&name=&client=: gate on control, run the change,
    // reply {refusal, files:[{name,size}]}. A dump being read by Send at that moment is "busy".
    private static SimpleWebServer.Response ChangeReport(SimpleWebServer.PostRequest req, ControlAuthority authority,
        Func<string, string, (AgOpenWeb.Services.BugReport.BugReportAttachments.Refusal,
            IReadOnlyList<AgOpenWeb.Services.BugReport.BugReportAttachments.Attachment>)> change)
    {
        string Q(string k) => req.Query.TryGetValue(k, out var v) ? v : "";
        if (!Guid.TryParse(Q("client"), out var client) || !authority.HoldsFresh(client))
            return new SimpleWebServer.Response(403, "text/plain", "view only"u8.ToArray());
        var path = BugReportZip(Q("zip"));
        if (path is null || Q("name").Length == 0) return SimpleWebServer.Response.NotFound;
        object reply;
        try
        {
            var (refusal, files) = change(path, Q("name"));
            reply = new
            {
                refusal = refusal.ToString(),
                files = files.Select(f => new { name = f.Name, size = f.Size }),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            reply = new { refusal = "Busy", files = Array.Empty<object>() };
        }
        return SimpleWebServer.Response.Text(System.Text.Json.JsonSerializer.Serialize(reply), "application/json",
            new[] { ("Cache-Control", "no-store") });
    }

    /// <summary>Raised once the server has stopped (the backend is shutting down): what was
    /// wired to this backend in statics lets go of it, as the process may outlive the backend
    /// (Android) and start another.</summary>
    public event Action? Stopped;

    public async Task StopAsync()
    {
        if (_server is null) return;
        if (_broadcaster is not null) await _broadcaster.DisposeAsync().ConfigureAwait(false);
        await _server.StopAsync().ConfigureAwait(false);
        _server = null;
        try { Stopped?.Invoke(); } catch { /* a teardown fault must not wedge the shut-down */ }
        Stopped = null;
    }

    // Web imagery: cap the longest side so an iOS WKWebView can decode it. Native
    // composites are often 6000+ px / tens of MB; the WebView's image-decode budget is
    // far smaller than the app's. Cache the result by path + mtime + size so a 42 MB
    // PNG is decoded at most once per change. Small images pass through as-is (PNG).
    private const int WebImageryMaxDim = 2048;
    private static readonly ConcurrentDictionary<string, (long Stamp, byte[] Bytes, string ContentType)> _backpicCache = new();

    private readonly record struct WebImage(byte[] Bytes, string ContentType);

    private static WebImage? GetBackpicForWeb(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var fi = new FileInfo(path);
            long stamp = fi.LastWriteTimeUtc.Ticks ^ fi.Length;
            if (_backpicCache.TryGetValue(path, out var c) && c.Stamp == stamp)
                return new WebImage(c.Bytes, c.ContentType);

            // Peek dimensions cheaply (no full decode) — pass through if already small.
            int w, h;
            using (var codec = SKCodec.Create(path))
            {
                if (codec is null) return new WebImage(File.ReadAllBytes(path), "image/png");
                w = codec.Info.Width; h = codec.Info.Height;
            }
            if (System.Math.Max(w, h) <= WebImageryMaxDim)
            {
                var raw = File.ReadAllBytes(path);
                _backpicCache[path] = (stamp, raw, "image/png");
                return new WebImage(raw, "image/png");
            }

            // Downscale: decode (the app process already decodes this for the native map,
            // so the memory is proven) → resize → JPEG. Bound the cache.
            using var src = SKBitmap.Decode(path);
            if (src is null) return new WebImage(File.ReadAllBytes(path), "image/png");
            double scale = (double)WebImageryMaxDim / System.Math.Max(w, h);
            int nw = System.Math.Max(1, (int)System.Math.Round(w * scale));
            int nh = System.Math.Max(1, (int)System.Math.Round(h * scale));
            using var scaled = src.Resize(new SKImageInfo(nw, nh), new SKSamplingOptions(SKCubicResampler.Mitchell));
            if (scaled is null) return new WebImage(File.ReadAllBytes(path), "image/png");
            using var img = SKImage.FromBitmap(scaled);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, 85);
            var jpg = data.ToArray();
            if (_backpicCache.Count > 8) _backpicCache.Clear();
            _backpicCache[path] = (stamp, jpg, "image/jpeg");
            return new WebImage(jpg, "image/jpeg");
        }
        catch { return null; }
    }


    private static readonly HttpClient _uldkHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    private static SimpleWebServer.Response GeoportalError(int status, string message) =>
        new(status, "application/json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = message })));

    private static List<(double X, double Y)> ParseUldkOuterRing(string wkt)
    {
        int start = wkt.IndexOf("((", StringComparison.Ordinal);
        if (start < 0) return new();
        start += 2;
        int end = wkt.IndexOf(')', start);
        if (end < 0) return new();
        string ring = wkt[start..end];
        const string number = @"[-+]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][-+]?\d+)?";
        var matches = Regex.Matches(ring, $@"({number})\s+({number})");
        var points = new List<(double X, double Y)>(matches.Count);
        foreach (Match m in matches)
        {
            if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                && double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                && double.IsFinite(x) && double.IsFinite(y)
                && x >= 100000 && x <= 900000 && y >= 0 && y <= 1000000)
                points.Add((x, y));
        }
        if (points.Count > 1 && points[0] == points[^1]) points.RemoveAt(points.Count - 1);
        return points;
    }

    // EPSG:2180 (PUWG 1992), GRS80 ellipsoid, transverse Mercator, central
    // meridian 19°E, scale 0.9993, false easting 500000 m, false northing -5300000 m.
    private const double PuwgA = 6378137.0;
    private const double PuwgF = 1.0 / 298.257222101;
    private const double PuwgK0 = 0.9993;
    private const double PuwgLon0 = 19.0 * Math.PI / 180.0;
    private static readonly double PuwgE2 = PuwgF * (2.0 - PuwgF);
    private static readonly double PuwgEp2 = PuwgE2 / (1.0 - PuwgE2);

    private static (double Easting, double Northing) Wgs84ToPuwg1992(double latitude, double longitude)
    {
        double phi = latitude * Math.PI / 180.0;
        double lambda = longitude * Math.PI / 180.0;
        double sin = Math.Sin(phi), cos = Math.Cos(phi), tan = Math.Tan(phi);
        double n = PuwgA / Math.Sqrt(1.0 - PuwgE2 * sin * sin);
        double t = tan * tan;
        double c = PuwgEp2 * cos * cos;
        double a = (lambda - PuwgLon0) * cos;
        double e4 = PuwgE2 * PuwgE2, e6 = e4 * PuwgE2;
        double m = PuwgA * ((1 - PuwgE2 / 4 - 3 * e4 / 64 - 5 * e6 / 256) * phi
            - (3 * PuwgE2 / 8 + 3 * e4 / 32 + 45 * e6 / 1024) * Math.Sin(2 * phi)
            + (15 * e4 / 256 + 45 * e6 / 1024) * Math.Sin(4 * phi)
            - (35 * e6 / 3072) * Math.Sin(6 * phi));
        double east = 500000 + PuwgK0 * n * (a + (1 - t + c) * Math.Pow(a, 3) / 6
            + (5 - 18 * t + t * t + 72 * c - 58 * PuwgEp2) * Math.Pow(a, 5) / 120);
        double north = -5300000 + PuwgK0 * (m + n * tan * (a * a / 2
            + (5 - t + 9 * c + 4 * c * c) * Math.Pow(a, 4) / 24
            + (61 - 58 * t + t * t + 600 * c - 330 * PuwgEp2) * Math.Pow(a, 6) / 720));
        return (east, north);
    }

    private static (double Latitude, double Longitude) Puwg1992ToWgs84(double easting, double northing)
    {
        double x = (easting - 500000) / PuwgK0;
        double y = (northing + 5300000) / PuwgK0;
        double e4 = PuwgE2 * PuwgE2, e6 = e4 * PuwgE2;
        double mu = y / (PuwgA * (1 - PuwgE2 / 4 - 3 * e4 / 64 - 5 * e6 / 256));
        double root = Math.Sqrt(1 - PuwgE2);
        double e1 = (1 - root) / (1 + root);
        double phi1 = mu
            + (3 * e1 / 2 - 27 * Math.Pow(e1, 3) / 32) * Math.Sin(2 * mu)
            + (21 * e1 * e1 / 16 - 55 * Math.Pow(e1, 4) / 32) * Math.Sin(4 * mu)
            + (151 * Math.Pow(e1, 3) / 96) * Math.Sin(6 * mu)
            + (1097 * Math.Pow(e1, 4) / 512) * Math.Sin(8 * mu);
        double sin = Math.Sin(phi1), cos = Math.Cos(phi1), tan = Math.Tan(phi1);
        double n1 = PuwgA / Math.Sqrt(1 - PuwgE2 * sin * sin);
        double r1 = PuwgA * (1 - PuwgE2) / Math.Pow(1 - PuwgE2 * sin * sin, 1.5);
        double t1 = tan * tan, c1 = PuwgEp2 * cos * cos, d = x / n1;
        double lat = phi1 - (n1 * tan / r1) * (d * d / 2
            - (5 + 3 * t1 + 10 * c1 - 4 * c1 * c1 - 9 * PuwgEp2) * Math.Pow(d, 4) / 24
            + (61 + 90 * t1 + 298 * c1 + 45 * t1 * t1 - 252 * PuwgEp2 - 3 * c1 * c1)
                * Math.Pow(d, 6) / 720);
        double lon = PuwgLon0 + (d - (1 + 2 * t1 + c1) * Math.Pow(d, 3) / 6
            + (5 - 2 * c1 + 28 * t1 - 3 * c1 * c1 + 8 * PuwgEp2 + 24 * t1 * t1)
                * Math.Pow(d, 5) / 120) / cos;
        return (lat * 180 / Math.PI, lon * 180 / Math.PI);
    }

    private static SimpleWebServer.Response ClientFile(string file, string ext, string folder,
        string contentType, (string, string)[] headers)
    {
        if (file.Contains('/') || file.Contains('\\') || file.Contains("..")
            || !file.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            return SimpleWebServer.Response.NotFound;
        try { return SimpleWebServer.Response.Text(ReadAsset(folder + file), contentType, headers); }
        catch (FileNotFoundException) { return SimpleWebServer.Response.NotFound; }
    }

    private static string ReadAsset(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        var res = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(".wwwroot." + name, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException($"Embedded client asset not found: {name}");
        using var s = asm.GetManifestResourceStream(res)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    private static byte[] ReadAssetBytes(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        var res = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(".wwwroot." + name, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException($"Embedded client asset not found: {name}");
        using var s = asm.GetManifestResourceStream(res)!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
