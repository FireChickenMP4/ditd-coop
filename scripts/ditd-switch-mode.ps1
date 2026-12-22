# Losslessly switch Die in the Dungeon between Vanilla and Co-op modes on Windows.
# Moves winhttp.dll (preferred) or Mods\Ditd*.dll into .ditd-coop-disabled\ and back.
# Never touches or deletes any SaveData*.bytes files.
param(
    [string]$GameDir = "",
    [Parameter(Position = 0)]
    [ValidateSet("vanilla", "coop", "status")]
    [string]$Mode
)

$ErrorActionPreference = "Stop"

function Find-GameDir {
    $candidates = @()
    if ($env:ProgramFiles) {
        $candidates += (Join-Path $env:ProgramFiles "Steam\steamapps\common\Die in the Dungeon")
    }
    if (${env:ProgramFiles(x86)}) {
        $candidates += (Join-Path ${env:ProgramFiles(x86)} "Steam\steamapps\common\Die in the Dungeon")
    }
    foreach ($drive in (Get-PSDrive -PSProvider FileSystem -ErrorAction SilentlyContinue)) {
        $steamLib = Join-Path $drive.Root "SteamLibrary\steamapps\common\Die in the Dungeon"
        $candidates += $steamLib
    }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Container) { return $candidate }
    }
    return $null
}

if (-not $GameDir) {
    $GameDir = Find-GameDir
    if (-not $GameDir) {
        Write-Error "[ERR] Could not auto-detect the Steam game directory; pass -GameDir <path>."
        exit 3
    }
}
if (-not (Test-Path -LiteralPath $GameDir -PathType Container)) {
    Write-Error "[ERR] Game directory does not exist: $GameDir"
    exit 3
}
if (-not $Mode) {
    Write-Error "usage: pwsh -File scripts/ditd-switch-mode.ps1 [-GameDir <path>] <vanilla|coop|status>"
    exit 2
}

$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$DisabledDir = Join-Path $GameDir ".ditd-coop-disabled"
$DisabledMods = Join-Path $DisabledDir "Mods"
$ModsDir = Join-Path $GameDir "Mods"

function Get-ActiveMods {
    if (Test-Path -LiteralPath $ModsDir) {
        return @(Get-ChildItem -LiteralPath $ModsDir -Filter "Ditd*.dll" -File -ErrorAction SilentlyContinue)
    }
    return @()
}
function Get-DisabledMods {
    if (Test-Path -LiteralPath $DisabledMods) {
        return @(Get-ChildItem -LiteralPath $DisabledMods -Filter "Ditd*.dll" -File -ErrorAction SilentlyContinue)
    }
    return @()
}
function Get-ModeStatus {
    $disabledWinhttp = Join-Path $DisabledDir "winhttp.dll"
    if (Test-Path -LiteralPath (Join-Path $GameDir "winhttp.dll")) { return "coop" }
    if (Test-Path -LiteralPath $disabledWinhttp) { return "vanilla" }
    if ((Get-ActiveMods).Count -gt 0) { return "coop" }
    if ((Get-DisabledMods).Count -gt 0) { return "vanilla" }
    return "unknown"
}

switch ($Mode) {
    "status" {
        $winhttp = "missing"
        if (Test-Path -LiteralPath (Join-Path $GameDir "winhttp.dll")) { $winhttp = "present" }
        elseif (Test-Path -LiteralPath (Join-Path $DisabledDir "winhttp.dll")) { $winhttp = "disabled" }
        Write-Output "game_dir=$GameDir"
        Write-Output "mode=$(Get-ModeStatus)"
        Write-Output "winhttp=$winhttp"
        Write-Output "mods_active=$((Get-ActiveMods).Count)"
        Write-Output "mods_disabled=$((Get-DisabledMods).Count)"
        Write-Output "save_files=untouched"
    }
    "vanilla" {
        New-Item -ItemType Directory -Force -Path $DisabledDir | Out-Null
        $activeWinhttp = Join-Path $GameDir "winhttp.dll"
        $disabledWinhttp = Join-Path $DisabledDir "winhttp.dll"
        if (Test-Path -LiteralPath $activeWinhttp) {
            Move-Item -LiteralPath $activeWinhttp -Destination $disabledWinhttp -Force
            Write-Output "[OK] vanilla: disabled winhttp.dll (moved to .ditd-coop-disabled\)"
        } elseif (Test-Path -LiteralPath $disabledWinhttp) {
            Write-Output "[OK] vanilla: winhttp.dll already disabled"
        } else {
            $mods = Get-ActiveMods
            if ($mods.Count -gt 0) {
                New-Item -ItemType Directory -Force -Path $DisabledMods | Out-Null
                foreach ($m in $mods) { Move-Item -LiteralPath $m.FullName -Destination $DisabledMods -Force }
                Write-Output "[OK] vanilla: no winhttp.dll found, disabled $($mods.Count) Mods\Ditd*.dll file(s)"
            } else {
                Write-Output "[OK] vanilla: already in vanilla state"
            }
        }
    }
    "coop" {
        $restored = 0
        $activeWinhttp = Join-Path $GameDir "winhttp.dll"
        $disabledWinhttp = Join-Path $DisabledDir "winhttp.dll"
        if (Test-Path -LiteralPath $disabledWinhttp) {
            if (-not (Test-Path -LiteralPath $activeWinhttp)) {
                Move-Item -LiteralPath $disabledWinhttp -Destination $activeWinhttp -Force
                $restored++
            } else {
                Write-Output "[WARN] both active and disabled winhttp.dll exist; keeping active copy"
            }
        }
        $disabledMods = Get-DisabledMods
        if ($disabledMods.Count -gt 0) {
            New-Item -ItemType Directory -Force -Path $ModsDir | Out-Null
            foreach ($m in $disabledMods) {
                Move-Item -LiteralPath $m.FullName -Destination $ModsDir -Force
                $restored++
            }
        }
        if ($restored -gt 0) {
            Write-Output "[OK] coop: restored $restored file(s) from .ditd-coop-disabled\"
        } elseif ((Test-Path -LiteralPath $activeWinhttp) -or ((Get-ActiveMods).Count -gt 0)) {
            Write-Output "[OK] coop: already in coop state"
        } else {
            Write-Output "[WARN] coop: no winhttp.dll or Mods\Ditd*.dll found; install MelonLoader + mod files first"
        }
    }
}
