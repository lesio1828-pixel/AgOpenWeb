using Android.App;
using Android.OS;
using Android.Webkit;

namespace AgroChem.Android;

[Activity(Label = "AgroChem GPS", Theme = "@android:style/Theme.Material.Light.NoActionBar", MainLauncher = true,
    ConfigurationChanges = global::Android.Content.PM.ConfigChanges.Orientation | global::Android.Content.PM.ConfigChanges.ScreenSize |
                          global::Android.Content.PM.ConfigChanges.UiMode | global::Android.Content.PM.ConfigChanges.ScreenLayout)]
public sealed class MainActivity : Activity
{
    private WebView? _web;
    private const int LocationRequestCode = 4102;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.SetStatusBarColor(global::Android.Graphics.Color.ParseColor("#10251c"));
        Window?.SetNavigationBarColor(global::Android.Graphics.Color.ParseColor("#10251c"));
        var web = new WebView(this);
        _web = web;
        web.Settings.JavaScriptEnabled = true;
        web.Settings.DomStorageEnabled = true;
        web.Settings.AllowFileAccess = true;
        web.Settings.AllowContentAccess = true;
#pragma warning disable CS0618
        web.Settings.AllowUniversalAccessFromFileURLs = true;
#pragma warning restore CS0618
        web.Settings.SetGeolocationEnabled(true);
        web.Settings.LoadWithOverviewMode = true;
        web.Settings.UseWideViewPort = true;
        web.SetWebViewClient(new WebViewClient());
        web.SetWebChromeClient(new AgroChemChromeClient(this));
        web.AddJavascriptInterface(new AgroChemBridge(this), "agrochem");
        web.SetBackgroundColor(global::Android.Graphics.Color.ParseColor("#101813"));
        SetContentView(web);
        if (CheckSelfPermission(global::Android.Manifest.Permission.AccessFineLocation) != global::Android.Content.PM.Permission.Granted)
            RequestPermissions(new[] { global::Android.Manifest.Permission.AccessFineLocation, global::Android.Manifest.Permission.AccessCoarseLocation }, LocationRequestCode);
        web.LoadUrl("file:///android_asset/index.html");
    }

    private sealed class AgroChemChromeClient(MainActivity activity) : WebChromeClient
    {
        public override void OnGeolocationPermissionsShowPrompt(string? origin, GeolocationPermissions.ICallback? callback)
        {
            var fine = activity.CheckSelfPermission(global::Android.Manifest.Permission.AccessFineLocation) == global::Android.Content.PM.Permission.Granted;
            var coarse = activity.CheckSelfPermission(global::Android.Manifest.Permission.AccessCoarseLocation) == global::Android.Content.PM.Permission.Granted;
            callback?.Invoke(origin, fine || coarse, false);
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, global::Android.Content.PM.Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == LocationRequestCode && grantResults.Any(x => x == global::Android.Content.PM.Permission.Granted))
            _web?.EvaluateJavascript("document.getElementById('mapstatus').textContent='Dostęp do GPS przyznany.';", null);
    }

    public override void OnBackPressed()
    {
        if (_web?.CanGoBack() == true) { _web.GoBack(); return; }
#pragma warning disable CS0618
        base.OnBackPressed();
#pragma warning restore CS0618
    }

    protected override void OnDestroy()
    {
        _web?.Destroy();
        _web = null;
        base.OnDestroy();
    }
}


[ContentProvider(new[] { "com.agrochem.gps.files" }, Exported = false, GrantUriPermissions = true)]
public sealed class AgroChemFileProvider : global::Android.Content.ContentProvider
{
    public override bool OnCreate() => true;

    public override global::Android.OS.ParcelFileDescriptor? OpenFile(global::Android.Net.Uri? uri, string? mode)
    {
        if (uri == null || mode != "r") throw new FileNotFoundException();
        var token = uri.LastPathSegment ?? throw new FileNotFoundException();
        var encoded = token.Replace('-', '+').Replace('_', '/').PadRight((token.Length + 3) / 4 * 4, '=');
        var relative = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).Replace('/', Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(Path.Combine(Context!.FilesDir!.AbsolutePath, "AgroChem", "mrirw-labels"));
        var file = Path.GetFullPath(Path.Combine(root, relative));
        if (!file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(file))
            throw new FileNotFoundException("Nie znaleziono etykiety.");
        return global::Android.OS.ParcelFileDescriptor.Open(file, global::Android.OS.ParcelFileMode.ReadOnly);
    }

    public override string? GetType(global::Android.Net.Uri? uri)
    {
        var token = uri?.LastPathSegment ?? "";
        try
        {
            var encoded = token.Replace('-', '+').Replace('_', '/').PadRight((token.Length + 3) / 4 * 4, '=');
            var relative = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            return Path.GetExtension(relative).ToLowerInvariant() switch
            {
                ".pdf" => "application/pdf",
                ".doc" => "application/msword",
                ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                _ => null
            };
        }
        catch { return null; }
    }

    public override global::Android.Database.ICursor? Query(global::Android.Net.Uri? uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder) => null;
    public override global::Android.Net.Uri? Insert(global::Android.Net.Uri? uri, global::Android.Content.ContentValues? values) => throw new NotSupportedException();
    public override int Delete(global::Android.Net.Uri? uri, string? selection, string[]? selectionArgs) => throw new NotSupportedException();
    public override int Update(global::Android.Net.Uri? uri, global::Android.Content.ContentValues? values, string? selection, string[]? selectionArgs) => throw new NotSupportedException();
}
