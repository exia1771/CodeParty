#!/usr/bin/env bash
# Read receiver KEY=value files as literal data under the service account.
set -euo pipefail
for file in "$1" "$2" "$3" "$4"; do
  [ -f "$file" ] || continue
  while IFS= read -r line || [ -n "$line" ]; do
    [[ "$line" =~ ^[A-Za-z_][A-Za-z0-9_]*= ]] || continue
    export "$line"
  done < "$file"
done
shift 4
exec "$@"
