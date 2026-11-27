#!/usr/bin/env bash
# Runs any receiver in this repository as a systemd system service on Linux / WSL, so it starts with WSL
# and comes up on its own once the Hub is running (acp-participation C0-5: the Hub never starts
# receivers; auto-start belongs to the receiver and is opt-in here). A receiver joins by shipping
# <name>/service.conf (format in README.md).
#
#   service.sh [list]                 every integration and instance, installed or not
#   service.sh ui [--no-open]         local web page for everything below (http://127.0.0.1:5619)
#   service.sh credential             store the team's receiver credential, shared by every instance
#   service.sh <target> install [--accept-experimental]   create or upgrade config, ask for missing
#                                     secrets, enable + start (experimental integrations need the flag)
#   service.sh <target> token         store a connector token instead (manual mode), then restart
#   service.sh <target> discover      drop the connector token and announce with the credential again
#   service.sh <target> secret [NAME] replace a stored secret such as DEEPSEEK_API_KEY, then restart
#   service.sh <target> login [METHOD]   the Harness's own sign-in (e.g. Codex: device, browser,
#                                     api_key on stdin), through the instance's proxy; then restart
#   service.sh <target> logout        sign the Harness out of this instance
#   service.sh <target> login-status  signed_in / signed_out and a short summary, tab-separated
#   service.sh <target> settings [show|set]   configured model/effort/prices; set reads JSON on stdin,
#                                     saves without restarting; native application is checked later
#   service.sh <target> proxy [show|set|clear]   the instance's proxy; set reads the proxy URL and
#                                     an optional extra NO_PROXY line on stdin, then restarts
#   service.sh <target> follow [show|set <version>]   follow a local standalone Harness setup (its
#                                     providers and stored keys); set reads {"home","profile"} or null
#                                     on stdin, saves without restarting (INTEGRATION_NATIVE has follow)
#   service.sh <target> native-models the models the Harness offers, as JSON (INTEGRATION_NATIVE has models)
#   service.sh <name> candidates      Harness executables the descriptor found (path, label)
#   service.sh <target> status        systemd status
#   service.sh <target> logs [-f]     recent receiver logs (no secrets are logged)
#   service.sh <target> stop          stop now (stays stopped until start or the next WSL start)
#   service.sh <target> start         start it again
#   service.sh <target> restart       restart the service
#   service.sh <target> uninstall [--purge]   stop and remove (--purge also deletes config, token, secrets)
#   service.sh all <status|start|stop|restart|logs>   the same for every installed instance
#
# <target> is <name> or <name>@<instance>, e.g. dsh-acp or dsh-acp@fish: one instance per friend,
# each with its own service, config, token, secrets and data. With the receiver credential an
# instance announces itself and is added as a friend under the Hub's discovered friends; with a
# connector token it joins an existing friend. Credential, token and secrets are typed once (not
# echoed) into 0600 files (C0-9). Overridable for a single target (tests): SERVICE_NAME,
# CONFIG_DIR, DATA_DIR, HUB_URL, RUNTIME_BIN, ENTRY_DIR, CREDENTIAL_FILE. Descriptors may read more, e.g. DSH_BIN.
set -euo pipefail
# The per-command capability belongs only to sudo's askpass helper.
ui_askpass="${HARNESSHUB_UI_ASKPASS:-}"
ui_sudo_proof="${HARNESSHUB_UI_SUDO_PROOF:-}"
unset HARNESSHUB_UI_ASKPASS HARNESSHUB_UI_SUDO_PROOF

# Resolved so the script also works through a symlink, e.g. ~/.local/bin/hh-service.
ROOT="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/.." && pwd)"
# How the user called us, for hints: the bare name when it came from PATH (e.g. the symlink).
SELF="$0"
[ "$(command -v "$(basename "$0")" 2>/dev/null)" = "$0" ] && SELF="$(basename "$0")"
HUB_URL="${HUB_URL:-http://127.0.0.1:5617}"
UNIT_DIR="/etc/systemd/system"
# One receiver credential per machine, shared by every instance (Hub contract receiver-discovery §2).
CREDENTIAL_FILE="${CREDENTIAL_FILE:-$HOME/.config/harnesshub/receiver-credential.env}"
CREDENTIAL_ENV="HARNESSHUB_RECEIVER_CREDENTIAL"
# Loopback bypasses any proxy: curl does not understand no_proxy entries such as "127.*".
NOPROXY="127.0.0.1,localhost,::1"
# Per-target overrides from the environment, kept apart from the values load_target derives so
# that looping over several targets neither leaks one target's paths into the next nor drops them.
OVERRIDE_SERVICE_NAME="${SERVICE_NAME:-}"
OVERRIDE_CONFIG_DIR="${CONFIG_DIR:-}"
OVERRIDE_DATA_DIR="${DATA_DIR:-}"

say() { printf '%s\n' "$*"; }
die() { printf '错误：%s\n' "$*" >&2; exit 1; }

usage() {
  # The comment block from line 7 up to the first line of code.
  awk 'NR < 7 { next } !/^#/ { exit } { sub(/^# ?/, ""); print }' "$(readlink -f "${BASH_SOURCE[0]}")"
}

require_systemd() {
  systemctl show -p Version --value >/dev/null 2>&1 \
    || die "systemd 系统服务不可用。WSL 需在 /etc/wsl.conf 里设 [boot] systemd=true，然后在 Windows 上执行 wsl --shutdown 再打开。"
}

# Absolute but not symlink-resolved: nvm's bin/dsh sits next to node, and the receiver puts the
# Harness executable's directory on its child's PATH so "#!/usr/bin/env node" keeps working.
resolve_bin() {
  local name="$1" given="$2" found
  found="${given:-$(command -v "$name" || true)}"
  [ -n "$found" ] || die "找不到 $name，请用 ${name^^}_BIN=/绝对路径 指定。"
  realpath -s "$found"
}

resolve_harness_program() {
  "$RUNTIME_BIN" "$ROOT/common/connection-settings-cli.mjs" resolve "$INTEGRATION_SETTINGS_SECTION" "$1"
}

