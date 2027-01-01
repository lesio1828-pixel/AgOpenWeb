using Android.App;
using Android.OS;
using Android.Views;
using Android.Webkit;

namespace AgroChem.Android;

[Activity(Label = "AgroChem GPS", Theme = "@android:style/Theme.Material.Light.NoActionBar", MainLauncher = true,
    ConfigurationChanges = Android.Content.PM.ConfigChanges.Orientation | Android.Content.PM.ConfigChanges.ScreenSize |
                          Android.Content.PM.ConfigChanges.UiMode | Android.Content.PM.ConfigChanges.ScreenLayout)]
public sealed class MainActivity : Activity
{
    private WebView? _web;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.SetStatusBarColor(Android.Graphics.Color.ParseColor("#10251c"));
        Window?.SetNavigationBarColor(Android.Graphics.Color.ParseColor("#10251c"));
        Window?.DecorView?.SystemUiVisibility = (StatusBarVisibility)0;
        var web = new WebView(this);
        _web = web;
        web.Settings.JavaScriptEnabled = true;
        web.Settings.DomStorageEnabled = true;
        web.Settings.AllowFileAccess = true;
        web.Settings.AllowContentAccess = true;
        web.Settings.SetGeolocationEnabled(true);
        web.Settings.LoadWithOverviewMode = true;
        web.Settings.UseWideViewPort = true;
        web.SetWebViewClient(new WebViewClient());
        web.SetWebChromeClient(new WebChromeClient());
        web.SetBackgroundColor(Android.Graphics.Color.ParseColor("#101813"));
        SetContentView(web);
        web.LoadUrl("file:///android_asset/index.html");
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
