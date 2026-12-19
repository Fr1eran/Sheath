[CmdletBinding()]
param(
    [string]$Version = $env:SHEATH_VERSION,
    [string]$Dir = $env:SHEATH_INSTALL_DIR,
    [string]$Repo = $(if ($env:SHEATH_REPO) { $env:SHEATH_REPO } else { "Fr1eran/Sheath" })
)

$ErrorActionPreference = "Stop"

# Ensure TLS 1.2+ on Windows PowerShell 5.1
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {
}

function Fail([string]$Message) {
    Write-Error $Message
    exit 1
}

function Get-WindowsRid {
    $arch = $null
    try {
        $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    } catch {
    }

    switch -Regex ($arch) {
        '^X64$'   { return "win-x64" }
        '^Arm64$' { return "win-arm64" }
    }

    switch -Regex ($env:PROCESSOR_ARCHITECTURE) {
        '^AMD64$' { return "win-x64" }
        '^ARM64$' { return "win-arm64" }
        default   { Fail "Unsupported Windows CPU architecture: $($env:PROCESSOR_ARCHITECTURE) (supported: x64, arm64)." }
    }
}

function Resolve-LatestTag([string]$Repository) {
    $latestUrl = "https://github.com/$Repository/releases/latest"
    try {
        $request = [System.Net.HttpWebRequest]::Create($latestUrl)
        $request.Method = "HEAD"
        $request.AllowAutoRedirect = $true
        $request.UserAgent = "sheath-installer"
        $response = $request.GetResponse()
        try {
            $resolvedUrl = $response.ResponseUri.AbsoluteUri
        } finally {
            $response.Close()
        }
    } catch {
        Fail "Failed to resolve latest release from ${latestUrl}: $($_.Exception.Message)"
    }

    if ($resolvedUrl -match '/releases/tag/([^/?#]+)') {
        return $Matches[1]
    }

    Fail "No published release found at $latestUrl (resolved to: $resolvedUrl). Pass -Version <tag> explicitly if installing a pre-release."
}

function Verify-Sha256([string]$ArchivePath, [string]$ChecksumPath) {
    $line = (Get-Content -Path $ChecksumPath -Raw).Trim()
    if ($line -notmatch '^([0-9a-fA-F]{64})\s+') {
        Fail "Invalid SHA-256 checksum file format: $ChecksumPath"
    }

    $expected = $Matches[1].ToLowerInvariant()
    $actual = (Get-FileHash -Path $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()

    if ($actual -ne $expected) {
        Fail "SHA-256 checksum mismatch for $(Split-Path -Leaf $ArchivePath). Expected: $expected, Actual: $actual"
    }
}

function Add-ToUserPath([string]$TargetDir) {
    $normalizedTarget = $TargetDir.TrimEnd('\')
    $userPath = [Environment]::GetEnvironmentVariable("Path", [EnvironmentVariableTarget]::User)
    $entries = @()
    if (-not [string]::IsNullOrWhiteSpace($userPath)) {
        $entries = @($userPath -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    }

    $exists = $false
    foreach ($entry in $entries) {
        if ($entry.TrimEnd('\').Equals($normalizedTarget, [System.StringComparison]::OrdinalIgnoreCase)) {
            $exists = $true
            break
        }
    }

    if (-not $exists) {
        $newUserPath = (@($entries) + @($normalizedTarget)) -join ';'
        [Environment]::SetEnvironmentVariable("Path", $newUserPath, [EnvironmentVariableTarget]::User)
        Write-Output "Added '$normalizedTarget' to your user PATH."
    }

    $sessionEntries = @($env:Path -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    $inSession = $false
    foreach ($entry in $sessionEntries) {
        if ($entry.TrimEnd('\').Equals($normalizedTarget, [System.StringComparison]::OrdinalIgnoreCase)) {
            $inSession = $true
            break
        }
    }
    if (-not $inSession) {
        $env:Path = "$normalizedTarget;$env:Path"
    }
}

$rid = Get-WindowsRid
$installDir = if ([string]::IsNullOrWhiteSpace($Dir)) {
    Join-Path $env:LOCALAPPDATA "Programs\sheath"
} else {
    $Dir.Trim().TrimEnd('\')
}

$tag = if ([string]::IsNullOrWhiteSpace($Version)) {
    Write-Output "Resolving latest release for $Repo..."
    Resolve-LatestTag -Repository $Repo
} else {
    $Version.Trim()
}

$archiveName = "sheath-$tag-$rid.zip"
$checksumName = "$archiveName.sha256"
$baseUrl = "https://github.com/$Repo/releases/download/$tag"

$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("sheath-install-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null

try {
    $archivePath = Join-Path $tmpDir $archiveName
    $checksumPath = Join-Path $tmpDir $checksumName
    $extractDir = Join-Path $tmpDir "extract"

    Write-Output "Downloading $archiveName ($tag, $rid)..."
    Invoke-WebRequest -Uri "$baseUrl/$archiveName" -OutFile $archivePath -UseBasicParsing
    Invoke-WebRequest -Uri "$baseUrl/$checksumName" -OutFile $checksumPath -UseBasicParsing

    Write-Output "Verifying SHA-256 checksum..."
    Verify-Sha256 -ArchivePath $archivePath -ChecksumPath $checksumPath

    Expand-Archive -Path $archivePath -DestinationPath $extractDir -Force

    $extractedCli = Join-Path $extractDir "sheath.exe"
    $extractedHost = Join-Path $extractDir "sheath-host.exe"
    if (-not (Test-Path -Path $extractedCli -PathType Leaf)) {
        Fail "Archive $archiveName does not contain expected 'sheath.exe' binary."
    }
    if (-not (Test-Path -Path $extractedHost -PathType Leaf)) {
        Fail "Archive $archiveName does not contain expected 'sheath-host.exe' binary."
    }

    if (-not (Test-Path -Path $installDir -PathType Container)) {
        New-Item -ItemType Directory -Path $installDir -Force | Out-Null
    }

    foreach ($binName in @("sheath.exe", "sheath-host.exe")) {
        $src = Join-Path $extractDir $binName
        $dst = Join-Path $installDir $binName
        $staged = Join-Path $installDir (".$binName.tmp." + $PID)
        Copy-Item -Path $src -Destination $staged -Force
        Move-Item -Path $staged -Destination $dst -Force
    }

    Add-ToUserPath -TargetDir $installDir

    Write-Output "Installed sheath $tag (sheath.exe + sheath-host.exe) to $installDir"
    Write-Output "Open a new terminal (or run 'sheath --version' in this session) to start using Sheath."
} finally {
    if (Test-Path -Path $tmpDir) {
        Remove-Item -Path $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
