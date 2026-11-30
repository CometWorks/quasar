#!/usr/bin/env pwsh
# Windows equivalent of scripts/package-linux-release.sh.
#
# Produces the win-x64 release artifacts under artifacts/windows:
#   - quasar-win-x64.zip (unified application, updater, Host and installers)
#   - quasar-symbols-win-x64.zip (portable PDBs, managed modules, source/hash manifest)
#   - SHA256SUMS               (sha256 of all archives, lowercase, two-space separated)
#
# The version-normalization rules mirror package-linux-release.sh exactly so the
# two pipelines stamp identical assembly/NuGet versions for the same input.

$ErrorActionPreference = 'Stop'
# PowerShell 7.4+ defaults to throwing on any native non-zero exit when
# ErrorActionPreference is Stop. Disable that here so the `git describe` probe can
# fall back gracefully; native failures we care about are checked via $LASTEXITCODE.
$PSNativeCommandUseErrorActionPreference = $false

$ScriptDir = $PSScriptRoot
$RepoDir = Split-Path -Parent $ScriptDir
$ArtifactDir = Join-Path $RepoDir 'artifacts\windows'
$Configuration = if ($env:CONFIGURATION) { $env:CONFIGURATION } else { 'Release' }
$Runtime = if ($env:RUNTIME) { $env:RUNTIME } else { 'win-x64' }
$Version = if ($env:VERSION) { $env:VERSION } else { '' }
$DefaultAssemblyFileVersion = '1.0.0'
$PackageArchiveName = 'quasar-win-x64.zip'
$PackageRootName = 'Quasar'
$SymbolsArchiveName = 'quasar-symbols-win-x64.zip'

function Normalize-VersionComponent {
    param([string]$Value)
    if ([string]::IsNullOrEmpty($Value)) { return '0' }
    if ($Value -notmatch '^[0-9]+$') { return '0' }
    $number = [int64]$Value
    if ($number -gt 65534) { $number = $number % 10000 }
    return "$number"
}

function Normalize-NugetVersion {
    param([string]$Raw)
    $v = $Raw -replace '^v', ''
    $plus = $v.IndexOf('+')
    if ($plus -ge 0) { $v = $v.Substring(0, $plus) }

    if ([string]::IsNullOrEmpty($v)) { return '1.0.0' }

    if ($v -match '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z][0-9A-Za-z.-]*)?$') { return $v }

    if ($v -match '^([0-9]+)\.([0-9]+)\.([0-9]+)\.([0-9]+)-([0-9A-Za-z][0-9A-Za-z.-]*)$') {
        return "$($Matches[1]).$($Matches[2]).$($Matches[3])-$($Matches[4]).$($Matches[5])"
    }

    if ($v -match '^[0-9]+(\.[0-9]+){3}$') {
        $parts = $v.Split('.')
        return "$($parts[0]).$($parts[1]).$($parts[2])-$($parts[3])"
    }

    $suffix = $v -replace '[^0-9A-Za-z.-]', '-'
    $suffix = $suffix -replace '^\.', ''
    $suffix = $suffix -replace '^-', ''
    if ([string]::IsNullOrEmpty($suffix)) { $suffix = 'local' }
    return "1.0.0-$suffix"
}

function Build-AssemblyFileVersion {
    param([string]$Raw)
    $raw = $Raw -replace '^v', ''
    $dash = $raw.IndexOf('-')
    if ($dash -ge 0) { $raw = $raw.Substring(0, $dash) }
    $plus = $raw.IndexOf('+')
    if ($plus -ge 0) { $raw = $raw.Substring(0, $plus) }

    if ($raw -match '^[0-9]+$') {
        $numeric = [int64]$raw
        $build = $numeric % 10000
        return "0.0.$build"
    }

    if ($raw -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?$') {
        return $DefaultAssemblyFileVersion
    }

    $parts = $raw.Split('.')
    $major = Normalize-VersionComponent $parts[0]
    $minor = Normalize-VersionComponent $parts[1]
    $build = Normalize-VersionComponent $parts[2]
    return "$major.$minor.$build"
}

