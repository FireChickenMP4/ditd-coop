#!/usr/bin/env bash
# Clean-Room、架构依赖方向与隐私脱敏扫描：本地与 GitHub Actions CI 共用。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

if ! git rev-parse --is-inside-work-tree >/dev/null 2>&1; then
    echo "[ERR] Not inside a git work tree: $ROOT" >&2
    exit 1
fi

python3 - <<'PY'
import pathlib
import re
import subprocess
import sys

root = pathlib.Path.cwd()
# 同时扫描已跟踪与未忽略的新文件，保证提交前 git add 之前也能覆盖新文件
tracked_proc = subprocess.run(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"], capture_output=True, check=True)
tracked = sorted(set(p for p in tracked_proc.stdout.decode("utf-8", "surrogateescape").split("\0") if p))
errors = []

def fail(msg):
    errors.append(msg)

# 1) 禁止跟踪二进制/游戏物料/本地目录文件
for path in tracked:
    low = path.lower()
    parts = low.split("/")
    if ".local" in parts:
        fail(f"tracked .local path: {path}")
    if low.endswith((".dll", ".exe", ".bytes", ".pdb", ".assets", ".resource", ".so", ".dylib", ".zip")):
        fail(f"tracked forbidden artifact: {path}")
    if pathlib.Path(path).name.lower() in {"assembly-csharp.dll", "gameassembly.dll", "global-metadata.dat"}:
        fail(f"tracked game binary: {path}")

# 2) 架构依赖方向与禁止引用检查
def read_text(path):
    try:
        return pathlib.Path(path).read_text(encoding="utf-8")
    except Exception:
        return ""

forbidden_core_refs = re.compile(
    r"UnityEngine|Il2Cpp|MelonLoader|Steamworks|HarmonyLib|0Harmony|Il2CppInterop|Unity\.", re.IGNORECASE
)
for prefix in ("src/DitdCoop.Protocol/", "src/DitdCoop.Core/"):
    for path in tracked:
        if not path.startswith(prefix):
            continue
        if not path.endswith((".cs", ".csproj")):
            continue
        text = read_text(path)
        for i, line in enumerate(text.splitlines(), 1):
            stripped = line.strip()
            if stripped.startswith(("//", "*", "/*", "<!--")):
                continue
            if forbidden_core_refs.search(line):
                fail(f"core layer dependency violation {path}:{i}: {line.strip()}")

for path in tracked:
    if not path.startswith("src/DitdFramework/"):
        continue
    if not path.endswith((".cs", ".csproj")):
        continue
    text = read_text(path)
    for i, line in enumerate(text.splitlines(), 1):
        stripped = line.strip()
        if stripped.startswith(("//", "*", "/*", "<!--")):
            continue
        if "DitdCoop" in line:
            fail(f"framework reverse dependency {path}:{i}: {line.strip()}")

# 3) 个人路径 / 私有密钥 / 内网地址脱敏检查（仅扫描文本类 tracked 文件）
secret_patterns = [
    re.compile(r"/home/[A-Za-z0-9._-]+"),
    re.compile(r"\bfcmp4\b", re.IGNORECASE),
    re.compile(r"C:\\Users\\[A-Za-z0-9._-]+\\"),
    re.compile(r"ghp_[A-Za-z0-9]{20,}"),
    re.compile(r"github_pat_[A-Za-z0-9_]{20,}"),
    re.compile(r"AKIA[0-9A-Z]{16}"),
    re.compile(r"-----BEGIN [A-Z ]*PRIVATE KEY-----"),
    re.compile(r"\bsk-[A-Za-z0-9]{20,}"),
    re.compile(r"(?<![0-9])(?:10\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}|192\.168\.[0-9]{1,3}\.[0-9]{1,3}|172\.(?:1[6-9]|2[0-9]|3[01])\.[0-9]{1,3}\.[0-9]{1,3})(?![0-9])"),
]
text_exts = {
    ".cs", ".csproj", ".sln", ".props", ".md", ".txt", ".sh", ".ps1", ".bat", ".py", ".yml", ".yaml",
    ".json", ".cfg", ".xml", ".gitignore", ".editorconfig",
}
for path in tracked:
    p = pathlib.Path(path)
    low = path.lower()
    if p.suffix.lower() not in text_exts and p.name.lower() not in {".gitignore", "license"}:
        continue
    text = read_text(path)
    for rx in secret_patterns:
        for m in rx.finditer(text):
            line_no = text.count("\n", 0, m.start()) + 1
            fail(f"privacy/secret pattern in {path}:{line_no}: {m.group(0)}")

if errors:
    print(f"[ERR] Clean-Room check failed ({len(errors)} issues):", file=sys.stderr)
    for err in errors[:80]:
        print(f"  - {err}", file=sys.stderr)
    sys.exit(1)

print(f"[OK] Clean-Room check passed ({len(tracked)} tracked files, architecture + privacy clean)")
PY
