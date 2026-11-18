#!/usr/bin/env bash
# The secrets key: 32 random bytes that encrypt the tokens people connect (each token under its own data key, which this
# key wraps). It lives in a folder on the host, outside the data volume and outside every backup, mounted read-only into
# core at /run/meshstead-keys (compose.yaml). Run as root, from anywhere:
#   sudo deploy/keys.sh init                       make the key; prints its recovery key once
#   sudo deploy/keys.sh restore [--replace]        write the key back from its recovery key, read from stdin (never an argument);
#                                                  --replace keeps the key it replaces as kek.replaced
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
# Compose reads a relative bind source from deploy/, and this script would read it from the current folder: two folders.
if [[ "$dir" != /* ]]; then
  echo "MESHSTEAD_KEY_DIR must be an absolute path (compose and keys.sh would read a relative one from different folders); got '$dir'" >&2
  exit 2
fi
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

# The check group: the first four base32 characters of the key's SHA-256, read from stdin. A typo in the recovery key's
# other 13 groups gives another key, and so another check group.
check_of() {
  local hash
  hash="$(sha256sum | cut -c1-6)"
  printf "\\x${hash:0:2}\\x${hash:2:2}\\x${hash:4:2}" | base32 | cut -c1-4
}

# The recovery key, checked before anything is made: 14 groups of four base32 characters (13 for the 32 bytes, then the
# check group), in any case, with any spaces, dashes, line breaks or padding. Piped in, it is read to the end; typed at
# a terminal, it is one line, not shown as it is typed. The key goes only through pipes (printf is a shell builtin), never
# into the arguments of a process.
if [[ "$command" == restore ]]; then
  if [[ -t 0 ]]; then
    tty_mode="$(stty -g)"
    trap 'stty "$tty_mode"' EXIT
    trap 'exit 130' INT TERM
    stty -echo
    printf 'Paste the recovery key (it is not shown), then press Enter: ' >&2
    IFS= read -r text || true
    stty "$tty_mode"
    echo >&2
  else
    text="$(cat)"
  fi
  text="${text//[[:space:]=-]/}"
  text="${text^^}"
  if [[ ! "$text" =~ ^[A-Z2-7]{56}$ ]]; then
    # At a terminal only the first line is read, so a key typed over two lines arrives cut.
    one_line=""; [[ -t 0 ]] && one_line=" Paste it on one line."
    echo "That is not a recovery key: it is 14 groups of four letters A-Z and digits 2-7. Nothing was changed.$one_line" >&2
    exit 1
  fi
  body="${text:0:52}"
  # The 52nd character carries one bit of the key: only its canonical form is accepted, so every typo is caught.
  if [[ "$(printf '%s====' "$body" | base32 -d | base32 -w0 | tr -d '=')" != "$body" ]] \
    || [[ "$(printf '%s====' "$body" | base32 -d | check_of)" != "${text:52:4}" ]]; then
    echo "That recovery key has a typo: check it against the copy you printed." >&2
    exit 1
  fi
fi

# The folder is made, or given back to core's uid and mode 0700 if it exists (Docker makes a missing bind-mount source
# owned by root). The key is written to a temporary file beside it, installed 0400 for that uid as a second temporary
# file, and renamed over kek, so there is never a moment without a key. A key it replaces is kept as kek.replaced.
# Temporary files a killed run left behind (they may hold key bytes) are removed first; this run's are removed on exit,
# and an interrupt exits through that trap too (bash runs no EXIT trap for a signal it does not trap). The traps are set
# before either file is made.
install -d -m 0700 -o "$uid" -g "$uid" "$dir"
rm -f -- "$dir"/.kek.??????
staged="" ready=""
trap 'rm -f -- "$staged" "$ready"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM HUP
staged="$(mktemp "$dir/.kek.XXXXXX")"
ready="$(mktemp "$dir/.kek.XXXXXX")"
if [[ "$command" == init ]]; then
  head -c 32 /dev/urandom > "$staged"
else
  printf '%s====' "$body" | base32 -d > "$staged"
fi
if [[ "$(wc -c < "$staged")" != 32 ]]; then
  echo "The key came out at $(wc -c < "$staged") bytes, not 32. Nothing was changed." >&2
  exit 1
fi
install -m 0400 -o "$uid" -g "$uid" "$staged" "$ready"
kept=""
if [[ -e "$file" ]]; then
  install -m 0600 -o "$uid" -g "$uid" "$file" "$dir/kek.replaced"
  kept="$dir/kek.replaced"
fi
mv -f "$ready" "$file"

if [[ "$command" == init ]]; then
  echo "The secrets key is in $file (owner uid $uid, mode 0400)."
  echo "Its recovery key, shown this once. Keep it in a password manager, never beside the backups:"
  echo
  echo "  $({ base32 -w0 < "$staged" | tr -d '='; check_of < "$staged"; } | tr -d '\n' | sed -E 's/(.{4})/\1 /g; s/ $//')"
  echo
else
  echo "The secrets key is back in $file (owner uid $uid, mode 0400)."
  [[ -z "$kept" ]] || echo "The key it replaced is kept as $kept (mode 0600). Delete it once connections open again."
fi
echo "$restart"