# Runs git tolerating non-zero exits and stderr. Windows PowerShell 5.1 wraps a
# native command's redirected stderr in a terminating NativeCommandError when
# ErrorActionPreference is Stop, so lower it for the duration of the probe.
function Invoke-GitProbe {
    param([Parameter(ValueFromRemainingArguments)][string[]]$Arguments)
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'SilentlyContinue'
    try {
        $output = (& git @Arguments 2>$null)
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }
    return [pscustomobject]@{
        Output   = (($output -join "`n").Trim())
        ExitCode = $code
    }
}

# Copies the *contents* of $Source into $Destination, merging into any existing
# tree. Enumerating files and recreating their relative paths avoids the
# Copy-Item -Recurse "copy into vs. merge" ambiguity.
function Copy-Tree {
    param([string]$Source, [string]$Destination)
    $resolvedSource = (Resolve-Path -LiteralPath $Source).Path
    if (-not (Test-Path -LiteralPath $Destination)) {
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    }
    $resolvedDestination = (Resolve-Path -LiteralPath $Destination).Path
    Get-ChildItem -LiteralPath $resolvedSource -Recurse -File | ForEach-Object {
        $relative = $_.FullName.Substring($resolvedSource.Length).TrimStart('\', '/')
        $target = Join-Path $resolvedDestination $relative
        $targetDir = Split-Path -Parent $target
        if (-not (Test-Path -LiteralPath $targetDir)) {
            New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
        }
        Copy-Item -LiteralPath $_.FullName -Destination $target -Force
    }
}

# Builds the launcher archive's README from the repo README plus the Windows
# install/run instructions, so whoever unpacks quasar-win-x64.zip learns how to
# actually run the binary they downloaded — not just the project overview.
#
# Two transforms are applied to the packaged copy (the in-repo README is left
# untouched, keeping its GitHub-friendly relative links and platform-agnostic
# "Getting started" pointer):
#   1. The `<!-- BEGIN/END packaged install instructions -->` marker block is
#      replaced with the platform snippet ($Snippet).
#   2. Repo-relative doc links (`](Docs/...)`) are rewritten to absolute GitHub
#      URLs. The extracted launcher zip has no Docs/ tree beside the README, so
#      relative links would dangle when opened from the unpacked archive.
function Build-PackagedReadme {
    param([string]$Source, [string]$Snippet, [string]$Destination)
    $owner = if ($env:GITHUB_REPOSITORY) { ($env:GITHUB_REPOSITORY -split '/')[0] } else { 'CometWorks' }
    $repo = if ($env:GITHUB_REPOSITORY) { ($env:GITHUB_REPOSITORY -split '/')[1] } else { 'quasar' }
    # Pin doc links to main: docs on main are always current and always resolve,
    # unlike a tag/PR-merge ref that may predate a doc or not be a valid blob path.
    $baseUrl = "https://github.com/$owner/$repo/blob/main/Docs/"
    # Read as UTF-8 explicitly: Windows PowerShell 5.1's default Get-Content uses the
    # ANSI codepage and would mojibake the README's UTF-8 characters (e.g. em-dashes).
    $content = Get-Content -LiteralPath $Source -Raw -Encoding UTF8
    $snippetText = (Get-Content -LiteralPath $Snippet -Raw -Encoding UTF8).TrimEnd()
    # Replace the marker block (inclusive) with the platform snippet. A
    # MatchEvaluator delegate inserts the snippet verbatim, so any `$` in the
    # snippet is not treated as a regex replacement reference.
    $pattern = '(?s)<!-- BEGIN packaged install instructions -->.*?<!-- END packaged install instructions -->'
    $content = [System.Text.RegularExpressions.Regex]::Replace($content, $pattern, { param($m) $snippetText })
    $content = $content -replace '\]\(Docs/', "]($baseUrl"
    # Write UTF-8 without BOM to match the source README's encoding.
    [System.IO.File]::WriteAllText($Destination, $content, (New-Object System.Text.UTF8Encoding($false)))
}

function New-ZipFromDirectory {
    param(
        [string]$SourceDir,
        [string]$ZipPath,
        [switch]$IncludeBaseDirectory
    )
    if (-not ('System.IO.Compression.ZipFile' -as [type])) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
    }
    if (Test-Path -LiteralPath $ZipPath) {
        Remove-Item -LiteralPath $ZipPath -Force
    }
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        (Resolve-Path -LiteralPath $SourceDir).Path,
        $ZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $IncludeBaseDirectory.IsPresent)
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $described = Invoke-GitProbe -C $RepoDir describe --tags --exact-match
    if ($described.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($described.Output)) {
        $Version = $described.Output
    }
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = (Invoke-GitProbe -C $RepoDir rev-parse --short HEAD).Output
}
$Version = $Version -replace '^v', ''
$InformationalVersion = $Version
$NugetVersion = Normalize-NugetVersion $Version
$AssemblyFileVersion = Build-AssemblyFileVersion $Version

