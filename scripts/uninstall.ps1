[CmdletBinding()]
param(
    [string]$Dir = $env:SHEATH_INSTALL_DIR,
    [switch]$Purge,
    [switch]$Yes
)

$ErrorActionPreference = "Stop"

function Fail([string]$Message) {
    Write-Error $Message
    exit 1
}

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-WindowsNativeSudo {
    if ([Environment]::OSVersion.Version.Build -lt 26100) {
        return $false
    }
    if (-not (Get-Command sudo -ErrorAction SilentlyContinue)) {
        return $false
    }
    try {
        $val = Get-ItemPropertyValue -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Sudo" -Name "Enabled" -ErrorAction Stop
        return ($val -is [int] -and $val -ne 0)
    } catch {
        return $false
    }
}

function Find-SheathBinary([string]$ExplicitDir) {
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($ExplicitDir)) {
        $candidates += (Join-Path $ExplicitDir.Trim().TrimEnd('\') "sheath.exe")
    }
    $candidates += (Join-Path $env:LOCALAPPDATA "Programs\sheath\sheath.exe")

    foreach ($candidate in $candidates) {
        if (Test-Path -Path $candidate -PathType Leaf) {
            return $candidate
        }
    }

    $cmd = Get-Command sheath.exe -ErrorAction SilentlyContinue
    if ($cmd -and (Test-Path -Path $cmd.Source -PathType Leaf)) {
        return $cmd.Source
    }

    return $null
}

function Remove-FromUserPath([string]$TargetDir) {
    $normalizedTarget = $TargetDir.TrimEnd('\')
    $userPath = [Environment]::GetEnvironmentVariable("Path", [EnvironmentVariableTarget]::User)
    if (-not [string]::IsNullOrWhiteSpace($userPath)) {
        $filtered = @(
            $userPath -split ';' | Where-Object {
                -not [string]::IsNullOrWhiteSpace($_) -and
                -not $_.TrimEnd('\').Equals($normalizedTarget, [System.StringComparison]::OrdinalIgnoreCase)
            }
        )
        [Environment]::SetEnvironmentVariable("Path", ($filtered -join ';'), [EnvironmentVariableTarget]::User)
    }

    $sessionFiltered = @(
        $env:Path -split ';' | Where-Object {
            -not [string]::IsNullOrWhiteSpace($_) -and
            -not $_.TrimEnd('\').Equals($normalizedTarget, [System.StringComparison]::OrdinalIgnoreCase)
        }
    )
    $env:Path = $sessionFiltered -join ';'
}

function Remove-SheathService([string]$ExplicitDir) {
    $svc = Get-Service -Name "sheath" -ErrorAction SilentlyContinue
    if (-not $svc) {
        return
    }

    $sheathBin = Find-SheathBinary -ExplicitDir $ExplicitDir
    if (-not $sheathBin) {
        Fail "Found installed Windows service 'sheath', but could not locate 'sheath.exe' to run 'sheath service remove -y'. Aborting to prevent orphaned SCM services and %ProgramData%\sheath files."
    }

    Write-Host "Removing Windows system service 'sheath'..."
    if (Test-IsAdministrator) {
        & $sheathBin service remove -y
        if ($LASTEXITCODE -ne 0) {
            Fail "Failed to remove Windows service 'sheath' (exit code $LASTEXITCODE). Aborting before deleting binaries."
        }
        return
    }

    if (Test-WindowsNativeSudo) {
        & sudo $sheathBin service remove -y
        if ($LASTEXITCODE -ne 0) {
            Fail "Failed to remove Windows service 'sheath' via sudo (exit code $LASTEXITCODE). Aborting before deleting binaries."
        }
        return
    }

    Fail "Administrator privileges are required to remove the installed Windows service 'sheath'. Re-run uninstall.ps1 from an elevated PowerShell terminal (Run as Administrator)."
}

function Remove-Binaries([string]$ExplicitDir) {
    $installDir = if (-not [string]::IsNullOrWhiteSpace($ExplicitDir)) {
        $ExplicitDir.Trim().TrimEnd('\')
    } else {
        $found = Find-SheathBinary -ExplicitDir ""
        if ($found) { Split-Path -Parent $found } else { Join-Path $env:LOCALAPPDATA "Programs\sheath" }
    }

    $defaultInstallDir = (Join-Path $env:LOCALAPPDATA "Programs\sheath").TrimEnd('\')
    $removedAny = $false
    foreach ($binName in @("sheath.exe", "sheath-host.exe")) {
        $binPath = Join-Path $installDir $binName
        if (Test-Path -Path $binPath -PathType Leaf) {
            Remove-Item -Path $binPath -Force
            Write-Host "Removed binary: $binPath"
            $removedAny = $true
        }
    }

    $dirRemoved = $false
    if ((Test-Path -Path $installDir -PathType Container) -and ((Get-ChildItem -Path $installDir -Force | Measure-Object).Count -eq 0)) {
        Remove-Item -Path $installDir -Force
        Write-Host "Removed empty directory: $installDir"
        $dirRemoved = $true
    }

    $isDefaultDir = $installDir.Equals($defaultInstallDir, [System.StringComparison]::OrdinalIgnoreCase)
    if ($dirRemoved -or $isDefaultDir -or -not (Test-Path -Path $installDir -PathType Container)) {
        Remove-FromUserPath -TargetDir $installDir
    }

    if (-not $removedAny) {
        Write-Host "No sheath binaries found in '$installDir'."
    }
}

function Invoke-DataPurge {
    $dataDir = Join-Path $env:LOCALAPPDATA "sheath"
    $configDir = Join-Path $env:APPDATA "sheath"
    $programDataDir = Join-Path $env:ProgramData "sheath"

    $doPurge = $Purge.IsPresent
    if (-not $doPurge -and -not $Yes.IsPresent -and [Environment]::UserInteractive) {
        $answer = Read-Host "Remove sheath data and configuration directories? [y/N]"
        if ($answer -match '^(y|yes)$') {
            $doPurge = $true
        }
    }

    if ($doPurge) {
        foreach ($userDir in @($dataDir, $configDir)) {
            if (Test-Path -Path $userDir -PathType Container) {
                Remove-Item -Path $userDir -Recurse -Force
                Write-Host "Removed directory: $userDir"
            }
        }

        if (Test-Path -Path $programDataDir -PathType Container) {
            Write-Host "Removing system directory ($programDataDir)..."
            if (Test-IsAdministrator) {
                Remove-Item -Path $programDataDir -Recurse -Force
                Write-Host "Removed directory: $programDataDir"
            } elseif (Test-WindowsNativeSudo) {
                & sudo powershell -NoProfile -Command "Remove-Item -LiteralPath '$programDataDir' -Recurse -Force"
                if ($LASTEXITCODE -ne 0) {
                    Fail "Failed to remove '$programDataDir' via sudo."
                }
                Write-Host "Removed directory: $programDataDir"
            } else {
                Fail "Administrator privileges are required to remove '$programDataDir'. Re-run with -Purge from an elevated PowerShell terminal."
            }
        }
    } else {
        Write-Host "Preserved sheath data/config directories (pass -Purge to remove):"
        if (Test-Path -Path $dataDir)        { Write-Host "  Data:   $dataDir" }
        if (Test-Path -Path $configDir)      { Write-Host "  Config: $configDir" }
        if (Test-Path -Path $programDataDir) { Write-Host "  System: $programDataDir" }
    }

    Write-Host "User-managed sing-box configurations were not modified."
}

Remove-SheathService -ExplicitDir $Dir
Remove-Binaries -ExplicitDir $Dir
Invoke-DataPurge
Write-Host "Sheath uninstall complete."
