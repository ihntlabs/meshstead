#!/usr/bin/env bash
set -euo pipefail

OPTIONS_FILE="/data/options.json"
CONFIG_DIR="/data/meshstead-node"
mkdir -p "$CONFIG_DIR"
chmod 700 "$CONFIG_DIR"

export MESHSTEAD_NODE_HOME="$CONFIG_DIR"
export MESHSTEAD_NODE_PROFILE="lan-bridge"
export MESHSTEAD_BRIDGE_HA_URL="http://supervisor/core"

if [ -f "$OPTIONS_FILE" ]; then
  SERVER_URL="$(jq -r '.server_url // empty' "$OPTIONS_FILE")"
  PAIR_CODE="$(jq -r '.pair_code // empty' "$OPTIONS_FILE")"
  BRIDGE_NAME="$(jq -r '.bridge_name // empty' "$OPTIONS_FILE")"
  READ_ONLY="$(jq -r '.read_only // false' "$OPTIONS_FILE")"

  if [ -n "$SERVER_URL" ]; then
    export MESHSTEAD_NODE_SERVER_URL="$SERVER_URL"
  fi
  if [ -n "$PAIR_CODE" ]; then
    export MESHSTEAD_NODE_PAIR_CODE="$PAIR_CODE"
  fi
  if [ -n "$BRIDGE_NAME" ]; then
    export MESHSTEAD_BRIDGE_NAME="$BRIDGE_NAME"
  fi

  if [ ! -f "$CONFIG_DIR/policy.json" ]; then
    /usr/local/bin/meshstead-node bridge init
  fi
  /usr/local/bin/meshstead-node bridge set-ha "http://supervisor/core" --token-env SUPERVISOR_TOKEN --read-only "$([ "$READ_ONLY" = "true" ] && echo on || echo off)"
fi

exec /usr/local/bin/meshstead-node run --profile lan-bridge
