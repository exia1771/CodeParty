#!/usr/bin/env bash
# Runs any receiver in this repository as a systemd system service on Linux / WSL, so it starts with WSL
# and comes up on its own once the Hub is running (acp-participation C0-5: the Hub never starts
# receivers; auto-start belongs to the receiver and is opt-in here). A receiver joins by shipping
# <name>/service.conf (format in README.md).
#
#   service.sh [list]                 every integration and instance, installed or not
#   service.sh ui [--no-open] [--foreground]   local web page for everything below (http://127.0.0.1:5619);
#                                     install/start also runs it as harnesshub-receiver-console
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
#   service.sh <target> env [show|set <version>]   per-instance custom environment variables (plain
#                                     and secret); set reads JSON on stdin, saves 0600, then restarts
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
HUB_URL_EXPLICIT="${HUB_URL:-}"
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
normalize_lang_value() {
  local raw="${1:-}"
  raw="${raw#"${raw%%[![:space:]]*}"}"
  raw="${raw%"${raw##*[![:space:]]}"}"
  local base="${raw%%[.@[:space:]]*}"
  case "${raw,,}" in
    ""|auto|system|default) return 1 ;;
  esac
  case "${base,,}" in
    ""|auto|system|default) return 1 ;;
    zh|zh-*|zh_*) printf 'zh-CN'; return 0 ;;
    *) printf 'en'; return 0 ;;
  esac
}
detect_lang() {
  local candidate _lang_parts part
  for candidate in "${HARNESSHUB_LANG:-}" "${LC_ALL:-}" "${LC_MESSAGES:-}"; do
    if normalize_lang_value "$candidate"; then return 0; fi
  done
  if [ -n "${LANGUAGE:-}" ]; then
    IFS=':' read -ra _lang_parts <<< "${LANGUAGE:-}"
    for part in ${_lang_parts[@]+"${_lang_parts[@]}"}; do
      if normalize_lang_value "$part"; then return 0; fi
    done
  fi
  if normalize_lang_value "${LANG:-}"; then return 0; fi
  printf 'en'
}
RECEIVER_LANG="${RECEIVER_LANG:-$(detect_lang)}"
t_msg() {
  if [ "${RECEIVER_LANG:-en}" = "zh-CN" ]; then
    printf '%s' "$1"
  else
    printf '%s' "$2"
  fi
}
die() { printf '%s%s\n' "$(t_msg "错误：" "Error: ")" "$*" >&2; exit 1; }

usage() {
  if [ "${RECEIVER_LANG:-en}" = "zh-CN" ]; then
    cat <<'EOF'
service.sh [list]                 查看全部接入与实例（含未安装）
service.sh ui [--no-open] [--foreground]   打开管理网页（默认随接收端服务运行；--foreground 在前台启动）
service.sh credential             保存团队共用的接收端凭证
service.sh <target> install [--accept-experimental]   创建或更新配置、填写密钥、启用自启并启动管理页服务
service.sh <target> token         保存接入 Token（手动模式）并重启服务
service.sh <target> discover      清除接入 Token，改回接收端凭证发现模式
service.sh <target> secret [NAME] 更新已保存的模型或扩展密钥并重启
service.sh <target> login [METHOD]   使用 Harness 官方登录并重启
service.sh <target> logout        退出此实例的 Harness 登录
service.sh <target> login-status  输出登录状态（tab 分隔：signed_in / signed_out / none）
service.sh <target> settings [show|set]   查看或保存模型/思考/速度/价格配置
service.sh <target> proxy [show|set|clear]   查看、设置或清除此实例代理
service.sh <target> env [show|set <version>]   查看或保存此实例自定义环境变量并重启
service.sh <target> follow [show|set <version>]   查看或设置跟随本机 Harness 配置
service.sh <target> native-models 输出原生可用模型 JSON
service.sh <name> candidates      列出探测到的 Harness 可执行文件
service.sh <target> status|logs|stop|start|restart|uninstall [--purge]
service.sh all <status|start|stop|restart|logs>
全局参数：--lang auto|zh-CN|en
EOF
  else
    # The comment block from line 7 up to the first line of code.
    awk 'NR < 7 { next } !/^#/ { exit } { sub(/^# ?/, ""); print }' "$(readlink -f "${BASH_SOURCE[0]}")"
    printf 'Global option: --lang auto|zh-CN|en\n'
  fi
}

require_systemd() {
  systemctl show -p Version --value >/dev/null 2>&1 \
    || die "$(t_msg "systemd 系统服务不可用。WSL 需在 /etc/wsl.conf 里设 [boot] systemd=true，然后在 Windows 上执行 wsl --shutdown 再打开。" "systemd is unavailable. On WSL, set [boot] systemd=true in /etc/wsl.conf, run wsl --shutdown on Windows, and reopen.")"
}

# Absolute but not symlink-resolved: nvm's bin/dsh sits next to node, and the receiver puts the
# Harness executable's directory on its child's PATH so "#!/usr/bin/env node" keeps working.
resolve_bin() {
  local name="$1" given="$2" found
  found="${given:-$(command -v "$name" || true)}"
  [ -n "$found" ] || die "$(t_msg "找不到 $name，请用 ${name^^}_BIN=/绝对路径 指定。" "$name not found. Set ${name^^}_BIN=/absolute/path.")"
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
  [[ "$NAME" =~ ^[a-z0-9][a-z0-9-]*$ ]] || die "$(t_msg "接入名只能用小写字母、数字和 -：$NAME" "Integration name may only contain lowercase letters, digits, and '-': $NAME")"
  if [[ "$TARGET" == *@* ]]; then
    [[ "$INSTANCE" =~ ^[a-z0-9][a-z0-9-]*$ ]] || die "$(t_msg "实例名只能用小写字母、数字和 -（不能为空）：$TARGET" "Instance name may only contain lowercase letters, digits, and '-' (non-empty): $TARGET")"
  fi
  local conf="$ROOT/$NAME/service.conf"
  [ -f "$conf" ] || die "$(t_msg "没有这个接入：$NAME（现有：$(integrations | xargs)）" "Unknown integration: $NAME (available: $(integrations | xargs))")"

  INTEGRATION_DESCRIPTION="HarnessHub receiver $NAME"
  INTEGRATION_DESCRIPTION_EN=""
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
  INTEGRATION_EXPERIMENTAL_EN=""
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
  if [ "$RECEIVER_LANG" != "zh-CN" ]; then
    [ -z "$INTEGRATION_DESCRIPTION_EN" ] || INTEGRATION_DESCRIPTION="$INTEGRATION_DESCRIPTION_EN"
    [ -z "$INTEGRATION_EXPERIMENTAL_EN" ] || INTEGRATION_EXPERIMENTAL="$INTEGRATION_EXPERIMENTAL_EN"
  fi
  [ -n "$INTEGRATION_ENTRY" ] || die "$(t_msg "$conf 没有设置 INTEGRATION_ENTRY。" "$conf does not set INTEGRATION_ENTRY.")"
  declare -F integration_write_config >/dev/null || die "$(t_msg "$conf 没有定义 integration_write_config。" "$conf does not define integration_write_config.")"

  local suffix="${INSTANCE:+-$INSTANCE}"
  SERVICE_NAME="${OVERRIDE_SERVICE_NAME:-$INTEGRATION_SERVICE$suffix}"
  [[ "$SERVICE_NAME" =~ ^[a-zA-Z0-9_-]+$ ]] || die "$(t_msg "服务名称无效。" "Invalid service name.")"
  CONFIG_DIR="${OVERRIDE_CONFIG_DIR:-$HOME/.config/$INTEGRATION_DIRNAME$suffix}"
  DATA_DIR="${OVERRIDE_DATA_DIR:-$HOME/.local/share/$INTEGRATION_DIRNAME$suffix}"
  CONFIG_FILE="$CONFIG_DIR/config.json"
  TOKEN_FILE="$CONFIG_DIR/token.env"
  TOKEN_ENV="$INTEGRATION_TOKEN_ENV"
  SECRETS_FILE="$CONFIG_DIR/secrets.env"
  PROXY_FILE="$CONFIG_DIR/proxy.env"
  CUSTOM_ENV_FILE="$CONFIG_DIR/custom-env.json"
  CUSTOM_ENV_DATA_FILE="$CONFIG_DIR/custom-env.env"
  UNIT_FILE="$UNIT_DIR/$SERVICE_NAME.service"
  if [ -e "$UNIT_FILE" ] && [ "${INVENTORY:-}" != 1 ] && ! owned_unit "$UNIT_FILE"; then
    die "$(t_msg "同名系统服务已由其他实例或账号使用：$SERVICE_NAME。" "A system service named $SERVICE_NAME already belongs to another instance or account.")"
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
    say "$(t_msg "在 Hub 的好友资料页 → 设置接入凭据 → 生成接入 Token，复制后粘贴到这里（$TARGET）。" "In Hub: Friend Profile -> Connection Credentials -> Generate Token, then paste it here ($TARGET).")"
    read -rsp "$(t_msg "接入 Token（输入时不显示）：" "Connector token (hidden): ")" token || true
    printf '\n'
  else
    # Piped input may lack a trailing newline; read then returns non-zero but still fills token.
    read -r token || true
  fi
  token="$(printf '%s' "$token" | tr -d '[:space:]')"
  [ -n "$token" ] || die "$(t_msg "没有收到 Token。" "No token received.")"
  [[ "$token" =~ ^[A-Za-z0-9._-]{1,512}$ ]] || die "$(t_msg "接入 Token 格式无效，请重新复制。" "Invalid connector token format; copy it again.")"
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
    200) say "$(t_msg "Token 有效。" "Token is valid.")" ;;
    401) say "$(t_msg "注意：Hub 拒绝了这个 Token（401），请确认复制完整、没有被撤销；可用 $HINT token 重新输入。" "Note: Hub rejected this token (401). Check that it was copied completely and not revoked; re-enter via $HINT token.")" ;;
    000) say "$(t_msg "Hub 现在没开，服务会每 10 秒重试，Hub 启动后自动接上。" "Hub is not running right now. The service retries every 10s and connects automatically when Hub starts.")" ;;
    *) say "$(t_msg "Hub 返回 $code，服务启动后会继续重试。" "Hub returned $code; the service will keep retrying after start.")" ;;
  esac
}

