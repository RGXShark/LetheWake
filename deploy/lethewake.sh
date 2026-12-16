#!/bin/sh
set -eu
base=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
exec "$base/web/lethewake-web" --workspace "${XDG_DATA_HOME:-$HOME/.local/share}/LetheWake/Projects" --webroot "$base/web/wwwroot" "$@"
