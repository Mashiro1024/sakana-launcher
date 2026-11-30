<#
.SYNOPSIS
    Builds Sakana Launcher as a zero-dependency (self-contained .NET 10 + Windows App SDK 2.7)
    Velopack single-file installer (Setup.exe) and Portable ZIP bundle.

.EXAMPLE
    .\scripts\package-release.ps1
    .\scripts\package-release.ps1 -Runtime win-arm64
#>
[CmdletBinding()]
param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",

    [string]$Version = "",

    [string]$OutputDir = "",

    [switch]$KeepStage
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$propsPath = Join-Path $repoRoot "Directory.Build.props"
$appProject = Join-Path $repoRoot "src\Sakana.App\Sakana.App.csproj"
$iconPath = Join-Path $repoRoot "src\Sakana.App\Assets\AppIcon.ico"

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$propsXml = Get-Content -Path $propsPath -Encoding UTF8
    $Version = ($propsXml.Project.PropertyGroup.Version | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1).Trim()
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Could not read <Version> from $propsPath."
    }
}

$versionPattern = '\A(?<core>(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2})(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z'
$versionMatch = [regex]::Match($Version, $versionPattern)
if (-not $versionMatch.Success -or @($versionMatch.Groups['core'].Value.Split('.') | Where-Object { [int]$_ -gt 65534 }).Count -gt 0) {
    throw "Release version must use YY.Cycle.Patch with an optional prerelease suffix, for example 26.1.2-rc.1."
}
$assemblyVersion = $versionMatch.Groups['core'].Value + '.0'

$platform = switch ($Runtime) {
    "win-x64"   { "x64" }
    "win-arm64" { "ARM64" }
}

$archTag = switch ($Runtime) {
    "win-x64"   { "x64" }
    "win-arm64" { "arm64" }
}

# Use Velopack's default 'win' channel for win-x64 so UpdateManager(new GithubSource(...)) works out of the box.
$channel = switch ($Runtime) {
    "win-x64"   { "win" }
    "win-arm64" { "win-arm64" }
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "artifacts\releases\$Runtime"
}

$OutputDir = $PSCmdlet.GetUnresolvedProviderPathFromPSPath($OutputDir)
$runDir = (New-Item -ItemType Directory -Path (Join-Path $env:TEMP ("sakana-release-" + [guid]::NewGuid().ToString('N')))).FullName
$stageDir = Join-Path $runDir 'publish'
$packDir = Join-Path $runDir 'pack'

Write-Host "============================================================"
Write-Host " Sakana Launcher Release Packager"
Write-Host " Version  : $Version"
Write-Host " Runtime  : $Runtime (Platform=$Platform, Channel=$Channel)"
Write-Host " Output   : $OutputDir"
Write-Host "============================================================"

