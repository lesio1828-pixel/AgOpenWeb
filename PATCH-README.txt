AgOpenWeb — Geoportal parcel preview patch

Target source: AgOpenWeb-develop.zip supplied in this conversation.
Apply from the repository root (the folder containing AgOpenWeb.sln):

  unzip -o AgOpenWeb-Geoportal-preview-patch.zip -d .

What this patch adds:
- A GUGiK aggregated EGiB WFS client. It queries the parcel around the current GPS fix,
  parses EPSG:2180 GML, and converts the ring with AgOpenWeb's existing LocalPlane.
- A same-origin proxy for GUGiK StandardResolution WMTS orthophoto tiles (EPSG:3857).
- A Geoportal button in the boundary menu. It previews the parcel and orthophoto first.
- Applying the preview requires operator control and explicit confirmation. It reuses the
  existing boundary-from-map-points pathway, replacing the outer boundary only and retaining
  inner boundaries. This command does not capture or overwrite the saved field imagery.
- The existing Bing Draw-on-Map source and its saved-imagery behavior remain unchanged.

Android build (from repository root; .NET SDK 10.0.404 and Java 17 required):

  dotnet workload install android --version 10.0.404
  dotnet restore Platforms/AgOpenWeb.Android/AgOpenWeb.Android.csproj
  dotnet publish Platforms/AgOpenWeb.Android/AgOpenWeb.Android.csproj -c Release -f net10.0-android -o publish/android

The output APK is under publish/android. A local build may use a debug signing key. It may
not install as an update over an existing APK signed with a different key.

Verification performed before packaging:
- ZIP integrity and original source archive integrity.
- JavaScript syntax checks (node --check) for all modified client scripts.
- HTML parser check.
- Tools/i18n-extract.py --check.
- Tools/license-headers.py --check.
- EPSG:2180 forward projection check against a control coordinate.

Not yet verified in this environment:
- .NET/Android compilation (the .NET SDK is not installed here).
- Live GUGiK WFS/WMTS requests and in-app visual test (external service access is not available
  from the build container).
- Browser translation-fit test (Playwright Chromium is not installed here).