# The receiver credential cannot be tested without announcing (which lists this machine in the
# Hub), so only ask the public meta whether the Hub offers discovery at all.
check_discovery() {
  local meta
  meta="$(curl -s --noproxy "$NOPROXY" -m 3 "$HUB_URL/api/v1/meta" || true)"
  if [ -z "$meta" ]; then
    say "$(t_msg "Hub 现在没开，服务会一直重试，Hub 启动后自动报到。" "Hub is not running right now. The service will keep retrying and announce when Hub starts.")"
  elif ! printf '%s' "$meta" | grep -q '"receiver_discovery": *true'; then
    say "$(t_msg "注意：这个 Hub 还不支持发现好友（meta.entries.receiver_discovery），接收端会以退出码 5 停下；升级 Hub 后执行 $HINT start。" "Note: This Hub does not support friend discovery (meta.entries.receiver_discovery); receiver will stop with exit code 5. Upgrade Hub then run $HINT start.")"
  fi
}

cmd_credential() {
  local credential url temporary runtime
  if [ -t 0 ]; then
    say "$(t_msg "在 Hub 生成接收端凭证（hhr_ 开头），复制后粘贴到这里；本机所有接收端实例共用它。" "Generate a receiver credential in Hub (starts with hhr_) and paste it here; all instances on this machine share it.")"
    read -rsp "$(t_msg "接收端凭证（输入时不显示）：" "Receiver credential (hidden): ")" credential || true
    printf '\n'
  else
    read -r credential || true
  fi
  [ -n "$credential" ] || die "$(t_msg "没有收到接收端凭证。" "No receiver credential received.")"
  local pattern='^[[:space:]]*(hhr_(hhc\.[a-f0-9]{32}\.[a-f0-9]{64}|[A-Za-z0-9_-]{43}))[[:space:]]*$'
  [[ "$credential" =~ $pattern ]] || die "$(t_msg "请从 Hub 的「发现好友 → 接收端凭证」重新复制完整凭证。" "Copy the full credential from Hub \"Discover Friends -> Receiver Credential\".")"
  credential="${BASH_REMATCH[1]}"
  mkdir -p "$(dirname "$CREDENTIAL_FILE")"
  runtime="$(resolve_bin node "${RUNTIME_BIN:-}")"
  url="$("$runtime" "$ROOT/common/connection-settings-cli.mjs" hub-url "" "$HUB_URL")"
  temporary="$(mktemp "$CREDENTIAL_FILE.XXXXXX")"
  printf '%s=%s\nHARNESSHUB_MANAGED_HUB_URL=%s\n' "$CREDENTIAL_ENV" "$credential" "$url" > "$temporary"
  mv -f -- "$temporary" "$CREDENTIAL_FILE"
  say "$(t_msg "已保存：$CREDENTIAL_FILE（0600）。" "Saved: $CREDENTIAL_FILE (0600).")"
  say "$(t_msg "新装：$SELF <接入名> install；已装的实例用 $SELF all restart 让它们用上新凭证。" "New install: $SELF <integration> install; restart existing instances with $SELF all restart to pick up the new credential.")"
}

has_secret() {
  [ -f "$SECRETS_FILE" ] && grep -q "^$1=" "$SECRETS_FILE"
}