integrations() {
  local conf
  for conf in "$ROOT"/*/service.conf; do
    [ -f "$conf" ] && basename "$(dirname "$conf")"
  done
}

# Sets every per-target variable from <name>/service.conf. Call it in a subshell when
# looping, since the descriptor defines variables and a hook function.
load_target() {
  TARGET="$1"
  NAME="${TARGET%%@*}"
  INSTANCE=""
  [[ "$TARGET" == *@* ]] && INSTANCE="${TARGET#*@}"
  [[ "$NAME" =~ ^[a-z0-9][a-z0-9-]*$ ]] || die "接入名只能用小写字母、数字和 -：$NAME"
  if [[ "$TARGET" == *@* ]]; then
    [[ "$INSTANCE" =~ ^[a-z0-9][a-z0-9-]*$ ]] || die "实例名只能用小写字母、数字和 -（不能为空）：$TARGET"
  fi
  local conf="$ROOT/$NAME/service.conf"
  [ -f "$conf" ] || die "没有这个接入：$NAME（现有：$(integrations | xargs)）"

  INTEGRATION_DESCRIPTION="HarnessHub receiver $NAME"
  INTEGRATION_SERVICE="harnesshub-$NAME"
  INTEGRATION_DIRNAME="harnesshub-$NAME"
  INTEGRATION_RUNTIME=""
  INTEGRATION_ENTRY=""
  INTEGRATION_TOKEN_ENV="HARNESSHUB_TOKEN"
  INTEGRATION_NO_RESTART=""
  INTEGRATION_SECRETS=""
  # The Harness's own sign-in methods (space-separated, e.g. "device browser api_key"); empty when
  # its model credential is a secret above. Implemented by integration_login* hooks.
  INTEGRATION_LOGIN=""
  INTEGRATION_SETTINGS_SECTION=""
  # Environment variable the install reads the chosen Harness executable from (e.g. CODEX_BIN).
  INTEGRATION_BIN_VAR=""
  # Non-empty marks an integration built on an experimental upstream API; the text says why.
  INTEGRATION_EXPERIMENTAL=""
  # Optional capabilities over the Harness's own standalone setup (common/native-harness.mjs):
  # "follow" (use a local Harness configuration's providers and credentials) and/or "models"
  # (list the models the Harness offers). INTEGRATION_NATIVE_ENTRY is the adapter, relative to the
  # integration directory, run as `<entry> detect|models <config.json>`.
  INTEGRATION_NATIVE=""
  INTEGRATION_NATIVE_ENTRY=""
  unset -f integration_write_config integration_upgrade_config integration_bin_candidates \
    integration_login integration_logout integration_login_status
  # shellcheck source=/dev/null
  source "$conf"
  [ -n "$INTEGRATION_ENTRY" ] || die "$conf 没有设置 INTEGRATION_ENTRY。"
  declare -F integration_write_config >/dev/null || die "$conf 没有定义 integration_write_config。"

  local suffix="${INSTANCE:+-$INSTANCE}"
  SERVICE_NAME="${OVERRIDE_SERVICE_NAME:-$INTEGRATION_SERVICE$suffix}"
  [[ "$SERVICE_NAME" =~ ^[a-zA-Z0-9_-]+$ ]] || die "服务名称无效。"
  CONFIG_DIR="${OVERRIDE_CONFIG_DIR:-$HOME/.config/$INTEGRATION_DIRNAME$suffix}"
  DATA_DIR="${OVERRIDE_DATA_DIR:-$HOME/.local/share/$INTEGRATION_DIRNAME$suffix}"
  CONFIG_FILE="$CONFIG_DIR/config.json"
  TOKEN_FILE="$CONFIG_DIR/token.env"
  TOKEN_ENV="$INTEGRATION_TOKEN_ENV"
  SECRETS_FILE="$CONFIG_DIR/secrets.env"
  PROXY_FILE="$CONFIG_DIR/proxy.env"
  UNIT_FILE="$UNIT_DIR/$SERVICE_NAME.service"
  if [ -e "$UNIT_FILE" ] && [ "${INVENTORY:-}" != 1 ] && ! owned_unit "$UNIT_FILE"; then
    die "同名系统服务已由其他实例或账号使用：$SERVICE_NAME。"
  fi
  ENTRY="$(cd "${ENTRY_DIR:-$ROOT/$NAME/$(dirname "$INTEGRATION_ENTRY")}" && pwd)/$(basename "$INTEGRATION_ENTRY")"
  HINT="$SELF $TARGET"
}

# Installed instances of the loaded integration: the default unit plus <service>-<instance> units.
installed_targets() {
  local unit instance
  [ -f "$UNIT_DIR/$INTEGRATION_SERVICE.service" ] && owned_unit "$UNIT_DIR/$INTEGRATION_SERVICE.service" && say "$NAME"
  for unit in "$UNIT_DIR/$INTEGRATION_SERVICE"-*.service; do
    [ -f "$unit" ] || continue
    instance="$(basename "$unit" .service)"
    grep -Fq "# Code Party Receiver uid=$(id -u) target=$NAME@" "$unit" || continue
    say "$NAME@${instance#"$INTEGRATION_SERVICE"-}"
  done
}

configured_hub_url() {
  resolve_runtime
  local config=""
  [ ! -f "$CONFIG_FILE" ] || config="$CONFIG_FILE"
  "$RUNTIME_BIN" "$ROOT/common/connection-settings-cli.mjs" hub-url "$config" "$HUB_URL"
}

ask_token() {
  local token url temporary
  mkdir -p "$CONFIG_DIR"
  if [ -t 0 ]; then
    say "在 Hub 的好友资料页 → 设置接入凭据 → 生成接入 Token，复制后粘贴到这里（$TARGET）。"
    read -rsp "接入 Token（输入时不显示）：" token || true
    printf '\n'
  else
    # Piped input may lack a trailing newline; read then returns non-zero but still fills token.
    read -r token || true
  fi
  token="$(printf '%s' "$token" | tr -d '[:space:]')"
  [ -n "$token" ] || die "没有收到 Token。"
  [[ "$token" =~ ^[A-Za-z0-9._-]{1,512}$ ]] || die "接入 Token 格式无效，请重新复制。"
  url="$(configured_hub_url)"
  temporary="$(mktemp "$TOKEN_FILE.XXXXXX")"
  printf '%s=%s\nHARNESSHUB_MANAGED_HUB_URL=%s\n' "$TOKEN_ENV" "$token" "$url" > "$temporary"
  mv -f -- "$temporary" "$TOKEN_FILE"
  check_token "$token" "$url"
}

# Tells whether the token works without printing it; the Hub may simply not be running yet.
check_token() {
  local code
  code="$(printf 'header = "Authorization: Bearer %s"\n' "$1" | curl --config - -s --noproxy "$NOPROXY" -o /dev/null -w '%{http_code}' -m 3 "$2/api/v1/projects" || true)"
  case "$code" in
    200) say "Token 有效。" ;;
    401) say "注意：Hub 拒绝了这个 Token（401），请确认复制完整、没有被撤销；可用 $HINT token 重新输入。" ;;
    000) say "Hub 现在没开，服务会每 10 秒重试，Hub 启动后自动接上。" ;;
    *) say "Hub 返回 $code，服务启动后会继续重试。" ;;
  esac
}

# The receiver credential cannot be tested without announcing (which lists this machine in the
# Hub), so only ask the public meta whether the Hub offers discovery at all.
check_discovery() {
  local meta
  meta="$(curl -s --noproxy "$NOPROXY" -m 3 "$HUB_URL/api/v1/meta" || true)"
  if [ -z "$meta" ]; then
    say "Hub 现在没开，服务会一直重试，Hub 启动后自动报到。"
  elif ! printf '%s' "$meta" | grep -q '"receiver_discovery": *true'; then
    say "注意：这个 Hub 还不支持发现好友（meta.entries.receiver_discovery），接收端会以退出码 5 停下；升级 Hub 后执行 $HINT start。"
  fi
}

cmd_credential() {
  local credential url temporary runtime
  if [ -t 0 ]; then
    say "在 Hub 生成接收端凭证（hhr_ 开头），复制后粘贴到这里；本机所有接收端实例共用它。"
    read -rsp "接收端凭证（输入时不显示）：" credential || true
    printf '\n'
  else
    read -r credential || true
  fi
  [ -n "$credential" ] || die "没有收到接收端凭证。"
  local pattern='^[[:space:]]*(hhr_(hhc\.[a-f0-9]{32}\.[a-f0-9]{64}|[A-Za-z0-9_-]{43}))[[:space:]]*$'
  [[ "$credential" =~ $pattern ]] || die "请从 Hub 的「发现好友 → 接收端凭证」重新复制完整凭证。"
  credential="${BASH_REMATCH[1]}"
  mkdir -p "$(dirname "$CREDENTIAL_FILE")"
  runtime="$(resolve_bin node "${RUNTIME_BIN:-}")"
  url="$("$runtime" "$ROOT/common/connection-settings-cli.mjs" hub-url "" "$HUB_URL")"
  temporary="$(mktemp "$CREDENTIAL_FILE.XXXXXX")"
  printf '%s=%s\nHARNESSHUB_MANAGED_HUB_URL=%s\n' "$CREDENTIAL_ENV" "$credential" "$url" > "$temporary"
  mv -f -- "$temporary" "$CREDENTIAL_FILE"
  say "已保存：$CREDENTIAL_FILE（0600）。"
  say "新装：$SELF <接入名> install；已装的实例用 $SELF all restart 让它们用上新凭证。"
}

has_secret() {
  [ -f "$SECRETS_FILE" ] && grep -q "^$1=" "$SECRETS_FILE"
}

# Asks for one secret the receiver needs (e.g. its model key; not echoed) and stores it in
# $SECRETS_FILE (0600), replacing an earlier value.
ask_secret() {
  local name="$1" value
  [[ "$name" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || die "密钥变量名无效：$name"
  mkdir -p "$CONFIG_DIR"
  if [ -t 0 ]; then
    read -rsp "$TARGET 的 $name（输入时不显示）：" value || true
    printf '\n'
  else
    read -r value || true
  fi
  value="$(printf '%s' "$value" | tr -d '[:space:]')"
  [ -n "$value" ] || die "没有收到 $name。"
  # systemd reads the file with its own quoting rules; refuse what it would reinterpret.
  case "$value" in
    *[\"\'\\\$\`]*) die "$name 含有引号、反斜杠、\$ 或反引号，不能安全写入 systemd 环境文件。" ;;
  esac
  (
    umask 077
    { [ -f "$SECRETS_FILE" ] && grep -v "^$name=" "$SECRETS_FILE" || true; printf '%s=%s\n' "$name" "$value"; } > "$SECRETS_FILE.tmp"
  )
  chmod 600 "$SECRETS_FILE.tmp"
  mv "$SECRETS_FILE.tmp" "$SECRETS_FILE"
}

# The web manager pipes stdin for receiver settings. Its foreground terminal
# can still host sudo's password prompt; detached/background jobs must not read it.
admin() {
  if [ "$EUID" = 0 ]; then "$@"; return; fi
  if [ -n "$ui_askpass" ]; then
    SUDO_ASKPASS="$ui_askpass" HARNESSHUB_UI_SUDO_PROOF="$ui_sudo_proof" sudo -A -- "$@" </dev/null
    return
  fi
  local group foreground
  if read -r group foreground < <(ps -o pgid=,tpgid= -p "$$") && [[ "$group" = "$foreground" && "$foreground" != -1 ]]; then
    sudo -- "$@" </dev/tty
  else
    sudo -n -- "$@" || {
      if [ -n "${install_retry:-}" ]; then
        printf '当前操作没有前台终端。如需 sudo 授权，请在 Linux / WSL 终端执行：%s\n' "$install_retry" >&2
      else
        printf '当前操作没有前台终端。如需 sudo 授权，请在 Linux / WSL 前台终端运行 %s ui 后重试。\n' "$SELF" >&2
      fi
      return 1
    }
  fi
}

owned_unit() {
  grep -Fxq "# Code Party Receiver uid=$(id -u) target=$TARGET" "$1"
}

unit_arg() {
  local arg="$1"
  [[ "$arg" != *[[:cntrl:]]* ]] || die "服务路径含控制字符。"
  arg="${arg//\\/\\\\}"
  arg="${arg//\"/\\\"}"
  arg="${arg//%/%%}"
  printf '"%s"' "$arg"
}

commit_unit() (
  local source="$1" retire_user_unit="${2:-}" fragment staged
  fragment="$(systemctl show "$SERVICE_NAME.service" -p FragmentPath --value 2>/dev/null || true)"
  [[ -z "$fragment" || "$fragment" = "$UNIT_FILE" ]] || die "同名服务来自 $fragment，请选择其他实例名。"
  [ ! -L "$UNIT_FILE" ] || die "同名服务是符号链接。"
  staged="$(admin mktemp -- "$UNIT_DIR/.$SERVICE_NAME.XXXXXXXX")" || exit 1
  trap 'admin rm -f -- "$staged"' EXIT
  admin install -m 0644 -- "$source" "$staged" || die "写入系统服务失败。"
  if [ "$retire_user_unit" = yes ]; then retire_legacy_unit || exit 1; fi
  if [ -e "$UNIT_FILE" ]; then
    owned_unit "$UNIT_FILE" || die "同名服务已由其他账号或实例使用。"
    admin mv -T -- "$staged" "$UNIT_FILE" || die "更新系统服务失败。"
  else
    admin ln -T -- "$staged" "$UNIT_FILE" || die "注册系统服务失败，请检查同名服务。"
  fi
)

write_unit() (
  local path="$(dirname "$RUNTIME_BIN"):/usr/local/bin:/usr/bin:/bin" temporary arg
  local -a args=(/bin/bash "$ROOT/scripts/service-env.sh" "$CREDENTIAL_FILE" "$TOKEN_FILE" "$SECRETS_FILE" "$PROXY_FILE")
  [ -z "$RUNTIME_BIN" ] || args+=("$RUNTIME_BIN")
  args+=("$ENTRY" --config "$CONFIG_FILE")
  for arg in "$HOME" "$path" "${args[@]}"; do unit_arg "$arg" >/dev/null || exit 1; done
  temporary="$(mktemp)"
  trap 'rm -f -- "$temporary"' EXIT
  {
    cat <<EOF
# Code Party Receiver uid=$(id -u) target=$TARGET
[Unit]
Description=$INTEGRATION_DESCRIPTION ($SERVICE_NAME)
After=network-online.target
StartLimitIntervalSec=0

[Service]
Type=simple
User=$(id -u)
Group=$(id -g)
Environment=$(unit_arg "HOME=$HOME")
Environment=$(unit_arg "PATH=$path")
WorkingDirectory=$(dirname "$ENTRY" | sed 's/%/%%/g')/
EOF
    # ':' disables systemd variable expansion in ExecStart arguments.
    printf 'ExecStart=:'
    for arg in "${args[@]}"; do unit_arg "$arg"; printf ' '; done
    printf '\nRestart=always\nRestartSec=10\n'
    [ -z "$INTEGRATION_NO_RESTART" ] || say "RestartPreventExitStatus=$INTEGRATION_NO_RESTART"
    cat <<EOF
KillSignal=SIGTERM
KillMode=mixed
TimeoutStopSec=30

[Install]
WantedBy=multi-user.target
EOF
  } > "$temporary"
  commit_unit "$temporary" yes
)

retire_legacy_unit() {
  local legacy="$HOME/.config/systemd/user/$SERVICE_NAME.service"
  [ -f "$legacy" ] || return 0
  grep -Fxq "# Written by Code Party Receiver bin/service.sh for $TARGET; reinstall instead of editing." "$legacy" \
    || die "旧用户目录中存在其他同名服务，请先检查 $legacy。"
  systemctl --user disable --now "$SERVICE_NAME.service" || die "未能停止旧实例，请在原安装账号的会话重试。"
  mv -- "$legacy" "$legacy.migrated" || die "备份旧服务定义失败。"
  systemctl --user daemon-reload || die "重新加载旧服务目录失败。"
}

require_installed() {
  [ -f "$UNIT_FILE" ] || die "还没有安装 $TARGET，先执行 $HINT install。"
}

migrate_unit_paths() (
  local temporary line previous changed=0 old_env new_env old_entry new_entry old_dir new_dir
  old_env="$(unit_arg "$ROOT/bin/service-env.sh")" || exit 1
  new_env="$(unit_arg "$ROOT/scripts/service-env.sh")" || exit 1
  old_entry="$(unit_arg "$ROOT/$NAME/bin/connector.mjs")" || exit 1
  new_entry="$(unit_arg "$ROOT/$NAME/$INTEGRATION_ENTRY")" || exit 1
  old_dir="$ROOT/$NAME/bin"
  old_dir="${old_dir//%/%%}"
  new_dir="$(dirname "$ROOT/$NAME/$INTEGRATION_ENTRY")"
  new_dir="${new_dir//%/%%}"
  temporary="$(mktemp)" || exit 1
  trap 'rm -f -- "$temporary"' EXIT
  # Keep the original runtime and config arguments, and any other unit settings.
  while IFS= read -r line || [ -n "$line" ]; do
    previous="$line"
    case "$line" in
      ExecStart=*)
        line="${line//"$old_env"/"$new_env"}"
        line="${line//"$old_entry"/"$new_entry"}"
        ;;
      "WorkingDirectory=$old_dir"|"WorkingDirectory=$old_dir/") line="${line/"$old_dir"/"$new_dir"}" ;;
    esac
    if [ "$line" != "$previous" ]; then changed=1; fi
    printf '%s\n' "$line" || exit 1
  done < "$UNIT_FILE" > "$temporary" || exit 1
  if [ "$changed" = 1 ]; then
    [ -f "$ROOT/scripts/service-env.sh" ] && [ -f "$ROOT/$NAME/$INTEGRATION_ENTRY" ] \
      || die "新版接收端入口缺失，请检查源码目录。"
    commit_unit "$temporary" || exit 1
    admin systemctl daemon-reload
  elif [ "$(systemctl show "$SERVICE_NAME.service" -p NeedDaemonReload --value)" = yes ]; then
    admin systemctl daemon-reload
  fi
)

start_system_service() {
  migrate_unit_paths || return 1
  admin systemctl reset-failed "$SERVICE_NAME.service" >/dev/null 2>&1 || true
  admin systemctl "$1" "$SERVICE_NAME.service"
}

resolve_runtime() {
  RUNTIME_BIN="${RUNTIME_BIN:-}"
  if [ -n "$INTEGRATION_RUNTIME" ]; then
    RUNTIME_BIN="$(resolve_bin "$INTEGRATION_RUNTIME" "$RUNTIME_BIN")"
  fi
}

# Restarts an installed instance so it picks up a change; nothing to do before install. A service
# the user stopped stays stopped; one that failed (e.g. waiting for this sign-in) is started.
restart_if_installed() {
  [ -f "$UNIT_FILE" ] || return 0
  local state
  state="$(systemctl is-active "$SERVICE_NAME.service" 2>/dev/null || true)"
  if [ "$state" = inactive ]; then
    say "$SERVICE_NAME 已手动停止，没有自动启动；需要时执行 $HINT start。"
    return 0
  fi
  start_system_service restart
  say "已重启 $SERVICE_NAME。"
}

# ----- experimental integrations ----------------------------------------------------------
# An experimental integration is installed only on an explicit yes, and its configuration
# records the note and when it was accepted, so the file itself says what it runs on.
confirm_experimental() {
  [ -n "$INTEGRATION_EXPERIMENTAL" ] || return 0
  say "注意：$NAME 是实验性接入。$INTEGRATION_EXPERIMENTAL"
  [ "$1" = 1 ] && return 0
  [ "${ACCEPT_EXPERIMENTAL:-}" = 1 ] && return 0
  if [ -f "$CONFIG_FILE" ] && grep -q '"experimental"' "$CONFIG_FILE"; then return 0; fi
  if [ -t 0 ]; then
    local answer
    read -rp "仍要安装？[y/N] " answer || true
    [[ "$answer" =~ ^[Yy] ]] && return 0
    die "已取消。"
  fi
  die "这是实验性接入，确认后用 $HINT install --accept-experimental 安装。"
}

mark_experimental() {
  [ -n "$INTEGRATION_EXPERIMENTAL" ] || return 0
  [ -f "$CONFIG_FILE" ] || return 0
  local node
  node="$(resolve_bin node "${NODE_BIN:-}")"
  CFG_FILE="$CONFIG_FILE" CFG_NOTE="$INTEGRATION_EXPERIMENTAL" "$node" -e '
    const fs = require("node:fs");
    const file = process.env.CFG_FILE;
    const config = JSON.parse(fs.readFileSync(file, "utf8"));
    if (config.experimental?.note === process.env.CFG_NOTE) process.exit(0);
    config.experimental = { note: process.env.CFG_NOTE, accepted_at: config.experimental?.accepted_at ?? new Date().toISOString() };
    fs.writeFileSync(file + ".tmp", JSON.stringify(config, null, 2) + "\n", { mode: fs.statSync(file).mode & 0o777 });
    fs.renameSync(file + ".tmp", file);
  '
}

# ----- proxy ---------------------------------------------------------------------------------
PROXY_VARS="HTTP_PROXY HTTPS_PROXY ALL_PROXY NO_PROXY http_proxy https_proxy all_proxy no_proxy NODE_USE_ENV_PROXY"

# Login and status checks see exactly the proxy the service will see: the caller's own proxy
# variables are dropped, and the instance's proxy.env (if any) is applied.
use_proxy_env() {
  local name key value
  for name in $PROXY_VARS; do unset "$name"; done
  [ -f "$PROXY_FILE" ] || return 0
  while IFS='=' read -r key value; do
    [[ " $PROXY_VARS " == *" $key "* ]] && export "$key=$value"
  done < "$PROXY_FILE"
  return 0
}

# The proxy URL with its whole user-info replaced (user:password@ or a bare token@), for display.
mask_proxy() {
  sed -E 's#^([a-z0-9]+://)[^@/]*@#\1***@#'
}

proxy_url() {
  [ -f "$PROXY_FILE" ] && sed -n 's/^HTTPS_PROXY=//p' "$PROXY_FILE" | head -n 1
}

proxy_note() {
  local url
  url="$(proxy_url || true)"
  if [ -n "$url" ]; then say "使用代理：$(printf '%s' "$url" | mask_proxy)"
  else say "$TARGET 未设置代理。登录进程将直接连接。可在此实例的「凭据与代理 → 代理」中保存，或运行 $HINT proxy set。"
  fi
}

# Host of the Hub this instance talks to, so the proxy never sits between them.
hub_host() {
  local url="$HUB_URL"
  if [ -f "$CONFIG_FILE" ]; then
    url="$(sed -n 's/.*"base_url": *"\([^"]*\)".*/\1/p' "$CONFIG_FILE" | head -n 1)"
    [ -n "$url" ] || url="$HUB_URL"
  fi
  printf '%s' "$url" | sed -E 's#^[a-z]+://([^/:]+|\[[^]]+\]).*#\1#'
}

