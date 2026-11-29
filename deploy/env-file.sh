# shellcheck shell=bash
# Reading deploy/.env the way Compose reads it. Sourced by setup.sh, keys.sh and backup.sh, never run; the file it reads is never
# sourced or executed.
#   env_file_value <file> <key>   prints the key's value: the last "KEY=value" line (also "export KEY=value" and "KEY = value"),
#                                 an unquoted value cut at " #", one pair of surrounding quotes removed. Nothing when unset.
#   env_file_is_line <line> <key> succeeds when <line> is one of <key>'s lines, in any of those shapes.

env_file_is_line() {
  [[ "$1" =~ ^[[:space:]]*(export[[:space:]]+)?"$2"[[:space:]]*= ]]
}

env_file_value() {
  local file="$1" key="$2" line value=""
  [[ -r "$file" ]] || return 0
  while IFS= read -r line || [[ -n "$line" ]]; do
    if [[ "$line" =~ ^[[:space:]]*(export[[:space:]]+)?"$key"[[:space:]]*=[[:space:]]*(.*)$ ]]; then value="${BASH_REMATCH[2]}"; fi
  done < "$file"
  value="${value%$'\r'}"
  if [[ "$value" =~ ^\"([^\"]*)\"([[:space:]]+#.*)?[[:space:]]*$ || "$value" =~ ^\'([^\']*)\'([[:space:]]+#.*)?[[:space:]]*$ ]]; then
    value="${BASH_REMATCH[1]}"
  else
    value="${value%%[[:space:]]#*}"
    value="${value%"${value##*[![:space:]]}"}"
  fi
  printf '%s' "$value"
}
