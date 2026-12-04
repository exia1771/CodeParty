#!/usr/bin/env bash
# Read receiver KEY=value files as literal data under the service account.
# Optional per-instance custom-env.env + custom-env.json (siblings of $3 in CONFIG_DIR)
# are validated and exported in ONE pass via `common/custom-env-cli.mjs export` so the
# launched process consumes the EXACT same verified snapshot (zero TOCTOU re-read).
# Hub credentials, declared secrets, and instance proxy settings load AFTERWARD so they
# ALWAYS take precedence; corrupted/mismatched custom-env files fail closed (exit 5).
set -euo pipefail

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

# Shared/global environment lives beside the receiver credential. Storage layouts put an
# instance at <shared>/<target>/config (Windows storage root) or at <shared>/<slug> (XDG).
receiver_shared_dir() {
  local instance_dir="$1"
  if [ -n "${HARNESSHUB_RECEIVER_HOME:-}" ]; then printf '%s' "$HARNESSHUB_RECEIVER_HOME"; return 0; fi
  if [ "$(basename "$instance_dir")" = "config" ]; then dirname "$(dirname "$instance_dir")"; else printf '%s' "$(dirname "$instance_dir")/harnesshub"; fi
}

if [ -n "${3:-}" ]; then
  config_dir="$(dirname "$3")"
  custom_meta_file="$config_dir/custom-env.json"
  custom_env_file="$config_dir/custom-env.env"
  # Receiver-wide defaults live beside the receiver credential; the instance directory is
  # <shared>/<target>/config on both the XDG and Windows-storage layouts.
  shared_dir="$(receiver_shared_dir "$config_dir")"
  global_config_file="$shared_dir/receiver.json"
  global_meta_file="$shared_dir/custom-env.json"
  global_env_file="$shared_dir/custom-env.env"
  if [ -e "$custom_meta_file" ] || [ -L "$custom_meta_file" ] || [ -e "$custom_env_file" ] || [ -L "$custom_env_file" ] \
    || [ -e "$global_meta_file" ] || [ -L "$global_meta_file" ] || [ -e "$global_env_file" ] || [ -L "$global_env_file" ]; then
    script_dir="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")" && pwd)"
    exporter="$script_dir/../common/custom-env-cli.mjs"
    node_bin=""
    if [ -n "${5:-}" ] && [ -x "${5:-}" ] && [[ "$(basename "$5")" == node* ]]; then
      node_bin="$5"
    else
      node_bin="$(command -v node 2>/dev/null || true)"
    fi
    if [ -z "$node_bin" ] || [ ! -f "$exporter" ]; then
      printf '{"level":"error","event":"startup-failed","code":"CONFIG_INVALID"}\n' >&2
      exit 5
    fi
    # Consume NUL-delimited KEY=value records from the single validated in-memory snapshot;
    # never re-open custom-env.env from disk after validation.
    custom_records=()
    exec 3< <("$node_bin" "$exporter" export "$config_dir/config.json" "" "" "$global_config_file" 2>/dev/null)
    export_pid=$!
    while IFS= read -r -d '' entry <&3; do
      custom_records+=("$entry")
    done
    exec 3<&-
    if ! wait "$export_pid"; then
      printf '{"level":"error","event":"startup-failed","code":"CONFIG_INVALID"}\n' >&2
      exit 5
    fi
    for entry in "${custom_records[@]}"; do
      [[ "$entry" =~ ^([A-Za-z_][A-Za-z0-9_]*)=.+$ ]] || continue
      if is_reserved_custom_env "${BASH_REMATCH[1]}"; then continue; fi
      export "$entry"
    done
  fi
fi

for file in "$1" "$2" "$3" "$4"; do
  [ -f "$file" ] || continue
  while IFS= read -r line || [ -n "$line" ]; do
    [[ "$line" =~ ^[A-Za-z_][A-Za-z0-9_]*= ]] || continue
    export "$line"
  done < "$file"
done
shift 4
exec "$@"