cmd_proxy() {
  case "${1:-show}" in
    show)
      if [ -f "$PROXY_FILE" ]; then
        say "代理：$(proxy_url | mask_proxy)"
        say "不走代理：$(sed -n 's/^NO_PROXY=//p' "$PROXY_FILE" | head -n 1)"
      else
        say "$TARGET 没有设置代理。"
      fi
      ;;
    set)
      local url extra no_proxy
      read -r url || true
      read -r extra || true
      url="$(printf '%s' "$url" | tr -d '[:space:]')"
      extra="$(printf '%s' "$extra" | tr -d '[:space:]')"
      [ -n "$url" ] || die "没有收到代理地址。"
      # systemd parses the file with its own quoting rules; refuse what it would reinterpret.
      # (Patterns sit in variables so bash does not re-quote their brackets.)
      local url_pattern='^(http|https|socks5|socks5h)://([A-Za-z0-9._~%!&*+,;=:-]+@)?[A-Za-z0-9._-]+(:[0-9]{1,5})?/?$'
      local extra_pattern='^[][A-Za-z0-9.*,:_-]*$'
      [[ "$url" =~ $url_pattern ]] \
        || die "代理地址应是 http://主机:端口（也可 https / socks5 / socks5h，可带 用户:密码@），不能含引号、反斜杠、\$ 或反引号。"
      [[ "$extra" =~ $extra_pattern ]] || die "不走代理的地址用逗号分隔，只能含字母、数字和 . * : _ - [ ]。"
      no_proxy="127.0.0.1,localhost,::1"
      local hub
      hub="$(hub_host)"
      [[ ",$no_proxy," == *",$hub,"* ]] || no_proxy="$no_proxy,$hub"
      no_proxy="$no_proxy${extra:+,$extra}"
      mkdir -p "$CONFIG_DIR"
      (
        umask 077
        {
          for name in HTTP_PROXY HTTPS_PROXY ALL_PROXY http_proxy https_proxy all_proxy; do printf '%s=%s\n' "$name" "$url"; done
          printf 'NO_PROXY=%s\nno_proxy=%s\n' "$no_proxy" "$no_proxy"
          # Node's fetch ignores proxy variables unless asked (Node >= 24.5); http(s) proxies only.
          if [[ "$url" =~ ^https?:// ]]; then printf 'NODE_USE_ENV_PROXY=1\n'; fi
        } > "$PROXY_FILE.tmp"
      )
      chmod 600 "$PROXY_FILE.tmp"
      mv "$PROXY_FILE.tmp" "$PROXY_FILE"
      say "已保存代理：$(printf '%s' "$url" | mask_proxy)（$PROXY_FILE，0600）；不走代理：$no_proxy"
      proxy_reachable "$url"
      proxy_unit_changed
      ;;
    clear)
      if [ -f "$PROXY_FILE" ]; then rm -f "$PROXY_FILE"; say "已清除 $TARGET 的代理。"; else say "$TARGET 没有设置代理。"; fi
      proxy_unit_changed
      ;;
    *) die "用法：$HINT proxy [show|set|clear]" ;;
  esac
}

