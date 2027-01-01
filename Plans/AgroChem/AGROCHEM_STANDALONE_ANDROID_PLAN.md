# AgroChem GPS — standalone Android application

## Goal

Ship AgroChem GPS as a separate Android APK with its own launcher icon, application ID, storage and user interface. It must not require AgOpenWeb to be installed or running.

## Functional scope

1. Product and label catalogue: search products, choose crop and target, inspect the applicable label conditions, and calculate treatment quantities.
2. Treatment records: persist the selected field/parcels, crop, product, target, dose, water volume, date and application notes locally.
3. Geoportal: display the Polish GUGiK orthophoto basemap; allow the operator to tap a parcel, identify it through ULDK, retrieve its boundary and add it to the current field. Support selecting multiple adjacent parcels.
4. GPS: allow location-based parcel lookup and show the current position. GPS permission is requested at runtime and parcel identification must still work by map tap when GPS is unavailable.
5. Mobile layout: optimize touch targets, panels and keyboard handling for a 10-inch tablet and Galaxy S24 Ultra.

## Existing reusable code

- AgroChem domain models: `Shared/AgOpenWeb.Models/AgroChem`.
- Calculation, label import/catalogue and treatment persistence: `Shared/AgOpenWeb.Services/AgroChem`.
- Geoportal map/parcel implementation to reuse or port: `Shared/AgOpenWeb.RemoteServer/wwwroot/js/geoportal-area.js`, `Shared/AgOpenWeb.Services/Geoportal`, and the Geoportal UI in the accepted AgOpenWeb baseline.
- Existing Android host is an all-in-one guidance application and must not be copied wholesale as the AgroChem app; it starts the full AgOpenWeb guidance backend.

## Architecture constraints

- Create a dedicated Android project and package ID (separate from `com.agopenweb.android`).
- Keep AgOpenWeb and its existing APK/workflows unchanged.
- Reuse the shared AgroChem Models/Services where practical; do not duplicate dose or label validation logic.
- Geoportal and ULDK must work inside AgroChem without an AgOpenWeb process.
- Keep source provenance and retrieval dates for imported official MRiRW data. Never present an MRiRW use-register entry as a substitute for the product label.
- Do not claim label compliance where a verified, current label rule is unavailable; clearly flag missing source data.
- Persist treatment records locally and make export/import a separate, testable feature.

## Delivery and verification

- Build a separately signed APK named `AgroChem-GPS.apk`.
- Add automated tests for parcel selection, ULDK parsing, boundary persistence, calculation and label checks.
- Verify the signed APK and installability in CI. Physical tests on the Galaxy S24 Ultra (map touch, GPS permission, keyboard, offline/reconnect) remain a separate acceptance step.
