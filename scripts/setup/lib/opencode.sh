# shellcheck shell=bash

configure_opencode_host() {
  local enabled
  enabled="$(get_env_value MEDIA_SUMMARY_ENABLED)"
  if [ -n "$enabled" ] && ! is_truthy "$enabled"; then
    log "OpenCode: media summaries disabled."
    return
  fi

  if [ "$OPENCODE_MODE" = container ]; then
    set_env_value MEDIA_SUMMARY_HOST_SOCKET ""
    set_env_value MEDIA_SUMMARY_HOST_QUEUE ""
    log "OpenCode backend: container."
    return
  fi

  local args=(--no-config)
  local command=(bash "$PROJECT_DIR/scripts/install-opencode-host.sh")
  local result=0
  case "$OPENCODE_MODE" in
    yes) args+=(--yes) ;;
    no-download) args+=(--no-download) ;;
  esac
  if ! command -v python3 >/dev/null 2>&1; then
    warn "Native OpenCode setup requires Python 3; using the container backend."
    result=2
  elif is_root_user; then
    if [ -n "${SUDO_USER:-}" ] && [ "$SUDO_USER" != root ]; then
      if [ ! -d "$PROJECT_DIR/data" ]; then
        install -d -o "$SUDO_UID" -g "$SUDO_GID" "$PROJECT_DIR/data"
      fi
      sudo -H -u "$SUDO_USER" env XDG_RUNTIME_DIR="/run/user/$SUDO_UID" \
        DBUS_SESSION_BUS_ADDRESS="unix:path=/run/user/$SUDO_UID/bus" \
        "${command[@]}" "${args[@]}" || result=$?
    else
      warn "Run the native OpenCode installer as the desktop/host user to use their provider configuration."
      result=2
    fi
  else
    "${command[@]}" "${args[@]}" || result=$?
  fi

  if [ "$result" -eq 0 ]; then
    set_env_value MEDIA_SUMMARY_HOST_SOCKET "/data/opencode-host.sock"
    set_env_value MEDIA_SUMMARY_HOST_QUEUE ""
    log "OpenCode backend: native host."
  else
    if [ "$result" -ne 2 ]; then
      warn "Native OpenCode setup failed; preserving existing summary backend configuration."
      return
    fi
    set_env_value MEDIA_SUMMARY_HOST_SOCKET ""
    set_env_value MEDIA_SUMMARY_HOST_QUEUE ""
  fi
}
