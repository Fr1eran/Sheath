#!/bin/sh
set -eu

INSTALL_DIR="${SHEATH_INSTALL_DIR:-}"
PURGE=0
ASSUME_YES=0

usage() {
    cat <<'EOF'
Usage: uninstall.sh [OPTIONS]

Uninstall sheath: removes active systemd services first, then the binary,
and optionally purges sheath data/config directories.

Options:
  --dir <path>   Directory containing the sheath binary
  --purge        Remove sheath data and config directories
  -y, --yes      Non-interactive mode (assume yes for prompts)
  -h, --help     Show this help message and exit

Environment variables:
  SHEATH_INSTALL_DIR  Same as --dir
EOF
}

log_info() {
    printf '%s\n' "$*"
}

log_err() {
    printf 'Error: %s\n' "$*" >&2
}

die() {
    log_err "$*"
    exit 1
}

parse_args() {
    while [ "$#" -gt 0 ]; do
        case "$1" in
            --dir)
                [ "$#" -ge 2 ] || die "Missing value for --dir"
                INSTALL_DIR="$2"
                shift 2
                ;;
            --dir=*)
                INSTALL_DIR="${1#--dir=}"
                shift
                ;;
            --purge)
                PURGE=1
                shift
                ;;
            -y|--yes)
                ASSUME_YES=1
                shift
                ;;
            -h|--help)
                usage
                exit 0
                ;;
            *)
                die "Unknown option: $1 (use --help for usage)"
                ;;
        esac
    done
}

find_sheath_binary() {
    if [ -n "$INSTALL_DIR" ] && [ -x "${INSTALL_DIR}/sheath" ]; then
        printf '%s\n' "${INSTALL_DIR}/sheath"
        return 0
    fi

    if command -v sheath >/dev/null 2>&1; then
        command -v sheath
        return 0
    fi

    if [ -n "${HOME:-}" ] && [ -x "${HOME}/.local/bin/sheath" ]; then
        printf '%s\n' "${HOME}/.local/bin/sheath"
        return 0
    fi

    if [ -x "/usr/local/bin/sheath" ]; then
        printf '%s\n' "/usr/local/bin/sheath"
        return 0
    fi

    return 1
}

remove_services() {
    config_home="${XDG_CONFIG_HOME:-${HOME:-}/.config}"
    user_unit="${config_home}/systemd/user/sheath.service"
    system_unit="/etc/systemd/system/sheath.service"

    has_user_unit=0
    has_system_unit=0
    if { [ -n "${HOME:-}" ] || [ -n "${XDG_CONFIG_HOME:-}" ]; } && [ -f "$user_unit" ]; then
        has_user_unit=1
    fi
    if [ -f "$system_unit" ]; then
        has_system_unit=1
    fi

    if [ "$has_user_unit" -eq 0 ] && [ "$has_system_unit" -eq 0 ]; then
        return 0
    fi

    sheath_bin="$(find_sheath_binary || true)"
    if [ -z "$sheath_bin" ]; then
        die "Found installed sheath systemd service(s), but could not locate the 'sheath' binary to run 'sheath service remove'. Aborting before deleting anything to prevent orphaned systemd units and /usr/local/libexec/sheath/sing-box."
    fi

    if [ "$has_user_unit" -eq 1 ]; then
        log_info "Removing user systemd service (${user_unit})..."
        if ! "$sheath_bin" service remove --scope user -y; then
            die "Failed to remove user service. Aborting before deleting '${sheath_bin}' to prevent orphaned systemd units."
        fi
    fi

    if [ "$has_system_unit" -eq 1 ]; then
        log_info "Removing system systemd service (${system_unit})..."
        if [ "$(id -u)" -eq 0 ]; then
            if ! "$sheath_bin" service remove --scope system -y; then
                die "Failed to remove system service. Aborting before deleting '${sheath_bin}' to prevent orphaned systemd units and /usr/local/libexec/sheath/sing-box."
            fi
        else
            if ! command -v sudo >/dev/null 2>&1; then
                die "'sudo' is required to remove the system service (${system_unit}). Aborting before deleting '${sheath_bin}' to prevent orphaned systemd units and /usr/local/libexec/sheath/sing-box."
            fi
            if ! sudo "$sheath_bin" service remove --scope system -y; then
                die "Failed to remove system service (sudo declined or command failed). Aborting before deleting '${sheath_bin}' to prevent orphaned systemd units and /usr/local/libexec/sheath/sing-box."
            fi
        fi
    fi
}

