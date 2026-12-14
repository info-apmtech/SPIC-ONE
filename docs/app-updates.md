# App updates: Android, iOS, Windows, Mac

How a new SPIC ONE version reaches installed apps, and how to make an update optional or
compulsory. Building and uploading each store package is in `store-publishing.md`.

## What updates without a new app build

The apps are a MAUI Blazor Hybrid shell: the screens are compiled into the app, the data and
rules come from the API. So:

| Change | Reaches users |
|---|---|
| API, database, business rules, reports | On API deploy, every app at once |
| Content served by the API (help guides from the API, library, notices, config) | On API deploy |
| Screens, layout, navigation, anything in `SPIC.MauiBlazorApp.Shared` | Only with a new app version through the store / feed |

Downloading new screen code into an installed app ("code push") is not done: Apple's
guideline 2.5.2 forbids it for iOS and Mac, and keeping one rule for all platforms is simpler.

## How a new app version reaches the device

| Platform | Delivery | Automatic? |
|---|---|---|
| Android | Google Play | Yes, Play auto-updates (default on) |
| iOS | App Store | Yes, App Store auto-updates (default on) |
| Mac | Mac App Store (`store-publishing.md` §3A) | Yes |
| Windows | MSIX + `.appinstaller` link (§3.1), or Microsoft Store (§3.3) | Yes: checked on every launch |

Store auto-update can be off on a device, or take days. The **update check** below closes
that gap and lets you force an update after a breaking API change.

## The update check (built 2026-12-13)

- **API**: `GET api/AppUpdate?platform=android&version=1.6.0` (anonymous; reads configuration
  only). Answers `{ status, latestVersion, minimumVersion, updateUrl, notes }` with status
  `UpToDate` (0), `Optional` (1) or `Required` (2). Code: `SpicAPI/Controllers/AppUpdateController.cs`,
  rules in `SPIC.Core/AppUpdates/AppUpdateModels.cs`.
- **App**: `AppUpdatePrompt` (in `Routes.razor`, so it also covers the login screen) calls it after
  start-up and every 6 hours.
  - `Optional`: green banner "SPIC ONE x.y.z is available" with **Update** and a close button.
    Closing hides it until the next app start.
  - `Required`: full-screen block, only **Update now**. The app cannot be used until updated.
  - Any failure (offline, timeout, old API) shows nothing: the check never blocks work by mistake.
- **Web**: does nothing; the website is always current.
- Versions compare as numbers: `1.6` = `1.6.0`; `1.10.0` > `1.9.0`.

### Configuration (API, section `AppUpdates`)

Platforms: `Android`, `iOS`, `Windows`, `MacCatalyst`. Each has:

| Key | Meaning |
|---|---|
| `LatestVersion` | Newest version live in the store / feed. Older apps get the optional banner. Empty = no banner. |
| `MinimumVersion` | Oldest version still allowed. Older apps are blocked. Empty = never block. |
| `UpdateUrl` | What **Update** opens. |
| `Notes` | Optional one line, e.g. "New SAS payment screen". |

`appsettings.json` ships with every version empty (feature switched off) and the Play link filled in.
In Azure set them as App Service settings, for example:

```
AppUpdates__Android__LatestVersion = 1.7.0
AppUpdates__Android__MinimumVersion = 1.6.0
AppUpdates__iOS__UpdateUrl        = https://apps.apple.com/app/id<APPLE_ID>
AppUpdates__Windows__UpdateUrl    = https://<static site>/windows/SPICONE.appinstaller
AppUpdates__MacCatalyst__UpdateUrl = https://apps.apple.com/app/id<APPLE_ID>
```

Changing an App Service setting restarts the API (a few seconds); no code deploy needed.

Update URLs:

| Platform | URL |
|---|---|
| Android | `https://play.google.com/store/apps/details?id=com.apmiot.spicone` (already set) |
| iOS / Mac | `https://apps.apple.com/app/id<Apple ID>`: the numeric Apple ID is on App Store Connect, *App Information* |
| Windows (App Installer) | `<BaseUrl>SPICONE.appinstaller` on the static site (§3.1). Opening it in the browser starts App Installer. |
| Windows (Store) | `ms-windows-store://pdp/?productid=<Store ID>` |

## Release routine

1. Bump the version **once** in `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.csproj`:
   `ApplicationDisplayVersion` (e.g. 1.6.0 → 1.7.0) and `ApplicationVersion` (+1, e.g. 9 → 10).
   All four platforms use the same numbers (they used to differ per platform; unified at 1.6.0 build 9).
2. If the release needs new API endpoints, deploy the API first.
3. Build and upload each platform (`store-publishing.md` §5).
4. **Only after a platform's store has approved and published the build**, set that platform's
   `AppUpdates__<Platform>__LatestVersion`. Setting it earlier sends people to a store page that
   still has the old version.
5. Make it compulsory (`MinimumVersion`) only when older apps would break, e.g. a removed or
   changed API endpoint. Give the store a day to roll out first: a user blocked by the app but
   not yet offered the update by the store is stuck.

## Windows specifics

`deploy/windows/New-AppInstaller.ps1` writes `SPICONE.appinstaller` from the built `.msix`
(name, publisher and version are read from the package). With it Windows checks the feed on
every start, shows "updating" and installs a newer `.msix` before the app opens, and also checks
every 8 hours in the background. Pass `-NoBlock` to install in the background and apply on the
next start instead. Desktop users therefore normally never see the in-app banner; the banner and
the block are the fallback for PCs where that check failed or was turned off by policy.

The Windows app reports its full package version (e.g. `1.6.0.9`); set
`AppUpdates__Windows__LatestVersion` to the three-part version (`1.6.0`), which the script prints.

Before the first real Windows release, `Publisher` in `Platforms/Windows/Package.appxmanifest`
must be changed from the template's `CN=User Name` to the signing certificate's subject (the
script warns while it is still the placeholder).

## Not built (on purpose)

- **Play In-App Updates API** (Google's native update sheet). The server-driven prompt does the
  same job on every platform; the Play API works only for builds installed from Play, so it can
  only be tested after a Play release. Add it later if the native sheet is wanted.
- **Mac direct download outside the Mac App Store** (Developer ID + notarization + Sparkle).
  Use the Mac App Store; it handles updates.
