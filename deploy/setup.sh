#!/usr/bin/env bash
# Installs Meshstead on this computer. Run it with sudo, from the repository; it is safe to run again (and again after every
# upgrade, which rebuilds the images):
#   sudo deploy/setup.sh [--url https://<address>] [--domain <name>] [--preview-domain <name>] [--engine docker|podman] [--from <dir>] [--no-build]
#   cd deploy && docker compose up -d
#   --url            the address people open Meshstead at (Meshstead__PublicUrl); asked once on a terminal when neither it nor --domain is given
#   --domain         adds compose.https.yaml: Caddy in front of the core, with a certificate for <name>, on ports 80 and 443 (which must be free)
#   --preview-domain dedicated single-host domain for live workspace previews through Caddy (requires --domain; uses Caddyfile.preview)
#   --engine         Docker or rootful Podman, instead of the one found (Docker when `docker info` answers, else rootful Podman's socket)
#   --from           a folder holding cloud-hypervisor and the kernel (deploy/vm/fetch.sh's --from), instead of downloading them
#   --no-build       writes and makes everything but the images
# In order, each step changing only what is not yet as it should be:
#   1. checks: root through sudo, x86_64, the engine and Compose v2, and whether KVM is usable (/dev/kvm a device whose group is not
#      root's). No KVM is not an error on a fresh install: `Sandbox__Backend=auto` falls back to in-sandbox container
#      workspaces, and the end says why. One whose COMPOSE_FILE names compose.microvm.yaml stops instead, rather than
#      silently downgrading from microVMs to container workspaces;
#   2. deploy/.env, made from .env.example when missing, the sudo user's, mode 0600 (deploy/ 0700). A value already set is never
#      replaced, except MESHSTEAD_KVM_GID when /dev/kvm's group changed. Written when unset: the three secrets (openssl rand -hex 32),
#      the public URL, the host's addresses (hostname -I), the sandbox's number (10002) and folder (/var/lib/meshstead/sandbox, or an
#      older install's MESHSTEAD_EGRESS_DIR), the engine, with --domain the domain, Caddy as the known proxy and the core's port on
#      127.0.0.1 alone (MESHSTEAD_CORE_PUBLISH), and with KVM the kvm group and the machines' memory, CPUs and limit. COMPOSE_FILE
#      is reconciled: compose.yaml, compose.microvm.yaml exactly when KVM is usable, compose.https.yaml when a domain is set, then
#      the operator's own entries in their order;
#   3. the secrets key: deploy/keys.sh init when there is none (it prints the recovery key, once, straight to this terminal);
#   4. the sandbox's folder, made by root and given to the sandbox's number, and its vm/ tree, made by that number itself;
#   5. the images: docker compose build (core, sandbox) and, with KVM, the microVMs' root image (deploy/vm/build-images.sh);
#   6. a summary, and what to run next.
# Every refusal comes before anything is written. Setup never changes an account or a group, and stops or starts no container.
set -euo pipefail
umask 077

die() { echo "setup.sh: $*" >&2; exit 1; }

# Nothing is read or written by a run that cannot finish.
[ "$(id -u)" = 0 ] || die "run this with sudo (sudo deploy/setup.sh): it makes the sandbox's folder for a number no account has, which only root can do; nothing was changed."

url='' domain='' preview_domain='' engine_flag='' from='' build=1
while [ $# -gt 0 ]; do
  case $1 in
    --url) [ $# -ge 2 ] || die "--url needs the address people open Meshstead at"; url=$2; shift 2 ;;
    --domain) [ $# -ge 2 ] || die "--domain needs a name"; domain=$2; shift 2 ;;
    --preview-domain) [ $# -ge 2 ] || die "--preview-domain needs a name"; preview_domain=$2; shift 2 ;;
    --engine) [ $# -ge 2 ] || die "--engine needs docker or podman"; engine_flag=$2; shift 2 ;;
    --from) [ $# -ge 2 ] || die "--from needs a folder"; from=$2; shift 2 ;;
    --no-build) build=0; shift ;;
    *) die "unknown argument: $1 (the top of deploy/setup.sh lists the flags)" ;;
  esac