remove_binary_file() {
    target_bin="$1"
    [ -e "$target_bin" ] || [ -L "$target_bin" ] || return 0

    target_dir="$(dirname "$target_bin")"
    if [ -w "$target_dir" ] || [ "$(id -u)" -eq 0 ]; then
        rm -f "$target_bin"
    else
        command -v sudo >/dev/null 2>&1 || die "Cannot remove '${target_bin}' (directory not writable and 'sudo' not available)."
        sudo rm -f "$target_bin"
    fi
    log_info "Removed binary: ${target_bin}"
}

remove_binaries() {
    removed_any=0

    if [ -n "$INSTALL_DIR" ]; then
        case "$INSTALL_DIR" in
            /) ;;
            */) INSTALL_DIR="${INSTALL_DIR%/}" ;;
        esac
        if [ -e "${INSTALL_DIR}/sheath" ] || [ -L "${INSTALL_DIR}/sheath" ]; then
            remove_binary_file "${INSTALL_DIR}/sheath"
            removed_any=1
        fi
    else
        if [ -n "${HOME:-}" ] && { [ -e "${HOME}/.local/bin/sheath" ] || [ -L "${HOME}/.local/bin/sheath" ]; }; then
            remove_binary_file "${HOME}/.local/bin/sheath"
            removed_any=1
        fi

        if [ -e "/usr/local/bin/sheath" ] || [ -L "/usr/local/bin/sheath" ]; then
            remove_binary_file "/usr/local/bin/sheath"
            removed_any=1
        fi

        path_bin="$(command -v sheath 2>/dev/null || true)"
        if [ -n "$path_bin" ] && { [ -e "$path_bin" ] || [ -L "$path_bin" ]; }; then
            remove_binary_file "$path_bin"
            removed_any=1
        fi
    fi

    if [ "$removed_any" -eq 0 ]; then
        log_info "No sheath binary found to remove."
    fi
}

handle_data_purge() {
    data_dir="${XDG_DATA_HOME:-${HOME:-}/.local/share}/sheath"
    config_dir="${XDG_CONFIG_HOME:-${HOME:-}/.config}/sheath"
    system_state_dir="/var/lib/sheath"

    if [ "$PURGE" -eq 0 ] && [ "$ASSUME_YES" -eq 0 ] && [ -t 0 ]; then
        printf 'Remove sheath data and configuration directories? [y/N] '
        if read -r answer; then
            case "$answer" in
                y|Y|yes|YES)
                    PURGE=1
                    ;;
                *)
                    ;;
            esac
        fi
    fi

    if [ "$PURGE" -eq 1 ]; then
        if [ -n "${HOME:-}" ] || [ -n "${XDG_DATA_HOME:-}" ]; then
            if [ -d "$data_dir" ]; then
                rm -rf "$data_dir"
                log_info "Removed data directory: ${data_dir}"
            fi
        fi

        if [ -n "${HOME:-}" ] || [ -n "${XDG_CONFIG_HOME:-}" ]; then
            if [ -d "$config_dir" ]; then
                rm -rf "$config_dir"
                log_info "Removed config directory: ${config_dir}"
            fi
        fi

        if [ -d "$system_state_dir" ]; then
            log_info "Removing system state directory (${system_state_dir})..."
            if [ "$(id -u)" -eq 0 ]; then
                rm -rf "$system_state_dir"
            else
                command -v sudo >/dev/null 2>&1 || die "Cannot remove '${system_state_dir}' without 'sudo'."
                sudo rm -rf "$system_state_dir"
            fi
            log_info "Removed system state directory: ${system_state_dir}"
        fi
    else
        log_info "Preserved sheath data/config directories (pass --purge to remove):"
        if [ -n "${HOME:-}" ] || [ -n "${XDG_DATA_HOME:-}" ]; then
            log_info "  Data:   ${data_dir}"
        fi
        if [ -n "${HOME:-}" ] || [ -n "${XDG_CONFIG_HOME:-}" ]; then
            log_info "  Config: ${config_dir}"
        fi
        if [ -d "$system_state_dir" ]; then
            log_info "  System: ${system_state_dir}"
        fi
    fi

    log_info "User-managed sing-box configurations were not modified."
}

main() {
    parse_args "$@"
    if [ -n "${SUDO_UID:-}" ]; then
        die "Do not run uninstall.sh with sudo. Run it as your normal user; the script invokes sudo automatically when removing system-scope services, system binaries, or /var/lib/sheath."
    fi
    remove_services
    remove_binaries
    handle_data_purge
    log_info "Sheath uninstall complete."
}

main "$@"
