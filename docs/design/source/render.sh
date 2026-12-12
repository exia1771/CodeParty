#!/usr/bin/env bash
# 渲染设计稿：把 common.css 与 icons.svg 注入 *.src.html，再用 Windows Edge 无头截图到 ../screens/。
# 用法（WSL）：bash docs/design/source/render.sh [名称...]   名称省略时渲染全部。
# 产物为 2x 像素 PNG；生成的自包含 HTML 只放在临时目录，不入库。
set -euo pipefail
SRC="$(cd "$(dirname "$0")" && pwd)"
OUT="$SRC/../screens"
EDGE="${EDGE:-/mnt/c/Program Files (x86)/Microsoft/Edge/Application/msedge.exe}"

# 名称:宽,高（CSS 像素，含窗口外 20px 留白）
declare -A SIZE=(
  [list-mode]=1440,1110
  [chat-mode]=1440,1110
  [usage]=1180,930
  [settings]=980,760
  [browser-use]=1100,800
)
NAMES=("$@"); [ ${#NAMES[@]} -eq 0 ] && NAMES=("${!SIZE[@]}")

WTEMP=$(cmd.exe /c "echo %TEMP%" 2>/dev/null | tr -d '\r')
TMP="$(wslpath "$WTEMP")/code-party-design"; mkdir -p "$TMP"; WTMP=$(wslpath -w "$TMP")

for n in "${NAMES[@]}"; do
  sz=${SIZE[$n]:?未知名称 $n}
  if [ -f "$SRC/$n.src.html" ]; then
    python3 - "$SRC" "$n" "$TMP/$n.html" <<'EOF'
import sys,os
src,n,out=sys.argv[1:]
r=lambda f:open(os.path.join(src,f),encoding='utf-8').read()
s=r(n+'.src.html').replace('/*CSS*/',r('common.css'),1).replace('<!--ICONS-->',r('icons.svg'),1)
open(out,'w',encoding='utf-8').write(s)
EOF
  else
    cp "$SRC/$n.html" "$TMP/$n.html"
  fi
  (cd "$TMP" && "$EDGE" --headless=new --disable-gpu --hide-scrollbars --force-device-scale-factor=2 \
     --window-size="$sz" --user-data-dir="$WTMP\\profile" --screenshot="$WTMP\\$n.png" \
     "file:///${WTMP//\\//}/$n.html" >/dev/null 2>&1)
  cp "$TMP/$n.png" "$OUT/$n.png"
  echo "rendered $n -> screens/$n.png"
done
