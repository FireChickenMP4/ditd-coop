#!/usr/bin/env bash
# Die in the Dungeon Co-op Linux / Steam Deck 一键安装器
# 安装 MelonLoader v0.7.4 (x64) + .NET 6 Desktop Runtime (Proton prefix) + DITD Co-op Mod
# 优先使用同目录离线包（MelonLoader.x64.zip / windowsdesktop-runtime-6*.exe / ditd-coop-*.zip），缺失时自动联网下载。
# 绝不触碰任何原版 SaveData*.bytes 存档文件。
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
APP_ID="2026820"
GAME_EXE="Die in the Dungeon.exe"
MELON_URL="https://github.com/LavaGang/MelonLoader/releases/download/v0.7.4/MelonLoader.x64.zip"
DOTNET_URL="https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/6.0.36/windowsdesktop-runtime-6.0.36-win-x64.exe"
COOP_LATEST_API="https://api.github.com/repos/FireChickenMP4/ditd-coop/releases/latest"
COOP_FALLBACK_URL="https://github.com/FireChickenMP4/ditd-coop/releases/download/v0.5.0/ditd-coop-v0.5.0.zip"

GAME_DIR=""
ASSUME_YES=0
SKIP_DOTNET=0
FORCE_MELON=0

usage() {
    cat <<'EOF'
用法: bash install-ditd-coop.sh [选项] [游戏目录]

选项:
  --game-dir <路径>   手动指定《Die in the Dungeon》游戏目录
  -y, --yes           非交互模式（自动确认默认选项）
  --skip-dotnet       跳过 Proton prefix 内的 .NET 6 Desktop Runtime 安装
  --force-melon       即使已存在 MelonLoader 也强制重新覆盖安装 v0.7.4
  -h, --help          显示帮助
EOF
}

while [ $# -gt 0 ]; do
    case "$1" in
        --game-dir)
            [ $# -ge 2 ] || { echo "[错误] --game-dir 需要路径参数" >&2; exit 2; }
            GAME_DIR="$2"
            shift 2
            ;;
        -y|--yes)
            ASSUME_YES=1
            shift
            ;;
        --skip-dotnet)
            SKIP_DOTNET=1
            shift
            ;;
        --force-melon)
            FORCE_MELON=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        -*)
            echo "[错误] 未知参数: $1" >&2
            usage >&2
            exit 2
            ;;
        *)
            GAME_DIR="$1"
            shift
            ;;
    esac
done

log_info() { echo "[INFO] $*"; }
log_ok()   { echo "[完成] $*"; }
log_warn() { echo "[提示] $*"; }
log_err()  { echo "[错误] $*" >&2; }

normalize_game_dir() {
    local raw="${1:-}"
    raw="${raw#\"}"
    raw="${raw%\"}"
    raw="${raw#\'}"
    raw="${raw%\'}"
    [ -n "$raw" ] || return 1
    if [ -f "$raw" ]; then
        raw="$(dirname "$raw")"
    fi
    if [ -f "$raw/$GAME_EXE" ]; then
        (cd "$raw" && pwd -P)
        return 0
    fi
    return 1
}

list_steam_roots() {
    local cand
    for cand in \
        "$HOME/.local/share/Steam" \
        "$HOME/.steam/steam" \
        "$HOME/.steam/root" \
        "$HOME/.steam/debian-installation" \
        "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam"; do
        if [ -d "$cand/steamapps" ]; then
            (cd "$cand" && pwd -P)
        fi
    done | awk '!seen[$0]++'
}

list_steam_libraries() {
    local root vdf path
    while IFS= read -r root; do
        [ -n "$root" ] || continue
        echo "$root"
        vdf="$root/steamapps/libraryfolders.vdf"
        if [ -f "$vdf" ]; then
            while IFS= read -r path; do
                if [ -n "$path" ] && [ -d "$path/steamapps" ]; then
                    (cd "$path" && pwd -P)
                fi
            done < <(grep -oE '"path"[[:space:]]+"[^"]+"' "$vdf" 2>/dev/null | sed -E 's/^"path"[[:space:]]+"([^"]+)"$/\1/; s#\\\\#/#g')
        fi
    done < <(list_steam_roots) | awk '!seen[$0]++'
}

