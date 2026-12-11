# WireFox Automated Release Script
# https://github.com/TalviFox/WireFox
# Usage: .\release.ps1 -Version "1.1.0"

[CmdletBinding()]
param(
    [Parameter(Position=0, Mandatory=$false)]
    [string]$Version,

    [Parameter()]
    [switch]$DryRun,

    [Parameter()]
    [switch]$SkipGit
)

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = "Stop"

$foxEmoji = [char]::ConvertFromUtf32(0x1F98A)
$tadaEmoji = [char]::ConvertFromUtf32(0x1F389)
$clipboardEmoji = [char]::ConvertFromUtf32(0x1F4CB)
$memoEmoji = [char]::ConvertFromUtf32(0x1F4DD)
$lockEmoji = [char]::ConvertFromUtf32(0x1F512)
$rocketEmoji = [char]::ConvertFromUtf32(0x1F680)
$packageEmoji = [char]::ConvertFromUtf32(0x1F4E6)

Write-Host @"
  =============================================================
     $foxEmoji WireFox Release Builder & Hash Signer
     FoxDen Software
  =============================================================
"@ -ForegroundColor DarkCyan

$root = $PSScriptRoot
$csprojPath = Join-Path $root "WireFox.csproj"
$publishDir = Join-Path $root "publish"

# 1. Determine Target Version
[xml]$projXml = Get-Content $csprojPath
$currentVersionNode = $projXml.Project.PropertyGroup.Version
$currentVersion = if ($currentVersionNode) { $currentVersionNode.Trim() } else { "1.0.0" }

if (-not $Version) {
    Write-Host "[?] Current version in WireFox.csproj is: v$currentVersion" -ForegroundColor Yellow
    $suggested = [Version]::Parse($currentVersion)
    $nextPatch = "$($suggested.Major).$($suggested.Minor).$($suggested.Build + 1)"
    $inputVer = Read-Host "    Enter release version to build (default: $nextPatch)"
    $Version = if ([string]::IsNullOrWhiteSpace($inputVer)) { $nextPatch } else { $inputVer.Trim() }
}

$cleanVersion = $Version.Trim().TrimStart('v', 'V')
Write-Host "[*] Target Release Version: v$cleanVersion" -ForegroundColor Cyan

# 2. Update WireFox.csproj & install.ps1 Versions
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
if (-not $DryRun) {
    Write-Host "[*] Updating version tags in WireFox.csproj..." -ForegroundColor Cyan
    $csprojContent = Get-Content $csprojPath -Raw
    $csprojContent = [regex]::Replace($csprojContent, "<Version>.*?</Version>", "<Version>$cleanVersion</Version>")
    $csprojContent = [regex]::Replace($csprojContent, "<FileVersion>.*?</FileVersion>", "<FileVersion>$cleanVersion</FileVersion>")
    $csprojContent = [regex]::Replace($csprojContent, "<AssemblyVersion>.*?</AssemblyVersion>", "<AssemblyVersion>$cleanVersion</AssemblyVersion>")
    Set-Content -Path $csprojPath -Value $csprojContent -Encoding UTF8

    $installPath = Join-Path $root "install.ps1"
    if (Test-Path $installPath) {
        Write-Host "[*] Updating banner version in install.ps1..." -ForegroundColor Cyan
        $installContent = [System.IO.File]::ReadAllText($installPath, $utf8NoBom)
        $installUpdated = [regex]::Replace(
            $installContent,
            '(WireFox\$esc\[0m \$esc\[1;34mv)[0-9]+\.[0-9]+\.[0-9]+',
            "`${1}$cleanVersion"
        )
        [System.IO.File]::WriteAllText($installPath, $installUpdated, $utf8NoBom)
    }
}

# 3. Locate .NET SDK (pick the newest installed dotnet.exe between Program Files and LocalAppData)
$dotnetPath = "dotnet"
$candidates = @(
    "$env:ProgramFiles\dotnet\dotnet.exe",
    "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
) | Where-Object { Test-Path $_ }

$bestVersion = [Version]"0.0.0"
foreach ($cand in $candidates) {
    try {
        $verText = (& $cand --version 2>$null | Select-Object -First 1).Trim()
        if ($verText -match '^(\d+\.\d+\.\d+)') {
            $parsed = [Version]$Matches[1]
            if ($parsed -gt $bestVersion) {
                $bestVersion = $parsed
                $dotnetPath = $cand
            }
        }
    } catch { }
}