# A wrong port is the usual mistake (the Harness then retries for minutes and the Hub shows it
# "thinking"), so try to open the proxy's port once and say so when nothing answers. Saved anyway.
proxy_reachable() {
  local rest host port
  rest="${1#*://}"; rest="${rest##*@}"; rest="${rest%%/*}"
  host="${rest%%:*}"
  port="${rest##*:}"
  if [ "$port" = "$rest" ]; then
    case "$1" in https://*) port=443 ;; socks5*) port=1080 ;; *) port=80 ;; esac
  fi
  if timeout 3 bash -c 'exec 3<>"/dev/tcp/$0/$1"' "$host" "$port" 2>/dev/null; then
    say "代理 $host:$port 可以连上。"
  else
    say "注意：连不上代理 $host:$port，请确认代理软件在运行、端口是它实际监听的那个（Windows 的代理软件在 WSL 镜像网络下也是 127.0.0.1）。"
  fi
}

# All system units load the per-instance proxy before starting the receiver.
proxy_unit_changed() {
  [ -f "$UNIT_FILE" ] || return 0
  restart_if_installed
}

# ----- the Harness's own sign-in -----------------------------------------------------------------
require_login() {
  [ -n "$INTEGRATION_LOGIN" ] || die "$NAME 不使用官方登录；它的凭据用 $HINT secret 保存。"
  declare -F integration_login >/dev/null || die "$NAME 的 service.conf 没有定义 integration_login。"
}