# Asks for one secret the receiver needs (e.g. its model key; not echoed) and stores it in
# $SECRETS_FILE (0600), replacing an earlier value.
ask_secret() {
  local name="$1" value
  [[ "$name" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || die "$(t_msg "密钥变量名无效：$name" "Invalid secret variable name: $name")"
  mkdir -p "$CONFIG_DIR"
  if [ -t 0 ]; then
    read -rsp "$(t_msg "$TARGET 的 $name（输入时不显示）：" "$name for $TARGET (hidden): ")" value || true
    printf '\n'
  else
    read -r value || true
  fi
  value="$(printf '%s' "$value" | tr -d '[:space:]')"
  [ -n "$value" ] || die "$(t_msg "没有收到 $name。" "Did not receive $name.")"
  # systemd reads the file with its own quoting rules; refuse what it would reinterpret.
  case "$value" in
    *[\"\'\\\$\`]*) die "$(t_msg "$name 含有引号、反斜杠、\$ 或反引号，不能安全写入 systemd 环境文件。" "$name contains quotes, backslash, \$, or backticks and cannot be written safely to a systemd environment file.")" ;;
  esac
  # Keys use the same secret custom-env record as the management page, so a later CLI edit
  # cannot resurrect a stale secrets.env value that shadows the page.
  printf '%s\n' "$value" | "$RUNTIME_BIN" "$ROOT/common/custom-env-cli.mjs" set-secret "$CONFIG_FILE" "$name" || die "$(t_msg "无法保存 $name。" "Could not save $name.")"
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
        printf '%s\n' "$(t_msg "当前操作没有前台终端。如需 sudo 授权，请在 Linux / WSL 终端执行：$install_retry" "No interactive terminal is available. To authorize sudo, run in a Linux / WSL terminal: $install_retry")" >&2
      else
        printf '%s\n' "$(t_msg "当前操作没有前台终端。如需 sudo 授权，请在 Linux / WSL 前台终端运行 $SELF ui 后重试。" "No interactive terminal is available. Start $SELF ui from an interactive Linux / WSL terminal and retry.")" >&2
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
  [[ "$arg" != *[[:cntrl:]]* ]] || die "$(t_msg "服务路径含控制字符。" "Service path contains control characters.")"
  arg="${arg//\\/\\\\}"
  arg="${arg//\"/\\\"}"
  arg="${arg//%/%%}"
  printf '"%s"' "$arg"
}

commit_unit() (
  local source="$1" retire_user_unit="${2:-}" fragment staged
  fragment="$(systemctl show "$SERVICE_NAME.service" -p FragmentPath --value 2>/dev/null || true)"
  [[ -z "$fragment" || "$fragment" = "$UNIT_FILE" ]] || die "$(t_msg "同名服务来自 $fragment，请选择其他实例名。" "Service name conflicts with $fragment; choose another instance name.")"
  [ ! -L "$UNIT_FILE" ] || die "$(t_msg "同名服务是符号链接。" "Existing unit file is a symlink.")"
  staged="$(admin mktemp -- "$UNIT_DIR/.$SERVICE_NAME.XXXXXXXX")" || exit 1
  trap 'admin rm -f -- "$staged"' EXIT
  admin install -m 0644 -- "$source" "$staged" || die "$(t_msg "写入系统服务失败。" "Failed to write system service unit.")"
  if [ "$retire_user_unit" = yes ]; then retire_legacy_unit || exit 1; fi
  if [ -e "$UNIT_FILE" ]; then
    owned_unit "$UNIT_FILE" || die "$(t_msg "同名服务已由其他账号或实例使用。" "A service with the same name is used by another account or instance.")"
    admin mv -T -- "$staged" "$UNIT_FILE" || die "$(t_msg "更新系统服务失败。" "Failed to update system service unit.")"
  else
    admin ln -T -- "$staged" "$UNIT_FILE" || die "$(t_msg "注册系统服务失败，请检查同名服务。" "Failed to register system service unit; check for naming conflicts.")"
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
  grep -Fxq \
    -e "# Written by Code Party Receiver bin/service.sh for $TARGET; reinstall instead of editing." \
    -e "# Written by HarnessHub-Receivers bin/service.sh for $TARGET; reinstall instead of editing." \
    "$legacy" \
    || die "$(t_msg "旧用户目录中存在其他同名服务，请先检查 $legacy。" "Another unit with the same name exists in legacy user units; inspect $legacy first.")"
  systemctl --user disable --now "$SERVICE_NAME.service" || die "$(t_msg "未能停止旧实例，请在原安装账号的会话重试。" "Could not stop legacy user service; retry from the original account session.")"
  mv -- "$legacy" "$legacy.migrated" || die "$(t_msg "备份旧服务定义失败。" "Failed to archive legacy service unit.")"
  systemctl --user daemon-reload || die "$(t_msg "重新加载旧服务目录失败。" "Failed to reload legacy user systemd units.")"
}

# ----- the one management console shared by every instance ---------------------------------------
# The page is a per-machine singleton, not part of an instance unit: each Harness instance has its
# own service account/config, while the page must act as the installing user and keep the existing
# loopback + per-run token + one-shot sudo checks. One console unit also means instances never race
# for the same port. It is a system unit (so it starts with WSL) that still runs as that user.
CONSOLE_SERVICE="harnesshub-receiver-console"
CONSOLE_OWNER="# Code Party Receiver console uid=$(id -u)"

console_unit_file() { printf '%s/%s.service\n' "$UNIT_DIR" "$CONSOLE_SERVICE"; }

console_owned() { [ -f "$1" ] && grep -Fxq "$CONSOLE_OWNER" "$1"; }

console_port_of() { sed -n 's/^Environment="UI_PORT=\([0-9][0-9]*\)"$/\1/p' "$1" 2>/dev/null | tail -n 1; }

console_env_of() {
  sed -n "s/^Environment=\"$1=\(.*\)\"$/\1/p" "$2" 2>/dev/null | tail -n 1
}

console_active() {
  local file
  file="$(console_unit_file)"
  console_owned "$file" || return 1
  [ "$(systemctl is-active "$CONSOLE_SERVICE.service" 2>/dev/null || true)" = active ]
}

console_enabled() {
  local file
  file="$(console_unit_file)"
  console_owned "$file" || return 1
  [ "$(systemctl is-enabled "$CONSOLE_SERVICE.service" 2>/dev/null || true)" = enabled ]
}

console_listening() {
  local port="$1"
  [[ "$port" =~ ^[0-9]+$ ]] || return 1
  (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null
}

# A foreground `ui` started by the same product answers the fixed health marker. Anything else on
# the port must be left alone; a page title is not an application identity.
console_page_is_ours() {
  local port="$1" body
  command -v curl >/dev/null 2>&1 || return 1
  body="$(curl -s --noproxy "$NOPROXY" -m 2 "http://127.0.0.1:$port/api/health" 2>/dev/null || true)"
  printf '%s' "$body" | grep -Fq '"app":"code-party-receiver-console"'
}

normalize_hub_value() {
  local value="$1" runtime
  [ -n "$value" ] || return 1
  runtime="${RUNTIME_BIN:-${node:-$(command -v node || true)}}"
  [ -n "$runtime" ] || return 1
  "$runtime" "$ROOT/common/connection-settings-cli.mjs" hub-url "" "$value" 2>/dev/null
}

console_handoff_note() {
  local port="$1"
  say "$(t_msg "端口 $port 上是本项目自己的前台管理页：已登记并启用管理页服务，没有结束当前页面。关闭那个前台页面后，systemd 会自动接管：http://127.0.0.1:$port/。" "Port $port is served by this project's own foreground console: the service unit is registered and enabled, and the current page was not stopped. After you close that foreground page, systemd takes over automatically: http://127.0.0.1:$port/.")"
}

is_temporary_checkout() {
  # ROOT is the Receiver/ directory. A linked worktree has a .git file at the repository top,
  # i.e. one level above Receiver/; check that, the Git top-level (for worktrees checked out
  # elsewhere) and the old direct location. Release archives and normal clones have a .git
  # directory (or no .git at all).
  local top
  [ -f "$ROOT/.git" ] && return 0
  [ -f "$(dirname "$ROOT")/.git" ] && return 0
  if command -v git >/dev/null 2>&1; then
    top="$(git -C "$ROOT" rev-parse --show-toplevel 2>/dev/null || true)"
    [ -n "$top" ] && [ -f "$top/.git" ] && return 0
  fi
  case "$ROOT" in
    /tmp/*|/var/tmp/*) return 0 ;;
  esac
  return 1
}

open_console_url() {
  local url="$1" opener
  for opener in explorer.exe wslview xdg-open; do
    command -v "$opener" >/dev/null 2>&1 || continue
    "$opener" "$url" >/dev/null 2>&1 &
    return 0
  done
  return 0
}

# Creates or refreshes the singleton console and starts it. Best effort on purpose: a page problem
# must never fail installing or starting the receiver itself.
ensure_console() (
  local file requested existing port node entry path temporary arg
  local existing_hub hub_url lang existing_lang config_hub
  [ "${HARNESSHUB_RECEIVER_CONSOLE:-1}" != "0" ] || return 0
  if is_temporary_checkout && [ "${HARNESSHUB_RECEIVER_CONSOLE_ALLOW_WORKTREE:-0}" != 1 ]; then
    say "$(t_msg "当前是临时检出或 Git worktree：不注册长期管理页服务（入口会随检出删除）。用 $SELF ui 前台打开，或从稳定检出安装。" "This is a temporary checkout or Git worktree: no long-lived console unit was registered (its paths would disappear). Run $SELF ui in the foreground, or install from a stable checkout.")"
    return 0
  fi
  # The page must keep acting as the installing user; a root console would bypass the sudo prompt.
  if [ "$(id -u)" = 0 ]; then
    say "$(t_msg "当前是 root：不创建管理页服务（避免网页请求绕过 sudo）。请用安装账号运行 $SELF ui。" "Running as root: no console unit was created (so page actions cannot bypass sudo). Run $SELF ui as the install user.")"
    return 0
  fi
  file="$(console_unit_file)"
  if [ -f "$file" ] && ! console_owned "$file"; then
    say "$(t_msg "同名管理页服务不属于当前账号，未改动：$file" "A management console unit owned by another account already exists; left untouched: $file")"
    return 0
  fi
  requested="${UI_PORT:-}"
  existing=""
  existing_hub=""
  existing_lang=""
  if [ -f "$file" ]; then
    existing="$(console_port_of "$file")"
    existing_hub="$(console_env_of HUB_URL "$file")"
    existing_lang="$(console_env_of HARNESSHUB_LANG "$file")"
  fi
  # A remote Hub and a non-default language are part of the page's startup contract: persist the
  # value that was effective at install time and restore it on later upgrades when the environment
  # does not override it. Otherwise the console would silently go back to 127.0.0.1 and break hhr_
  # discovery for a remote Hub.
  config_hub=""
  if [ -n "${CONFIG_FILE:-}" ] && [ -f "$CONFIG_FILE" ]; then
    local hub_cli="${RUNTIME_BIN:-$(command -v node || true)}"
    if [ -n "$hub_cli" ]; then
      config_hub="$("$hub_cli" "$ROOT/common/connection-settings-cli.mjs" hub-url "$CONFIG_FILE" "$HUB_URL" 2>/dev/null || true)"
    fi
  fi
  # The built-in loopback default needs no Environment entry; writing it would make every start
  # look like a configuration change and restart the page.
  if [ -z "$HUB_URL_EXPLICIT" ] && [ "$config_hub" = "http://127.0.0.1:5617" ]; then config_hub=""; fi
  hub_url="${HUB_URL_EXPLICIT:-${existing_hub:-$config_hub}}"
  lang="${existing_lang:-$RECEIVER_LANG}"
  case "$lang" in zh-CN|en) ;; *) lang="$RECEIVER_LANG" ;; esac
  if [ -n "$EXPLICIT_LANG_PREF" ]; then lang="$RECEIVER_LANG"; fi
  port="${requested:-${existing:-5619}}"
  if ! [[ "$port" =~ ^[0-9]+$ ]] || [ "$port" -lt 1 ] || [ "$port" -gt 65535 ]; then
    say "$(t_msg "UI_PORT 无效（$port），管理页未随服务启动。" "Invalid UI_PORT ($port); the management console was not started with the service.")"
    return 0
  fi
  node="$(resolve_bin node "${RUNTIME_BIN:-}" 2>/dev/null || true)"
  entry="$ROOT/ui/server.mjs"
  if [ -z "$node" ] || [ ! -f "$entry" ]; then
    say "$(t_msg "找不到 node 或 $entry，管理页未随服务启动；可用 $SELF ui 手动打开。" "Could not find node or $entry; the console was not started with the service. Run $SELF ui instead.")"
    return 0
  fi
  # Persist only the validator's normalized address; it rejects credentials, query strings and
  # fragments. An invalid override must not be written into a long-lived unit.
  if [ -n "$hub_url" ]; then
    local normalized_hub
    normalized_hub="$(normalize_hub_value "$hub_url" || true)"
    if [ -z "$normalized_hub" ]; then
      say "$(t_msg "HUB_URL 无效：未写入管理页服务。请使用不带账号、查询参数或片段的 HTTP/HTTPS 地址。" "Invalid HUB_URL: the console unit was not written. Use an HTTP/HTTPS address without credentials, query parameters, or fragments.")"
      return 0
    fi
    hub_url="$normalized_hub"
  fi
  if [ -z "$node" ] || [ ! -f "$entry" ]; then
    say "$(t_msg "找不到 node 或 $entry，管理页未随服务启动；可用 $SELF ui 手动打开。" "Could not find node or $entry; the console was not started with the service. Run $SELF ui instead.")"
    return 0
  fi
  local handoff=0
  if console_listening "$port"; then
    if console_page_is_ours "$port"; then
      handoff=1
    else
      say "$(t_msg "端口 $port 已被其他程序占用；没有结束它，也没有另建管理页。可打开 http://127.0.0.1:$port/ 确认，或设置 UI_PORT=<端口> 后重新 install。" "Port $port is already used by another program; it was left running and no second console was created. Open http://127.0.0.1:$port/ to check, or set UI_PORT=<port> and install again.")"
      return 0
    fi
  fi
  if [ -f "$file" ] && [ "$existing" = "$port" ] && [ "$existing_hub" = "$hub_url" ] \
    && [ "$existing_lang" = "$lang" ] && grep -Fq "$entry" "$file" && grep -Fq "$node" "$file"; then
    if ! console_active; then
      if [ "$handoff" = 1 ]; then
        admin systemctl enable "$CONSOLE_SERVICE.service" >/dev/null 2>&1 || true
        admin systemctl start --no-block "$CONSOLE_SERVICE.service" >/dev/null 2>&1 || true
        console_handoff_note "$port"
      else
        admin systemctl enable --now "$CONSOLE_SERVICE.service" >/dev/null 2>&1 \
          || say "$(t_msg "管理页服务已存在但启动失败；用 $SELF ui --foreground 查看原因。" "The console unit exists but did not start; run $SELF ui --foreground to see why.")"
      fi
    fi
    return 0
  fi
  path="$(dirname "$node"):/usr/local/bin:/usr/bin:/bin"
  for arg in "$HOME" "$path" "$node" "$entry" "$hub_url"; do
    [ -z "$arg" ] || unit_arg "$arg" >/dev/null || return 0
  done
  temporary="$(mktemp)" || return 0
  trap 'rm -f -- "$temporary"' EXIT
  {
    cat <<EOF
$CONSOLE_OWNER
[Unit]
Description=Code Party Receiver management console ($CONSOLE_SERVICE)
After=network.target
StartLimitIntervalSec=0

[Service]
Type=simple
User=$(id -u)
Group=$(id -g)
Environment=$(unit_arg "HOME=$HOME")
Environment=$(unit_arg "PATH=$path")
Environment="UI_PORT=$port"
Environment="UI_NO_OPEN=1"
Environment="HARNESSHUB_LANG=$lang"
EOF
    if [ -n "$hub_url" ]; then printf 'Environment=%s\n' "$(unit_arg "HUB_URL=$hub_url")"; fi
    cat <<EOF
WorkingDirectory=$(dirname "$entry" | sed 's/%/%%/g')/
EOF
    printf 'ExecStart=:'
    unit_arg "$node"
    printf ' '
    unit_arg "$entry"
    printf ' --no-open\n'
    cat <<EOF
Restart=always
RestartSec=10
KillSignal=SIGTERM
TimeoutStopSec=10

[Install]
WantedBy=multi-user.target
EOF
  } > "$temporary"
  admin install -m 0644 -- "$temporary" "$file" || {
    say "$(t_msg "写入管理页服务失败；接收端本身不受影响，可用 $SELF ui 手动打开。" "Could not write the console unit; the receiver is unaffected. Run $SELF ui to open the page manually.")"
    return 0
  }
  if ! admin systemctl daemon-reload >/dev/null 2>&1 || ! admin systemctl enable "$CONSOLE_SERVICE.service" >/dev/null 2>&1; then
    say "$(t_msg "管理页服务已写入但未能启用：$file" "The console unit was written but could not be enabled: $file")"
    return 0
  fi
  if [ "$handoff" = 1 ]; then
    # Keep the foreground page alive (this install request is being served by it) and let
    # Restart=always take the port over once it closes.
    admin systemctl start --no-block "$CONSOLE_SERVICE.service" >/dev/null 2>&1 || true
    console_handoff_note "$port"
    return 0
  fi
  if ! admin systemctl restart "$CONSOLE_SERVICE.service" >/dev/null 2>&1; then
    say "$(t_msg "管理页服务已写入但未能启动：$file" "The console unit was written but did not start: $file")"
    return 0
  fi
  [ -f "$ROOT/ui/dist/index.html" ] || say "$(t_msg "管理页前端还未构建：按 Receiver/README.md 运行 npm --prefix ui/app ci && npm --prefix ui/app run build。" "The page front end is not built yet: run npm --prefix ui/app ci && npm --prefix ui/app run build as described in Receiver/README.md.")"
  say "$(t_msg "管理页已随服务启动：http://127.0.0.1:$port/（随系统启动；旧命令 $SELF ui 仍会打开它）。" "Management console started with the service: http://127.0.0.1:$port/ (starts with the system; $SELF ui still opens it).")"
)

# A receiver unit can predate this checkout: the current system marker, the old HarnessHub-Receivers
# comment, or an unmigrated user unit with the same legacy comment all count as an installed
# instance. Keeping the console running for any of them avoids breaking a still-used page.
looks_like_receiver_unit() {
  local file="$1"
  grep -Fq "# Code Party Receiver uid=$(id -u) target=" "$file" 2>/dev/null && return 0
  grep -Fq "# Written by HarnessHub-Receivers bin/service.sh for " "$file" 2>/dev/null && return 0
  grep -Fq "# Written by Code Party Receiver bin/service.sh for " "$file" 2>/dev/null && return 0
  return 1
}

# The console is shared, so it is disabled only after the last receiver unit disappears. The unit
# file stays for a quick reinstall; no other process is stopped or killed here.
retire_console_if_unused() {
  local file dir unit found=0
  file="$(console_unit_file)"
  console_owned "$file" || return 0
  for dir in "$UNIT_DIR" "$HOME/.config/systemd/user"; do
    for unit in "$dir"/*.service; do
      [ -f "$unit" ] || continue
      [ "$unit" = "$file" ] && continue
      if looks_like_receiver_unit "$unit"; then
        found=1
      elif [ "$dir" = "$HOME/.config/systemd/user" ]; then
        case "$(basename "$unit")" in harnesshub-*.service) found=1 ;; esac
      fi
      [ "$found" = 0 ] || break 2
    done
  done
  [ "$found" = 0 ] || return 0
  admin systemctl disable --now "$CONSOLE_SERVICE.service" >/dev/null 2>&1 || true
  say "$(t_msg "管理页服务已随最后一个实例停用（unit 保留）：需要时运行 $SELF ui，或重新 install 恢复随服务启动。" "The console was disabled after the last receiver was removed (unit kept): run $SELF ui, or install again to restore it with the service.")"
}

require_installed() {
  [ -f "$UNIT_FILE" ] || die "$(t_msg "还没有安装 $TARGET，先执行 $HINT install。" "$TARGET is not installed yet; run $HINT install first.")"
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
      || die "$(t_msg "新版接收端入口缺失，请检查源码目录。" "New receiver entrypoint is missing; check the repository directory.")"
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

# Records that the running service is still using old configuration. The page compares this
# timestamp with the process start time, so a manual restart clears the warning without deleting it.
mark_restart_required() {
  [ -d "$CONFIG_DIR" ] || return 0
  local at
  at="$(date +%s%3N 2>/dev/null || date +%s000)"
  (
    umask 077
    printf '{"at":%s,"reason":"%s"}\n' "$at" "${1:-config}" > "$CONFIG_DIR/restart-required.json.tmp"
  ) && mv "$CONFIG_DIR/restart-required.json.tmp" "$CONFIG_DIR/restart-required.json"
}

# Restarts an installed instance so it picks up a change; nothing to do before install. A service
# the user stopped stays stopped; one that failed (e.g. waiting for this sign-in) is started.
# The management page sets HARNESSHUB_NO_RESTART=1 for configuration saves: keep the old process and
# let the page show the pending restart explicitly.
restart_if_installed() {
  [ -f "$UNIT_FILE" ] || return 0
  if [ "${HARNESSHUB_NO_RESTART:-}" = 1 ]; then
    mark_restart_required "${HARNESSHUB_RESTART_REASON:-config}"
    say "$(t_msg "已保存；当前服务仍在用旧配置，请在管理页手动重启后生效。" "Saved; the running service still uses the old configuration. Restart it from the management page to apply.")"
    return 0
  fi
  local state
  state="$(systemctl is-active "$SERVICE_NAME.service" 2>/dev/null || true)"
  if [ "$state" = inactive ]; then
    say "$(t_msg "$SERVICE_NAME 已手动停止，没有自动启动；需要时执行 $HINT start。" "$SERVICE_NAME was stopped manually and was not auto-started; run $HINT start when needed.")"
    return 0
  fi
  start_system_service restart
  say "$(t_msg "已重启 $SERVICE_NAME。" "Restarted $SERVICE_NAME.")"
}

# ----- experimental integrations ----------------------------------------------------------
# An experimental integration is installed only on an explicit yes, and its configuration
# records the note and when it was accepted, so the file itself says what it runs on.
confirm_experimental() {
  [ -n "$INTEGRATION_EXPERIMENTAL" ] || return 0
  say "$(t_msg "注意：$NAME 是实验性接入。$INTEGRATION_EXPERIMENTAL" "Note: $NAME is an experimental integration. $INTEGRATION_EXPERIMENTAL")"
  [ "$1" = 1 ] && return 0
  [ "${ACCEPT_EXPERIMENTAL:-}" = 1 ] && return 0
  if [ -f "$CONFIG_FILE" ] && grep -q '"experimental"' "$CONFIG_FILE"; then return 0; fi
  if [ -t 0 ]; then
    local answer
    read -rp "$(t_msg "仍要安装？[y/N] " "Install anyway? [y/N] ")" answer || true
    [[ "$answer" =~ ^[Yy] ]] && return 0
    die "$(t_msg "已取消。" "Cancelled.")"
  fi
  die "$(t_msg "这是实验性接入，确认后用 $HINT install --accept-experimental 安装。" "This is an experimental integration; run $HINT install --accept-experimental to confirm.")"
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

# ----- custom environment variables ----------------------------------------------------------
is_reserved_custom_env() {
  local upper="${1^^}"
  case "$upper" in
    HARNESSHUB_*|LD_*|DYLD_*) return 0 ;;
    PATH|PATHEXT|SYSTEMROOT|SYSTEMDRIVE|COMSPEC|WINDIR|\
    TEMP|TMP|TMPDIR|HOME|USERPROFILE|HOMEPATH|HOMEDRIVE|\
    APPDATA|LOCALAPPDATA|PROGRAMFILES|\
    USERNAME|USERDOMAIN|USER|LOGNAME|SHELL|PWD|OLDPWD|SHLVL|\
    IFS|ENV|BASH_ENV|PROMPT_COMMAND|CDPATH|SHELLOPTS|BASHOPTS|GLOBIGNORE|FPATH|ZDOTDIR|\
    SUDO_ASKPASS|SUDO_USER|SUDO_UID|SUDO_GID|SUDO_COMMAND|\
    WSLENV|WSL_INTEROP|WSL_DISTRO_NAME|\
    XDG_CONFIG_HOME|XDG_DATA_HOME|XDG_STATE_HOME|XDG_CACHE_HOME|XDG_RUNTIME_DIR|\
    DISPLAY|WAYLAND_DISPLAY|DBUS_SESSION_BUS_ADDRESS|SSH_AUTH_SOCK|\
    LANG|LC_ALL|LC_MESSAGES|LANGUAGE|NUMBER_OF_PROCESSORS|PROCESSOR_ARCHITECTURE|\
    NODE_OPTIONS|NODE_PATH|NODE_REDIRECT_WARNINGS|\
    NODE_EXTRA_CA_CERTS|NODE_USE_SYSTEM_CA|SSL_CERT_FILE|SSL_CERT_DIR|\
    OPENSSL_CONF|OPENSSL_ENGINES|OPENSSL_MODULES|\
    PYTHONSTARTUP|PYTHONPATH|RUBYOPT|PERL5OPT|PERL5LIB|\
    JAVA_TOOL_OPTIONS|_JAVA_OPTIONS|\
    DOTNET_STARTUP_HOOKS|CORECLR_PROFILER|CORECLR_PROFILER_PATH|COR_PROFILER|COR_PROFILER_PATH|\
    GCONV_PATH|LOCPATH|HOSTALIASES|RES_OPTIONS|MALLOC_CHECK_|\
    HTTP_PROXY|HTTPS_PROXY|ALL_PROXY|NO_PROXY|NODE_USE_ENV_PROXY|\
    CODEX_HOME|CODEX_BIN|CODEX_INTERNAL_ORIGINATOR_OVERRIDE|\
    CLAUDE_CONFIG_DIR|CLAUDE_BIN|CLAUDE_CODE_OAUTH_TOKEN|\
    CLAUDE_CODE_ENTRYPOINT|CLAUDE_AGENT_SDK_CLIENT_APP|CLAUDE_CODE_ENTRYPOINT_ON_REQUESTS|DISABLE_AUTOUPDATER|\
    DSH_HOME|DSH_BIN|DSH_BUNDLED_SKILL_DIR|DSH_STDOUT_GUARD_TAGS|\
    ANTIGRAVITY_BIN|ANTIGRAVITY_GEMINI_DIR|ANTIGRAVITY_APP_DATA_DIR|ANTIGRAVITY_CONFIG_REL_DIR|AGY_ACCOUNT)
      return 0 ;;
  esac
  return 1
}

CUSTOM_ENV_EXPORTED_NAMES=()

receiver_shared_dir() {
  local instance_dir="$1"
  if [ -n "${HARNESSHUB_RECEIVER_HOME:-}" ]; then printf '%s' "$HARNESSHUB_RECEIVER_HOME"; return 0; fi
  if [ "$(basename "$instance_dir")" = "config" ]; then dirname "$(dirname "$instance_dir")"; else printf '%s' "$(dirname "$instance_dir")/harnesshub"; fi
}

use_custom_env() {
  CUSTOM_ENV_EXPORTED_NAMES=()
  local shared_dir global_meta_file global_env_file
  shared_dir="$(receiver_shared_dir "$CONFIG_DIR")"
  global_meta_file="$shared_dir/custom-env.json"
  global_env_file="$shared_dir/custom-env.env"
  if [ ! -e "$CUSTOM_ENV_FILE" ] && [ ! -L "$CUSTOM_ENV_FILE" ] && [ ! -e "$CUSTOM_ENV_DATA_FILE" ] && [ ! -L "$CUSTOM_ENV_DATA_FILE" ] \
    && [ ! -e "$global_meta_file" ] && [ ! -L "$global_meta_file" ] && [ ! -e "$global_env_file" ] && [ ! -L "$global_env_file" ]; then
    return 0
  fi
  local node_bin="${RUNTIME_BIN:-$(command -v node 2>/dev/null || true)}"
  if [ -z "$node_bin" ]; then
    die "$(t_msg "自定义环境变量配置文件损坏或版本/分类不一致，请重新保存或清理后重试。" "Custom environment files are corrupted or out of sync; re-save or clear them and retry.")"
  fi
  # Validate and stream NUL-delimited KEY=value records from ONE in-memory snapshot (no second disk read).
  local -a custom_records=()
  local entry export_pid global_config_file
  global_config_file="$(receiver_shared_dir "$CONFIG_DIR")/receiver.json"
  exec 3< <("$node_bin" "$ROOT/common/custom-env-cli.mjs" export "$CONFIG_FILE" "" "$INTEGRATION_SECRETS" "$global_config_file" 2>/dev/null)
  export_pid=$!
  while IFS= read -r -d '' entry <&3; do
    custom_records+=("$entry")
  done
  exec 3<&-
  if ! wait "$export_pid"; then
    die "$(t_msg "自定义环境变量配置文件损坏或版本/分类不一致，请重新保存或清理后重试。" "Custom environment files are corrupted or out of sync; re-save or clear them and retry.")"
  fi
  for entry in "${custom_records[@]}"; do
    [[ "$entry" =~ ^([A-Za-z_][A-Za-z0-9_]*)=.+$ ]] || continue
    if is_reserved_custom_env "${BASH_REMATCH[1]}"; then continue; fi
    export "$entry"
    CUSTOM_ENV_EXPORTED_NAMES+=("${BASH_REMATCH[1]}")
  done
  return 0
}

cmd_env() {
  [ -f "$CONFIG_FILE" ] || die "$(t_msg "还没有配置 $TARGET。" "$TARGET is not configured yet.")"
  resolve_runtime
  case "${1:-show}" in
    show)
      "$RUNTIME_BIN" "$ROOT/common/custom-env-cli.mjs" show "$CONFIG_FILE"
      ;;
    set)
      local status=0
      "$RUNTIME_BIN" "$ROOT/common/custom-env-cli.mjs" set "$CONFIG_FILE" "${2:-}" "$INTEGRATION_SECRETS" || status=$?
      if [ "$status" -ne 0 ]; then exit "$status"; fi
      restart_if_installed
      ;;
    *)
      die "$(t_msg "用法：$HINT env [show|set <version>]" "Usage: $HINT env [show|set <version>]")"
      ;;
  esac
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
  if [ -n "$url" ]; then say "$(t_msg "使用代理：$(printf '%s' "$url" | mask_proxy)" "Using proxy: $(printf '%s' "$url" | mask_proxy)")"
  else say "$(t_msg "$TARGET 未设置代理。登录进程将直接连接。可在此实例的「凭据与代理 → 代理」中保存，或运行 $HINT proxy set。" "$TARGET has no proxy configured; sign-in connects directly. Save one under Credentials & Proxy -> Proxy or run $HINT proxy set.")"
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
        say "$(t_msg "代理：$(proxy_url | mask_proxy)" "Proxy: $(proxy_url | mask_proxy)")"
        say "$(t_msg "不走代理：$(sed -n 's/^NO_PROXY=//p' "$PROXY_FILE" | head -n 1)" "No proxy: $(sed -n 's/^NO_PROXY=//p' "$PROXY_FILE" | head -n 1)")"
      else
        say "$(t_msg "$TARGET 没有设置代理。" "$TARGET has no proxy configured.")"
      fi
      ;;
    set)
      local url extra no_proxy
      read -r url || true
      read -r extra || true
      url="$(printf '%s' "$url" | tr -d '[:space:]')"
      extra="$(printf '%s' "$extra" | tr -d '[:space:]')"
      [ -n "$url" ] || die "$(t_msg "没有收到代理地址。" "No proxy URL received.")"
      # systemd parses the file with its own quoting rules; refuse what it would reinterpret.
      # (Patterns sit in variables so bash does not re-quote their brackets.)
      local url_pattern='^(http|https|socks5|socks5h)://([A-Za-z0-9._~%!&*+,;=:-]+@)?[A-Za-z0-9._-]+(:[0-9]{1,5})?/?$'
      local extra_pattern='^[][A-Za-z0-9.*,:_-]*$'
      [[ "$url" =~ $url_pattern ]] \
        || die "$(t_msg "代理地址应是 http://主机:端口（也可 https / socks5 / socks5h，可带 用户:密码@），不能含引号、反斜杠、\$ 或反引号。" "Proxy URL must be http://host:port (or https/socks5/socks5h with optional user:pass@), without quotes, backslash, \$, or backticks.")"
      [[ "$extra" =~ $extra_pattern ]] || die "$(t_msg "不走代理的地址用逗号分隔，只能含字母、数字和 . * : _ - [ ]。" "NO_PROXY entries must be comma-separated and only use letters, digits, and . * : _ - [ ].")"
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
      say "$(t_msg "已保存代理：$(printf '%s' "$url" | mask_proxy)（$PROXY_FILE，0600）；不走代理：$no_proxy" "Saved proxy: $(printf '%s' "$url" | mask_proxy) ($PROXY_FILE, 0600); no_proxy: $no_proxy")"
      proxy_reachable "$url"
      proxy_unit_changed
      ;;
    clear)
      if [ -f "$PROXY_FILE" ]; then rm -f "$PROXY_FILE"; say "$(t_msg "已清除 $TARGET 的代理。" "Cleared proxy for $TARGET.")"; else say "$(t_msg "$TARGET 没有设置代理。" "$TARGET has no proxy configured.")"; fi
      proxy_unit_changed
      ;;
    *) die "$(t_msg "用法：$HINT proxy [show|set|clear]" "Usage: $HINT proxy [show|set|clear]")" ;;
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
    say "$(t_msg "代理 $host:$port 可以连上。" "Proxy $host:$port is reachable.")"
  else
    say "$(t_msg "注意：连不上代理 $host:$port，请确认代理软件在运行、端口是它实际监听的那个（Windows 的代理软件在 WSL 镜像网络下也是 127.0.0.1）。" "Note: Could not connect to proxy $host:$port. Check that your proxy app is running on the right port (on WSL mirrored networking, Windows host proxies also use 127.0.0.1).")"
  fi
}

# All system units load the per-instance proxy before starting the receiver.
proxy_unit_changed() {
  [ -f "$UNIT_FILE" ] || return 0
  restart_if_installed
}

# ----- the Harness's own sign-in -----------------------------------------------------------------
require_login() {
  [ -n "$INTEGRATION_LOGIN" ] || die "$(t_msg "$NAME 不使用官方登录；它的凭据用 $HINT secret 保存。" "$NAME does not use interactive sign-in; save its API key via $HINT secret.")"
  declare -F integration_login >/dev/null || die "$(t_msg "$NAME 的 service.conf 没有定义 integration_login。" "$NAME's service.conf does not define integration_login.")"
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
  [[ " $INTEGRATION_LOGIN " == *" $method "* ]] || die "$(t_msg "$NAME 支持的登录方式：$INTEGRATION_LOGIN" "Supported sign-in methods for $NAME: $INTEGRATION_LOGIN")"
  resolve_runtime
  ensure_config
  if follows_harness_home; then die "$(t_msg "当前使用本机 Harness 配置，请在 Harness 自身管理登录。" "Using local Harness configuration; manage sign-in directly inside the Harness.")"; fi
  use_instance_env
  proxy_note
  integration_login "$method" || die "$(t_msg "登录没有完成。" "Sign-in did not complete.")"
  say "$(t_msg "登录完成。" "Sign-in completed.")"
  restart_if_installed
}

cmd_logout() {
  require_login
  [ -f "$CONFIG_FILE" ] || die "$(t_msg "$TARGET 还没有配置，无需退出登录。" "$TARGET is not configured yet; nothing to sign out of.")"
  resolve_runtime
  if follows_harness_home; then die "$(t_msg "当前使用本机 Harness 配置，请在 Harness 自身管理登录。" "Using local Harness configuration; manage sign-in directly inside the Harness.")"; fi
  use_instance_env
  integration_logout || die "$(t_msg "退出登录失败。" "Sign-out failed.")"
  if [ "${HARNESSHUB_NO_RESTART:-}" = 1 ]; then mark_restart_required logout; fi
  say "$(t_msg "已退出登录；服务下次启动会提示需要登录。" "Signed out; the service will ask for sign-in on next start.")"
}

# One line for the page: signed_in|signed_out|none, a tab, and a short summary without secrets.
cmd_login_status() {
  if [ -z "$INTEGRATION_LOGIN" ] || ! declare -F integration_login_status >/dev/null; then printf 'none\t\n'; return 0; fi
  if [ ! -f "$CONFIG_FILE" ]; then printf 'signed_out\t%s\n' "$(t_msg "还没有配置" "Not configured")"; return 0; fi
  resolve_runtime
  if follows_harness_home; then printf 'none\t%s\n' "$(t_msg "跟随本机配置" "Follow native setup")"; return 0; fi
  use_instance_env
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
    die "$(t_msg "请用原安装账号运行 service.sh；脚本会在注册系统服务时请求 sudo。" "Run service.sh as your normal user account; sudo is requested when registering the system unit.")"
  fi
  require_systemd
  [ -f "$ENTRY" ] || die "$(t_msg "找不到接收端入口：$ENTRY" "Receiver entrypoint not found: $ENTRY")"
  resolve_runtime
  local mode
  if [ -f "$TOKEN_FILE" ]; then
    mode=token
  elif [ -f "$CREDENTIAL_FILE" ]; then
    mode=discovery
  else
    die "$(t_msg "还没有接收端凭证：先在 Hub 生成接收端凭证，执行 $SELF credential 保存后再 install；或者用 $HINT token 粘贴已有好友的接入 Token（手动模式）。" "No receiver credential yet: generate one in Hub and save it via $SELF credential before install, or save a friend's token via $HINT token.")"
  fi
  if [ -f "$CONFIG_FILE" ]; then
    say "$(t_msg "沿用已有配置：$CONFIG_FILE" "Keeping existing config: $CONFIG_FILE")"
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
      say "$(t_msg "沿用已保存的 $name（要更换用 $HINT secret $name）。" "Keeping saved $name (replace with $HINT secret $name).")"
    else
      ask_secret "$name"
    fi
  done
  write_unit
  admin systemctl daemon-reload
  admin systemctl enable --now "$SERVICE_NAME.service" >/dev/null
  say "$(t_msg "已安装并启动：$SERVICE_NAME（随系统自动启动；Hub 没开时会等它）。" "Installed and started: $SERVICE_NAME (autostarts with systemd; waits if Hub is offline).")"
  ensure_console
  if [ "$mode" = token ]; then
    say "$(t_msg "使用已保存的接入 Token（要更换用 $HINT token）。" "Using saved connector token (replace with $HINT token).")"
  else
    say "$(t_msg "使用共用的接收端凭证：到 Hub 的「发现好友」里把它加为好友，加好后自动开始工作。" "Using shared receiver credential: add this friend under Hub \"Discover Friends\" to start automatically.")"
    check_discovery
  fi
  if [ -n "$INTEGRATION_LOGIN" ] && [ "$(cmd_login_status | cut -f1)" != signed_in ]; then
    say "$(t_msg "还需要登录 $NAME 自己的账号：$HINT login（或在管理页面点“登录”）；登录完成后服务自动重启。" "$NAME also requires its own sign-in: run $HINT login (or click Sign in in the management UI); the service restarts automatically afterwards.")"
  fi
  [ -f "$PROXY_FILE" ] && proxy_note
  say "$(t_msg "查看：$HINT status · 日志：$HINT logs -f" "Status: $HINT status · Logs: $HINT logs -f")"
}

cmd_secret() {
  local allowed="$INTEGRATION_SECRETS" extension_names="" names name
  if [ -f "$CONFIG_FILE" ] && [ -n "$INTEGRATION_SETTINGS_SECTION" ]; then
    resolve_runtime
    extension_names="$("$RUNTIME_BIN" "$ROOT/common/extensions-cli.mjs" secret-names "$CONFIG_FILE")" || die "$(t_msg "扩展密钥引用无效，请先修正扩展目录。" "Invalid extension secret reference; fix the extension catalog first.")"
    allowed="$allowed $extension_names"
  fi
  [ -n "${allowed// /}" ] || die "$(t_msg "$NAME 没有声明需要保存的密钥。" "$NAME does not declare any stored secrets.")"
  if [ -n "${1:-}" ] && [[ " $allowed " != *" $1 "* ]]; then
    die "$(t_msg "$NAME 没有声明密钥 $1。" "$NAME does not declare secret $1.")"
  fi
  names="${1:-$allowed}"
  for name in $names; do ask_secret "$name"; done
  say "$(t_msg "已保存到实例环境变量（0600）。" "Saved to the instance environment (0600).")"
  restart_if_installed
}

cmd_token() {
  ask_token
  restart_if_installed
}

cmd_discover() {
  [ -f "$CREDENTIAL_FILE" ] || die "$(t_msg "还没有接收端凭证，先执行 $SELF credential。" "No receiver credential saved; run $SELF credential first.")"
  local url expected
  url="$(configured_hub_url)"
  expected="$(sed -n 's/^HARNESSHUB_MANAGED_HUB_URL=//p' "$CREDENTIAL_FILE" | tail -n 1)"
  expected="${expected:-$HUB_URL}"
  if [ "$url" != "$("$RUNTIME_BIN" "$ROOT/common/connection-settings-cli.mjs" hub-url "" "$expected")" ]; then
    die "$(t_msg "接收端凭证属于另一个 Hub 地址。" "Receiver credential belongs to a different Hub URL.")"
  fi
  if [ -f "$TOKEN_FILE" ]; then
    rm -f "$TOKEN_FILE"
    say "$(t_msg "已删除接入 Token，改用接收端凭证报到。" "Removed connector token; switched to receiver credential discovery.")"
  else
    say "$(t_msg "已经在用接收端凭证报到。" "Already announcing with receiver credential.")"
  fi
  restart_if_installed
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
  local node arg foreground=0 no_open=0 port file
  local -a args=()
  for arg in "$@"; do
    case "$arg" in
      --foreground) foreground=1 ;;
      --no-open) no_open=1; args+=("$arg") ;;
      *) args+=("$arg") ;;
    esac
  done
  file="$(console_unit_file)"
  # The console owns the default port after install. Reuse it instead of failing on EADDRINUSE;
  # --foreground keeps the old terminal-only behaviour for debugging.
  if [ "$foreground" = 0 ] && { console_active || console_enabled; }; then
    port="$(console_port_of "$file")"
    port="${port:-5619}"
    say "$(t_msg "管理页已随接收端服务运行：http://127.0.0.1:$port/（停止它用 sudo systemctl stop $CONSOLE_SERVICE.service）。" "The management console is already running with the receiver service: http://127.0.0.1:$port/ (stop it with sudo systemctl stop $CONSOLE_SERVICE.service).")"
    [ "$no_open" = 1 ] || open_console_url "http://127.0.0.1:$port/"
    return 0
  fi
  node="$(resolve_bin node "${RUNTIME_BIN:-}")"
  exec "$node" "$ROOT/ui/server.mjs" "${args[@]}"
}

cmd_uninstall() {
  if [ -f "$UNIT_FILE" ]; then
    admin systemctl disable --now "$SERVICE_NAME.service" || die "$(t_msg "停止服务失败。" "Failed to stop service.")"
    admin rm -- "$UNIT_FILE" || die "$(t_msg "移除服务定义失败。" "Failed to remove unit file.")"
    admin systemctl daemon-reload
    admin systemctl reset-failed "$SERVICE_NAME.service" >/dev/null 2>&1 || true
    say "$(t_msg "已停止并移除服务 $SERVICE_NAME。" "Stopped and removed service $SERVICE_NAME.")"
  else
    say "$(t_msg "没有安装服务 $SERVICE_NAME。" "Service $SERVICE_NAME is not installed.")"
  fi
  if [ "${1:-}" = "--purge" ]; then
    rm -f "$TOKEN_FILE" "$CONFIG_FILE" "$SECRETS_FILE" "$PROXY_FILE" "$CUSTOM_ENV_FILE" "$CUSTOM_ENV_DATA_FILE"
    say "$(t_msg "已删除配置、Token、密钥、环境变量与代理设置（运行数据 $DATA_DIR 与 Harness 自己的登录目录保留，需要时手动删除；共用的接收端凭证 $CREDENTIAL_FILE 保留）。" "Removed config, token, secrets, custom environment variables, and proxy settings (runtime data $DATA_DIR and Harness sign-in data are preserved for manual removal; shared credential $CREDENTIAL_FILE is preserved).")"
  fi
  retire_console_if_unused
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
        say "$(t_msg "$name    未安装（$SELF $name install）" "$name    not installed ($SELF $name install)")"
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
  if console_active; then
    say "$(t_msg "管理页    http://127.0.0.1:$(console_port_of "$(console_unit_file)")/（随服务运行）" "console    http://127.0.0.1:$(console_port_of "$(console_unit_file)")/ (runs with the service)")"
  else
    say "$(t_msg "管理页    未随服务运行；用 $SELF ui 打开（安装实例后会自动随服务启动）。" "console    not running with the service; run $SELF ui (an installed receiver starts it automatically).")"
  fi
}

cmd_settings() {
  [ -n "$INTEGRATION_SETTINGS_SECTION" ] || die "$(t_msg "这个接入还不支持模型设置。" "This integration does not support model settings yet.")"
  [ -f "$CONFIG_FILE" ] || die "$(t_msg "还没有配置 $TARGET。" "$TARGET is not configured yet.")"
  resolve_runtime
  "$RUNTIME_BIN" "$ROOT/common/runtime-settings.mjs" "${1:-show}" "$CONFIG_FILE" "$INTEGRATION_SETTINGS_SECTION" ${2:+"$2"}
}

cmd_extensions() {
  [ -n "$INTEGRATION_SETTINGS_SECTION" ] || die "$(t_msg "这个接入还不支持扩展目录。" "This integration does not support extensions yet.")"
  [ -f "$CONFIG_FILE" ] || die "$(t_msg "还没有配置 $TARGET。" "$TARGET is not configured yet.")"
  resolve_runtime
  "$RUNTIME_BIN" "$ROOT/common/extensions-cli.mjs" "${1:-show}" "$CONFIG_FILE" ${2:+"$2"}
}

# ----- the Harness's own standalone setup (common/native-harness.mjs) ----------------------------
require_native() {
  [[ " $INTEGRATION_NATIVE " == *" $1 "* ]] || die "$(t_msg "$NAME 不支持$2。" "$NAME does not support $3.")"
  [ -n "$INTEGRATION_NATIVE_ENTRY" ] || die "$(t_msg "$NAME 的 service.conf 没有设置 INTEGRATION_NATIVE_ENTRY。" "$NAME's service.conf does not set INTEGRATION_NATIVE_ENTRY.")"
  [ -f "$CONFIG_FILE" ] || die "$(t_msg "还没有配置 $TARGET。" "$TARGET is not configured yet.")"
  resolve_runtime
}

# The instance's own environment, as its service sees it: custom env, then keys from secrets.env and its proxy.
use_instance_env() {
  local key value name
  # Ambient host keys must never leak into a status check, login, or adapter probe; custom env
  # then supplies the receiver-wide/instance values, and legacy secrets.env is a fallback.
  for name in $INTEGRATION_SECRETS GEMINI_API_KEY GOOGLE_API_KEY MINIMAX_API_KEY; do unset "$name"; done
  use_custom_env
  use_proxy_env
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
  require_native models "列出原生模型" "listing native models"
  use_instance_env
  native_adapter models normalize-models
}

cmd_follow() {
  require_native follow "跟随本机配置" "following a local setup"
  case "${1:-show}" in
    show)
      local saved sources
      saved="$("$RUNTIME_BIN" "$ROOT/common/native-harness.mjs" follow-show "$CONFIG_FILE")" || return 1
      sources="$(native_adapter detect normalize-sources 2>/dev/null)" || sources='{"sources":[],"failed":true}'
      printf '{"saved":%s,"detected":%s}\n' "$saved" "$sources"
      ;;
    set) "$RUNTIME_BIN" "$ROOT/common/native-harness.mjs" follow-set "$CONFIG_FILE" "${2:-}" ;;
    *) die "$(t_msg "用法：$HINT follow show|set <version>（set 从 stdin 读 JSON，null 表示停止跟随）" "Usage: $HINT follow show|set <version> (set reads JSON on stdin; null stops following)")" ;;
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
      [ "${1:-}" = set ] || die "$(t_msg "用法：$HINT connection set <version>" "Usage: $HINT connection set <version>")"
      require_installed
      resolve_runtime
      "$RUNTIME_BIN" "$ROOT/common/connection-settings-cli.mjs" set "$CONFIG_FILE" "$TOKEN_FILE" "$INTEGRATION_SETTINGS_SECTION" "${2:-}" "$TOKEN_ENV" "$DATA_DIR"
      ;;
    browse-roots)
      [ "${1:-}" = set ] || die "$(t_msg "用法：$HINT browse-roots set <version>" "Usage: $HINT browse-roots set <version>")"
      require_installed
      resolve_runtime
      "$RUNTIME_BIN" "$ROOT/common/browse-roots-cli.mjs" set "$CONFIG_FILE" "${2:-}"
      ;;
    proxy) cmd_proxy "${1:-show}" ;;
    env) cmd_env "${1:-show}" "${2:-}" ;;
    candidates) cmd_candidates ;;
    status) require_installed; systemctl status "$SERVICE_NAME.service" --no-pager ;;
    logs) journalctl -u "$SERVICE_NAME.service" -n 50 --no-pager "$@" ;;
    stop)
      require_installed
      # A manual stop is not undone by Restart=always; the unit stays enabled for the next WSL start.
      admin systemctl stop "$SERVICE_NAME.service"
      say "$(t_msg "已停止 $SERVICE_NAME。下次 WSL 启动或执行 $HINT start 时会再运行；不想再自启用 $HINT uninstall。" "Stopped $SERVICE_NAME. It starts again on next WSL boot or $HINT start; run $HINT uninstall to remove autostart.")"
      ;;
    start)
      require_installed
      start_system_service start
      say "$(t_msg "已启动 $SERVICE_NAME。" "Started $SERVICE_NAME.")"
      ensure_console
      ;;
    restart)
      require_installed
      start_system_service restart
      say "$(t_msg "已重启 $SERVICE_NAME。" "Restarted $SERVICE_NAME.")"
      ensure_console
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
  [ ${#targets[@]} -gt 0 ] || die "$(t_msg "还没有安装任何接入，先执行 $SELF <接入名> install（$SELF list 查看）。" "No integrations installed yet; run $SELF <integration> install ($SELF list to inspect).")"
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

LANG_ARGS=()
EXPLICIT_LANG_PREF=""
while [ $# -gt 0 ]; do
  case "$1" in
    --lang)
      [ $# -ge 2 ] || die "$(t_msg "--lang 缺少参数（支持 auto、zh-CN、en）。" "Missing value for --lang (supported: auto, zh-CN, en).")"
      _lang_val="$2"; shift 2 ;;
    --lang=*)
      _lang_val="${1#--lang=}"; shift ;;
    *)
      LANG_ARGS+=("$1"); shift; continue ;;
  esac
  case "${_lang_val,,}" in
    auto|system)
      EXPLICIT_LANG_PREF="auto"
      unset HARNESSHUB_LANG
      RECEIVER_LANG="$(detect_lang)"
      ;;
    zh|zh-*|zh_*)
      EXPLICIT_LANG_PREF="zh-CN"
      export HARNESSHUB_LANG="zh-CN"
      RECEIVER_LANG="zh-CN"
      ;;
    en|en-*|en_*)
      EXPLICIT_LANG_PREF="en"
      export HARNESSHUB_LANG="en"
      RECEIVER_LANG="en"
      ;;
    *)
      die "$(t_msg "--lang 参数无效：$_lang_val（支持 auto、zh-CN、en）。" "Invalid --lang value: $_lang_val (supported: auto, zh-CN, en).")"
      ;;
  esac
done
set -- "${LANG_ARGS[@]}"
if [ -z "$EXPLICIT_LANG_PREF" ]; then
  export HARNESSHUB_LANG="$RECEIVER_LANG"
fi

case "${1:-list}" in
  list) cmd_list ;;
  credential) cmd_credential ;;
  describe) cmd_describe ;;
  ui)
    shift
    if [ -n "$EXPLICIT_LANG_PREF" ]; then cmd_ui --lang "$EXPLICIT_LANG_PREF" "$@"; else cmd_ui "$@"; fi
    ;;
  help|-h|--help) usage ;;
  all) shift; run_all "$@" ;;
  *) run_target "$@" ;;
esac