find_steam_game_dir() {
    local lib cand
    while IFS= read -r lib; do
        cand="$lib/steamapps/common/Die in the Dungeon"
        if normalize_game_dir "$cand" >/dev/null 2>&1; then
            normalize_game_dir "$cand"
            return 0
        fi
    done < <(list_steam_libraries)
    return 1
}

find_steam_client_root() {
    list_steam_roots | head -n 1
}

find_compatdata_dir() {
    local lib cand
    # 优先选择游戏所在 Steam 库的 compatdata
    local game_lib
    game_lib="$(cd "$GAME_DIR/../../.." 2>/dev/null && pwd -P || true)"
    if [ -n "$game_lib" ] && [ -d "$game_lib/steamapps/compatdata/$APP_ID" ]; then
        echo "$game_lib/steamapps/compatdata/$APP_ID"
        return 0
    fi
    while IFS= read -r lib; do
        cand="$lib/steamapps/compatdata/$APP_ID"
        if [ -d "$cand" ]; then
            echo "$cand"
            return 0
        fi
    done < <(list_steam_libraries)
    # 尚未生成 compatdata 时回退到主 Steam 根
    local root
    root="$(find_steam_client_root || true)"
    if [ -n "$root" ]; then
        echo "$root/steamapps/compatdata/$APP_ID"
        return 0
    fi
    return 1
}