follows_harness_home() {
  case "$INTEGRATION_SETTINGS_SECTION" in
    codex|claude) "$RUNTIME_BIN" "$ROOT/common/native-home.mjs" followed "$CONFIG_FILE" "$INTEGRATION_SETTINGS_SECTION" ;;
    *) return 1 ;;
  esac
}

# Login before install is fine: the hooks read the instance's configuration, so write it first.
# Writing it marks an experimental integration as accepted, so ask exactly as install does.
ensure_config() {
  [ -f "$CONFIG_FILE" ] && return 0
  confirm_experimental 0
  mkdir -p "$CONFIG_DIR"
  integration_write_config
  mark_experimental
}

cmd_login() {
  require_login
  local method="${1:-${INTEGRATION_LOGIN%% *}}"
  [[ " $INTEGRATION_LOGIN " == *" $method "* ]] || die "$NAME 支持的登录方式：$INTEGRATION_LOGIN"
  resolve_runtime
  ensure_config
  if follows_harness_home; then die "当前使用本机 Harness 配置，请在 Harness 自身管理登录。"; fi
  use_proxy_env
  proxy_note
  integration_login "$method" || die "登录没有完成。"
  say "登录完成。"
  restart_if_installed
}

cmd_logout() {
  require_login
  [ -f "$CONFIG_FILE" ] || die "$TARGET 还没有配置，无需退出登录。"
  resolve_runtime
  if follows_harness_home; then die "当前使用本机 Harness 配置，请在 Harness 自身管理登录。"; fi
  use_proxy_env
  integration_logout || die "退出登录失败。"
  say "已退出登录；服务下次启动会提示需要登录。"
}

