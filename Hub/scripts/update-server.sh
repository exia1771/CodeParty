#!/usr/bin/env bash
set -euo pipefail

hub_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
project="$hub_root/app/HarnessHub.Service/HarnessHub.Service.csproj"

fail() { printf '%s\n' "$*" >&2; exit 1; }

select_dotnet() {
  if command -v dotnet >/dev/null; then
    windows_dotnet=0
  elif command -v wslpath >/dev/null && command -v dotnet.exe >/dev/null; then
    windows_dotnet=1
  else
    fail 'No .NET SDK command found. Install the Linux .NET 10 SDK or make Windows dotnet.exe available in WSL.'
  fi
}

publish_linux_server() {
  local publish="$1" executable=dotnet project_path="$project" output_path="$1"
  if (( windows_dotnet )); then
    executable=dotnet.exe
    mkdir -p -- "$publish"
    project_path="$(wslpath -w "$project")"
    output_path="$(wslpath -w "$publish")"
  fi

  "$executable" publish "$project_path" -c Release -r linux-x64 --self-contained true \
    -o "$output_path" -p:NuGetLockFilePath=obj/packages.linux-x64.lock.json
  if (( windows_dotnet )) && [[ -f "$publish/HarnessHub.Service" ]]; then
    chmod a+x -- "$publish/HarnessHub.Service"
  fi
  [[ -x "$publish/HarnessHub.Service" ]] || fail 'Hub server publication failed.'
}

begin_update() {
  mkdir -p -- "$hub_root/artifacts/update"
  exec {update_lock}>"$hub_root/artifacts/update/linux.lock"
  flock -n "$update_lock" || fail 'A Hub update is already running from this checkout.'
  trap end_update EXIT
}

end_update() {
  flock -u "$update_lock"
  exec {update_lock}>&-
}

update_installed_server() {
  local unit=harnesshub-server.service directory work publish relative existing was_running=0
  local -a previous=() added=()
  directory="$(systemctl show "$unit" -p WorkingDirectory --value)"
  [[ "$directory" == /* && -x "$directory/HarnessHub.Service" ]] || fail "Cannot find the program directory for $unit."
  case "$(systemctl show "$unit" -p ExecStart --value)" in
    "{ path=$directory/HarnessHub.Service ;"*) ;;
    *) fail "$unit does not point to HarnessHub.Service in its working directory." ;;
  esac

  umask 022
  work="$(mktemp -d "$hub_root/artifacts/update/linux-x64.XXXXXXXX")"
  publish="$work/publish"
  publish_linux_server "$publish"

  # Back up the existing published files before stopping the server. Keep machine-local settings.
  while IFS= read -r -d '' relative; do
    existing="$directory/$relative"
    if [[ -e "$existing" || -L "$existing" ]]; then
      if [[ "${relative##*/}" == appsettings*.json ]]; then
        rm -- "$publish/$relative"
        continue
      fi
      [[ ! -d "$existing" ]] || fail "Unexpected deployment path: $existing"
      previous+=("$relative")
    else
      added+=("$existing")
    fi
  done < <(find "$publish" -type f -printf '%P\0')

  sudo -v
  if (( ${#previous[@]} )); then
    sudo tar -cf "$work/previous.tar" -C "$directory" -- "${previous[@]}"
  fi
  if systemctl is-active --quiet "$unit"; then was_running=1; fi
  sudo systemctl stop "$unit"
  if sudo cp -R --remove-destination -- "$publish/." "$directory/" && sudo systemctl start "$unit" \
    && systemctl is-active --quiet "$unit"; then
    systemctl status "$unit" --no-pager
    return
  fi

  printf 'Hub update failed. Restoring program files from %s.\n' "$work" >&2
  sudo systemctl stop "$unit"
  if (( ${#added[@]} )); then sudo rm -f -- "${added[@]}"; fi
  if (( ${#previous[@]} )); then sudo tar -xf "$work/previous.tar" -C "$directory"; fi
  if (( was_running )); then sudo systemctl start "$unit"; fi
  return 1
}

update_development_server() {
  local data_directory="$1" server_url="$2" process executable directory option cwd pid='' previous_cwd=''
  local native_apphost="$hub_root/app/HarnessHub.Service/bin/Release/net10.0/HarnessHub.Service"
  local wsl_publish="$hub_root/artifacts/update/wsl-linux-x64/publish"
  local wsl_apphost="$wsl_publish/HarnessHub.Service"
  local apphost="$native_apphost"
  local -a arguments=() previous_arguments=()
  local index worker
  for process in /proc/[0-9]*; do
    [[ -O "$process" ]] || continue
    executable="$(readlink -- "$process/exe" 2>/dev/null)" || continue
    case "$executable" in
      "$native_apphost"|"$native_apphost (deleted)"|"$wsl_apphost"|"$wsl_apphost (deleted)") ;;
      *) continue ;;
    esac
    mapfile -d '' -t arguments 2>/dev/null < "$process/cmdline" || continue
    directory=''
    worker=0
    for index in "${!arguments[@]}"; do
      option="${arguments[index]}"
      case "$option" in
        --tenant-worker|--stop|--backup-database|--help) worker=1 ;;
        --data-dir) [[ -n "$directory" ]] || directory="${arguments[index+1]:-}" ;;
      esac
    done
    [[ "$worker" == 0 && -n "$directory" ]] || continue
    cwd="$(readlink -- "$process/cwd")" || continue
    if [[ "$directory" != /* ]]; then directory="$cwd/$directory"; fi
    directory="$(realpath -m -- "$directory")" || continue
    [[ "$directory" == "$data_directory" ]] || continue
    [[ -z "$pid" ]] || fail "Multiple development servers match $data_directory."
    pid="${process##*/}"
    previous_cwd="$cwd"
    previous_arguments=("${arguments[@]:1}")
  done

  if [[ -n "$pid" ]]; then
    kill -TERM "$pid"
    local deadline=$((SECONDS + 30))
    while [[ -L "/proc/$pid/exe" ]] && readlink -- "/proc/$pid/exe" >/dev/null 2>&1; do
      (( SECONDS < deadline )) || fail "The old server did not stop (PID $pid)."
      sleep 0.2
    done
  fi

  if (( windows_dotnet )); then
    publish_linux_server "$wsl_publish"
    apphost="$wsl_apphost"
  else
    dotnet build "$project" -c Release
  fi
  # The foreground process must release the update lock so the next invocation can stop it.
  end_update
  trap - EXIT
  if [[ -n "$previous_cwd" ]]; then
    cd -- "$previous_cwd"
    exec "$apphost" "${previous_arguments[@]}"
  fi
  exec "$apphost" --data-dir "$data_directory" --urls "$server_url"
}

case "${1:-}" in
  --help|-h)
    printf '%s\n' 'Usage: bash scripts/update-server.sh [--system-service]' \
      'With no argument, update or launch the foreground server. HARNESSHUB_DATA_DIR selects its data directory.' \
      'Use --system-service to update the installed harnesshub-server.service.'
    ;;
  --system-service)
    [[ "$#" == 1 ]] || fail 'Pass --help to see the supported arguments.'
    cd -- "$hub_root"
    select_dotnet
    begin_update
    update_installed_server
    ;;
  '')
    data_directory="$(realpath -m -- "${HARNESSHUB_DATA_DIR:-$HOME/.local/state/harnesshub}")"
    cd -- "$hub_root"
    select_dotnet
    begin_update
    update_development_server "$data_directory" "${HARNESSHUB_SERVER_URL:-http://127.0.0.1:5617}"
    ;;
  *) fail 'Pass --help to see the supported arguments.' ;;
esac
