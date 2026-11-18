#!/usr/bin/env bash
# The secrets key: 32 random bytes that encrypt the tokens people connect (each token under its own data key, which this
# key wraps). It lives in a folder on the host, outside the data volume and outside every backup, mounted read-only into
# core at /run/meshstead-keys (compose.yaml). Run as root, from anywhere:
#   sudo deploy/keys.sh init                       make the key; prints its recovery key once
#   sudo deploy/keys.sh restore [--replace]        write the key back from its recovery key, read from stdin (never an argument)
# Keep the recovery key in a password manager, never beside the backups: a backup and its key together open every token.
# Without the key, stored connections can't be read and people connect them again.
# Core reads the key once at start, so restart it afterwards. A start without a usable key runs with connections off.
# MESHSTEAD_KEY_DIR (default /etc/meshstead/keys) and MESHSTEAD_CORE_UID (the uid core runs as, default 1654, the image's
# `app` user) are read from the environment, and when not set there from deploy/.env, as backup.sh reads it.
set -euo pipefail
umask 077
here="$(cd "$(dirname "$0")" && pwd)"
# One setting from deploy/.env, the file compose reads: the last "KEY=value" line (also "export KEY=value" and "KEY = value"), an unquoted value cut at " #", one pair of
# surrounding quotes removed. The file is never sourced, and only the keys asked for below are read. (Copied from backup.sh.)
from_env_file() {
  local key="$1" line value=""
  [[ -r "$here/.env" ]] || return 0
  while IFS= read -r line || [[ -n "$line" ]]; do
    if [[ "$line" =~ ^[[:space:]]*(export[[:space:]]+)?"$key"[[:space:]]*=[[:space:]]*(.*)$ ]]; then value="${BASH_REMATCH[2]}"; fi
  done < "$here/.env"
  value="${value%$'\r'}"
  if [[ "$value" =~ ^\"([^\"]*)\"([[:space:]]+#.*)?[[:space:]]*$ || "$value" =~ ^\'([^\']*)\'([[:space:]]+#.*)?[[:space:]]*$ ]]; then
    value="${BASH_REMATCH[1]}"
  else
    value="${value%%[[:space:]]#*}"
    value="${value%"${value##*[![:space:]]}"}"
  fi
  printf '%s' "$value"
}

usage() {
  echo "usage: keys.sh init | keys.sh restore [--replace]   (the recovery key on stdin)" >&2
  exit 2
}

command="${1:-}"
replace=0
case "$command" in
  init) (( $# == 1 )) || usage ;;
  restore)
    shift
    for arg in "$@"; do
      if [[ "$arg" == --replace ]]; then replace=1
      else echo "keys.sh restore reads the recovery key from stdin, never from an argument (arguments are visible to other users and kept in shell history)." >&2; exit 2
      fi
    done
    ;;
  *) usage ;;
esac

dir="${MESHSTEAD_KEY_DIR:-}"
[[ -n "$dir" ]] || dir="$(from_env_file MESHSTEAD_KEY_DIR)"
dir="${dir:-/etc/meshstead/keys}"
uid="${MESHSTEAD_CORE_UID:-}"
[[ -n "$uid" ]] || uid="$(from_env_file MESHSTEAD_CORE_UID)"
uid="${uid:-1654}"
if [[ ! "$uid" =~ ^[0-9]{1,10}$ ]]; then
  echo "MESHSTEAD_CORE_UID must be a number (the uid core runs as); got '$uid'" >&2
  exit 2
fi
file="$dir/kek"
restart="Now restart core: docker compose restart core"

if [[ -e "$file" || -L "$file" ]] && [[ "$command" == init || $replace == 0 ]]; then
  echo "There is already a key at $file; nothing was changed." >&2
  [[ "$command" == init ]] && echo "To put back a key from its recovery key instead, use: keys.sh restore --replace" >&2
  exit 1
fi

# The recovery key, before anything is made: 52 base32 characters (32 bytes), in any case, with any spaces, dashes,
# line breaks or padding.
if [[ "$command" == restore ]]; then
  [[ -t 0 ]] && printf 'Paste the recovery key, then press Enter and Ctrl-D: ' >&2
  text="$(cat)"
  text="${text//[[:space:]=-]/}"
  text="${text^^}"
  if [[ ! "$text" =~ ^[A-Z2-7]{52}$ ]]; then
    echo "That is not a recovery key: it is 13 groups of four letters A-Z and digits 2-7. Nothing was changed." >&2
    exit 1
  fi
fi

# The folder is made, or given back to core's uid and mode 0700 if it exists (Docker makes a missing bind-mount source
# owned by root). The key is written to a temporary file beside it and installed 0400 for that uid.
install -d -m 0700 -o "$uid" -g "$uid" "$dir"
staged="$(mktemp "$dir/.kek.XXXXXX")"
trap 'rm -f "$staged"' EXIT
if [[ "$command" == init ]]; then
  head -c 32 /dev/urandom > "$staged"
else
  # printf is a shell builtin: the key is never an argument of another process.
  printf '%s====' "$text" | base32 -d > "$staged"
fi
if [[ "$(wc -c < "$staged")" != 32 ]]; then
  echo "The key came out at $(wc -c < "$staged") bytes, not 32. Nothing was changed." >&2
  exit 1
fi
install -m 0400 -o "$uid" -g "$uid" "$staged" "$file"

if [[ "$command" == init ]]; then
  echo "The secrets key is in $file (owner uid $uid, mode 0400)."
  echo "Its recovery key, shown this once. Keep it in a password manager, never beside the backups:"
  echo
  echo "  $(base32 -w0 < "$staged" | tr -d '=' | sed -E 's/(.{4})/\1 /g; s/ $//')"
  echo
else
  echo "The secrets key is back in $file (owner uid $uid, mode 0400)."
fi
echo "$restart"