done
# [[:digit:]], not [0-9]: under a UTF-8 locale [0-9] also matches other scripts' digits (٣, ３), which arithmetic then refuses.
# No $: Compose reads .env's values with interpolation, so a $ would give the core another address than the one typed.
valid_url() { [[ $1 != *'$'* ]] && [[ $1 =~ ^https://[^/[:space:]]+(/[^[:space:]]*)?$ || $1 =~ ^http://localhost(:[[:digit:]]+)?(/[^[:space:]]*)?$ ]]; }
url_rule='https://<address>, without a $ (only http://localhost may be plain http)'
if [ -n "$url" ] && ! valid_url "$url"; then die "--url must be $url_rule; nothing was changed."; fi
label='[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?'
if [ -n "$domain" ] && ! [[ $domain =~ ^$label(\.$label)+$ ]]; then die "--domain must be a host name, like meshstead.example.org: $domain"; fi
if [ -n "$preview_domain" ] && ! [[ $preview_domain =~ ^$label(\.$label)+$ ]]; then die "--preview-domain must be a host name, like preview.example.org: $preview_domain"; fi
case $engine_flag in '' | docker | podman) ;; *) die "--engine must be docker or podman, not $engine_flag" ;; esac
case $from in '' | /*) ;; *) from=$PWD/$from ;; esac
if [ -n "$from" ] && [ ! -d "$from" ]; then die "--from $from is not a folder"; fi

installer_uid=${SUDO_UID:-0} installer_gid=${SUDO_GID:-${SUDO_UID:-0}}
[[ $installer_uid =~ ^[[:digit:]]+$ && $installer_gid =~ ^[[:digit:]]+$ ]] || die "SUDO_UID and SUDO_GID must be numbers"
started_in=$PWD
deploy=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
repo=$(cd "$deploy/.." && pwd)
env_file=$deploy/.env
cd /
# One run at a time for this install: a second would read the same .env and write other secrets over the first's. The lock is
# the deploy folder itself, opened read-only (nothing to plant or truncate); build-images.sh runs under it. Closed (9<&-) for
# everything run as another account.
exec 9<"$deploy"
flock -n 9 || die "another deploy/setup.sh (or deploy/vm/build-images.sh) is running for this install; wait for it to finish and run this again; nothing was changed."
export MESHSTEAD_SETUP_LOCKED=1
# Tests give another device, architecture and default folder; the defaults are the real ones.
kvm=${MESHSTEAD_KVM_DEVICE:-/dev/kvm}
arch=${MESHSTEAD_SETUP_ARCH:-$(uname -m)}
default_dir=${MESHSTEAD_SETUP_SANDBOX_DIR:-/var/lib/meshstead/sandbox}

[ "$arch" = x86_64 ] || die "Meshstead installs only on x86_64 for now; this computer is $arch."

# .env is edited on a copy, which replaces it only once every check has passed, and only if it differs.
work=$(mktemp)
trap 'rm -f -- "$work"' EXIT
if [ -e "$env_file" ] || [ -L "$env_file" ]; then
  [ -f "$env_file" ] && [ ! -L "$env_file" ] || die "$env_file is not a plain file; nothing was changed."
  cp -- "$env_file" "$work"
  new_env=0
else
  [ -f "$deploy/.env.example" ] || die "there is no $deploy/.env.example to make $env_file from"
  cp -- "$deploy/.env.example" "$work"
  new_env=1
fi

# One value, read as Compose reads it (deploy/env-file.sh: also "export KEY=value", "KEY = value" and a " # comment"; the
# last line wins). The file is never executed.
# shellcheck source-path=SCRIPTDIR source=env-file.sh
. "$deploy/env-file.sh"
get() { env_file_value "$work" "$1"; }
# Sets a value, in place where its line is (every such line, in any shape get reads), else on a new line at the end. In bash alone: a secret never
# becomes an argument of a process, which every user of this computer could read.
written=()
set_var() {
  local key=$1 value=$2 line found=0 out
  out=$(mktemp)
  while IFS= read -r line || [ -n "$line" ]; do
    if env_file_is_line "$line" "$key"; then printf '%s=%s\n' "$key" "$value"; found=1; else printf '%s\n' "$line"; fi
  done < "$work" > "$out"
  [ "$found" = 1 ] || printf '%s=%s\n' "$key" "$value" >> "$out"
  cat -- "$out" > "$work"
  rm -f -- "$out"
  written+=("$key")
}
kept=() host_note=''

# ---- 1. The engine and Compose -------------------------------------------------------------------------------------
# Docker: `docker info` answers, and `docker` is Docker (podman-docker's `docker` is Podman's CLI under that name). Rootful Podman:
# its socket answers. Compose reaches either through /var/run/docker.sock, which under Podman is podman-docker's link to Podman's.
podman_sock=/run/podman/podman.sock docker_sock=/var/run/docker.sock
is_docker() { local v; docker info >/dev/null 2>&1 && v=$(docker --version 2>/dev/null) && [[ ${v,,} != *podman* ]]; }
podman_answers() { command -v podman >/dev/null && podman --url "unix://$1" info >/dev/null 2>&1; }
engine=$(get MESHSTEAD_ENGINE)
if [ -n "$engine_flag" ]; then
  [ -z "$engine" ] || [ "$engine" = "$engine_flag" ] \
    || die "MESHSTEAD_ENGINE is $engine in $env_file and --engine says $engine_flag: change it there to switch engines; nothing was changed."
  engine=$engine_flag
elif [ -z "$engine" ]; then
  if is_docker; then engine=docker
  elif podman_answers "$podman_sock"; then engine=podman
  else die "no container engine answers: neither Docker (docker info) nor rootful Podman ($podman_sock: sudo systemctl enable --now podman.socket). Install one and run this again; nothing was changed."
  fi
fi
case $engine in
  docker) docker info >/dev/null 2>&1 || die "Docker does not answer (docker info): start it (sudo systemctl enable --now docker) and run this again; nothing was changed." ;;
  podman)
    podman_answers "$podman_sock" || die "rootful Podman's socket ($podman_sock) does not answer: sudo systemctl enable --now podman.socket, and run this again; nothing was changed."
    podman_answers "$docker_sock" || die "Compose reaches Podman through $docker_sock, which does not answer: install the podman-docker package (it links $docker_sock to $podman_sock), or make the link yourself (sudo ln -s $podman_sock $docker_sock), and run this again; nothing was changed." ;;
  *) die "MESHSTEAD_ENGINE in $env_file must be docker or podman, not $engine" ;;
esac
compose_version=$(docker compose version 2>/dev/null || true)
[[ $compose_version =~ version\ v?([0-9]+)\. ]] && [ "${BASH_REMATCH[1]}" -ge 2 ] \
  || die "Docker Compose v2 is needed (docker compose version): install your distribution's docker-compose-plugin (or Compose v2 for Podman), and run this again; nothing was changed."

# ---- KVM ----------------------------------------------------------------------------------------------------------
kvm_ok=0 kvm_gid='' kvm_why=''
if [ ! -e "$kvm" ]; then kvm_why="$kvm is missing (this computer has no KVM, or its module is not loaded)"
elif [ ! -c "$kvm" ]; then kvm_why="$kvm is not a device"
else
  kvm_gid=$(stat -L -c %g -- "$kvm")
  if [ "$kvm_gid" = 0 ]; then kvm_why="$kvm belongs to group 0, not a kvm group, and root's group is never given to the sandbox"
  else kvm_ok=1
  fi
fi

# ---- 2. The values -------------------------------------------------------------------------------------------------
for key in POSTGRES_PASSWORD MESHSTEAD_SANDBOX_TOKEN MESHSTEAD_EGRESS_TOKEN; do
  if [ -z "$(get "$key")" ]; then
    secret=$(openssl rand -hex 32)
    [[ $secret =~ ^[0-9a-f]{64}$ ]] || die "openssl rand -hex 32 did not give 64 hex digits; nothing was changed."
    set_var "$key" "$secret"
  fi
done
unset secret

# The sandbox's folder: an older install's egress folder is the same folder under its old name, and stays where it is.
sandbox_dir=$(get MESHSTEAD_SANDBOX_DIR)
if [ -z "$sandbox_dir" ]; then
  sandbox_dir=$(get MESHSTEAD_EGRESS_DIR)
  sandbox_dir=${sandbox_dir:-$default_dir}
  set_var MESHSTEAD_SANDBOX_DIR "$sandbox_dir"
fi
case $sandbox_dir in /?*) ;; *) die "MESHSTEAD_SANDBOX_DIR in $env_file must be a full path, not $sandbox_dir; nothing was changed." ;; esac
sandbox_dir=${sandbox_dir%/}

# The sandbox's number: never root's, never the installer's (it could then read deploy/.env), and by default one no account has.
uid=$(get MESHSTEAD_SANDBOX_UID) gid=$(get MESHSTEAD_SANDBOX_GID)
uid_set=0
[ -z "$uid" ] || uid_set=1
[ -n "$uid" ] || { uid=10002; set_var MESHSTEAD_SANDBOX_UID "$uid"; }
[ -n "$gid" ] || { gid=10002; set_var MESHSTEAD_SANDBOX_GID "$gid"; }
[[ $uid =~ ^[[:digit:]]+$ && $gid =~ ^[[:digit:]]+$ ]] || die "MESHSTEAD_SANDBOX_UID and MESHSTEAD_SANDBOX_GID in $env_file must be numbers; nothing was changed."
refuse_number() {
  if [ "$2" = 0 ] || [ "$2" = "$installer_uid" ] || [ "$2" = "$3" ]; then
    die "$1 is $2, which is root's or yours (the user who ran sudo), and a sandbox with it could read deploy/.env: set $1 to another number in $env_file and run this again; nothing was changed."
  fi
}
refuse_number MESHSTEAD_SANDBOX_UID "$uid" "$installer_uid"
refuse_number MESHSTEAD_SANDBOX_GID "$gid" "$installer_gid"
if [ "$uid_set" = 0 ] && account=$(id -nu "$uid" 2>/dev/null); then
  die "user number $uid already belongs to the account $account on this computer, and the sandbox's number must be one no account has: set MESHSTEAD_SANDBOX_UID and MESHSTEAD_SANDBOX_GID in $env_file to a free number (or to $uid, to use it anyway) and run this again; nothing was changed."
fi

# The host's addresses, as many as the core accepts (src/Meshstead.Tools/BuiltIn/GuardFloor.cs refuses at boot an IPv6 entry it
# would never dial): every IPv4 address, and an IPv6 address only when it has no zone and no IPv4 address in it, and is global
# unicast (2000::/3, but not 6to4's 2002::/16 or Teredo's 2001:0::/32) or unique-local (fc00::/7). The rest (fe80:: link-local,
# fec0:: site-local, which QEMU's user network gives out, ::1, multicast) the core refuses to list, so they are left out.
core_lists() {
  local a=$1 first second rest
  [[ $a =~ ^[[:digit:]]{1,3}(\.[[:digit:]]{1,3}){3}$ ]] && return 0
  [[ $a == *:* && $a != *%* && $a != *.* ]] || return 1
  first=${a%%:*} rest=${a#*:}
  second=${rest%%:*}
  [[ $first =~ ^[[:xdigit:]]{1,4}$ ]] || return 1
  [[ $second =~ ^[[:xdigit:]]{0,4}$ ]] || return 1
  first=$(( 16#$first )) second=$(( 16#${second:-0} ))
  if (( first >= 0x2000 && first <= 0x3fff )); then
    (( first != 0x2002 )) && ! (( first == 0x2001 && second == 0 ))
  else
    (( first >= 0xfc00 && first <= 0xfdff ))
  fi
}
if [ -z "$(get MESHSTEAD_HOST_ADDRESSES)" ]; then
  read -ra found <<< "$(hostname -I 2>/dev/null || true)"
  addresses=() left_out=()
  for address in "${found[@]}"; do
    if core_lists "$address"; then addresses+=("$address"); else left_out+=("$address"); fi
  done
  if [ ${#addresses[@]} -gt 0 ]; then set_var MESHSTEAD_HOST_ADDRESSES "$(IFS=,; printf '%s' "${addresses[*]}")"; fi
  if [ ${#left_out[@]} -gt 0 ]; then
    host_note=$(IFS=,; printf '%s' "${left_out[*]}")
    host_note="setup.sh: left out of MESHSTEAD_HOST_ADDRESSES: ${host_note//,/, } (IPv6 addresses the core never dials, so it refuses to list them)."
  fi
fi

[ -n "$(get MESHSTEAD_ENGINE)" ] || set_var MESHSTEAD_ENGINE "$engine"

# HTTPS: a domain set before stays; Caddy needs ports 80 and 443, free or already its own (a re-run).
domain_flag=$domain
domain_set=$(get MESHSTEAD_DOMAIN)
if [ -n "$domain" ] && [ -z "$domain_set" ]; then set_var MESHSTEAD_DOMAIN "$domain"; domain_set=$domain
elif [ -n "$domain" ] && [ "$domain" != "$domain_set" ]; then kept+=("MESHSTEAD_DOMAIN stays $domain_set (not --domain's $domain)")
fi
domain=$domain_set

preview_domain_flag=$preview_domain
preview_domain_set=$(get MESHSTEAD_PREVIEW_DOMAIN)
if [ -n "$preview_domain_flag" ] && [ -z "$domain" ]; then
  die "--preview-domain needs --domain (or MESHSTEAD_DOMAIN in $env_file) because it adds the preview site to Caddy; with your own proxy, set MESHSTEAD_PREVIEW_URL in $env_file; nothing was changed."
fi
if [ -n "$preview_domain_set" ]; then
  preview_domain=$preview_domain_set
  if [ -n "$preview_domain_flag" ] && [ "$preview_domain_flag" != "$preview_domain_set" ]; then
    kept+=("MESHSTEAD_PREVIEW_DOMAIN stays $preview_domain_set (not --preview-domain's $preview_domain_flag)")
  fi
fi
if [ -n "$preview_domain" ] && [ -n "$domain" ] && [ "${preview_domain,,}" = "${domain,,}" ]; then
  die "--preview-domain ($preview_domain) must be a different host name than --domain ($domain) so auth cookies stay isolated; nothing was changed."
fi

if [ -n "$domain" ]; then
  project=$(get COMPOSE_PROJECT_NAME); project=${project:-meshstead}
  # Read whole, then matched: a grep -q that stops reading early would fail its pipeline under pipefail.
  listening=$(ss -Hltn 2>/dev/null | awk '{print $4}' || true)
  caddy_ports=$("$engine" ps --filter "label=com.docker.compose.project=$project" --filter label=com.docker.compose.service=caddy \
    --format '{{.Ports}}' 2>/dev/null || true)
  for port in 80 443; do
    grep -Eq "[:.]$port\$" <<< "$listening" || continue
    [[ $caddy_ports != *":$port->"* ]] || continue
    die "port $port is in use on this computer, and compose.https.yaml's Caddy needs ports 80 and 443: free it (ss -ltnp shows what holds it), or run setup without --domain and put your own proxy in front of port 8780; nothing was changed."
  done
  proxy_ip=$(get MESHSTEAD_HTTPS_PROXY_IP); proxy_ip=${proxy_ip:-172.30.80.2}
  known=$(get Meshstead__Proxy__KnownProxies__0)
  if [ -z "$known" ]; then set_var Meshstead__Proxy__KnownProxies__0 "$proxy_ip"
  elif [ "$known" != "$proxy_ip" ]; then kept+=("Meshstead__Proxy__KnownProxies__0 stays $known (Caddy is $proxy_ip: set it there, or add it as the next KnownProxies entry)")
  fi
  if [ -n "$preview_domain" ]; then
    [ -n "$preview_domain_set" ] || set_var MESHSTEAD_PREVIEW_DOMAIN "$preview_domain"
    preview_url_set=$(get MESHSTEAD_PREVIEW_URL)
    if [ -z "$preview_url_set" ]; then
      set_var MESHSTEAD_PREVIEW_URL "https://$preview_domain"
    elif [ -n "$preview_domain_flag" ] && [ "$preview_url_set" != "https://$preview_domain_flag" ]; then
      kept+=("MESHSTEAD_PREVIEW_URL stays $preview_url_set (not https://$preview_domain_flag from --preview-domain)")
    fi
    caddyfile_set=$(get MESHSTEAD_CADDYFILE)
    if [ -z "$caddyfile_set" ]; then
      set_var MESHSTEAD_CADDYFILE ./Caddyfile.preview
    elif [ "$caddyfile_set" != ./Caddyfile.preview ]; then
      kept+=("MESHSTEAD_CADDYFILE stays $caddyfile_set (not ./Caddyfile.preview)")
    fi
  fi
  # With Caddy in front, the core's plain port is this computer's alone.
  [ -n "$(get MESHSTEAD_CORE_PUBLISH)" ] || set_var MESHSTEAD_CORE_PUBLISH 127.0.0.1:8780
  core_publish=$(get MESHSTEAD_CORE_PUBLISH)
fi

if [ "$kvm_ok" = 1 ]; then
  [ "$(get MESHSTEAD_KVM_GID)" = "$kvm_gid" ] || set_var MESHSTEAD_KVM_GID "$kvm_gid"
  memory=$(get MESHSTEAD_SANDBOX_MEMORY_MB)
  if ! [[ $memory =~ ^[[:digit:]]{1,9}$ ]] || [ "$memory" -eq 0 ]; then
    gb=$(( $(awk '/^MemTotal:/ {print $2}' /proc/meminfo) / 1024 / 1024 / 2 ))
    [ "$gb" -ge 1 ] || die "this computer has too little memory for microVMs (they get half of it, in whole GB); nothing was changed."
    memory=$(( gb * 1024 ))
    set_var MESHSTEAD_SANDBOX_MEMORY_MB "$memory"
  fi
  memory=$(( 10#$memory ))
  cpus=$(get MESHSTEAD_SANDBOX_CPUS)
  if ! [[ $cpus =~ ^[[:digit:]]{1,9}$ ]] || [ "$cpus" -eq 0 ]; then
    cpus=$(( $(nproc) - 1 ))
    [ "$cpus" -ge 1 ] || cpus=1
    set_var MESHSTEAD_SANDBOX_CPUS "$cpus"
  fi
  cpus=$(( 10#$cpus ))
  [ -n "$(get MESHSTEAD_SANDBOX_LIMIT_MB)" ] || set_var MESHSTEAD_SANDBOX_LIMIT_MB "$(( memory + 512 ))"
fi

# COMPOSE_FILE: the files setup owns first, in their order, then the operator's own, in theirs.
compose_now=$(get COMPOSE_FILE)
IFS=: read -ra entries <<< "$compose_now"
compose_want=compose.yaml
[ "$kvm_ok" = 0 ] || compose_want+=:compose.microvm.yaml
[ -z "$domain" ] || compose_want+=:compose.https.yaml
for entry in "${entries[@]}"; do
  # ./compose.microvm.yaml is compose.microvm.yaml: matched without a leading ./, and an operator's own entry kept as written.
  name=${entry#./}
  # A microVM install whose /dev/kvm is missing right now (a module not loaded after a kernel update, say) is not silently
  # downgraded to container workspaces: setup stops and names both ways.
  if [ "$name" = compose.microvm.yaml ] && [ "$kvm_ok" = 0 ]; then
    die "COMPOSE_FILE in $env_file names compose.microvm.yaml, and $kvm_why. Workspaces ran in microVMs here, so setup stops rather than downgrade them to container workspaces: fix KVM and run this again, or, to switch to container workspaces on purpose, remove compose.microvm.yaml from COMPOSE_FILE and run this again; nothing was changed."
  fi
  case $name in '' | compose.yaml | compose.microvm.yaml | compose.https.yaml) continue ;; esac
  case :$compose_want: in *":$entry:"*) continue ;; esac
  compose_want+=:$entry
done
[ "$compose_now" = "$compose_want" ] || set_var COMPOSE_FILE "$compose_want"

# ---- The folders' check: before anything is written --------------------------------------------------------------
# The folders are the sandbox's number's, so that number can swap any of them for a link. Setup runs as root, so it refuses a
# link, a file or another owner at any of them before it changes anything, and then makes what is below the top folder AS the
# number: a link swapped in after this check can only lead where the number itself can already write.
for folder in "$sandbox_dir" "$sandbox_dir/vm" "$sandbox_dir/vm/shared" "$sandbox_dir/vm/shared/empty"; do
  if [ -L "$folder" ] || { [ -e "$folder" ] && { [ ! -d "$folder" ] || [ "$(stat -c %u -- "$folder")" != "$uid" ]; }; }; then
    die "$folder is a link, is not a folder, or does not belong to the sandbox's number (uid $uid); nothing was changed. Look at what it is, remove it if it should not be there, and run this again."
  fi
done

# ---- The URL, last: asked only once nothing else can stop the run -------------------------------------------------
public=$(get Meshstead__PublicUrl)
if [ -z "$public" ]; then
  [ -n "$url" ] || [ -z "$domain" ] || url=https://$domain
  if [ -z "$url" ]; then
    [ -t 0 ] || die "Meshstead__PublicUrl is not set and there is no terminal to ask on: pass --url https://<the address people open Meshstead at> (or --domain <name>) and run this again; nothing was changed."
    read -r -p "The address people will open Meshstead at (https://...; passkeys are bound to it): " url
    valid_url "$url" || die "the address must be $url_rule; nothing was changed."
  fi
  set_var Meshstead__PublicUrl "$url"
else
  # A flag that implies another address: --url's, else --domain's https://<domain>. Kept, never replaced, and named: a kept
  # http://localhost:8780 on a domain install would leave passkeys broken there.
  implied='' from_flag=''
  if [ -n "$url" ]; then implied=$url from_flag=--url
  elif [ -n "$domain_flag" ]; then implied=https://$domain from_flag=--domain
  fi
  if [ -n "$implied" ] && [ "$implied" != "$public" ]; then
    kept+=("Meshstead__PublicUrl stays $public, not $implied ($from_flag)")
  fi
fi

# ---- 2. deploy/.env, written -------------------------------------------------------------------------------------
chmod 0700 -- "$deploy"
names=$(IFS=,; printf '%s' "${written[*]}")
names=${names//,/, }
if [ "$new_env" = 1 ]; then
  cat -- "$work" > "$env_file"
  echo "setup.sh: made $env_file from .env.example and wrote $names."
elif [ ${#written[@]} -gt 0 ]; then
  cat -- "$work" > "$env_file"
  echo "setup.sh: wrote $names to $env_file."
else
  echo "setup.sh: $env_file is already as it should be."
fi
[ -z "$host_note" ] || echo "$host_note"
for line in "${kept[@]}"; do echo "setup.sh: $line: a value already set is never replaced; to change it, edit $env_file, then run setup again."; done
[ "$(stat -c %a -- "$env_file")" = 600 ] || chmod 0600 -- "$env_file"
[ "$(stat -c %u:%g -- "$env_file")" = "$installer_uid:$installer_gid" ] || chown "$installer_uid:$installer_gid" "$env_file"

# ---- 3. The secrets key ------------------------------------------------------------------------------------------
key_dir=${MESHSTEAD_KEY_DIR:-$(get MESHSTEAD_KEY_DIR)}
key_dir=${key_dir:-/etc/meshstead/keys}
key_made=0
if [ ! -e "$key_dir/kek" ] && [ ! -L "$key_dir/kek" ]; then
  # Its output, the recovery key, goes straight to this terminal: never into a variable or a file of setup's.
  "$deploy/keys.sh" init
  key_made=1
fi

# ---- 4. The sandbox's folder ---------------------------------------------------------------------------------------
parent=$(dirname -- "$sandbox_dir")
[ -d "$parent" ] || (umask 022 && mkdir -p -- "$parent")
folder_made=0
if [ ! -e "$sandbox_dir" ]; then
  mkdir -m 0700 -- "$sandbox_dir"
  chown -h "$uid:$gid" -- "$sandbox_dir"
  folder_made=1
fi
# As the number, never as root (`install -d -o` run by root follows a link and gives its target away). setpriv, not sudo: sudo
# refuses a number no account has.
setpriv --reuid="$uid" --regid="$gid" --clear-groups install 9<&- -d -m 0700 -- "$sandbox_dir/vm" "$sandbox_dir/vm/shared" "$sandbox_dir/vm/shared/empty" \
  || die "the sandbox's number (uid $uid) could not make its folders under $sandbox_dir."

# ---- 5. The images -------------------------------------------------------------------------------------------------
if [ "$build" = 1 ]; then
  echo "setup.sh: building the images (network-bound; about 15 minutes the first time)."
  (cd "$deploy" && docker compose build core sandbox)
  if [ "$kvm_ok" = 1 ]; then
    MESHSTEAD_ENGINE=$engine MESHSTEAD_SANDBOX_UID=$uid MESHSTEAD_SANDBOX_GID=$gid "$deploy/vm/build-images.sh" "$sandbox_dir" ${from:+--from "$from"}
  fi
fi

# ---- 6. The end ----------------------------------------------------------------------------------------------------
echo
echo "setup.sh: done."
if [ "$key_made" = 1 ]; then
  echo "  The secrets key: made. Its recovery key is above, shown this once: keep it in a password manager, never beside the backups."
else
  echo "  The secrets key: already in $key_dir, left as it was."
fi
if [ "$folder_made" = 1 ]; then echo "  The sandbox's folder: $sandbox_dir, made, owned by $uid:$gid."
else echo "  The sandbox's folder: $sandbox_dir, already there, left as it was."
fi
if [ "$kvm_ok" = 1 ]; then echo "  Workspaces: microVMs ($kvm, group $kvm_gid)."
else echo "  Workspaces: container fallback. $kvm_why, so workspaces run inside the sandbox container instead of per-workspace microVMs. Run setup again once KVM works."
fi
if [ -n "$domain" ] && [ -n "$preview_domain" ]; then echo "  HTTPS: Caddy, for $domain (live previews on $preview_domain), on ports 80 and 443; the core's plain port is published at $core_publish."
elif [ -n "$domain" ]; then echo "  HTTPS: Caddy, for $domain, on ports 80 and 443; the core's plain port is published at $core_publish."
else echo "  HTTPS: yours to put in front of port 8780 (a proxy, or tailscale serve); --domain <name> adds Caddy instead."
fi
if [ "$build" = 1 ]; then echo "  Images: built."; else echo "  Images: not built (--no-build)."; fi
if [ "$engine" = podman ]; then
  echo "  Podman: containers come back after a reboot only through podman-restart.service, which setup does not enable:"
  echo "    sudo systemctl enable podman-restart.service"
fi
cd_to=$deploy
[ "$started_in" != "$repo" ] || cd_to=deploy
echo "Next: cd $cd_to && docker compose up -d"
echo "Then the setup link, from its log: docker compose logs core | grep \"set up Meshstead\" (later: docker compose exec core dotnet Meshstead.Web.dll setup-link)"
# Compose needs the engine's socket. Setup changes no group: it names the two ways. The shell's own test asks the kernel; the
# Rust coreutils' /usr/bin/test (Ubuntu 26.04) ignores supplementary groups, so it said no to a member of docker.
# shellcheck disable=SC2016 # $1 is the inner shell's, on purpose
if [ "$installer_uid" != 0 ] && ! setpriv --reuid="$installer_uid" --regid="$installer_gid" --init-groups /bin/sh -c 'test -w "$1"' sh "$docker_sock" 2>/dev/null 9<&-; then
  who=${SUDO_USER:-uid $installer_uid}
  group=$(stat -L -c %G -- "$docker_sock" 2>/dev/null || true)
  if [ -n "$group" ] && [ "$group" != root ]; then
    echo "$who cannot use $docker_sock without sudo. Either join the $group group (sudo usermod -aG $group $who, then log in again),"
    echo "which is the same as giving $who root on this computer, or run docker compose with sudo."
  else
    echo "$who cannot use $docker_sock without sudo: run docker compose with sudo."
  fi
fi