Push-Location $repoRoot
try {
    Write-Host "`n[1/4] Restoring repo-local dotnet tools (vpk)..."
    dotnet tool restore
    if ($LASTEXITCODE -ne 0) { throw "dotnet tool restore failed with exit code $LASTEXITCODE." }

    Write-Host "`n[2/4] Publishing self-contained .NET 10 + Windows App SDK 2.7 ($Runtime)..."
    dotnet publish $appProject `
        -c Release `
        -p:Platform=$platform `
        -p:RuntimeIdentifier=$Runtime `
        -p:WindowsPackageType=None `
        -p:SelfContained=true `
        -p:WindowsAppSDKSelfContained=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -p:Version=$Version `
        -p:AssemblyVersion=$assemblyVersion `
        -p:FileVersion=$assemblyVersion `
        -o $stageDir `
        --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

    # Verify mandatory self-contained runtime binaries & bundled assets are present
    $requiredFiles = @(
        "Sakana_Launcher.exe",
        "Sakana_Launcher.pri",
        "coreclr.dll",
        "hostfxr.dll",
        "Microsoft.ui.xaml.dll",
        "Microsoft.WindowsAppRuntime.dll",
        "e_sqlite3.dll",
        "Assets\AppIcon.ico",
        "Assets\AppLogo.png",
        "Assets\Fonts\IBMPlexSans-VF.ttf",
        "Assets\Fonts\Inter-VF.ttf",
        "Assets\Fonts\NotoSans-VF.ttf",
        "Assets\Fonts\NotoSansCJKsc-Regular.otf",
        "Assets\Fonts\NotoSerif-VF.ttf",
        "Assets\Fonts\NotoSerifCJKsc-Regular.otf",
        "Assets\Fonts\LICENSES.txt",
        "Assets\Licenses\BouncyCastle.Cryptography.md",
        "Assets\Licenses\BouncyCastle.BZip2.txt",
        "LICENSE"
    )
    foreach ($rel in $requiredFiles) {
        $full = Join-Path $stageDir $rel
        if (-not (Test-Path $full)) {
            throw "Self-contained verification failed: missing expected file '$rel' in publish output."
        }
    }

    Write-Host "`n[3/4] Packing Velopack Setup.exe + Portable.zip + update feed..."
    dotnet vpk pack `
        --packId "Sakana_Launcher" `
        --packVersion $Version `
        --packTitle "Sakana Launcher" `
        --packAuthors "Mashiro1024" `
        --packDir $stageDir `
        --outputDir $packDir `
        --mainExe "Sakana_Launcher.exe" `
        --icon $iconPath `
        --runtime $Runtime `
        --channel $channel
    if ($LASTEXITCODE -ne 0) { throw "vpk pack failed with exit code $LASTEXITCODE." }

    # Rename user-facing installer & portable zip to clean versioned GitHub Release names.
    # Keep releases.<channel>.json and *.nupkg names untouched so Velopack auto-update works seamlessly.
    $setupName = "Sakana_Launcher_${Version}_${archTag}_Setup.exe"
    $portableName = "Sakana_Launcher_${Version}_${Runtime}.zip"
    Rename-Item -LiteralPath (Join-Path $packDir "Sakana_Launcher-$channel-Setup.exe") -NewName $setupName
    Rename-Item -LiteralPath (Join-Path $packDir "Sakana_Launcher-$channel-Portable.zip") -NewName $portableName

    $feedName = "releases.$channel.json"
    $feed = Get-Content -LiteralPath (Join-Path $packDir $feedName) -Raw | ConvertFrom-Json
    $fullPackages = @(Get-ChildItem -LiteralPath $packDir -File -Filter 'Sakana_Launcher-*-full.nupkg')
    if ($fullPackages.Count -ne 1 -or $feed.Assets.FileName -notcontains $fullPackages[0].Name) {
        throw "The Velopack update feed does not reference the expected full package."
    }
    $artifactNames = @($setupName, $portableName, $fullPackages[0].Name, $feedName)
    Write-Host "`n[4/4] Generating SHA-256 checksums..."
    $sumName = "SHA256SUMS-$Runtime.txt"
    $lines = foreach ($name in ($artifactNames | Sort-Object)) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $packDir $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $name"
    }
    [IO.File]::WriteAllLines((Join-Path $packDir $sumName), $lines)

    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    $oldFeedPath = Join-Path $OutputDir $feedName
    $oldPackageNames = @()
    if (Test-Path -LiteralPath $oldFeedPath -PathType Leaf) {
        try {
            $oldFeed = Get-Content -LiteralPath $oldFeedPath -Raw | ConvertFrom-Json
            $oldPackageNames = @($oldFeed.Assets.FileName | Where-Object {
                $_ -cmatch '\ASakana_Launcher-[0-9][0-9A-Za-z.-]*-(?:full|delta)\.nupkg\z'
            })
        }
        catch {
            Write-Warning "Could not clean previous Velopack packages listed in $oldFeedPath."
        }
    }

    foreach ($name in ($artifactNames + $sumName)) {
        Move-Item -LiteralPath (Join-Path $packDir $name) -Destination (Join-Path $OutputDir $name) -Force
    }
    $obsoleteNames = $oldPackageNames + @("assets.$channel.json", "Sakana_Launcher-$channel-Setup.exe", "Sakana_Launcher-$channel-Portable.zip", 'RELEASES')
    $archPattern = '\ASakana_Launcher_[0-9][0-9A-Za-z.-]*_(?:' +
        [regex]::Escape($archTag) + '_Setup\.exe|' + [regex]::Escape($Runtime) + '\.zip)\z'
    foreach ($item in (Get-ChildItem -LiteralPath $OutputDir -File)) {
        if ($item.Name -notin $artifactNames -and
            ($item.Name -cmatch $archPattern -or $item.Name -in $obsoleteNames)) {
            Remove-Item -LiteralPath $item.FullName -Force
        }
    }

    Write-Host "`n=== Release Artifacts Ready ($OutputDir) ==="
    Get-Item -LiteralPath (($artifactNames + $sumName) | ForEach-Object { Join-Path $OutputDir $_ }) | Sort-Object Name | ForEach-Object {
        Write-Host ("  - {0,-46} {1,8:N2} MB" -f $_.Name, ($_.Length / 1MB))
    }
}
finally {
    Pop-Location
    if ($KeepStage) {
        Write-Host "Staging files kept at $runDir"
    }
    elseif ((Split-Path -Parent $runDir) -eq (Resolve-Path -LiteralPath $env:TEMP).ProviderPath -and
        (Split-Path -Leaf $runDir) -cmatch '\Asakana-release-[0-9a-f]{32}\z') {
        Remove-Item -LiteralPath $runDir -Recurse -Force
    }
}
