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
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using SkiaSharp;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Magnum;
using AgOpenWeb.Services.AgroChem;
using AgOpenWeb.Services.Geoportal;
using AgOpenWeb.Models.AgroChem;
using System.Text;
using System.Text.Json;

namespace AgOpenWeb.RemoteServer;

public sealed class RemoteServerHost
{
    private static readonly HttpClient GeoportalHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly HttpClient NominatimHttp = CreateNominatimClient();
    private static readonly SemaphoreSlim NominatimGate = new(1, 1);
    private static DateTimeOffset _lastNominatimRequestUtc = DateTimeOffset.MinValue;

    private static HttpClient CreateNominatimClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AgOpenWeb/1.0 (+https://github.com/lesio1828-pixel/AgOpenWeb)");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("pl-PL,pl;q=0.9");
        return client;
    }
    private SimpleWebServer? _server;
    private readonly AgroChemMrirwUseStore _mrirwUseStore = new();
    private readonly AgroChemLabelArchiveService _labelArchive = new();
    private readonly object _mrirwSyncGate = new();
    private bool _mrirwSyncRunning;
    private string _mrirwSyncStage = "Nie rozpoczęto";
    private long _mrirwSyncBytesReceived;
    private long? _mrirwSyncTotalBytes;
    private string? _mrirwSyncError;
    private DateTimeOffset _mrirwSyncUpdatedAt = DateTimeOffset.MinValue;

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static string NormalizeGeoportalWkt(string value)
    {
        var wkt = value.Trim();
        if (!wkt.StartsWith("SRID=", StringComparison.OrdinalIgnoreCase)) return wkt;
        var separator = wkt.IndexOf(';');
        return separator >= 0 ? wkt[(separator + 1)..].Trim() : wkt;
    }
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
        INtripClientService? ntrip = null, int port = 5174, MagnumTelemetryStore? magnumTelemetry = null, AgroChemLabelCatalog? agroChemCatalog = null, AgroChemTreatmentStore? agroChemTreatments = null, IMagnumSerialMonitorControl? magnumSerialControl = null)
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

        // The /ws receive loop's token is linked to the server's shutdown inside
        // SimpleWebServer, so StopAsync cancels connected browsers promptly.
        server.MapWebSocket("/ws", (socket, from, ct) => _ws.HandleAsync(socket, ct, from));

        // The UI bundle (HTML + JS) ships inside the app and changes with every build, and
        // the server is in-process on localhost — so there's no value in caching it, and a
        // stale copy in the WebView's HTTP cache silently runs old code after an app update.
        // Force a fresh fetch every load.
        var noStore = new[] { ("Cache-Control", "no-store") };
        server.MapPost("/api/geoportal/location", 4 * 1024, async req =>
        {
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                if (!document.RootElement.TryGetProperty("locality", out var localityElement)
                    || localityElement.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("Wpisz nazwę miejscowości.");
                var locality = localityElement.GetString()?.Trim() ?? "";
                if (locality.Length < 2 || locality.Length > 120)
                    throw new ArgumentException("Nazwa miejscowości musi mieć od 2 do 120 znaków.");

                await NominatimGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var wait = TimeSpan.FromSeconds(1) - (DateTimeOffset.UtcNow - _lastNominatimRequestUtc);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait).ConfigureAwait(false);
                    _lastNominatimRequestUtc = DateTimeOffset.UtcNow;
                    var url = "https://nominatim.openstreetmap.org/search?format=jsonv2&limit=1&country=Poland&q="
                        + Uri.EscapeDataString(locality);
                    using var response = await NominatimHttp.GetAsync(url).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using var result = JsonDocument.Parse(body);
                    if (result.RootElement.ValueKind != JsonValueKind.Array || result.RootElement.GetArrayLength() == 0)
                        throw new InvalidOperationException("Nie znaleziono miejscowości w Polsce. Sprawdź pisownię.");
                    var item = result.RootElement[0];
                    var latText = item.TryGetProperty("lat", out var latElement) ? latElement.GetString() : null;
                    var lonText = item.TryGetProperty("lon", out var lonElement) ? lonElement.GetString() : null;
                    if (!double.TryParse(latText, NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
                        || !double.TryParse(lonText, NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude)
                        || !double.IsFinite(latitude) || !double.IsFinite(longitude)
                        || latitude < -90 || latitude > 90 || longitude < -180 || longitude > 180)
                        throw new InvalidOperationException("Wyszukiwarka miejscowości zwróciła nieprawidłowe współrzędne.");
                    var displayName = item.TryGetProperty("display_name", out var nameElement)
                        ? nameElement.GetString() ?? locality : locality;
                    return SimpleWebServer.Response.Text(JsonSerializer.Serialize(new
                    {
                        latitude, longitude, displayName,
                        attribution = "Dane geokodowania: OpenStreetMap / Nominatim"
                    }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
                }
                finally { NominatimGate.Release(); }
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or HttpRequestException
                or TaskCanceledException or InvalidOperationException or FormatException)
            {
                var error = new { error = ex is TaskCanceledException ? "Przekroczono czas wyszukiwania miejscowości." : ex.Message };
                return new SimpleWebServer.Response(400, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore);
            }
        });
        server.MapPost("/api/geoportal/lookup", 8 * 1024, async req =>
        {
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                if (!document.RootElement.TryGetProperty("parcelIds", out var idsElement) || idsElement.ValueKind != JsonValueKind.Array)
                    throw new ArgumentException("Podaj listę identyfikatorów działek.");
                var ids = idsElement.EnumerateArray().Select(x => x.GetString()?.Trim() ?? string.Empty)
                    .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(11).ToArray();
                if (ids.Length == 0 || ids.Length > 10 || ids.Any(x => x.Length > 100))
                    throw new ArgumentException("Wyszukaj od 1 do 10 działek; identyfikator może mieć maksymalnie 100 znaków.");

                var results = new List<object>();
                foreach (var id in ids)
                {
                    var url = "https://uldk.gugik.gov.pl/?request=GetParcelByIdOrNr&id=" +
                        Uri.EscapeDataString(id) +
                        "&result=id,voivodeship,county,commune,region,parcel,geom_wkt&srid=4326";
                    var body = await GeoportalHttp.GetStringAsync(url).ConfigureAwait(false);
                    var lines = body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (lines.Length < 2 || !int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count <= 0)
                    {
                        results.Add(new { query = id, found = false, message = "Nie znaleziono działki w ULDK." });
                        continue;
                    }
                    foreach (var line in lines.Skip(1))
                    {
                        var parts = line.Split('|');
                        if (parts.Length < 7) continue;
                        results.Add(new
                        {
                            query = id, found = true, parcelId = parts[0], voivodeship = parts[1],
                            county = parts[2], commune = parts[3], region = parts[4],
                            parcelNumber = parts[5], geometryWkt = NormalizeGeoportalWkt(parts[6])
                        });
                    }
                }
                return SimpleWebServer.Response.Text(JsonSerializer.Serialize(new { results }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or HttpRequestException or TaskCanceledException)
            {
                var error = new { error = ex is TaskCanceledException ? "Przekroczono czas odpowiedzi ULDK." : ex.Message };
                return new SimpleWebServer.Response(400, "application/json", System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore);
            }
        });
        server.MapPost("/api/geoportal/identify", 4 * 1024, async req =>
        {
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                var root = document.RootElement;
                if (!root.TryGetProperty("longitude", out var lonElement) ||
                    !root.TryGetProperty("latitude", out var latElement) ||
                    !lonElement.TryGetDouble(out var longitude) || !latElement.TryGetDouble(out var latitude) ||
                    !double.IsFinite(longitude) || !double.IsFinite(latitude) ||
                    longitude < -180 || longitude > 180 || latitude < -90 || latitude > 90)
                    throw new ArgumentException("Nieprawidłowe współrzędne wskazanego punktu.");

                var xy = longitude.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "," +
                    latitude.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ",4326";
                var url = "https://uldk.gugik.gov.pl/?request=GetParcelByXY&xy=" +
                    Uri.EscapeDataString(xy) +
                    "&result=id,voivodeship,county,commune,region,parcel,geom_wkt&srid=4326";
                var body = await GeoportalHttp.GetStringAsync(url).ConfigureAwait(false);
                var lines = body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (lines.Length < 2 || !int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count <= 0)
                    throw new ArgumentException("Nie znaleziono działki w miejscu wskazanym na mapie.");
                var results = new List<object>();
                foreach (var line in lines.Skip(1))
                {
                    var parts = line.Split('|');
                    if (parts.Length < 7) continue;
                    results.Add(new
                    {
                        found = true, parcelId = parts[0], voivodeship = parts[1],
                        county = parts[2], commune = parts[3], region = parts[4],
                        parcelNumber = parts[5], geometryWkt = NormalizeGeoportalWkt(parts[6])
                    });
                }
                return SimpleWebServer.Response.Text(JsonSerializer.Serialize(new { results }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or HttpRequestException or TaskCanceledException)
            {
                var error = new { error = ex is TaskCanceledException ? "Przekroczono czas odpowiedzi ULDK." : ex.Message };
                return new SimpleWebServer.Response(400, "application/json", System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore);
            }
        });
        server.MapPost("/api/geoportal/aggregate", 8 * 1024, async req =>
        {
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                if (!document.RootElement.TryGetProperty("parcelIds", out var idsElement) || idsElement.ValueKind != JsonValueKind.Array)
                    throw new ArgumentException("Podaj identyfikatory działek.");
                var ids = idsElement.EnumerateArray().Select(x => x.GetString()?.Trim() ?? string.Empty)
                    .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(11).ToArray();
                if (ids.Length < 2 || ids.Length > 10 || ids.Any(x => x.Length > 100))
                    throw new ArgumentException("Łączenie wymaga od 2 do 10 identyfikatorów działek.");

                var parcelWkts = new List<string>(ids.Length);
                foreach (var id in ids)
                {
                    var url = "https://uldk.gugik.gov.pl/?request=GetParcelByIdOrNr&id=" +
                        Uri.EscapeDataString(id) + "&result=geom_wkt&srid=4326";
                    var body = await GeoportalHttp.GetStringAsync(url).ConfigureAwait(false);
                    if (body.Length > 2_000_000)
                        throw new ArgumentException("Geometria działki z ULDK przekracza limit 2 MB: " + id);
                    var lines = body.Split(new[] { '\r', '\n' },
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (lines.Length < 2 || !int.TryParse(lines[0], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var count) || count <= 0)
                        throw new ArgumentException("ULDK nie znalazł działki: " + id);
                    if (count > 1)
                        throw new ArgumentException("Identyfikator „" + id +
                            "” wskazuje kilka działek. Użyj pełnego identyfikatora TERYT.");
                    var wkt = lines[1].Split('|')[0].Trim();
                    if (string.IsNullOrWhiteSpace(wkt))
                        throw new ArgumentException("ULDK nie zwrócił geometrii działki: " + id);
                    parcelWkts.Add(wkt);
                }

                var mergedWkt = GeoportalParcelMerger.MergeAdjacentParcels(parcelWkts);
                return SimpleWebServer.Response.Text(JsonSerializer.Serialize(
                    new { geometryWkt = mergedWkt, parcelIds = ids },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or HttpRequestException
                or TaskCanceledException or FormatException or InvalidOperationException)
            {
                var error = new
                {
                    error = ex is TaskCanceledException ? "Przekroczono czas odpowiedzi ULDK." : ex.Message
                };
                return new SimpleWebServer.Response(400, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore);
            }
        });
        server.MapGet("/api/magnum", () =>
        {
            var latest = magnumTelemetry?.Latest;
            var history = magnumTelemetry?.GetHistory() ?? Array.Empty<AgOpenWeb.Models.Magnum.MagnumTelemetry>();
            var connected = magnumTelemetry?.IsLatestFresh(TimeSpan.FromSeconds(3)) ?? false;
            var latestAgeMilliseconds = magnumTelemetry?.LatestAgeMilliseconds;
            var serialConnected = magnumSerialControl?.IsConnected ?? false;
            var payload = new
            {
                connected,
                serialConnected,
                connectionError = magnumSerialControl?.LastError,
                serverNowUtc = DateTimeOffset.UtcNow,
                latestAgeMilliseconds,
                latest,
                history,
                engineHours = magnumTelemetry?.EngineHours ?? 0,
                persistenceError = magnumTelemetry?.PersistenceError
            };
            return SimpleWebServer.Response.Text(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
        });
        server.MapGet("/api/magnum/export", () =>
        {
            var csv = magnumTelemetry?.ExportCsv() ?? "timestamp_utc,rpm,engine_temp_c,battery_v,fuel_pct,oil_switch,transmission_temp_c" + Environment.NewLine;
            return SimpleWebServer.Response.Text(csv, "text/csv; charset=utf-8", noStore);
        });
        server.MapGet("/api/magnum/ports", () =>
        {
            var payload = new
            {
                available = magnumSerialControl is not null,
                ports = magnumSerialControl?.GetAvailablePorts() ?? Array.Empty<string>(),
                selectedPort = magnumSerialControl?.SelectedPort,
                lastError = magnumSerialControl?.LastError
            };
            return SimpleWebServer.Response.Text(
                JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                "application/json", noStore);
        });
        server.MapPost("/api/magnum/connect", 8 * 1024, req =>
        {
            if (magnumSerialControl is null)
                return Task.FromResult(new SimpleWebServer.Response(503, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = "Sterowanie portem COM jest niedostępne na tej platformie." })), noStore));
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                        System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = "Oczekiwano obiektu JSON." })), noStore));
                var portName = root.TryGetProperty("portName", out var portElement) &&
                    portElement.ValueKind == JsonValueKind.String ? portElement.GetString() : null;
                if (string.IsNullOrWhiteSpace(portName))
                    return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                        System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = "Wybierz port COM." })), noStore));
                if (!magnumSerialControl.TrySelectPort(portName, out var error))
                    return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                        System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error })), noStore));
                var payload = new { selectedPort = magnumSerialControl.SelectedPort, message = "Wybrano port. Trwa nawiązywanie połączenia." };
                return Task.FromResult(SimpleWebServer.Response.Text(
                    JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = "Nieprawidłowy JSON: " + ex.Message })), noStore));
            }
        });
        server.MapPost("/api/magnum/disconnect", 1024, req =>
        {
            if (magnumSerialControl is null)
                return Task.FromResult(new SimpleWebServer.Response(503, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = "Sterowanie portem COM jest niedostępne na tej platformie." })), noStore));
            magnumSerialControl.TrySelectPort(null, out _);
            return Task.FromResult(SimpleWebServer.Response.Text(
                JsonSerializer.Serialize(new { selectedPort = (string?)null, message = "Rozłączono adapter." }),
                "application/json", noStore));
        });
        server.MapPost("/api/agrochem/calculate", 16 * 1024, req =>
        {
            try
            {
                var draft = JsonSerializer.Deserialize<AgroChemTreatmentDraft>(req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (draft is null) return Task.FromResult(new SimpleWebServer.Response(400, "application/json", System.Text.Encoding.UTF8.GetBytes("{\"error\":\"Brak danych zabiegu.\"}"), noStore));
                var calculation = AgroChemCalculationService.Calculate(draft);
                var payload = new { calculation, labelVerification = "NOT_VERIFIED", message = "Obliczenie ilości nie potwierdza zgodności z etykietą. Sprawdź aktualną etykietę środka." };
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is ArgumentException or OverflowException or System.Text.Json.JsonException)
            {
                var payload = new { error = ex.Message };
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json", System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)), noStore));
            }
        });
        server.MapPost("/api/agrochem/inspect-mrirw-xlsx", 7 * 1024 * 1024, req =>
        {
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                var root = document.RootElement;
                if (!root.TryGetProperty("base64", out var encoded) || encoded.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("Brak zawartości pliku XLSX.");
                var bytes = Convert.FromBase64String(encoded.GetString() ?? string.Empty);
                if (bytes.Length == 0 || bytes.Length > 5 * 1024 * 1024)
                    throw new ArgumentException("Plik XLSX musi mieć od 1 bajta do 5 MB.");
                using var input = new MemoryStream(bytes, writable: false);
                var preview = AgroChemXlsxInspector.Inspect(input, maxRows: 8, maxColumns: 20);
                var payload = new { sheets = preview.Sheets.Select(sheet => new { name = sheet.Name, rows = sheet.Rows }), errors = preview.Errors, note = "Podgląd struktury pliku. To nie jest import ani potwierdzenie zgodności z etykietą." };
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidDataException or FormatException)
            {
                var error = new { error = ex.Message };
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json", System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore));
            }
        });
        server.MapPost("/api/agrochem/import-mrirw-xlsx", 7 * 1024 * 1024, req =>
        {
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("base64", out var encoded) || encoded.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("Brak zawartości pliku XLSX.");
                var bytes = Convert.FromBase64String(encoded.GetString() ?? string.Empty);
                if (bytes.Length == 0 || bytes.Length > 5 * 1024 * 1024)
                    throw new ArgumentException("Plik XLSX musi mieć od 1 bajta do 5 MB.");
                using var input = new MemoryStream(bytes, writable: false);
                var imported = AgroChemMrirwUseImporter.ImportXlsx(input, DateOnly.FromDateTime(DateTime.Now));
                if (imported.Records.Count == 0 || imported.Errors.Count > 0)
                {
                    var rejected = new { imported = false, count = imported.Records.Count, errors = imported.Errors,
                        note = "Dane MRiRW są referencją wyszukiwania, a nie pełną etykietą." };
                    return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(rejected, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
                }
                _mrirwUseStore.Replace(imported.Records);
                var accepted = new { imported = true, count = imported.Records.Count, errors = Array.Empty<string>(),
                    note = "Zapisano osobną bazę referencyjną MRiRW. Nie potwierdza ona zgodności zabiegu z pełną etykietą." };
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(accepted, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidDataException or FormatException or IOException)
            {
                var error = new { imported = false, count = 0, errors = new[] { ex.Message } };
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json", System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore));
            }
        });
        server.MapGet("/api/agrochem/labels/status", () =>
            SimpleWebServer.Response.Text(JsonSerializer.Serialize(new
            {
                pdfCount = _labelArchive.PdfCount,
                searchableCount = _labelArchive.SearchableCount,
                note = "Indeks pełnotekstowy służy do odnajdywania oryginalnych etykiet. Nie zatwierdza dawek ani zgodności zabiegu."
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
        server.MapPost("/api/agrochem/labels/import-zip", 150 * 1024 * 1024, req =>
        {
            try
            {
                using var input = new MemoryStream(req.Body, writable: false);
                var result = _labelArchive.Import(input);
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(new
                {
                    imported = true, result.PdfCount, result.TextCount, result.EmptyCount,
                    result.ErrorCount, result.TextCharacters, result.Errors,
                    note = "PDF-y zapisano i zindeksowano do wyszukiwania. Tekst nie jest automatycznie interpretowany jako reguły etykiety."
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                var error = new { imported = false, error = ex.Message };
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore));
            }
        });
        server.MapPost("/api/agrochem/labels/search", 8 * 1024, req =>
        {
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                var root = document.RootElement;
                var query = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("query", out var q)
                    && q.ValueKind == JsonValueKind.String ? q.GetString() : "";
                var matches = _labelArchive.Search(query, 30);
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(new
                {
                    count = matches.Count, matches,
                    note = "Otwórz oryginalny PDF i sprawdź pełną, aktualną etykietę. Wynik wyszukiwania nie jest potwierdzeniem dopuszczalności zabiegu."
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                var error = new { error = ex.Message };
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore));
            }
        });
        server.MapGetPrefix("/api/agrochem/labels/pdf/", id =>
        {
            if (!_labelArchive.TryGetPdfPath(id, out var path))
                return SimpleWebServer.Response.NotFound;
            try
            {
                return SimpleWebServer.Response.Bytes(File.ReadAllBytes(path), "application/pdf", noStore);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return SimpleWebServer.Response.NotFound;
            }
        });
        server.MapGet("/api/agrochem/sync-mrirw-use/status", () =>
        {
            lock (_mrirwSyncGate)
                return SimpleWebServer.Response.Text(JsonSerializer.Serialize(new
                {
                    running = _mrirwSyncRunning,
                    stage = _mrirwSyncStage,
                    bytesReceived = _mrirwSyncBytesReceived,
                    totalBytes = _mrirwSyncTotalBytes,
                    error = _mrirwSyncError,
                    updatedAt = _mrirwSyncUpdatedAt
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
        });
        server.MapPost("/api/agrochem/sync-mrirw-use", 1024, async req =>
        {
            lock (_mrirwSyncGate)
            {
                if (_mrirwSyncRunning)
                    return new SimpleWebServer.Response(409, "application/json",
                        System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = "Aktualizacja MRiRW już trwa." })), noStore);
                _mrirwSyncRunning = true;
                _mrirwSyncStage = "Rozpoczynam aktualizację MRiRW…";
                _mrirwSyncBytesReceived = 0;
                _mrirwSyncTotalBytes = null;
                _mrirwSyncError = null;
                _mrirwSyncUpdatedAt = DateTimeOffset.UtcNow;
            }
            var progress = new InlineProgress<AgroChemMrirwSyncProgress>(value =>
            {
                lock (_mrirwSyncGate)
                {
                    _mrirwSyncStage = value.Stage;
                    _mrirwSyncBytesReceived = value.BytesReceived;
                    _mrirwSyncTotalBytes = value.TotalBytes;
                    _mrirwSyncUpdatedAt = DateTimeOffset.UtcNow;
                }
            });
            try
            {
                var sync = new AgroChemMrirwAutoSyncService(_mrirwUseStore, _labelArchive);
                var result = await sync.DownloadAndImportAsync(progress).ConfigureAwait(false);
                lock (_mrirwSyncGate)
                {
                    _mrirwSyncRunning = false;
                    _mrirwSyncStage = "Aktualizacja MRiRW zakończona.";
                    _mrirwSyncBytesReceived = result.UseWorkbookBytes + result.RegisterWorkbookBytes + result.LabelsArchiveBytes;
                    _mrirwSyncTotalBytes = _mrirwSyncBytesReceived;
                    _mrirwSyncUpdatedAt = DateTimeOffset.UtcNow;
                }
                var payload = new
                {
                    imported = true,
                    count = result.ImportedCount,
                    registerProductCount = result.RegisterProductCount,
                    useWorkbookBytes = result.UseWorkbookBytes,
                    registerWorkbookBytes = result.RegisterWorkbookBytes,
                    labelsArchiveBytes = result.LabelsArchiveBytes,
                    labelPdfCount = result.LabelPdfCount,
                    labelTextCount = result.LabelTextCount,
                    labelEmptyCount = result.LabelEmptyCount,
                    labelErrorCount = result.LabelErrorCount,
                    labelTextCharacters = result.LabelTextCharacters,
                    registerImportError = result.RegisterImportError,
                    labelIndexError = result.LabelIndexError,
                    retrievedOn = result.RetrievedOn,
                    useSourceUrl = result.UseSourceUrl,
                    registerSourceUrl = result.RegisterSourceUrl,
                    labelsSourceUrl = result.LabelsSourceUrl,
                    sourceFiles = result.SourceFiles,
                    note = "Pobrano trzy oficjalne pakiety MRiRW. Zachowano oryginalne nazwy, oznaczenie publikacji, czas pobrania i sumy SHA-256. Rejestr i wyszukiwarka są danymi referencyjnymi; zgodność zabiegu nadal wymaga pełnej, aktualnej etykiety."
                };
                return SimpleWebServer.Response.Text(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lock (_mrirwSyncGate)
                {
                    _mrirwSyncRunning = false;
                    _mrirwSyncStage = "Aktualizacja MRiRW nie powiodła się.";
                    _mrirwSyncError = ex.Message;
                    _mrirwSyncUpdatedAt = DateTimeOffset.UtcNow;
                }
                var error = new { imported = false, error = ex.Message };
                return new SimpleWebServer.Response(502, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore);
            }
        });
        server.MapPost("/api/agrochem/import-mrirw-csv", 5 * 1024 * 1024, req =>
        {
            try
            {
                using var input = new MemoryStream(req.Body, writable: false);
                var imported = AgroChemMrirwUseImporter.ImportCsv(input, DateOnly.FromDateTime(DateTime.Now));
                if (imported.Records.Count == 0 || imported.Errors.Count > 0)
                    return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(
                        new { imported = false, count = imported.Records.Count, errors = imported.Errors },
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
                _mrirwUseStore.Replace(imported.Records);
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(
                    new { imported = true, count = imported.Records.Count, errors = Array.Empty<string>(),
                        note = "Zapisano bazę referencyjną MRiRW. To nie jest pełna etykieta ani potwierdzenie zgodności zabiegu." },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is IOException or DecoderFallbackException or ArgumentException)
            {
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { imported = false, count = 0, errors = new[] { ex.Message } })), noStore));
            }
        });
        server.MapPost("/api/agrochem/search-mrirw-use", 8 * 1024, req =>
        {
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                var root = document.RootElement;
                var query = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("query", out var q)
                    && q.ValueKind == JsonValueKind.String ? q.GetString() : string.Empty;
                var matches = _mrirwUseStore.Search(query, 100);
                var payload = new { count = _mrirwUseStore.Count, matches,
                    note = "Wyniki MRiRW są danymi referencyjnymi. Szczegóły dawki i terminu należy potwierdzić w aktualnej, pełnej etykiecie." };
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (JsonException)
            {
                var error = JsonSerializer.Serialize(new { error = "Invalid JSON" });
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(error), noStore));
            }
        });
        server.MapGet("/api/agrochem/mrirw-use/catalog", () =>
            SimpleWebServer.Response.Text(JsonSerializer.Serialize(new
            {
                count = _mrirwUseStore.Count,
                productCount = _mrirwUseStore.GetProductNames().Count
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
        server.MapPost("/api/agrochem/import-labels", 4 * 1024 * 1024, req =>
        {
            try
            {
                using var input = new MemoryStream(req.Body, writable: false);
                var imported = AgroChemLabelCsvImporter.Import(input);
                if (imported.Records.Count == 0 || imported.Errors.Count > 0)
                {
                    var rejected = new { imported = false, count = imported.Records.Count, errors = imported.Errors };
                    return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(rejected, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
                }
                agroChemCatalog?.Replace(imported.Records);
                var accepted = new { imported = true, count = imported.Records.Count, errors = Array.Empty<string>() };
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(accepted, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is IOException or DecoderFallbackException)
            {
                var error = new { imported = false, count = 0, errors = new[] { ex.Message } };
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(error, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
        });
        server.MapPost("/api/agrochem/validate", 16 * 1024, req =>
        {
            try
            {
                var request = JsonSerializer.Deserialize<AgroChemLabelValidationRequest>(req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (request is null) throw new ArgumentException("Brak danych kontroli.");
                var match = agroChemCatalog?.GetAll().FirstOrDefault(x =>
                    string.Equals(x.ProductName, request.ProductName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.Crop, request.Crop, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.Target, request.Target, StringComparison.OrdinalIgnoreCase));
                var result = AgroChemLabelValidationService.Validate(request, match);
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException)
            {
                var error = new { error = ex.Message };
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json", System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore));
            }
        });
        server.MapGet("/api/agrochem/catalog", () =>
        {
            var count = agroChemCatalog?.Count ?? 0;
            return SimpleWebServer.Response.Text(JsonSerializer.Serialize(new { count }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
        });
        server.MapGet("/api/agrochem/products", () =>
        {
            var products = (agroChemCatalog?.GetAll().Select(x => x.ProductName) ?? Array.Empty<string>())
                .Concat(_mrirwUseStore.GetProductNames())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            return SimpleWebServer.Response.Text(JsonSerializer.Serialize(products, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
        });
        server.MapPost("/api/agrochem/tank-mix/validate", 16 * 1024, req =>
        {
            try
            {
                var request = JsonSerializer.Deserialize<AgroChemTankMixRequest>(
                    req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (request is null) throw new ArgumentException("Brak danych mieszaniny.");
                var result = AgroChemTankMixValidator.Validate(request);
                return Task.FromResult(SimpleWebServer.Response.Text(
                    JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    "application/json", noStore));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                var error = new { error = ex.Message };
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore));
            }
        });
        server.MapPost("/api/agrochem/gps-overlap", 1024 * 1024, req =>
        {
            try
            {
                var request = JsonSerializer.Deserialize<AgroChemGpsOverlapRequest>(
                    req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (request is null) throw new ArgumentException("Brak danych śladu GPS.");
                if (request.Points is null) throw new ArgumentException("Brak punktów śladu GPS.");
                if (request.Points.Count > 10_000)
                    throw new ArgumentException("Ślad GPS przekracza limit 10 000 punktów.");
                if (request.Points.Any(point => point is null
                    || !double.IsFinite(point.Easting) || !double.IsFinite(point.Northing)
                    || Math.Abs(point.Easting) > 10_000_000 || Math.Abs(point.Northing) > 10_000_000))
                    throw new ArgumentException("Ślad GPS zawiera nieprawidłowe współrzędne.");
                var result = AgroChemGpsOverlapAnalyzer.Analyze(
                    request.Points, request.EffectiveSprayWidthMetres);
                return Task.FromResult(SimpleWebServer.Response.Text(
                    JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    "application/json", noStore));
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                var error = new { error = ex.Message };
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json",
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore));
            }
        });
        server.MapGet("/api/agrochem/treatments/export.csv", () =>
        {
            var records = agroChemTreatments?.GetAll() ?? Array.Empty<AgroChemTreatmentRecord>();
            static string Cell(string? value)
            {
                value ??= "";
                var first = value.TrimStart();
                if (first.Length > 0 && first[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
                    value = "'" + value;
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            }
            var csv = new System.Text.StringBuilder("\uFEFF");
            csv.AppendLine(string.Join(";", new[] { "Data zabiegu", "Pole", "Działki Geoportalu", "Uprawa", "Preparat", "Agrofag / cel", "BBCH", "Powierzchnia ha", "Dawka/ha", "Jednostka", "Woda l/ha", "Łączna ilość preparatu", "Łączna ilość wody l", "Szerokość robocza m", "Metoda pomiaru", "Kontrola etykiety", "Historia wcześniejszych zabiegów kompletna", "Dodatkowe wcześniejsze daty", "Pokrycie GPS m²", "Pokrycie GPS ha", "Punkty śladu GPS", "Ślad GPS ucięty", "Start rejestracji GPS", "Koniec rejestracji GPS" }.Select(Cell)));
            foreach (var record in records.OrderBy(x => x.AppliedAt))
            {
                var values = new[]
                {
                    record.AppliedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
                    record.FieldName, string.Join(",", record.GeoportalParcelIds ?? Array.Empty<string>()),
                    record.Crop, record.Product, record.Target, record.Bbch?.ToString(CultureInfo.InvariantCulture) ?? "",
                    record.AreaHa.ToString(CultureInfo.InvariantCulture), record.DosePerHa.ToString(CultureInfo.InvariantCulture),
                    record.DoseUnit, record.WaterPerHa.ToString(CultureInfo.InvariantCulture),
                    record.TotalProduct.ToString(CultureInfo.InvariantCulture), record.TotalWaterLitres.ToString(CultureInfo.InvariantCulture),
                    record.EffectiveSprayWidthMetres.ToString(CultureInfo.InvariantCulture), record.AreaMeasurementMethod,
                    record.LabelVerification, record.ApplicationHistoryComplete ? "TAK" : "NIE",
                    string.Join(",", (record.AdditionalPreviousApplications ?? Array.Empty<DateOnly>()).Select(x => x.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))),
                    record.CoverageAreaSqM?.ToString(CultureInfo.InvariantCulture) ?? "",
                    record.CoverageAreaHa?.ToString(CultureInfo.InvariantCulture) ?? "",
                    (record.CoverageTrackPoints?.Count ?? 0).ToString(CultureInfo.InvariantCulture),
                    record.CoverageTrackPointsTruncated ? "TAK" : "NIE",
                    record.CoverageStartedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "",
                    record.CoverageEndedAt?.ToString("O", CultureInfo.InvariantCulture) ?? ""
                };
                csv.AppendLine(string.Join(";", values.Select(Cell)));
            }
            return SimpleWebServer.Response.Text(csv.ToString(), "text/csv; charset=utf-8", noStore);
        });
        server.MapGet("/api/agrochem/treatments/export.xlsx", () =>
        {
            var records = agroChemTreatments?.GetAll() ?? Array.Empty<AgroChemTreatmentRecord>();
            var bytes = AgroChemTreatmentXlsxExporter.Export(records);
            return SimpleWebServer.Response.Bytes(bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", noStore);
        });
        server.MapGet("/api/agrochem/treatments", () =>
        {
            var records = agroChemTreatments?.GetAll() ?? Array.Empty<AgroChemTreatmentRecord>();
            return SimpleWebServer.Response.Text(JsonSerializer.Serialize(records, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore);
        });
        server.MapPost("/api/agrochem/treatments/history", 16 * 1024, req =>
        {
            try
            {
                using var document = JsonDocument.Parse(req.Body);
                var root = document.RootElement;
                var parcelIds = root.TryGetProperty("parcelIds", out var ids)
                    ? ids.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(x => x.Length > 0).ToArray()
                    : Array.Empty<string>();
                var product = root.TryGetProperty("product", out var productValue) ? productValue.GetString() ?? string.Empty : string.Empty;
                var crop = root.TryGetProperty("crop", out var cropValue) ? cropValue.GetString() ?? string.Empty : string.Empty;
                var dates = agroChemTreatments?.GetPreviousApplicationDates(parcelIds, product, crop) ?? Array.Empty<DateOnly>();
                return Task.FromResult(SimpleWebServer.Response.Text(JsonSerializer.Serialize(new { dates, count = dates.Count }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (JsonException)
            {
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json", System.Text.Encoding.UTF8.GetBytes("{\"error\":\"Invalid JSON\"}"), noStore));
            }
        });
        server.MapPost("/api/agrochem/treatments", 1024 * 1024, req =>
        {
            try
            {
                var record = JsonSerializer.Deserialize<AgroChemTreatmentRecord>(req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (record is null) throw new ArgumentException("Brak danych zabiegu.");
                if (record.CoverageTrackPoints is { Count: > 10_000 })
                    throw new ArgumentException("Ślad GPS przekracza limit 10 000 punktów.");
                if (record.CoverageTrackPoints is { Count: > 0 } trackPoints
                    && trackPoints.Any(point => point is null || !double.IsFinite(point.Easting) || !double.IsFinite(point.Northing)
                        || Math.Abs(point.Easting) > 10_000_000 || Math.Abs(point.Northing) > 10_000_000))
                    throw new ArgumentException("Ślad GPS zawiera nieprawidłowe współrzędne.");
                if (agroChemTreatments is null) throw new InvalidOperationException("Ewidencja zabiegów jest niedostępna.");
                if (agroChemCatalog is null) throw new InvalidOperationException("Katalog etykiet jest niedostępny.");
                var storedPreviousApplications = agroChemTreatments.GetPreviousApplicationDates(
                    record.GeoportalParcelIds ?? Array.Empty<string>(), record.Product, record.Crop);
                var previousApplications = storedPreviousApplications
                    .Concat(record.AdditionalPreviousApplications ?? Array.Empty<DateOnly>())
                    .Distinct()
                    .OrderBy(x => x)
                    .ToArray();
                var validationRequest = new AgroChemLabelValidationRequest(
                    record.Product, record.Crop, record.Target, record.DoseUnit, record.DosePerHa,
                    DateOnly.FromDateTime(record.AppliedAt.LocalDateTime), record.Bbch,
                    previousApplications, record.ApplicationHistoryComplete);
                var matchingUse = agroChemCatalog.GetAll().FirstOrDefault(x =>
                    string.Equals(x.ProductName, record.Product, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.Crop, record.Crop, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.Target, record.Target, StringComparison.OrdinalIgnoreCase));
                var validation = AgroChemLabelValidationService.Validate(validationRequest, matchingUse);
                if (validation.Issues.Any(x => x.IsBlocking))
                {
                    var rejected = new { saved = false, labelVerification = validation.Status, issues = validation.Issues };
                    return Task.FromResult(new SimpleWebServer.Response(422, "application/json",
                        System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rejected, new JsonSerializerOptions(JsonSerializerDefaults.Web))), noStore));
                }
                var verifiedRecord = record with { LabelVerification = validation.Status };
                var gpsOverlap = verifiedRecord.CoverageTrackPoints is { Count: >= 2 } points
                    ? AgroChemGpsOverlapAnalyzer.Analyze(points, (double)verifiedRecord.EffectiveSprayWidthMetres)
                    : null;
                agroChemTreatments.Add(verifiedRecord);
                var accepted = new { saved = true, labelVerification = validation.Status, issues = validation.Issues, gpsOverlap,
                    gpsTrackTruncated = verifiedRecord.CoverageTrackPointsTruncated };
                return Task.FromResult(SimpleWebServer.Response.Text(
                    JsonSerializer.Serialize(accepted, new JsonSerializerOptions(JsonSerializerDefaults.Web)), "application/json", noStore));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Text.Json.JsonException or IOException)
            {
                var error = new { saved = false, error = ex.Message };
                return Task.FromResult(new SimpleWebServer.Response(400, "application/json", System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(error)), noStore));
            }
        });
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

        // Satellite tile proxy (Phase MT — Draw boundary on map). Quadkey-addressed,
        // served same-origin (no CORS taint) + hard browser cache.
        server.MapGetPrefix("/sattile/", async quadkey =>
        {
            bool valid = quadkey.Length is > 0 and <= 23;
            foreach (var c in quadkey) if (c is < '0' or > '3') { valid = false; break; }
            if (!valid) return SimpleWebServer.Response.NotFound;
            // 404 = Bing has no tile here (the client falls back to a coarser one);
            // 502 = the fetch failed (the client asks again later).
            var (reply, bytes) = await FetchSatTileReplyAsync(quadkey).ConfigureAwait(false);
            if (reply == TileReply.NoTile) return SimpleWebServer.Response.NotFound;
            if (bytes is null) return new SimpleWebServer.Response(502, "text/plain", "tile fetch failed"u8.ToArray());
            return SimpleWebServer.Response.Bytes(bytes, "image/jpeg",
                new[] { ("Cache-Control", "public, max-age=604800") }); // a week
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
        if (!Guid.TryParse(Q("client"), CultureInfo.InvariantCulture, out var client) || !authority.HoldsFresh(client))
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