find_proton_bin() {
    local lib name cand
    while IFS= read -r lib; do
        for name in \
            "Proton - Experimental" \
            "Proton 10.0" \
            "Proton 9.0 (Beta)" \
            "Proton 9.0" \
            "Proton 8.0"; do
            cand="$lib/steamapps/common/$name/proton"
            if [ -x "$cand" ]; then
                echo "$cand"
                return 0
            fi
        done
        for cand in "$lib/steamapps/common"/Proton*/proton; do
            if [ -x "$cand" ]; then
                echo "$cand"
                return 0
            fi
        done
    done < <(list_steam_libraries)
    local root
    while IFS= read -r root; do
        for cand in "$root/compatibilitytools.d"/*/proton; do
            if [ -x "$cand" ]; then
                echo "$cand"
                return 0
            fi
        done
    done < <(list_steam_roots)
    return 1
}

download_file() {
    local url="$1"
    local dest="$2"
    local label="$3"
    local part="${dest}.part"
    rm -f "$part"
    log_info "正在下载 $label ..."
    echo "       $url"
    if command -v curl >/dev/null 2>&1; then
        curl -fL --retry 2 --connect-timeout 15 -o "$part" "$url"
    elif command -v wget >/dev/null 2>&1; then
        wget -O "$part" "$url"
    else
        log_err "系统缺少 curl 或 wget，无法自动下载；请把离线包放至脚本同目录。"
        return 1
    fi
    [ -s "$part" ] || { rm -f "$part"; log_err "下载结果为空: $url"; return 1; }
    mv -f "$part" "$dest"
}

extract_zip_overwrite() {
    local zip_path="$1"
    local dest_dir="$2"
    if command -v python3 >/dev/null 2>&1; then
        python3 - "$zip_path" "$dest_dir" <<'PY'
import pathlib, sys, zipfile
zip_path = pathlib.Path(sys.argv[1])
dest_dir = pathlib.Path(sys.argv[2]).resolve()
with zipfile.ZipFile(zip_path, "r") as zf:
    for info in zf.infolist():
        if not info.filename:
            continue
        target = (dest_dir / info.filename).resolve()
        if dest_dir != target and dest_dir not in target.parents:
            raise RuntimeError(f"unsafe zip entry path: {info.filename}")
        if info.is_dir():
            target.mkdir(parents=True, exist_ok=True)
        else:
            target.parent.mkdir(parents=True, exist_ok=True)
            with zf.open(info, "r") as src, open(target, "wb") as dst:
                dst.write(src.read())
            mode = (info.external_attr >> 16) & 0o777
            if mode:
                target.chmod(mode)
            elif target.suffix == ".sh":
                target.chmod(0o755)
PY
    elif command -v unzip >/dev/null 2>&1; then
        unzip -oq "$zip_path" -d "$dest_dir"
    else
        log_err "系统缺少 python3 或 unzip，无法解压 $zip_path"
        return 1
    fi
}

resolve_latest_coop_url() {
    if command -v curl >/dev/null 2>&1 && command -v python3 >/dev/null 2>&1; then
        local resolved
        resolved="$(curl -fsSL --connect-timeout 10 -H "User-Agent: DITD-Coop-Installer" "$COOP_LATEST_API" 2>/dev/null | python3 -c '
import json, sys
try:
    data = json.load(sys.stdin)
    for a in data.get("assets", []):
        name = a.get("name", "")
        url = a.get("browser_download_url", "")
        if name.startswith("ditd-coop-") and name.endswith(".zip") and url:
            print(url)
            break
except Exception:
    pass
' 2>/dev/null || true)"
        if [ -n "$resolved" ]; then
            echo "$resolved"
            return 0
        fi
    fi
    echo "$COOP_FALLBACK_URL"
}

find_local_artifact() {
    local pattern="$1"
    local min_bytes="${2:-1}"
    local exclude_substr="${3:-}"
    local d f base best="" best_mtime=0 mtime size
    for d in "$SCRIPT_DIR" "$GAME_DIR" "$PWD" "$CACHE_DIR"; do
        [ -d "$d" ] || continue
        for f in "$d"/$pattern; do
            [ -f "$f" ] || continue
            base="$(basename "$f")"
            if [ -n "$exclude_substr" ] && [[ "${base,,}" == *"${exclude_substr,,}"* ]]; then
                continue
            fi
            size="$(stat -L -c '%s' "$f" 2>/dev/null || echo 0)"
            [ "$size" -ge "$min_bytes" ] || continue
            mtime="$(stat -L -c '%Y' "$f" 2>/dev/null || echo 0)"
            if [ -z "$best" ] || [ "$mtime" -gt "$best_mtime" ]; then
                best="$f"
                best_mtime="$mtime"
            fi
        done
    done
    if [ -n "$best" ]; then
        echo "$best"
    fi
}

has_dotnet6_in_prefix() {
    local compat="$1"
    local base="$compat/pfx/drive_c/Program Files/dotnet/shared/Microsoft.WindowsDesktop.App"
    [ -d "$base" ] && ls -d "$base"/6.* >/dev/null 2>&1
}

# 写入 UserData/Loader.cfg：隐藏 MelonLoader 控制台窗口并关闭调试模式（保留用户已有其他设置）。
configure_loader_cfg() {
    local cfg="$GAME_DIR/UserData/Loader.cfg"
    mkdir -p "$GAME_DIR/UserData"
    if command -v python3 >/dev/null 2>&1; then
        python3 - "$cfg" <<'PY'
import pathlib
import re
import sys

path = pathlib.Path(sys.argv[1])
text = path.read_text(encoding="utf-8") if path.exists() else ""


def set_key(content, section, key, value):
    header = re.compile(r"(?m)^\[" + re.escape(section) + r"\]\s*$")
    match = header.search(content)
    if not match:
        prefix = content if (not content or content.endswith("\n")) else content + "\n"
        return prefix + f"[{section}]\n{key} = {value}\n"
    start = match.end()
    rest = content[start:]
    next_header = re.search(r"(?m)^\[[^\]]+\]\s*$", rest)
    end = start + (next_header.start() if next_header else len(rest))
    body = content[start:end]
    key_re = re.compile(r"(?m)^" + re.escape(key) + r"\s*=.*$")
    if key_re.search(body):
        body = key_re.sub(f"{key} = {value}", body, count=1)
    else:
        body = body.rstrip("\n") + f"\n{key} = {value}\n"
    return content[:start] + body + content[end:]


text = set_key(text, "loader", "debug_mode", "false")
text = set_key(text, "console", "hide_console", "true")
path.write_text(text, encoding="utf-8")
PY
        log_ok "已配置 UserData/Loader.cfg: hide_console=true, debug_mode=false。"
    elif [ ! -f "$cfg" ]; then
        printf '[loader]\ndebug_mode = false\n\n[console]\nhide_console = true\n' > "$cfg"
        log_ok "已创建 UserData/Loader.cfg: hide_console=true, debug_mode=false。"
    else
        log_warn "缺少 python3，跳过修改已有 UserData/Loader.cfg；可手动把 [console] hide_console 设为 true 隐藏控制台。"
    fi
}

echo "============================================================"
echo "  DITD Co-op Linux / Steam Deck 一键安装器"
echo "  (MelonLoader v0.7.4 + .NET 6 Proton + Co-op Mod)"
echo "============================================================"
echo "  说明: 仅安装 Mod 与运行库，绝不修改任何原版存档文件。"
echo ""

# 1. 定位游戏目录
if [ -n "$GAME_DIR" ]; then
    GAME_DIR="$(normalize_game_dir "$GAME_DIR")" || {
        log_err "指定路径下未找到 $GAME_EXE: $GAME_DIR"
        exit 2
    }
else
    GAME_DIR="$(normalize_game_dir "$SCRIPT_DIR" 2>/dev/null || find_steam_game_dir 2>/dev/null || true)"
    if [ -n "$GAME_DIR" ]; then
        log_ok "已自动找到游戏目录: $GAME_DIR"
        if [ "$ASSUME_YES" -eq 0 ]; then
            read -r -p "直接按回车使用该目录，或输入其他游戏目录: " ans || true
            if [ -n "${ans:-}" ]; then
                GAME_DIR="$(normalize_game_dir "$ans")" || {
                    log_err "输入路径下未找到 $GAME_EXE"
                    exit 2
                }
            fi
        fi
    else
        if [ "$ASSUME_YES" -eq 1 ]; then
            log_err "未能自动找到《Die in the Dungeon》目录，请通过 --game-dir 指定。"
            exit 2
        fi
        log_warn "未能自动定位《Die in the Dungeon》Steam 目录。"
        while [ -z "$GAME_DIR" ]; do
            read -r -p "请输入游戏目录路径（直接回车取消）: " ans || true
            [ -n "${ans:-}" ] || { log_err "已取消安装。"; exit 2; }
            GAME_DIR="$(normalize_game_dir "$ans" 2>/dev/null || true)"
            [ -n "$GAME_DIR" ] || log_warn "该路径下未找到 $GAME_EXE，请重新输入。"
        done
    fi
fi

while pgrep -f '(^|[/\\])Die in the Dungeon\.exe([[:space:]]|$)' >/dev/null 2>&1; do
    log_warn "检测到《Die in the Dungeon》正在运行，请先关闭游戏再继续。"
    if [ "$ASSUME_YES" -eq 1 ]; then
        break
    fi
    read -r -p "关闭游戏后按回车继续..." _ || true
done

CACHE_DIR="${XDG_CACHE_HOME:-$HOME/.cache}/ditd-coop-installer"
mkdir -p "$CACHE_DIR"
trap 'rm -f "$CACHE_DIR"/*.part' EXIT

# 2. 安装 MelonLoader v0.7.4 (x64)
echo ""
log_info "[1/3] 检查并安装 MelonLoader v0.7.4 (x64)..."
if [ ! -f "$GAME_DIR/winhttp.dll" ] && [ -f "$GAME_DIR/.ditd-coop-disabled/winhttp.dll" ]; then
    log_info "检测到此前切回原版时暂存的 winhttp.dll，正在恢复到联机模式..."
    mv -f "$GAME_DIR/.ditd-coop-disabled/winhttp.dll" "$GAME_DIR/winhttp.dll"
fi

NEED_MELON=1
if [ "$FORCE_MELON" -eq 0 ] && [ -f "$GAME_DIR/winhttp.dll" ] && [ -d "$GAME_DIR/MelonLoader/net6" ]; then
    if [ "$ASSUME_YES" -eq 1 ]; then
        NEED_MELON=0
        log_ok "游戏目录已存在 MelonLoader，跳过覆盖。"
    else
        read -r -p "游戏目录已存在 MelonLoader，按回车跳过（输入 r 重新覆盖安装 v0.7.4）: " ans || true
        if [ "${ans,,}" != "r" ]; then
            NEED_MELON=0
            log_ok "保留现有 MelonLoader。"
        fi
    fi
elif [ -d "$GAME_DIR/MelonLoader" ] && [ ! -f "$GAME_DIR/winhttp.dll" ]; then
    log_warn "检测到游戏目录已有 MelonLoader/ 文件夹，但缺少 winhttp.dll，将补装 MelonLoader。"
fi

if [ "$NEED_MELON" -eq 1 ]; then
    if [ "$SCRIPT_DIR" != "$GAME_DIR" ] && [ -f "$SCRIPT_DIR/winhttp.dll" ] && [ -d "$SCRIPT_DIR/MelonLoader/net6" ]; then
        log_info "使用同目录已解压的 MelonLoader 文件..."
        cp -a "$SCRIPT_DIR/winhttp.dll" "$GAME_DIR/"
        cp -a "$SCRIPT_DIR/MelonLoader" "$GAME_DIR/"
        log_ok "MelonLoader 拷贝完成。"
    else
        LOCAL_MELON="$(find_local_artifact 'MelonLoader*.zip' 1048576 'x86' || true)"
        if [ -n "$LOCAL_MELON" ] && [ -f "$LOCAL_MELON" ]; then
            log_info "使用本地离线包: $LOCAL_MELON"
            MELON_ZIP="$LOCAL_MELON"
        else
            MELON_ZIP="$CACHE_DIR/MelonLoader.x64.zip"
            download_file "$MELON_URL" "$MELON_ZIP" "MelonLoader v0.7.4 (约 24 MB)"
        fi
        log_info "正在解压 MelonLoader 到游戏目录..."
        extract_zip_overwrite "$MELON_ZIP" "$GAME_DIR"
        log_ok "MelonLoader v0.7.4 安装完成。"
    fi
fi

configure_loader_cfg

# 3. 安装 DITD Co-op Mod
echo ""
log_info "[2/3] 安装 DITD Co-op 联机 Mod..."
HAS_UNPACKED=1
for mf in \
    "Mods/DitdFramework.dll" \
    "Mods/DitdCoop.GameAdapter.dll" \
    "UserLibs/DitdCoop.Protocol.dll" \
    "UserLibs/DitdCoop.Core.dll" \
    "UserLibs/DitdCoop.Transport.Lan.dll" \
    "UserLibs/DitdCoop.Transport.Steam.dll"; do
    if [ ! -f "$SCRIPT_DIR/$mf" ]; then
        HAS_UNPACKED=0
        break
    fi
done

if [ "$HAS_UNPACKED" -eq 1 ] && [ "$SCRIPT_DIR" = "$GAME_DIR" ]; then
    log_ok "Mod 文件已位于游戏目录，无需重复拷贝。"
elif [ "$HAS_UNPACKED" -eq 1 ]; then
    log_info "使用同目录已解压的 Mod 文件..."
    for item in Mods UserLibs scripts docs COOP_GUIDE.md LICENSE; do
        if [ -e "$SCRIPT_DIR/$item" ]; then
            cp -a "$SCRIPT_DIR/$item" "$GAME_DIR/"
        fi
    done
    log_ok "DITD Co-op 文件拷贝完成。"
else
    LOCAL_COOP_ZIP="$(find_local_artifact 'ditd-coop-*.zip' 10240 || true)"
    if [ -n "$LOCAL_COOP_ZIP" ] && [ -f "$LOCAL_COOP_ZIP" ]; then
        log_info "使用本地离线包: $LOCAL_COOP_ZIP"
        COOP_ZIP="$LOCAL_COOP_ZIP"
    else
        COOP_URL="$(resolve_latest_coop_url)"
        COOP_NAME="$(basename "${COOP_URL%%\?*}")"
        [[ "$COOP_NAME" == *.zip ]] || COOP_NAME="ditd-coop-latest.zip"
        COOP_ZIP="$CACHE_DIR/$COOP_NAME"
        download_file "$COOP_URL" "$COOP_ZIP" "DITD Co-op 最新 Release"
    fi
    log_info "正在解压 DITD Co-op 到游戏目录..."
    extract_zip_overwrite "$COOP_ZIP" "$GAME_DIR"
    log_ok "DITD Co-op 安装完成。"
fi

# 4. 为 Steam Proton prefix 安装 .NET 6 Desktop Runtime (x64)
echo ""
log_info "[3/3] 检查 Steam Proton prefix (AppID $APP_ID) 中的 .NET 6 Desktop Runtime..."
if [ "$SKIP_DOTNET" -eq 1 ]; then
    log_warn "已按 --skip-dotnet 跳过 .NET 6 安装。"
else
    COMPAT_DIR="$(find_compatdata_dir || true)"
    STEAM_ROOT="$(find_steam_client_root || true)"
    PROTON_BIN="$(find_proton_bin || true)"

    if [ -n "$COMPAT_DIR" ] && has_dotnet6_in_prefix "$COMPAT_DIR"; then
        log_ok "Proton prefix 内已安装 .NET 6 Desktop Runtime: $COMPAT_DIR"
    elif [ -z "$COMPAT_DIR" ] || [ -z "$STEAM_ROOT" ] || [ -z "$PROTON_BIN" ]; then
        log_warn "未完整检测到 Steam Proton 环境（compatdata=${COMPAT_DIR:-缺失}, proton=${PROTON_BIN:-缺失}），跳过自动安装 .NET 6。"
        log_warn "如启动报缺少 .NET 6 Runtime，请先在 Steam 正常启动一次游戏生成 Proton prefix，再重新运行本脚本。"
    else
        DO_DOTNET=1
        if [ "$ASSUME_YES" -eq 0 ]; then
            read -r -p "是否自动向 Proton prefix ($COMPAT_DIR) 安装 .NET 6.0.36 Desktop Runtime? [Y/n] " yn || true
            if [ -n "${yn:-}" ] && [[ ! "${yn,,}" =~ ^y ]]; then
                DO_DOTNET=0
            fi
        fi
        if [ "$DO_DOTNET" -eq 1 ]; then
            LOCAL_DOTNET="$(find_local_artifact 'windowsdesktop-runtime-6*.exe' 1048576 || true)"
            if [ -n "$LOCAL_DOTNET" ] && [ -f "$LOCAL_DOTNET" ]; then
                log_info "使用本地离线包: $LOCAL_DOTNET"
                DOTNET_EXE="$LOCAL_DOTNET"
            else
                DOTNET_EXE="$CACHE_DIR/windowsdesktop-runtime-6.0.36-win-x64.exe"
                download_file "$DOTNET_URL" "$DOTNET_EXE" ".NET 6.0.36 Desktop Runtime (约 55 MB)"
            fi
            mkdir -p "$COMPAT_DIR"
            log_info "正在通过 $(basename "$(dirname "$PROTON_BIN")") 静默安装 .NET 6（可能需要 20~60 秒）..."
            set +e
            STEAM_COMPAT_APP_ID="$APP_ID" \
            STEAM_COMPAT_DATA_PATH="$COMPAT_DIR" \
            STEAM_COMPAT_CLIENT_INSTALL_PATH="$STEAM_ROOT" \
                "$PROTON_BIN" run "$DOTNET_EXE" /install /quiet /norestart
            rc=$?
            set -e
            if [ "$rc" -ne 0 ] && [ "$rc" -ne 3010 ]; then
                log_warn "Proton 安装器返回退出码 $rc，继续检查是否已写入..."
            fi
            if has_dotnet6_in_prefix "$COMPAT_DIR"; then
                log_ok "Proton prefix .NET 6 Desktop Runtime 安装完成。"
            else
                log_warn "未检测到安装后的 .NET 6 目录，请确认 Proton prefix 已初始化或手动重试。"
            fi
        else
            log_warn "已跳过 .NET 6 安装。"
        fi
    fi
fi

# 5. 安装完整性校验
echo ""
log_info "校验已安装文件..."
MISSING=()
for rel in \
    "winhttp.dll" \
    "MelonLoader" \
    "Mods/DitdFramework.dll" \
    "Mods/DitdCoop.GameAdapter.dll" \
    "UserLibs/DitdCoop.Protocol.dll" \
    "UserLibs/DitdCoop.Core.dll" \
    "UserLibs/DitdCoop.Transport.Lan.dll" \
    "UserLibs/DitdCoop.Transport.Steam.dll"; do
    if [ ! -e "$GAME_DIR/$rel" ]; then
        MISSING+=("$rel")
    fi
done

if [ "${#MISSING[@]}" -gt 0 ]; then
    log_err "安装不完整，缺少以下文件: ${MISSING[*]}"
    exit 4
fi

echo ""
echo "============================================================"
echo "  [完成] DITD Co-op 全部安装成功！"
echo "============================================================"
echo "  游戏目录: $GAME_DIR"
echo "  1. 【必做】在 Steam 中右键 Die in the Dungeon -> 属性 -> 启动选项，填写:"
echo '     WINEDLLOVERRIDES="winhttp=n,b" %command%'
echo "  2. 正常启动游戏，首次进入 MelonLoader 会初始化 20~60 秒，属正常现象。"
echo "  3. 进入游戏后按 F9 打开联机面板（支持 Steam P2P 好友邀请与 LAN TCP）。"
echo "  4. 联机自动只读继承原版存档进度并隔离保存，绝不修改原版存档。"
echo "  5. 想切回纯原版时执行:"
echo "     bash \"$GAME_DIR/scripts/ditd-switch-mode.sh\" vanilla"