Write-Host "[*] Using .NET toolchain: $dotnetPath (SDK $bestVersion)" -ForegroundColor Cyan

# 4. Clean and Publish Single-File Release
Write-Host "[*] Publishing single-file release executable (win-x64)..." -ForegroundColor Cyan
$existingNotes = $null
$releaseNotesPath = Join-Path $publishDir "release_notes.md"
if (Test-Path $releaseNotesPath) {
    $existingNotes = [System.IO.File]::ReadAllText($releaseNotesPath, [System.Text.Encoding]::UTF8)
}

if (Test-Path $publishDir) {
    Get-ChildItem -Path $publishDir -Exclude "release_notes.md" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}

$publishArgs = @(
    "publish",
    $csprojPath,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-o", $publishDir
)

& $dotnetPath $publishArgs
if ($LASTEXITCODE -ne 0) {
    Write-Host "`n[X] Build failed with exit code $LASTEXITCODE!" -ForegroundColor Red
    return
}

$targetExe = Join-Path $publishDir "WireFox.exe"
if (-not (Test-Path $targetExe)) {
    Write-Host "`n[X] Published executable was not found at $targetExe!" -ForegroundColor Red
    return
}

# 5. Calculate SHA-256 Hash and generate SHA256SUMS.txt
Write-Host "[*] Calculating cryptographic SHA-256 hashes..." -ForegroundColor Cyan
$hash = (Get-FileHash -Path $targetExe -Algorithm SHA256).Hash.ToLowerInvariant()
$fileSizeMb = [math]::Round(((Get-Item $targetExe).Length / 1MB), 2)

# Copy companion scripts to publish directory
$uninstallSrc = Join-Path $root "uninstall.ps1"
$verifySrc = Join-Path $root "verify.ps1"
$checksumEntries = [System.Collections.Generic.List[string]]::new()
$checksumEntries.Add("$hash  WireFox.exe")