# One line for the page: signed_in|signed_out|none, a tab, and a short summary without secrets.
cmd_login_status() {
  if [ -z "$INTEGRATION_LOGIN" ] || ! declare -F integration_login_status >/dev/null; then printf 'none\t\n'; return 0; fi
  if [ ! -f "$CONFIG_FILE" ]; then printf 'signed_out\t还没有配置\n'; return 0; fi
  resolve_runtime
  if follows_harness_home; then printf 'none\t跟随本机配置\n'; return 0; fi
  use_proxy_env
  local summary state=signed_in
  summary="$(integration_login_status 2>/dev/null)" || state=signed_out
  # Never echo anything that looks like a key, and keep it to one short line.
  summary="$(printf '%s' "$summary" | tr -d '\000-\037' | sed -E 's/(sk|key|token)[-_][A-Za-z0-9_-]{4,}/\1-…/Ig' | cut -c1-80)"
  printf '%s\t%s\n' "$state" "$summary"
}

cmd_candidates() {
  declare -F integration_bin_candidates >/dev/null || return 0
  integration_bin_candidates
}

cmd_install() {
  local install_retry
  printf -v install_retry '%q %q install' "$SELF" "$TARGET"
  [ "${1:-}" != "--accept-experimental" ] || install_retry+=" --accept-experimental"
  confirm_experimental "$([ "${1:-}" = "--accept-experimental" ] && echo 1 || echo 0)"
  if [ "$(id -u)" = 0 ] && [ -n "${SUDO_USER:-}" ] && [ "$SUDO_USER" != root ]; then
    die "请用原安装账号运行 service.sh；脚本会在注册系统服务时请求 sudo。"
  fi
  require_systemd
  [ -f "$ENTRY" ] || die "找不到接收端入口：$ENTRY"
  resolve_runtime
  local mode
  if [ -f "$TOKEN_FILE" ]; then
    mode=token
  elif [ -f "$CREDENTIAL_FILE" ]; then
    mode=discovery
  else
    die "还没有接收端凭证：先在 Hub 生成接收端凭证，执行 $SELF credential 保存后再 install；或者用 $HINT token 粘贴已有好友的接入 Token（手动模式）。"
  fi
  if [ -f "$CONFIG_FILE" ]; then
    say "沿用已有配置：$CONFIG_FILE"
    if declare -F integration_upgrade_config >/dev/null; then integration_upgrade_config; fi
  else
    mkdir -p "$CONFIG_DIR"
    # A new instance starts with the receiver's own configuration. Following a local Harness
    # setup is an explicit action from the page or `follow set`; an existing config is never
    # rewritten here.
    integration_write_config
  fi
  mark_experimental
  local name
  for name in $INTEGRATION_SECRETS; do
    if has_secret "$name"; then
      say "沿用已保存的 $name（要更换用 $HINT secret $name）。"
    else
      ask_secret "$name"
    fi
  done
  write_unit
  admin systemctl daemon-reload
  admin systemctl enable --now "$SERVICE_NAME.service" >/dev/null
  say "已安装并启动：$SERVICE_NAME（随系统自动启动；Hub 没开时会等它）。"
  if [ "$mode" = token ]; then
    say "使用已保存的接入 Token（要更换用 $HINT token）。"
  else
    say "使用共用的接收端凭证：到 Hub 的「发现好友」里把它加为好友，加好后自动开始工作。"
    check_discovery
  fi
  if [ -n "$INTEGRATION_LOGIN" ] && [ "$(cmd_login_status | cut -f1)" != signed_in ]; then
    say "还需要登录 $NAME 自己的账号：$HINT login（或在管理页面点“登录”）；登录完成后服务自动重启。"
  fi
  [ -f "$PROXY_FILE" ] && proxy_note
  say "查看：$HINT status · 日志：$HINT logs -f"
}

