@echo off
setlocal
chcp 65001 >nul
title DITD Co-op Installer (MelonLoader v0.7.4 + .NET 6 + Co-op Mod)
set "DITD_BAT=%~f0"
set "DITD_ARG=%~1"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$c=[IO.File]::ReadAllText($env:DITD_BAT,[Text.Encoding]::UTF8); $m='#__DITD_'+'PS_START__'; $i=$c.IndexOf($m); if($i -lt 0){throw 'Installer payload missing'}; & ([ScriptBlock]::Create($c.Substring($i+$m.Length))) $env:DITD_BAT $env:DITD_ARG"
set "EXIT_CODE=%ERRORLEVEL%"
echo.
pause
exit /b %EXIT_CODE%
#__DITD_PS_START__
param(
    [string]$BatPath,
    [string]$ArgGameDir
)

$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$ScriptDir = Split-Path -Parent $BatPath
$MelonUrl = "https://github.com/LavaGang/MelonLoader/releases/download/v0.7.4/MelonLoader.x64.zip"
$DotnetUrl = "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/6.0.36/windowsdesktop-runtime-6.0.36-win-x64.exe"
$CoopLatestApi = "https://api.github.com/repos/FireChickenMP4/ditd-coop/releases/latest"
$CoopFallbackUrl = "https://github.com/FireChickenMP4/ditd-coop/releases/download/v0.5.2/ditd-coop-v0.5.2.zip"
$GameExeName = "Die in the Dungeon.exe"

Add-Type -AssemblyName System.IO.Compression.FileSystem

function Write-Info([string]$msg) { Write-Host "[INFO] $msg" -ForegroundColor Cyan }
function Write-Ok([string]$msg)   { Write-Host "[完成] $msg" -ForegroundColor Green }
function Write-Warn([string]$msg) { Write-Host "[提示] $msg" -ForegroundColor Yellow }
function Write-Err([string]$msg)  { Write-Host "[错误] $msg" -ForegroundColor Red }

function Normalize-GameDir([string]$raw) {
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    $p = $raw.Trim().Trim('"').Trim("'")
    if ([string]::IsNullOrWhiteSpace($p)) { return $null }
    if (Test-Path -LiteralPath $p -PathType Leaf) {
        $p = Split-Path -Parent $p
    }
    if (Test-Path -LiteralPath (Join-Path $p $GameExeName) -PathType Leaf) {
        return (Resolve-Path -LiteralPath $p).Path
    }
    return $null
}