$uninstallHash = $null
if (Test-Path $uninstallSrc) {
    $dest = Join-Path $publishDir "uninstall.ps1"
    Copy-Item $uninstallSrc -Destination $dest -Force
    $uninstallHash = (Get-FileHash -Path $dest -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumEntries.Add("$uninstallHash  uninstall.ps1")
}

$verifyHash = $null
if (Test-Path $verifySrc) {
    $dest = Join-Path $publishDir "verify.ps1"
    Copy-Item $verifySrc -Destination $dest -Force
    $verifyHash = (Get-FileHash -Path $dest -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumEntries.Add("$verifyHash  verify.ps1")
}

$checksumsFile = Join-Path $publishDir "SHA256SUMS.txt"
Set-Content -Path $checksumsFile -Value ($checksumEntries -join "`r`n") -Encoding ASCII

# Also write individual hash file for convenience
$hashFile = Join-Path $publishDir "WireFox.exe.sha256"
Set-Content -Path $hashFile -Value $hash -Encoding ASCII

Write-Host "[+] Binary SHA-256:      $hash" -ForegroundColor Green
if ($uninstallHash) { Write-Host "[+] Uninstaller SHA-256: $uninstallHash" -ForegroundColor Green }
if ($verifyHash) { Write-Host "[+] Verifier SHA-256:    $verifyHash" -ForegroundColor Green }
Write-Host "[+] Checksums file:      $checksumsFile" -ForegroundColor Green

# 6. Git Commit & Tagging (if not DryRun or SkipGit)
if (-not $DryRun -and -not $SkipGit) {
    try {
        Write-Host "[*] Creating Git release commit and tag v$cleanVersion..." -ForegroundColor Cyan
        git add WireFox.csproj install.ps1 CHANGELOG.md 2>$null
        git commit -m "Release v$cleanVersion" -ErrorAction SilentlyContinue
        git tag -a "v$cleanVersion" -m "WireFox Release v$cleanVersion"
        Write-Host "[+] Git tag 'v$cleanVersion' created." -ForegroundColor Green
    } catch {
        Write-Host "[!] Git tagging failed: $_" -ForegroundColor Yellow
    }
}

# 7. Output Release Guidance
$bt = [char]96 # Backtick character
$tripleBt = "$bt$bt$bt"

Write-Host @"

  =============================================================
     $tadaEmoji RELEASE v$cleanVersion BUILT SUCCESSFULLY!
  =============================================================
  Output Binary:    $targetExe ($fileSizeMb MB)
  SHA-256 Hash:     $hash
  Checksums File:   $checksumsFile

  -------------------------------------------------------------
  $clipboardEmoji COPY & PASTE FOR GITHUB RELEASE NOTES:
  -------------------------------------------------------------
  ## $lockEmoji Checksums & Binary Verification
  | File | SHA-256 Checksum |
  | :--- | :--- |
  | **WireFox.exe** | ${bt}$hash${bt} |
  | **uninstall.ps1** | ${bt}$uninstallHash${bt} |
  | **verify.ps1** | ${bt}$verifyHash${bt} |

  Verify before running (PowerShell):
  ${tripleBt}powershell
  irm https://raw.githubusercontent.com/TalviFox/WireFox/main/verify.ps1 | iex
  ${tripleBt}
  -------------------------------------------------------------

  $packageEmoji GITHUB RELEASE ASSETS TO UPLOAD:
  1. publish\WireFox.exe
  2. publish\uninstall.ps1
  3. publish\verify.ps1
  4. publish\SHA256SUMS.txt
  5. publish\release_notes.md (Use this for the GitHub release body!)

  $rocketEmoji NEXT STEP (GIT PUSH):
  git push origin HEAD --tags
  =============================================================
"@ -ForegroundColor Green

# 8. Generate or Update release_notes.md
$releaseNotesPath = Join-Path $publishDir "release_notes.md"
$foxEmoji = [char]::ConvertFromUtf32(0x1F98A)
$memoEmoji = [char]::ConvertFromUtf32(0x1F4DD)
$lockEmoji = [char]::ConvertFromUtf32(0x1F512)
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

$checksumSection = @"
## $lockEmoji Checksums & Binary Verification

| File | SHA-256 Checksum |
| :--- | :--- |
| **WireFox.exe** | ${bt}$hash${bt} |
| **uninstall.ps1** | ${bt}$uninstallHash${bt} |
| **verify.ps1** | ${bt}$verifyHash${bt} |

Verify integrity before running (PowerShell):

${tripleBt}powershell
irm https://raw.githubusercontent.com/TalviFox/WireFox/main/verify.ps1 | iex
${tripleBt}
"@

if ($existingNotes -and $existingNotes -match "(?m)^## .*What's New in v$cleanVersion") {
    # Preserve existing custom changelog for this version, only update title and checksums table
    $updatedNotes = [regex]::Replace($existingNotes, "(?m)^# .*WireFox v.*$", "# $foxEmoji WireFox v$cleanVersion")
    $updatedNotes = [regex]::Replace($updatedNotes, "(?ms)^## [^\r\n]*Checksums & Binary Verification.*$", $checksumSection)
    [System.IO.File]::WriteAllText($releaseNotesPath, $updatedNotes, $utf8NoBom)
    Write-Host "[+] Updated checksums in existing release notes at $releaseNotesPath" -ForegroundColor Green
} else {
    $whatsNewBody = "- **<Feature or Fix>:** <Detailed description of changes made in this release>"
    $changelogPath = Join-Path $root "CHANGELOG.md"
    if (Test-Path $changelogPath) {
        $changelogContent = [System.IO.File]::ReadAllText($changelogPath, $utf8NoBom)
        $escapedVer = [regex]::Escape($cleanVersion)
        $sectionMatch = [regex]::Match($changelogContent, "(?ms)^## \[v$escapedVer\][^\r\n]*\r?\n(.*?)(?=^\s*---\s*$|^## \[|\z)")
        if ($sectionMatch.Success) {
            $bullets = ($sectionMatch.Groups[1].Value -split "`r?`n" | Where-Object { $_ -match '^\s*\*\s+' } | ForEach-Object { $_ -replace '^\s*\*\s+', '- ' }) -join "`r`n"
            if (-not [string]::IsNullOrWhiteSpace($bullets)) {
                $whatsNewBody = $bullets
            }
        }
    }

    $releaseNotesTemplate = @"
# $foxEmoji WireFox v$cleanVersion

WireFox bridges the missing link of WireGuard on Windows: intelligent background roaming and kernel-level tunnel watchdog protection.

## $memoEmoji What's New in v$cleanVersion

$whatsNewBody

Run PowerShell as Administrator to install or seamlessly upgrade in place:

${tripleBt}powershell
irm https://raw.githubusercontent.com/TalviFox/WireFox/main/install.ps1 | iex
${tripleBt}

$checksumSection
"@
    [System.IO.File]::WriteAllText($releaseNotesPath, $releaseNotesTemplate, $utf8NoBom)
    Write-Host "[+] Draft release notes saved to $releaseNotesPath" -ForegroundColor Green
}