cmd_secret() {
  local allowed="$INTEGRATION_SECRETS" extension_names="" names name
  if [ -f "$CONFIG_FILE" ] && [ -n "$INTEGRATION_SETTINGS_SECTION" ]; then
    resolve_runtime
    extension_names="$("$RUNTIME_BIN" "$ROOT/common/extensions-cli.mjs" secret-names "$CONFIG_FILE")" || die "扩展密钥引用无效，请先修正扩展目录。"
    allowed="$allowed $extension_names"
  fi
  [ -n "${allowed// /}" ] || die "$NAME 没有声明需要保存的密钥。"
  if [ -n "${1:-}" ] && [[ " $allowed " != *" $1 "* ]]; then
    die "$NAME 没有声明密钥 $1。"
  fi
  names="${1:-$allowed}"
  for name in $names; do ask_secret "$name"; done
  say "已保存到 $SECRETS_FILE（0600）。"
  [ -f "$UNIT_FILE" ] || return 0
  start_system_service restart
  say "已重启服务。"
}

cmd_token() {
  ask_token
  if [ -f "$UNIT_FILE" ]; then
    start_system_service restart
    say "已重启服务。"
  fi
}

cmd_discover() {
  [ -f "$CREDENTIAL_FILE" ] || die "还没有接收端凭证，先执行 $SELF credential。"
  local url expected
  url="$(configured_hub_url)"
  expected="$(sed -n 's/^HARNESSHUB_MANAGED_HUB_URL=//p' "$CREDENTIAL_FILE" | tail -n 1)"
  expected="${expected:-$HUB_URL}"
  if [ "$url" != "$("$RUNTIME_BIN" "$ROOT/common/connection-settings-cli.mjs" hub-url "" "$expected")" ]; then
    die "接收端凭证属于另一个 Hub 地址。"
  fi
  if [ -f "$TOKEN_FILE" ]; then
    rm -f "$TOKEN_FILE"
    say "已删除接入 Token，改用接收端凭证报到。"
  else
    say "已经在用接收端凭证报到。"
  fi
  [ -f "$UNIT_FILE" ] || return 0
  start_system_service restart
  say "已重启：到 Hub 的「发现好友」里把它加为好友。"
}

# Machine-readable state for ui/server.mjs, one tab-separated record per line. Paths and names
# only: never a credential, token or secret value.
cmd_describe() {
  local INVENTORY=1
  local name t systemd=no
  systemctl show -p Version --value >/dev/null 2>&1 && systemd=yes
  printf 'hub\t%s\n' "$HUB_URL"
  printf 'credential\t%s\n' "$CREDENTIAL_FILE"
  printf 'systemd\t%s\n' "$systemd"
  for name in $(integrations); do
    (
      load_target "$name"
      printf 'integration\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$NAME" "$INTEGRATION_DESCRIPTION" "$INTEGRATION_SECRETS" \
        "$INTEGRATION_LOGIN" "$INTEGRATION_BIN_VAR" "${INTEGRATION_EXPERIMENTAL//$'\t'/ }" "$INTEGRATION_NATIVE"
      for t in $(installed_targets); do
        (
          load_target "$t"
          printf 'target\t%s\t%s\t%s\t%s\t%s\n' "$TARGET" "$SERVICE_NAME" "$CONFIG_DIR" "$DATA_DIR" "$UNIT_FILE"
        )
      done
    )
  done
}

cmd_ui() {
  local node
  node="$(resolve_bin node "${RUNTIME_BIN:-}")"
  exec "$node" "$ROOT/ui/server.mjs" "$@"
}

cmd_uninstall() {
  if [ -f "$UNIT_FILE" ]; then
    admin systemctl disable --now "$SERVICE_NAME.service" || die "停止服务失败。"
    admin rm -- "$UNIT_FILE" || die "移除服务定义失败。"
    admin systemctl daemon-reload
    admin systemctl reset-failed "$SERVICE_NAME.service" >/dev/null 2>&1 || true
    say "已停止并移除服务 $SERVICE_NAME。"
  else
    say "没有安装服务 $SERVICE_NAME。"
  fi
  if [ "${1:-}" = "--purge" ]; then
    rm -f "$TOKEN_FILE" "$CONFIG_FILE" "$SECRETS_FILE" "$PROXY_FILE"
    say "已删除配置、Token、密钥与代理设置（运行数据 $DATA_DIR 与 Harness 自己的登录目录保留，需要时手动删除；共用的接收端凭证 $CREDENTIAL_FILE 保留）。"
  fi
}

cmd_list() {
  local INVENTORY=1
  local name
  for name in $(integrations); do
    (
      load_target "$name"
      local targets
      targets="$(installed_targets)"
      if [ -z "$targets" ]; then
        say "$name    未安装（$SELF $name install）"
        exit 0
      fi
      for t in $targets; do
        (
          load_target "$t"
          printf '%s    %s    %s\n' "$t" "$SERVICE_NAME" "$(systemctl is-active "$SERVICE_NAME.service" 2>/dev/null || true)"
        )
      done
    )
  done
}

cmd_settings() {
  [ -n "$INTEGRATION_SETTINGS_SECTION" ] || die "这个接入还不支持模型设置。"
  [ -f "$CONFIG_FILE" ] || die "还没有配置 $TARGET。"
  resolve_runtime
  "$RUNTIME_BIN" "$ROOT/common/runtime-settings.mjs" "${1:-show}" "$CONFIG_FILE" "$INTEGRATION_SETTINGS_SECTION" ${2:+"$2"}
}

cmd_extensions() {
  [ -n "$INTEGRATION_SETTINGS_SECTION" ] || die "这个接入还不支持扩展目录。"
  [ -f "$CONFIG_FILE" ] || die "还没有配置 $TARGET。"
  resolve_runtime
  "$RUNTIME_BIN" "$ROOT/common/extensions-cli.mjs" "${1:-show}" "$CONFIG_FILE" ${2:+"$2"}
}