$PublishDir = Join-Path $ArtifactDir 'publish'
$PackageDir = Join-Path $ArtifactDir $PackageRootName

if (Test-Path -LiteralPath $ArtifactDir) {
    Remove-Item -LiteralPath $ArtifactDir -Recurse -Force
}
New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null
New-Item -ItemType Directory -Path $PackageDir -Force | Out-Null

Write-Host "Building Quasar.Agent ($Configuration)..."
& dotnet build (Join-Path $RepoDir 'Quasar.Agent\Quasar.Agent.csproj') `
    -c $Configuration `
    -p:Platform=x64 `
    -p:RuntimeIdentifier= `
    -p:SelfContained= `
    -p:PublishSingleFile= `
    -v minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet build Quasar.Agent failed with exit code $LASTEXITCODE" }

Write-Host "Publishing Quasar ($Configuration, $Runtime, version $NugetVersion)..."
& dotnet publish (Join-Path $RepoDir 'Quasar\Quasar.csproj') `
    -c $Configuration `
    -r $Runtime -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:Version=$NugetVersion `
    -p:AssemblyVersion=$AssemblyFileVersion `
    -p:FileVersion=$AssemblyFileVersion `
    -p:InformationalVersion=$InformationalVersion `
    -p:DebugSymbols=true -p:DebugType=portable -p:Optimize=true -p:IncludeSymbolsInSingleFile=false `
    -o $PublishDir `
    -v minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet publish Quasar failed with exit code $LASTEXITCODE" }