function Find-SteamGameDir {
    $steamRoots = New-Object System.Collections.Generic.List[string]
    $regChecks = @(
        @{ Path = "HKCU:\Software\Valve\Steam"; Name = "SteamPath" },
        @{ Path = "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam"; Name = "InstallPath" },
        @{ Path = "HKLM:\SOFTWARE\Valve\Steam"; Name = "InstallPath" }
    )
    foreach ($rc in $regChecks) {
        try {
            $val = (Get-ItemProperty -Path $rc.Path -Name $rc.Name -ErrorAction SilentlyContinue).($rc.Name)
            if ($val) {
                $norm = $val.Replace("/", "\")
                if (-not $steamRoots.Contains($norm)) { $steamRoots.Add($norm) }
            }
        } catch {}
    }

    $libRoots = New-Object System.Collections.Generic.List[string]
    foreach ($sr in $steamRoots) {
        if (-not $libRoots.Contains($sr)) { $libRoots.Add($sr) }
        $vdf = Join-Path $sr "steamapps\libraryfolders.vdf"
        if (Test-Path -LiteralPath $vdf -PathType Leaf) {
            try {
                $vdfText = [IO.File]::ReadAllText($vdf, [Text.Encoding]::UTF8)
                foreach ($m in [regex]::Matches($vdfText, '"path"\s+"([^"]+)"')) {
                    $lp = $m.Groups[1].Value.Replace("\\", "\").Replace("/", "\")
                    if ($lp -and -not $libRoots.Contains($lp)) { $libRoots.Add($lp) }
                }
            } catch {}
        }
    }

    foreach ($envDir in @(${env:ProgramFiles(x86)}, $env:ProgramFiles)) {
        if ($envDir) {
            $p = Join-Path $envDir "Steam"
            if (-not $libRoots.Contains($p)) { $libRoots.Add($p) }
        }
    }
    foreach ($drive in (Get-PSDrive -PSProvider FileSystem -ErrorAction SilentlyContinue)) {
        foreach ($sub in @("SteamLibrary", "Steam", "Games\Steam")) {
            $p = Join-Path $drive.Root $sub
            if (-not $libRoots.Contains($p)) { $libRoots.Add($p) }
        }
    }

    foreach ($lib in $libRoots) {
        $cand = Join-Path $lib "steamapps\common\Die in the Dungeon"
        $ok = Normalize-GameDir $cand
        if ($ok) { return $ok }
    }
    return $null
}

function Set-CfgKey([string]$content, [string]$section, [string]$key, [string]$value) {
    $headerPattern = "(?m)^\[" + [regex]::Escape($section) + "\]\s*$"
    $match = [regex]::Match($content, $headerPattern)
    if (-not $match.Success) {
        $separator = if ($content.Length -gt 0 -and -not $content.EndsWith("`n")) { "`n" } else { "" }
        return $content + $separator + "[" + $section + "]`n" + $key + " = " + $value + "`n"
    }
    $start = $match.Index + $match.Length
    $rest = $content.Substring($start)
    $next = [regex]::Match($rest, "(?m)^\[[^\]]+\]\s*$")
    $end = if ($next.Success) { $start + $next.Index } else { $content.Length }
    $body = $content.Substring($start, $end - $start)
    $keyPattern = "(?m)^" + [regex]::Escape($key) + "\s*=.*$"
    $keyRegex = New-Object System.Text.RegularExpressions.Regex($keyPattern)
    if ($keyRegex.IsMatch($body)) {
        $body = $keyRegex.Replace($body, ($key + " = " + $value), 1)
    } else {
        $body = $body.TrimEnd([char[]]"`r`n") + "`n" + $key + " = " + $value + "`n"
    }
    return $content.Substring(0, $start) + $body + $content.Substring($end)
}

# 写入 UserData\Loader.cfg：隐藏 MelonLoader 控制台窗口并关闭调试模式（保留用户已有其他设置）。
function Set-LoaderCfg {
    $userData = Join-Path $GameDir "UserData"
    $cfgPath = Join-Path $userData "Loader.cfg"
    if (-not (Test-Path -LiteralPath $userData)) {
        [IO.Directory]::CreateDirectory($userData) | Out-Null
    }
    $text = if (Test-Path -LiteralPath $cfgPath) { [IO.File]::ReadAllText($cfgPath, [Text.Encoding]::UTF8) } else { "" }
    $text = Set-CfgKey $text "loader" "debug_mode" "false"
    $text = Set-CfgKey $text "console" "hide_console" "true"
    [IO.File]::WriteAllText($cfgPath, $text, (New-Object System.Text.UTF8Encoding($false)))
    Write-Ok "已配置 UserData\Loader.cfg: hide_console=true, debug_mode=false。"
}

function Test-DefenderBlockException($ex) {
    $cur = $ex
    while ($null -ne $cur) {
        if ($cur.HResult -eq -2147024671 -or $cur.HResult -eq -2147024670) { return $true }
        if ($cur.Message -match "virus|potentially unwanted|0x800700E1|0x800700E2|病毒|潜在不需要") { return $true }
        $cur = $cur.InnerException
    }
    return $false
}

function Download-File([string]$url, [string]$destPath, [string]$label) {
    Write-Info "正在下载 $label ..."
    Write-Host "       $url" -ForegroundColor DarkGray
    $partPath = "$destPath.part"
    if (Test-Path -LiteralPath $partPath) {
        Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
    }
    $curl = Get-Command "curl.exe" -ErrorAction SilentlyContinue
    $ok = $false
    if ($curl) {
        & $curl.Source -fL --retry 2 --connect-timeout 15 -o $partPath $url
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $partPath -PathType Leaf) -and ((Get-Item -LiteralPath $partPath).Length -gt 0)) {
            $ok = $true
        } else {
            Write-Warn "curl.exe 下载失败或文件被安全软件隔离 (exit=$LASTEXITCODE)，尝试回退到 PowerShell 下载..."
            if (Test-Path -LiteralPath $partPath) {
                Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
            }
        }
    }
    if (-not $ok) {
        $prevProg = $ProgressPreference
        $ProgressPreference = "SilentlyContinue"
        try {
            Invoke-WebRequest -Uri $url -OutFile $partPath -UseBasicParsing -Headers @{ "User-Agent" = "DITD-Coop-Installer" }
        } catch {
            if (Test-Path -LiteralPath $partPath) {
                Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
            }
            if (Test-DefenderBlockException $_.Exception) {
                throw "WINDOWS_DEFENDER_BLOCK::$label ($partPath)"
            }
            throw
        } finally {
            $ProgressPreference = $prevProg
        }
    }
    if (-not (Test-Path -LiteralPath $partPath -PathType Leaf) -or ((Get-Item -LiteralPath $partPath).Length -le 0)) {
        throw "下载失败或文件已被安全软件隔离: $label ($url)"
    }
    try {
        if (Test-Path -LiteralPath $destPath) {
            Remove-Item -LiteralPath $destPath -Force -ErrorAction SilentlyContinue
        }
        Move-Item -LiteralPath $partPath -Destination $destPath -Force
    } catch {
        if (Test-DefenderBlockException $_.Exception) {
            throw "WINDOWS_DEFENDER_BLOCK::$label ($destPath)"
        }
        throw
    }
}