# ----- the Harness's own standalone setup (common/native-harness.mjs) ----------------------------
require_native() {
  [[ " $INTEGRATION_NATIVE " == *" $1 "* ]] || die "$NAME 不支持$2。"
  [ -n "$INTEGRATION_NATIVE_ENTRY" ] || die "$NAME 的 service.conf 没有设置 INTEGRATION_NATIVE_ENTRY。"
  [ -f "$CONFIG_FILE" ] || die "还没有配置 $TARGET。"
  resolve_runtime
}

# The instance's own environment, as its service sees it: keys from secrets.env and its proxy.
use_instance_env() {
  local key value name
  use_proxy_env
  for name in $INTEGRATION_SECRETS GEMINI_API_KEY GOOGLE_API_KEY; do unset "$name"; done
  [ -f "$SECRETS_FILE" ] || return 0
  while IFS='=' read -r key value; do
    [[ "$key" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] && export "$key=$value"
  done < "$SECRETS_FILE"
  return 0
}

# Runs the integration's adapter and validates its JSON through the shared shapes; no secret is
# printed by either side.
native_adapter() {
  local action="$1" shape="$2" output
  output="$(cd "$ROOT/$NAME" && "$RUNTIME_BIN" "$ROOT/$NAME/$INTEGRATION_NATIVE_ENTRY" "$action" "$CONFIG_FILE")" || {
    printf '%s\n' "$output" >&2
    return 1
  }
  printf '%s' "$output" | "$RUNTIME_BIN" "$ROOT/common/native-harness.mjs" "$shape"
}

cmd_native_models() {
  require_native models "列出原生模型"
  use_instance_env
  native_adapter models normalize-models
}

cmd_follow() {
  require_native follow "跟随本机配置"
  case "${1:-show}" in
    show)
      local saved sources
      saved="$("$RUNTIME_BIN" "$ROOT/common/native-harness.mjs" follow-show "$CONFIG_FILE")" || return 1
      sources="$(native_adapter detect normalize-sources 2>/dev/null)" || sources='{"sources":[],"failed":true}'
      printf '{"saved":%s,"detected":%s}\n' "$saved" "$sources"
      ;;
    set) "$RUNTIME_BIN" "$ROOT/common/native-harness.mjs" follow-set "$CONFIG_FILE" "${2:-}" ;;
    *) die "用法：$HINT follow show|set <version>（set 从 stdin 读 JSON，null 表示停止跟随）" ;;
  esac
}

run_target() {
  load_target "$1"
  shift
  local cmd="${1:-}"
  [ $# -gt 0 ] && shift
  case "$cmd" in
    install) cmd_install "${1:-}" ;;
    token) cmd_token ;;
    secret) cmd_secret "${1:-}" ;;
    discover) cmd_discover ;;
    login) cmd_login "${1:-}" ;;
    logout) cmd_logout ;;
    login-status) cmd_login_status ;;
    settings) cmd_settings "${1:-show}" "${2:-}" ;;
    extensions) cmd_extensions "${1:-show}" "${2:-}" ;;
    native-models) cmd_native_models ;;
    follow) cmd_follow "${1:-show}" "${2:-}" ;;
    resolve-program)
      resolve_runtime
      resolve_harness_program "${1:-}"
      ;;
    connection)
      [ "${1:-}" = set ] || die "用法：$HINT connection set <version>"
      require_installed
      resolve_runtime
      "$RUNTIME_BIN" "$ROOT/common/connection-settings-cli.mjs" set "$CONFIG_FILE" "$TOKEN_FILE" "$INTEGRATION_SETTINGS_SECTION" "${2:-}" "$TOKEN_ENV" "$DATA_DIR"
      ;;
    browse-roots)
      [ "${1:-}" = set ] || die "用法：$HINT browse-roots set <version>"
      require_installed
      resolve_runtime
      "$RUNTIME_BIN" "$ROOT/common/browse-roots-cli.mjs" set "$CONFIG_FILE" "${2:-}"
      ;;
    proxy) cmd_proxy "${1:-show}" ;;
    candidates) cmd_candidates ;;
    status) require_installed; systemctl status "$SERVICE_NAME.service" --no-pager ;;
    logs) journalctl -u "$SERVICE_NAME.service" -n 50 --no-pager "$@" ;;
    stop)
      require_installed
      # A manual stop is not undone by Restart=always; the unit stays enabled for the next WSL start.
      admin systemctl stop "$SERVICE_NAME.service"
      say "已停止 $SERVICE_NAME。下次 WSL 启动或执行 $HINT start 时会再运行；不想再自启用 $HINT uninstall。"
      ;;
    start)
      require_installed
      start_system_service start
      say "已启动 $SERVICE_NAME。"
      ;;
    restart)
      require_installed
      start_system_service restart
      say "已重启 $SERVICE_NAME。"
      ;;
    uninstall) cmd_uninstall "${1:-}" ;;
    *) usage; exit 1 ;;
  esac
}

run_all() {
  local cmd="${1:-}" name targets=() units=()
  case "$cmd" in status|start|stop|restart|logs) ;; *) usage; exit 1 ;; esac
  shift
  for name in $(integrations); do
    while read -r t; do [ -n "$t" ] && targets+=("$t"); done < <(load_target "$name" && installed_targets)
  done
  [ ${#targets[@]} -gt 0 ] || die "还没有安装任何接入，先执行 $SELF <接入名> install（$SELF list 查看）。"
  if [ "$cmd" = "logs" ]; then
    # One interleaved journal, so -f follows every instance at once.
    for t in "${targets[@]}"; do units+=(-u "$(load_target "$t" && say "$SERVICE_NAME").service"); done
    journalctl "${units[@]}" -n 50 --no-pager "$@"
    return
  fi
  local failed=0
  for t in "${targets[@]}"; do
    [ "$cmd" = "status" ] || say "== $t"
    set +e
    ( set -e; run_target "$t" "$cmd" )
    [ "$?" = 0 ] || failed=1
    set -e
  done
  return "$failed"
}

case "${1:-list}" in
  list) cmd_list ;;
  credential) cmd_credential ;;
  describe) cmd_describe ;;
  ui) shift; cmd_ui "$@" ;;
  help|-h|--help) usage ;;
  all) shift; run_all "$@" ;;
  *) run_target "$@" ;;
esac