foreach ($component in @('Quasar.Updater','Quasar.Host')) {
    $directory = if ($component -eq 'Quasar.Updater') { 'Updater' } else { 'Host' }
    & dotnet publish (Join-Path $RepoDir "$component/$component.csproj") -c $Configuration -r $Runtime `
        -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:Version=$NugetVersion -p:AssemblyVersion=$AssemblyFileVersion -p:FileVersion=$AssemblyFileVersion `
        -p:InformationalVersion=$InformationalVersion -p:DebugSymbols=true -p:DebugType=portable -p:Optimize=true `
        -o (Join-Path $PublishDir $directory) -v minimal
    if ($LASTEXITCODE) { throw "Publish failed: $component" }
}
Copy-Tree (Join-Path $RepoDir 'Quasar/wwwroot') (Join-Path $PublishDir 'wwwroot')
& python (Join-Path $ScriptDir 'build-peer.py') --runtime $Runtime --output (Join-Path $PublishDir 'Peer/quasar-peer.exe')
if ($LASTEXITCODE -ne 0) { throw 'Native peer build failed.' }

& python (Join-Path $ScriptDir 'package-symbols.py') --repo $RepoDir --publish $PublishDir `
    --output (Join-Path $ArtifactDir $SymbolsArchiveName) --runtime $Runtime `
    --configuration $Configuration --version $Version
if ($LASTEXITCODE -ne 0) { throw "Matching release symbol packaging failed with exit code $LASTEXITCODE" }
Get-ChildItem -LiteralPath $PublishDir -Recurse -File -Filter '*.pdb' | Remove-Item -Force

$requiredApplicationFiles = @(
    'Quasar.exe',
    'LICENSE',
    'LICENSE.MIT',
    'NOTICE',
    'LICENSING.md',
    'EXCEPTION.md',
    'Peer/quasar-peer.exe',
    'Peer/quasar-peer.exe.json',
    'Peer/NOTICES.txt',
    'wwwroot/_quasar/sdk/v1/rtc.js',
    'wwwroot/_quasar/sdk/v1/boot.js',
    'wwwroot/_quasar/sdk/v1/dashboard.js',
    'Quasar.staticwebassets.endpoints.json',
    'wwwroot/_content/Quasar.Client/worldTransfers.js',
    'wwwroot/_quasar/sdk/v1/circuit.js',
    'wwwroot/_quasar/sdk/v1/download-worker.js',
    'Host/Quasar.Host.exe',
    'Updater/Quasar.Updater.exe',
    'wwwroot',
    'wwwroot/_framework/blazor.web.js',
    'wwwroot/_quasar/sdk/v1/client.js',
    'wwwroot/quasar-sdk.js',
    # Empty placeholders that installed versions still require. See QuasarWebReleaseLayout.
    'wwwroot/_content/MudBlazor/MudBlazor.min.css',
    'wwwroot/_content/MudBlazor/MudBlazor.min.js'
)
foreach ($requiredFile in $requiredApplicationFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $PublishDir $requiredFile))) {
        throw "application package missing required file: $requiredFile"
    }
}

Copy-Tree $PublishDir $PackageDir
Copy-Item -LiteralPath (Join-Path $ScriptDir 'install.ps1') -Destination (Join-Path $PackageDir 'install.ps1') -Force
Copy-Item -LiteralPath (Join-Path $ScriptDir 'uninstall.ps1') -Destination (Join-Path $PackageDir 'uninstall.ps1') -Force
Copy-Item -LiteralPath (Join-Path $ScriptDir 'Install.cmd'), (Join-Path $ScriptDir 'install-gui.ps1') -Destination $PackageDir -Force
Copy-Item -LiteralPath (Join-Path $RepoDir 'Docs/Installation.md') -Destination (Join-Path $PackageDir 'INSTALL.md') -Force
Build-PackagedReadme (Join-Path $RepoDir 'README.md') (Join-Path $ScriptDir 'readme-install-windows.md') (Join-Path $PackageDir 'README.md')

# Use the running application's normalized identity, not the NuGet build version.
$ReleaseVersion = & (Join-Path $PublishDir 'Quasar.exe') --version
if ($LASTEXITCODE) { throw 'Cannot read the packaged release identity.' }
@{
    version          = $ReleaseVersion.Trim()
    updaterProtocol  = 1
    browserTransport = 1
    webUi            = 1
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $PackageDir 'release.json') -Encoding utf8
$launcherFiles = Get-ChildItem -LiteralPath $PackageDir -File -Recurse | ForEach-Object {
    $_.FullName.Substring($PackageDir.Length).TrimStart('\', '/').Replace('\', '/')
} | Where-Object { $_ -notlike 'Updater/*' -and $_ -notin @('appsettings.json', 'service-installation.json', 'launcher-files.txt') } | Sort-Object
[IO.File]::WriteAllLines((Join-Path $PackageDir 'launcher-files.txt'), [string[]]$launcherFiles)
$packageZip = Join-Path $ArtifactDir $PackageArchiveName
New-ZipFromDirectory $PackageDir $packageZip -IncludeBaseDirectory

Push-Location $ArtifactDir
try {
    $sumLines = foreach ($name in @($PackageArchiveName, $SymbolsArchiveName)) {
        $hash = (Get-FileHash -LiteralPath $name -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $name"
    }
    Set-Content -LiteralPath 'SHA256SUMS' -Value $sumLines -Encoding ascii
}
finally {
    Pop-Location
}

Write-Host "Created Windows release artifacts in $ArtifactDir"
