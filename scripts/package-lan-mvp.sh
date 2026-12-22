#!/usr/bin/env bash
# 兼容入口：Phase 4 起统一由 scripts/package-release.sh 生成 Clean-Room 正式发布包。
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
echo "[INFO] package-lan-mvp.sh is retained for compatibility; running package-release.sh"
exec bash "$ROOT/scripts/package-release.sh" "$@"
