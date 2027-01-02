using Android.App;
using Android.OS;
using Android.Webkit;
using System.Text.Json;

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

    internal void NotifyDownloadFinished(string kind, string resultJson)
    {
        var kindJson = JsonSerializer.Serialize(kind);
        var resultJsonLiteral = JsonSerializer.Serialize(resultJson);
        RunOnUiThread(() =>
        {
            _web?.EvaluateJavascript($"window.agrochemDownloadFinished && window.agrochemDownloadFinished({kindJson}, {resultJsonLiteral});", null);
        });
    }

    internal void NotifyLabelCheckFinished(string resultJson)
    {
        var resultJsonLiteral = JsonSerializer.Serialize(resultJson);
        RunOnUiThread(() =>
        {
            _web?.EvaluateJavascript($"window.agrochemLabelCheckFinished && window.agrochemLabelCheckFinished({resultJsonLiteral});", null);
        });
    }

    private sealed class AgroChemChromeClient(MainActivity activity) : WebChromeClient
    {
        public override bool OnConsoleMessage(ConsoleMessage? consoleMessage)
        {
            if (consoleMessage is not null && consoleMessage.MessageLevel() == ConsoleMessage.MessageLevel.Error || consoleMessage.MessageLevel() == ConsoleMessage.MessageLevel.Warning)
            {
                var message = JsonSerializer.Serialize("Błąd JavaScript: " + consoleMessage.Message() + " (wiersz " + consoleMessage.LineNumber() + ")");
                activity.RunOnUiThread(() => activity._web?.EvaluateJavascript(
                    "(()=>{const s=document.getElementById('mapstatus');if(s)s.textContent=" + message + ";})()", null));
            }
            return true;
        }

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

