# FocusRGB WLED strip driver

This Windows driver sends native FocusRGB frames to WLED controllers on a trusted LAN.
It supports FocusRGB plugin protocol 1.8, Windows x64 and ARM64, and the .NET 10 runtime.

## Install and configure

If you have version 0.1.0, remove `driver-strip-wled` before installing `driver-wled`
as a new plugin. The plugin ID changed in 0.1.1.

1. Use FocusRGB's custom ZIP installation with `FocusRGB-Driver-WLED.zip`. Enable the driver.
2. Keep the PC and controllers on the same multicast network for automatic discovery
   (`_wled._tcp.local.`). The driver ignores legacy `addresses` settings. It only queries
   private and link-local IPv4 destinations.
3. Check that the PC can reach each controller over HTTP on port 80 and send UDP to its
   advertised port (default 21324). WLED must accept realtime UDP input.
4. Select the strip in Devices and apply native setup. Use only one writer per controller.

Each scan checks up to 64 hosts, starting with the IPs of online controllers,
then mDNS results. The driver allows 2.5 seconds per probe to read the LED count and MAC from
`/json/info`. It waits ten seconds between scans.

Frames continue through two missed scans. A successful probe resets that controller's count.
The third consecutive miss marks it offline, usually after about 30 seconds plus scan time.
Known offline devices retain their MAC identity. If an IP reports a different MAC, the driver
immediately stops using that IP for the previous controller. Two endpoints claiming the same
MAC disable output for that MAC until a scan resolves the conflict.
LAN discovery and realtime UDP are unauthenticated.

Frames use DNRGB packets of up to 489 LEDs. Release drains the current write through the SDK.
There is no background frame queue or keepalive. WLED should resume its own preset about
two seconds after the last packet. The driver never changes presets or SignalRGB settings.

## LED sections

By default, each controller has one `main` zone covering the whole strip. To place sections
independently on a layout, enter the following object in **LED sections** and restart the
driver after saving. The driver reads `sections` from `settings.json` in
`FOCUSRGB_PLUGIN_DATA_DIRECTORY` only at startup.

```json
{
  "mac:001122aabbcc": [
    { "id": "left", "start": 0, "count": 30 },
    { "id": "right", "start": 30, "count": 30 }
  ],
  "AA-BB-CC-DD-EE-FF": [
    { "id": "shelf", "start": 10, "count": 20 }
  ]
}
```

The first controller needs at least 60 LEDs. The second uses LEDs 10 through 29.
Use the controller ID (`mac:` followed by 12 hex digits) or a 12-digit hexadecimal MAC, optionally separated by colons or
hyphens. MAC keys ignore case. Give each controller 1 to 64 sections with unique,
case-sensitive IDs of 1 to 64 ASCII letters, digits or `._:-` characters. Each
`start` is a zero-based integer and each `count` is a positive integer.

Ranges must fit within `leds.count` and cannot overlap. Invalid sections or duplicate
MAC keys restore `main` for that controller and log a warning to standard error. An
invalid top-level sections value restores `main` for all controllers. Discovery
checks the ranges again when the LED count changes.

For a controller named Desk, the first example creates **Desk - left** and **Desk - right**.
Each device has a single `main` zone and can be placed independently in layouts, profiles
and Playground. Reassign existing layouts that used section zones. Long names keep the
section ID and shorten the controller name to fit 128 characters.

Whole strips use `mac:<mac>` for both IDs. Sections use `mac:<mac>:<section>` and physical
ID `wled:<mac>.<normalized-section>`. Long device IDs and sections containing uppercase
letters or colons use stable hash suffixes where needed. Keep this driver as the only
writer for each WLED controller because section IDs are distinct from the whole-strip ID.
The driver lists up to 64 devices, prioritizing online controllers and sorting by MAC.
It skips a controller and logs a warning if its sections cannot all fit.

Each request sends one DNRGB stream per affected controller. Gaps and sections that
have never received a frame stay black. Omitted sections keep their last accepted pixels
across batches. Release clears only the released pixels for the next stream. Changing
the LED count or section definitions resets the buffer. WLED segments and presets stay unchanged.

## Build and verify

Use the .NET 10 SDK specified in `global.json` and PowerShell. NuGet supplies
`FocusRgb.PluginSdk` 1.8.0 and Zeroconf. No other repository or hardware is required.

```powershell
dotnet restore Wled.slnx
dotnet build Wled.slnx -c Release --no-restore --disable-build-servers
$env:MSBUILDDISABLENODEREUSE = '1'
dotnet test --solution Wled.slnx -c Release --no-build
powershell -NoProfile -ExecutionPolicy Bypass -File package.ps1
dotnet build-server shutdown
```

Tests use fake discovery, HTTP and UDP. The package script publishes and verifies the archive
under `build/artifacts/`. The inner `SHA256SUMS` covers the payload. The adjacent
`SHA256SUMS` covers the ZIP and the published manifest.
