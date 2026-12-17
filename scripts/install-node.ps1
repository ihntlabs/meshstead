# Standalone Windows installer for meshstead-node (NativeAOT single binary).
# Usage:
#   irm https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.ps1 | iex
#   .\install-node.ps1 -Version node-v0.4.0
# Environment overrides (useful with irm | iex):
#   $env:MESHSTEAD_NODE_VERSION      Specific GitHub release tag (default: latest)
#   $env:MESHSTEAD_NODE_INSTALL_DIR  Destination directory (default: "$env:LOCALAPPDATA\meshstead-node\bin")
#   $env:MESHSTEAD_NODE_REPO         GitHub owner/repo (default: jeffcj/meshstead-releases)

[CmdletBinding()]
param(
    [string]$Version = $env:MESHSTEAD_NODE_VERSION,
    [string]$InstallDir = $env:MESHSTEAD_NODE_INSTALL_DIR,
    [string]$Repo = $(if ($env:MESHSTEAD_NODE_REPO) { $env:MESHSTEAD_NODE_REPO } else { 'jeffcj/meshstead-releases' })
)

$ErrorActionPreference = 'Stop'
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {}

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $localAppData = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { Join-Path $HOME 'AppData\Local' }
    $InstallDir = Join-Path $localAppData 'meshstead-node\bin'
}

function Get-TargetRid {
    $arch = $env:PROCESSOR_ARCHITEW6432
    if ([string]::IsNullOrWhiteSpace($arch)) { $arch = $env:PROCESSOR_ARCHITECTURE }
    switch ($arch.ToUpperInvariant()) {
        'AMD64' { return 'win-x64' }
        'X64'   { return 'win-x64' }
        'ARM64' { return 'win-arm64' }
    }
    try {
        $rtArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
        switch ($rtArch) {
            'x64'   { return 'win-x64' }
            'arm64' { return 'win-arm64' }
        }
    } catch {}
    throw "Unsupported Windows architecture '$arch' (supported: win-x64, win-arm64). See https://github.com/$Repo/releases."
}

$rid = Get-TargetRid
$apiUrl = if ([string]::IsNullOrWhiteSpace($Version)) {
    "https://api.github.com/repos/$Repo/releases/latest"
} else {
    "https://api.github.com/repos/$Repo/releases/tags/$Version"
}

$headers = @{
    'Accept'     = 'application/vnd.github+json'
    'User-Agent' = 'meshstead-node-installer'
}
$ghToken = if ($env:GH_TOKEN) { $env:GH_TOKEN } else { $env:GITHUB_TOKEN }
if (-not [string]::IsNullOrWhiteSpace($ghToken)) {
    $headers['Authorization'] = "Bearer $ghToken"
}

Write-Host "==> Fetching release metadata from $apiUrl"
$release = Invoke-RestMethod -Uri $apiUrl -Headers $headers -Method Get

$asset = $release.assets | Where-Object { $_.name -match "^meshstead-node-.*-$([regex]::Escape($rid))\.zip$" } | Select-Object -First 1
$sumsAsset = $release.assets | Where-Object { $_.name -eq 'SHA256SUMS.txt' } | Select-Object -First 1

if (-not $asset) {
    throw "Could not find a release archive matching 'meshstead-node-*-$rid.zip' at $apiUrl. See https://github.com/$Repo/releases."
}
if (-not $sumsAsset) {
    throw "SHA256SUMS.txt asset is missing from this release; refusing unverified install."
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("meshstead-node-install-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {
    $archivePath = Join-Path $tempDir $asset.name
    $sumsPath = Join-Path $tempDir 'SHA256SUMS.txt'

    Write-Host "==> Downloading $($asset.name) ($rid)"
    Invoke-WebRequest -Uri $asset.browser_download_url -Headers $headers -OutFile $archivePath -UseBasicParsing

    Write-Host "==> Downloading SHA256SUMS.txt"
    Invoke-WebRequest -Uri $sumsAsset.browser_download_url -Headers $headers -OutFile $sumsPath -UseBasicParsing

    $expectedHash = $null
    foreach ($line in (Get-Content -Path $sumsPath)) {
        if ($line -match '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') {
            if ($Matches[2] -eq $asset.name) {
                $expectedHash = $Matches[1].ToLowerInvariant()
                break
            }
        }
    }

    if (-not $expectedHash) {
        throw "No checksum entry found for '$($asset.name)' in SHA256SUMS.txt."
    }

    $actualHash = (Get-FileHash -Path $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHash) {
        throw "SHA-256 verification failed for $($asset.name)! Expected: $expectedHash, Actual: $actualHash"
    }
    Write-Host "==> Verified SHA-256 ($actualHash)"

    $extractDir = Join-Path $tempDir 'extract'
    Expand-Archive -Path $archivePath -DestinationPath $extractDir -Force

    $extractedExe = Join-Path $extractDir 'meshstead-node.exe'
    if (-not (Test-Path -Path $extractedExe -PathType Leaf)) {
        throw "Archive did not contain expected binary 'meshstead-node.exe'."
    }

    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    $targetPath = Join-Path $InstallDir 'meshstead-node.exe'
    Move-Item -Path $extractedExe -Destination $targetPath -Force

    Write-Host ""
    Write-Host "Installed meshstead-node.exe to $targetPath"

    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $pathEntries = if ($userPath) { $userPath -split ';' | Where-Object { $_ } } else { @() }
    $inUserPath = $pathEntries | Where-Object { $_.TrimEnd('\') -ieq $InstallDir.TrimEnd('\') }

    if (-not $inUserPath) {
        Write-Host ""
        Write-Host "NOTE: $InstallDir is not currently in your User PATH."
        Write-Host "Add it permanently with:"
        Write-Host "  `$u = [Environment]::GetEnvironmentVariable('Path', 'User'); [Environment]::SetEnvironmentVariable('Path', ((`$u, '$InstallDir' | Where-Object { `$_ }) -join ';'), 'User')"
        Write-Host "Or for this session only:"
        Write-Host "  `$env:Path = `"$InstallDir;`$env:Path`""
    }

    Write-Host ""
    Write-Host "Next steps:"
    Write-Host "  1. Generate a pairing code in Meshstead (Settings -> Devices)."
    Write-Host "  2. Pair this machine:"
    Write-Host "       meshstead-node pair <your-meshstead-url> --code <MSN-XXXX-YYYY>"
    Write-Host "  3. Start the local bridge:"
    Write-Host "       meshstead-node run"
    Write-Host "     (Or install as a background service: meshstead-node service install)"
}
finally {
    if (Test-Path -Path $tempDir) {
        Remove-Item -Path $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
