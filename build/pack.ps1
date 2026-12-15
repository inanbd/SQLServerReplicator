<#
.SYNOPSIS
    Builds SQL Server Replicator's installer (Setup.exe) and update packages with Velopack.

.DESCRIPTION
    1. Fetches the latest release already at the update location, so this release gets a small delta package.
    2. Publishes the app, and the Sync Agent inside it, self-contained for 64-bit Windows.
    3. Packs it with vpk into the output folder: Setup.exe, a portable zip, the full package, the delta
       package and the releases.win.json feed that installed copies read.
    4. With -Upload and a folder location, copies the new release there. For a web location, copy the
       output folder's files to the web server yourself.

    Installed copies look for updates at the location built in here (-UpdateSource), unless someone
    changes it in Settings > Updates. vpk is pinned in .config/dotnet-tools.json to the Velopack library's version.
    It runs on Windows, and on Linux or macOS with PowerShell 7, where delta packages also need the zstd tool.

.EXAMPLE
    ./build/pack.ps1 -Version 0.4.0 -UpdateSource \\fileserver\share\Replicator -Upload

.EXAMPLE
    ./build/pack.ps1 -Version 0.4.0 -UpdateSource https://downloads.example.com/replicator
#>
[CmdletBinding()]
param(
    # The release version, such as 0.4.0. Each release needs a higher version than the last.
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version,

    # Where installed copies look for updates: an https address or a full folder path. Empty builds a copy that doesn't update itself.
    [string] $UpdateSource = '',

    # Where the release files go. Keep it between releases (or let the script fetch the last release) so deltas can be made.
    [string] $Output = 'releases',

    # Copy the new release to the -UpdateSource folder when done.
    [switch] $Upload,

    # How many releases to keep in the -UpdateSource folder when uploading.
    [int] $KeepReleases = 5,

    # Optional signing command for vpk, with {{file}} where the file name goes, e.g. 'signtool sign /a /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 {{file}}'.
    [string] $SignTemplate = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$publish = Join-Path $root "artifacts/publish/$Version"
$channel = 'win'
# Setup.exe installs into %LOCALAPPDATA%\<packId> and uninstalling deletes that folder, so the id must differ
# from the app's data folder (%LOCALAPPDATA%\SQLServerReplicator, AppDatabase.FolderName). A test checks this.
$packId = 'SqlServerReplicatorApp'
$isWeb = $UpdateSource -match '^https://'
$isFolder = $UpdateSource -match '^([A-Za-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+)'

if ($UpdateSource -and -not ($isWeb -or $isFolder)) {
    throw "-UpdateSource must be an https:// address or a full folder path such as \\fileserver\share\Replicator."
}
if ($Upload -and -not $isFolder) {
    throw '-Upload copies the release to a folder location. For a web location, copy the files in the output folder to the web server.'
}

function Invoke-Checked([string] $what, [scriptblock] $command) {
    Write-Host "==> $what" -ForegroundColor Cyan
    & $command
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)." }
}

# vpk builds Windows packages on Linux and macOS too, with the [win] directive.
$vpk = @('vpk')
if ([Environment]::OSVersion.Platform -ne 'Win32NT') { $vpk += '[win]' }

Push-Location $root
try {
    Invoke-Checked 'Restore vpk' { dotnet tool restore }

    New-Item -ItemType Directory -Force -Path $Output | Out-Null
    if ($isFolder -and (Test-Path (Join-Path $UpdateSource "releases.$channel.json"))) {
        Invoke-Checked 'Fetch the latest release, for the delta' { dotnet @vpk download local --path $UpdateSource --outputDir $Output --channel $channel }
    }
    elseif ($isWeb) {
        Invoke-Checked 'Fetch the latest release, for the delta' { dotnet @vpk download http --url $UpdateSource --outputDir $Output --channel $channel --allowEmptyChannel }
    }

    if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
    Invoke-Checked 'Publish the app and the Sync Agent' {
        dotnet publish src/SqlServerReplicator.App -c Release -r win-x64 --self-contained true -o $publish `
            "-p:Version=$Version" "-p:UpdateSource=$UpdateSource"
    }

    $pack = @(
        'pack',
        '--packId', $packId,
        '--packVersion', $Version,
        '--packDir', $publish,
        '--mainExe', 'SqlServerReplicator.exe',
        '--packTitle', 'SQL Server Replicator',
        '--packAuthors', 'SQL Server Replicator',
        '--icon', (Join-Path $root 'src/SqlServerReplicator.App/Assets/app.ico'),
        '--runtime', 'win-x64',
        '--channel', $channel,
        '--outputDir', $Output
    )
    if ($SignTemplate) { $pack += @('--signTemplate', $SignTemplate) }
    Invoke-Checked 'Pack Setup.exe and the update packages' { dotnet @vpk @pack }

    if ($Upload) {
        Invoke-Checked "Copy the release to $UpdateSource" {
            dotnet @vpk upload local --path $UpdateSource --outputDir $Output --channel $channel --keepMaxReleases $KeepReleases
        }
    }
}
finally {
    Pop-Location
}

Write-Host ''
Write-Host "Release $Version is in $Output" -ForegroundColor Green
Write-Host "  $packId-$channel-Setup.exe   installs the app for the current user (no administrator needed)"
Write-Host "  $packId-$Version-*.nupkg      what installed copies download (the delta when they're one release behind)"
Write-Host "  releases.$channel.json        the list installed copies check"
if ($isWeb) {
    Write-Host "Copy the packages first and releases.$channel.json last to $UpdateSource, so no copy sees a release before its files are there."
}
elseif (-not $UpdateSource) {
    Write-Host 'Built without -UpdateSource: installed copies check for updates only once a location is entered in Settings > Updates.'
}
