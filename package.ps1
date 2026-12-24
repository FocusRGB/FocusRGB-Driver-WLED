$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = Join-Path $PSScriptRoot 'build/artifacts'
$publish = Join-Path $root 'publish/FocusRgb.Driver.Wled/release'
dotnet publish "$PSScriptRoot/src" -c Release --no-build --disable-build-servers
if ($LASTEXITCODE) { throw 'Publish failed' }

function Write-Checksums($files, $path) {
    $lines = foreach ($file in $files) {
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $(Split-Path $file -Leaf)"
    }
    [IO.File]::WriteAllText($path, ($lines -join "`n") + "`n")
}

$files = Get-ChildItem $publish -File | Where-Object { $_.Extension -in '.dll','.json' -or $_.Name -eq 'LICENSE' }
$sums = Join-Path $publish 'SHA256SUMS'
Write-Checksums $files.FullName $sums
$zip = Join-Path $root 'FocusRGB-Driver-WLED.zip'
Compress-Archive -LiteralPath ($files.FullName + @($sums)) -DestinationPath $zip -Force

$manifest = Join-Path $publish 'focusrgb-plugin.json'
Write-Checksums @($zip, $manifest) (Join-Path $root 'SHA256SUMS')
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($name in 'focusrgb-plugin.json','focusrgb-settings.schema.json','SHA256SUMS','FocusRgb.PluginSdk.dll',
        'Zeroconf.dll','System.Reactive.dll','FocusRgb.Driver.Wled.runtimeconfig.json','FocusRgb.Driver.Wled.deps.json') {
        if (!$archive.GetEntry($name)) { throw "Missing $name" }
    }
    $plugin = Get-Content $manifest -Raw | ConvertFrom-Json
    $settings = Get-Content "$publish/focusrgb-settings.schema.json" -Raw | ConvertFrom-Json
    if ($plugin.id -cne 'driver-wled' -or $plugin.displayName -cne 'WLED' -or $plugin.version -cne '0.1.1' -or
        $plugin.source -cne 'https://github.com/FocusRGB/FocusRGB-Driver-WLED' -or
        $plugin.contractVersion -cne '1.8' -or $plugin.schemaVersion -ne 1 -or
        ($plugin.roles -join ',') -cne 'driver' -or ($plugin.resources -join ',') -cne 'network.lan' -or
        ($plugin.operatingSystems -join ',') -cne 'windows' -or ($plugin.architectures -join ',') -cne 'x64,arm64' -or
        $plugin.license -cne 'MIT' -or !$archive.GetEntry($plugin.entryPoint) -or
        $settings.schemaVersion -ne 1 -or $settings.fields.Count -ne 1 -or
        $settings.fields[0].id -cne 'sections' -or $settings.fields[0].type -cne 'json' -or
        $settings.fields[0].format -cne 'led-sections') {
        throw 'Invalid driver manifest or settings schema'
    }
    foreach ($entry in $archive.Entries) {
        $stream = $entry.Open()
        try {
            $actual = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
            $expected = (Get-FileHash -LiteralPath (Join-Path $publish $entry.FullName) -Algorithm SHA256).Hash
            if ($actual -ne $expected) { throw "Corrupt entry $($entry.FullName)" }
        } finally { $stream.Dispose() }
    }
    Write-Output "Verified $zip"
} finally { $archive.Dispose() }