function Expand-ZipOverwrite([string]$zipPath, [string]$destDir, [string]$label = "") {
    $destFull = (Resolve-Path -LiteralPath $destDir).Path
    if (-not $destFull.EndsWith("\")) { $destFull += "\" }
    $zip = $null
    try {
        $zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
        foreach ($entry in $zip.Entries) {
            if ([string]::IsNullOrEmpty($entry.FullName)) { continue }
            $rel = $entry.FullName.Replace("/", "\")
            $target = [IO.Path]::GetFullPath((Join-Path $destFull $rel))
            if (-not $target.StartsWith($destFull, [StringComparison]::OrdinalIgnoreCase)) {
                throw "检测到异常压缩包路径: $($entry.FullName)"
            }
            if ($entry.FullName.EndsWith("/") -or $entry.FullName.EndsWith("\")) {
                [IO.Directory]::CreateDirectory($target) | Out-Null
            } else {
                $parent = Split-Path -Parent $target
                if ($parent) {
                    [IO.Directory]::CreateDirectory($parent) | Out-Null
                }
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
            }
        }
    } catch {
        if (Test-DefenderBlockException $_.Exception) {
            $tag = if ($label) { "$label ($zipPath)" } else { $zipPath }
            throw "WINDOWS_DEFENDER_BLOCK::$tag"
        }
        throw
    } finally {
        if ($zip) { $zip.Dispose() }
    }
}

function Test-Dotnet6Desktop {
    $base = Join-Path $env:ProgramFiles "dotnet\shared\Microsoft.WindowsDesktop.App"
    if (-not (Test-Path -LiteralPath $base -PathType Container)) { return $false }
    $vers = Get-ChildItem -LiteralPath $base -Directory -Filter "6.*" -ErrorAction SilentlyContinue
    return ($null -ne $vers -and @($vers).Count -gt 0)
}

function Resolve-LatestCoopDownloadUrl {
    try {
        $resp = Invoke-RestMethod -Uri $CoopLatestApi -UseBasicParsing -TimeoutSec 10 -Headers @{ "User-Agent" = "DITD-Coop-Installer" }
        foreach ($asset in $resp.assets) {
            if ($asset.name -like "ditd-coop-*.zip" -and $asset.browser_download_url) {
                return [string]$asset.browser_download_url
            }
        }
    } catch {
        Write-Warn "查询最新版本 API 失败，回退至 v0.5.2 直链。"
    }
    return $CoopFallbackUrl
}

function Find-LocalArtifact([string[]]$searchDirs, [string]$pattern, [long]$minBytes = 1, [string]$excludePattern = "") {
    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $found = @()
    foreach ($d in $searchDirs) {
        if ([string]::IsNullOrWhiteSpace($d)) { continue }
        if (-not (Test-Path -LiteralPath $d -PathType Container)) { continue }
        $full = (Resolve-Path -LiteralPath $d).Path
        if (-not $seen.Add($full)) { continue }
        $items = Get-ChildItem -LiteralPath $full -Filter $pattern -File -ErrorAction SilentlyContinue |
            Where-Object {
                $_.Length -ge $minBytes -and (
                    [string]::IsNullOrEmpty($excludePattern) -or ($_.Name -notlike $excludePattern)
                )
            }
        if ($items) { $found += $items }
    }
    return ($found | Sort-Object LastWriteTime -Descending | Select-Object -First 1)
}

function Copy-ItemTree([string]$src, [string]$dst) {
    if (-not (Test-Path -LiteralPath $src)) { return }
    if (Test-Path -LiteralPath $src -PathType Container) {
        [IO.Directory]::CreateDirectory($dst) | Out-Null
        foreach ($child in Get-ChildItem -LiteralPath $src -Force) {
            Copy-ItemTree $child.FullName (Join-Path $dst $child.Name)
        }
    } else {
        $parent = Split-Path -Parent $dst
        if ($parent) {
            [IO.Directory]::CreateDirectory($parent) | Out-Null
        }
        try {
            Copy-Item -LiteralPath $src -Destination $dst -Force
        } catch {
            if (Test-DefenderBlockException $_.Exception) {
                throw "WINDOWS_DEFENDER_BLOCK::$src"
            }
            throw
        }
    }
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  DITD Co-op Windows 一键安装器" -ForegroundColor Cyan
Write-Host "  (MelonLoader v0.7.4 + .NET 6 Desktop Runtime + Co-op Mod)" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  说明: 仅安装 Mod 与运行库，绝不修改任何原版存档文件。" -ForegroundColor DarkGray
Write-Host ""

# 1. 定位游戏目录
$GameDir = Normalize-GameDir $ArgGameDir
if (-not $GameDir) {
    $GameDir = Normalize-GameDir $ScriptDir
}
if (-not $GameDir) {
    $GameDir = Find-SteamGameDir
}

if ($GameDir) {
    Write-Ok "已自动找到游戏目录: $GameDir"
    $ans = Read-Host "直接按回车使用该目录，或粘贴/拖入其他游戏目录"
    if (-not [string]::IsNullOrWhiteSpace($ans)) {
        $custom = Normalize-GameDir $ans
        if (-not $custom) {
            Write-Err "输入的路径下未找到 $GameExeName"
            exit 2
        }
        $GameDir = $custom
    }
} else {
    Write-Warn "未能自动定位《Die in the Dungeon》Steam 目录。"
    while (-not $GameDir) {
        $ans = Read-Host "请把游戏文件夹(或 Die in the Dungeon.exe)拖到此窗口后按回车"
        if ([string]::IsNullOrWhiteSpace($ans)) {
            Write-Err "已取消安装。"
            exit 2
        }
        $GameDir = Normalize-GameDir $ans
        if (-not $GameDir) {
            Write-Warn "该路径下未找到 $GameExeName，请重新输入。"
        }
    }
}

# 检查游戏进程是否正在运行
while (Get-Process -Name "Die in the Dungeon" -ErrorAction SilentlyContinue) {
    Write-Warn "检测到游戏正在运行，请先关闭游戏窗口后再按回车继续..."
    Read-Host | Out-Null
}

$CacheDir = Join-Path $env:LOCALAPPDATA "DITD-Coop-Installer-Cache"
[IO.Directory]::CreateDirectory($CacheDir) | Out-Null

$SearchDirs = @($ScriptDir, $GameDir, (Get-Location).Path, $CacheDir)

try {
    # 2. 检查 / 安装 .NET 6 Desktop Runtime (x64)
    Write-Host ""
    Write-Info "[1/3] 检查 .NET 6 Desktop Runtime (x64)..."
    if (Test-Dotnet6Desktop) {
        Write-Ok ".NET 6 Desktop Runtime (x64) 已就绪。"
    } else {
        Write-Warn "未检测到 .NET 6 Desktop Runtime (x64)，MelonLoader (IL2CPP) 启动需要此运行库。"
        $localDotnet = Find-LocalArtifact $SearchDirs "windowsdesktop-runtime-6*.exe" 1048576
        $dotnetExe = $null
        if ($localDotnet) {
            Write-Info "发现本地离线安装包: $($localDotnet.FullName)"
            $dotnetExe = $localDotnet.FullName
        } else {
            $yn = Read-Host "是否自动下载并安装官方 .NET 6.0.36 Desktop Runtime? [Y/n]"
            if ([string]::IsNullOrWhiteSpace($yn) -or $yn.Trim().ToLowerInvariant().StartsWith("y")) {
                $dotnetExe = Join-Path $CacheDir "windowsdesktop-runtime-6.0.36-win-x64.exe"
                Download-File $DotnetUrl $dotnetExe ".NET 6.0.36 Desktop Runtime (约 55 MB)"
            } else {
                Write-Warn "已跳过 .NET 6 安装；如启动报缺少 runtime，请自行安装 .NET 6 Desktop Runtime (x64)。"
            }
        }
        if ($dotnetExe) {
            Write-Info "正在启动 .NET 6 安装程序（如弹出 UAC 权限提示请点允许）..."
            try {
                $proc = Start-Process -FilePath $dotnetExe -ArgumentList "/install", "/passive", "/norestart" -Wait -PassThru
                if ($proc.ExitCode -ne 0 -and $proc.ExitCode -ne 3010) {
                    Write-Warn ".NET 6 安装程序返回退出码 $($proc.ExitCode)，将继续检查环境。"
                }
            } catch {
                if (Test-DefenderBlockException $_.Exception) {
                    throw "WINDOWS_DEFENDER_BLOCK::$dotnetExe"
                }
                Write-Warn "启动 .NET 6 安装程序失败或 UAC 被取消 ($($_.Exception.Message))，将继续安装 Mod；如游戏启动报缺少 .NET 6，请手动运行安装包。"
            }
            if (Test-Dotnet6Desktop) {
                Write-Ok ".NET 6 Desktop Runtime 安装完成。"
            } else {
                Write-Warn "未检测到安装后的 .NET 6 目录，可能需要重启或手动安装。"
            }
        }
    }

    # 3. 安装 MelonLoader v0.7.4 (x64)
    Write-Host ""
    Write-Info "[2/3] 检查并安装 MelonLoader v0.7.4 (x64)..."
    $winhttpPath = Join-Path $GameDir "winhttp.dll"
    $disabledWinhttp = Join-Path $GameDir ".ditd-coop-disabled\winhttp.dll"
    $melonNet6Dir = Join-Path $GameDir "MelonLoader\net6"

    if (-not (Test-Path -LiteralPath $winhttpPath) -and (Test-Path -LiteralPath $disabledWinhttp)) {
        Write-Info "检测到此前切回原版时暂存的 winhttp.dll，正在恢复到联机模式..."
        Move-Item -LiteralPath $disabledWinhttp -Destination $winhttpPath -Force
    }

    $needMelon = $true
    if ((Test-Path -LiteralPath $winhttpPath) -and (Test-Path -LiteralPath $melonNet6Dir)) {
        $reinstall = Read-Host "游戏目录已存在 MelonLoader，按回车跳过（输入 R 重新覆盖安装 v0.7.4）"
        if ($reinstall.Trim().ToLowerInvariant() -ne "r") {
            $needMelon = $false
            Write-Ok "保留现有 MelonLoader。"
        }
    } elseif ((Test-Path -LiteralPath (Join-Path $GameDir "MelonLoader")) -and -not (Test-Path -LiteralPath $winhttpPath)) {
        Write-Warn "检测到游戏目录已有 MelonLoader\ 文件夹，但缺少 winhttp.dll（可能被安全软件隔离或未解压完整），将补装 MelonLoader。"
    }

    if ($needMelon) {
        $scriptHasUnpackedMelon = (Test-Path -LiteralPath (Join-Path $ScriptDir "winhttp.dll") -PathType Leaf) `
            -and (Test-Path -LiteralPath (Join-Path $ScriptDir "MelonLoader\net6") -PathType Container) `
            -and (-not [string]::Equals((Resolve-Path -LiteralPath $ScriptDir).Path.TrimEnd("\"), $GameDir.TrimEnd("\"), [StringComparison]::OrdinalIgnoreCase))

        $localMelon = Find-LocalArtifact $SearchDirs "MelonLoader*.zip" 1048576 "*x86*"
        if ($scriptHasUnpackedMelon) {
            Write-Info "使用同目录已解压的 MelonLoader 文件..."
            Copy-ItemTree (Join-Path $ScriptDir "winhttp.dll") (Join-Path $GameDir "winhttp.dll")
            Copy-ItemTree (Join-Path $ScriptDir "MelonLoader") (Join-Path $GameDir "MelonLoader")
            Write-Ok "MelonLoader 拷贝完成。"
        } else {
            if ($localMelon) {
                Write-Info "使用本地离线包: $($localMelon.FullName)"
                $melonZip = $localMelon.FullName
            } else {
                $melonZip = Join-Path $CacheDir "MelonLoader.x64.zip"
                Download-File $MelonUrl $melonZip "MelonLoader v0.7.4 (约 24 MB)"
            }
            Write-Info "正在解压 MelonLoader 到游戏目录..."
            Expand-ZipOverwrite $melonZip $GameDir "MelonLoader v0.7.4"
            Write-Ok "MelonLoader v0.7.4 安装完成。"
        }
    }

    Set-LoaderCfg

    # 4. 安装 DITD Co-op Mod
    Write-Host ""
    Write-Info "[3/3] 安装 DITD Co-op 联机 Mod..."
    $modCoreFiles = @(
        "Mods\DitdFramework.dll",
        "Mods\DitdCoop.GameAdapter.dll",
        "UserLibs\DitdCoop.Protocol.dll",
        "UserLibs\DitdCoop.Core.dll",
        "UserLibs\DitdCoop.Transport.Lan.dll",
        "UserLibs\DitdCoop.Transport.Steam.dll"
    )
    $hasUnpackedLocal = $true
    foreach ($mf in $modCoreFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $ScriptDir $mf) -PathType Leaf)) {
            $hasUnpackedLocal = $false
            break
        }
    }

    $sameDir = [string]::Equals(
        (Resolve-Path -LiteralPath $ScriptDir).Path.TrimEnd("\"),
        $GameDir.TrimEnd("\"),
        [StringComparison]::OrdinalIgnoreCase
    )

    if ($hasUnpackedLocal -and $sameDir) {
        Write-Ok "Mod 文件已位于游戏目录，无需重复拷贝。"
    } elseif ($hasUnpackedLocal) {
        Write-Info "使用同目录已解压的 Mod 文件..."
        foreach ($item in @("Mods", "UserLibs", "scripts", "docs", "COOP_GUIDE.md", "LICENSE")) {
            $src = Join-Path $ScriptDir $item
            if (Test-Path -LiteralPath $src) {
                Copy-ItemTree $src (Join-Path $GameDir $item)
            }
        }
        Write-Ok "DITD Co-op 文件拷贝完成。"
    } else {
        $localCoopZip = Find-LocalArtifact $SearchDirs "ditd-coop-*.zip" 10240
        if ($localCoopZip) {
            Write-Info "使用本地离线包: $($localCoopZip.FullName)"
            $coopZip = $localCoopZip.FullName
        } else {
            $coopUrl = Resolve-LatestCoopDownloadUrl
            $coopFileName = [IO.Path]::GetFileName(([Uri]$coopUrl).AbsolutePath)
            if ([string]::IsNullOrWhiteSpace($coopFileName) -or -not $coopFileName.EndsWith(".zip", [StringComparison]::OrdinalIgnoreCase)) {
                $coopFileName = "ditd-coop-latest.zip"
            }
            $coopZip = Join-Path $CacheDir $coopFileName
            Download-File $coopUrl $coopZip "DITD Co-op 最新 Release"
        }
        Write-Info "正在解压 DITD Co-op 到游戏目录..."
        Expand-ZipOverwrite $coopZip $GameDir "DITD Co-op Mod"
        Write-Ok "DITD Co-op 安装完成。"
    }

    # 5. 安装完整性校验
    Write-Host ""
    Write-Info "校验已安装文件..."
    $required = @(
        "winhttp.dll",
        "MelonLoader",
        "Mods\DitdFramework.dll",
        "Mods\DitdCoop.GameAdapter.dll",
        "UserLibs\DitdCoop.Protocol.dll",
        "UserLibs\DitdCoop.Core.dll",
        "UserLibs\DitdCoop.Transport.Lan.dll",
        "UserLibs\DitdCoop.Transport.Steam.dll"
    )
    $missing = @()
    foreach ($rel in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $GameDir $rel))) {
            $missing += $rel
        }
    }
    if ($missing.Count -gt 0) {
        Write-Err "安装不完整，缺少以下文件: $($missing -join ', ')"
        if ($missing -contains "winhttp.dll") {
            Write-Warn "检测到 winhttp.dll 缺失，通常是 Windows 安全中心在解压后将其隔离；请在 [Windows 安全中心 -> 保护历史记录] 中核实并还原，并将游戏目录加入排除项后重试。"
        }
        exit 4
    }

    Write-Host ""
    Write-Host "============================================================" -ForegroundColor Green
    Write-Host "  [完成] DITD Co-op 全部安装成功！" -ForegroundColor Green
    Write-Host "============================================================" -ForegroundColor Green
    Write-Host "  游戏目录: $GameDir"
    Write-Host "  1. 从 Steam 正常启动《Die in the Dungeon》即可。"
    Write-Host "  2. 首次启动 MelonLoader 会初始化 20~60 秒（黑框生成程序集），属正常现象。"
    Write-Host "  3. 进入游戏后按 F9 打开联机面板（支持 Steam P2P 好友邀请与 LAN TCP）。"
    Write-Host "  4. 联机自动只读继承原版存档进度并隔离保存，绝不修改原版存档。"
    Write-Host "  5. 想切回纯原版时，在游戏目录打开终端/PowerShell 执行:"
    Write-Host '     powershell -ExecutionPolicy Bypass -File "scripts\ditd-switch-mode.ps1" vanilla'
    exit 0
} catch {
    Write-Host ""
    $errMsg = $_.Exception.Message
    if ($errMsg -like "WINDOWS_DEFENDER_BLOCK::*" -or (Test-DefenderBlockException $_.Exception)) {
        $blockedItem = if ($errMsg -like "WINDOWS_DEFENDER_BLOCK::*") {
            $errMsg.Substring("WINDOWS_DEFENDER_BLOCK::".Length)
        } else {
            $errMsg
        }
        Write-Err "Windows 安全中心 / 杀毒软件拦截了压缩包或代理 DLL: $blockedItem"
        Write-Host ""
        Write-Host "原因说明:" -ForegroundColor Yellow
        Write-Host "  MelonLoader (开源 Unity Mod 加载器，通过 winhttp.dll + dobby.dll 注入游戏) 常被 Windows Defender 误报。"
        Write-Host "  如果目录里的压缩包或 winhttp.dll 突然消失，说明已被 Defender 移入隔离区，本脚本绝不会删除已下载的离线包。"
        Write-Host ""
        Write-Host "处理方法 (请由你确认后手动放行):" -ForegroundColor Yellow
        Write-Host "  1. 打开 [Windows 安全中心] -> [病毒和威胁防护] -> [保护历史记录]"
        Write-Host "     找到刚才拦截的条目，确认来源为官方 MelonLoader / 本项目后选择 [操作 -> 还原 / 在设备上允许]。"
        Write-Host "  2. 如重复拦截，可在 [病毒和威胁防护设置 -> 管理设置 -> 添加或删除排除项] 中"
        Write-Host "     将以下目录加入排除项:"
        Write-Host "       - 游戏目录: $GameDir"
        Write-Host "       - 缓存目录: $CacheDir"
        Write-Host "       - 脚本目录: $ScriptDir"
        Write-Host "  3. 放行后重新双击本脚本即可（已下载的包保留在缓存目录，无需重新下载）。"
    } else {
        Write-Err "安装失败: $errMsg"
        Write-Host "提示: 已下载成功的离线包保留在缓存目录 ($CacheDir)，重试时无需重新下载。" -ForegroundColor Yellow
        Write-Host "也可手动把 MelonLoader.x64.zip 和 ditd-coop-v0.5.2.zip 放到本脚本同目录后重试。" -ForegroundColor Yellow
    }
    exit 1
} finally {
    Get-ChildItem -LiteralPath $CacheDir -Filter "*.part" -File -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
}
