#!/bin/sh
set -eu

DEFAULT_REPO="Fr1eran/Sheath"
REPO="${SHEATH_REPO:-$DEFAULT_REPO}"
VERSION="${SHEATH_VERSION:-}"
INSTALL_DIR="${SHEATH_INSTALL_DIR:-}"

TMP_DIR=""

usage() {
    cat <<'EOF'
Usage: install.sh [OPTIONS]

Install the sheath CLI binary from GitHub Releases (Linux only).

Options:
  --version <tag>   Release tag to install (default: latest release)
  --dir <path>      Installation directory (default: $HOME/.local/bin)
  -h, --help        Show this help message and exit

Environment variables:
  SHEATH_VERSION      Same as --version
  SHEATH_INSTALL_DIR  Same as --dir
  SHEATH_REPO         GitHub repository (default: Fr1eran/Sheath)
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

cleanup() {
    if [ -n "$TMP_DIR" ] && [ -d "$TMP_DIR" ]; then
        rm -rf "$TMP_DIR"
    fi
}

trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

parse_args() {
    while [ "$#" -gt 0 ]; do
        case "$1" in
            --version)
                [ "$#" -ge 2 ] || die "Missing value for --version"
                VERSION="$2"
                shift 2
                ;;
            --version=*)
                VERSION="${1#--version=}"
                shift
                ;;
            --dir)
                [ "$#" -ge 2 ] || die "Missing value for --dir"
                INSTALL_DIR="$2"
                shift 2
                ;;
            --dir=*)
                INSTALL_DIR="${1#--dir=}"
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

detect_platform() {
    os_name="$(uname -s)"
    case "$os_name" in
        Linux)
            ;;
        *)
            die "Unsupported operating system: $os_name. This installer supports Linux only."
            ;;
    esac

    arch_name="$(uname -m)"
    case "$arch_name" in
        x86_64)
            RID="linux-x64"
            ;;
        aarch64|arm64)
            RID="linux-arm64"
            ;;
        *)
            die "Unsupported CPU architecture: $arch_name (supported: x86_64, aarch64/arm64)."
            ;;
    esac
}

detect_downloader() {
    if command -v curl >/dev/null 2>&1; then
        DOWNLOADER="curl"
    elif command -v wget >/dev/null 2>&1; then
        DOWNLOADER="wget"
    else
        die "Neither 'curl' nor 'wget' is installed. Please install one of them and retry."
    fi
}

resolve_latest_tag() {
    latest_url="https://github.com/${REPO}/releases/latest"
    resolved_url=""

    if [ "$DOWNLOADER" = "curl" ]; then
        resolved_url="$(curl -fsSL -o /dev/null -w '%{url_effective}' "$latest_url")" || die "Failed to resolve latest release from $latest_url"
    else
        resolved_url="$(wget -qS -O /dev/null "$latest_url" 2>&1 | tr -d '\r' | sed -n 's/^[[:space:]]*[Ll]ocation:[[:space:]]*//p' | tail -n 1 || true)"
        [ -n "$resolved_url" ] || die "Failed to resolve latest release redirect from $latest_url"
    fi

    case "$resolved_url" in
        */releases/tag/*)
            TAG="${resolved_url##*/releases/tag/}"
            TAG="${TAG%%[?#]*}"
            ;;
        *)
            die "No published release found at $latest_url (resolved to: $resolved_url). Pass --version <tag> explicitly if installing a pre-release."
            ;;
    esac

    [ -n "$TAG" ] || die "Resolved an empty release tag from $resolved_url"
}

download_file() {
    src_url="$1"
    dest_path="$2"

    if [ "$DOWNLOADER" = "curl" ]; then
        curl -fsSL -o "$dest_path" "$src_url" || die "Failed to download $src_url"
    else
        wget -q -O "$dest_path" "$src_url" || die "Failed to download $src_url"
    fi
}

verify_checksum() {
    checksum_file="$1"

    if command -v sha256sum >/dev/null 2>&1; then
        (cd "$TMP_DIR" && sha256sum -c "$checksum_file") || die "Checksum verification failed for $checksum_file"
    elif command -v shasum >/dev/null 2>&1; then
        (cd "$TMP_DIR" && shasum -a 256 -c "$checksum_file") || die "Checksum verification failed for $checksum_file"
    else
        die "Neither 'sha256sum' nor 'shasum' is available to verify the download checksum."
    fi
}

check_install_dir_writable() {
    target_dir="$1"
    if [ -e "$target_dir" ]; then
        [ -d "$target_dir" ] || die "Target path '$target_dir' exists and is not a directory."
        [ -w "$target_dir" ] || die "Target directory '$target_dir' is not writable. Re-run with sudo or specify a writable directory via --dir <path>."
        return 0
    fi

    parent_dir="$target_dir"
    while [ ! -e "$parent_dir" ]; do
        next_parent="$(dirname "$parent_dir")"
        [ "$next_parent" != "$parent_dir" ] || break
        parent_dir="$next_parent"
    done

    [ -d "$parent_dir" ] || die "Parent path '$parent_dir' for '$target_dir' is not a directory."
    [ -w "$parent_dir" ] || die "Cannot create target directory '$target_dir' (parent '$parent_dir' is not writable). Re-run with sudo or specify a writable directory via --dir <path>."
}

main() {
    parse_args "$@"
    detect_platform
    detect_downloader

    if [ -z "$INSTALL_DIR" ]; then
        [ -n "${HOME:-}" ] || die "HOME is not set; specify --dir <path> or SHEATH_INSTALL_DIR."
        INSTALL_DIR="${HOME}/.local/bin"
    fi

    # Strip trailing slash unless INSTALL_DIR is "/"
    case "$INSTALL_DIR" in
        /)
            ;;
        */)
            INSTALL_DIR="${INSTALL_DIR%/}"
            ;;
    esac

    check_install_dir_writable "$INSTALL_DIR"

    if [ -n "$VERSION" ]; then
        TAG="$VERSION"
    else
        log_info "Resolving latest release for ${REPO}..."
        resolve_latest_tag
    fi

    ARCHIVE="sheath-${TAG}-${RID}.tar.gz"
    CHECKSUM="${ARCHIVE}.sha256"
    BASE_URL="https://github.com/${REPO}/releases/download/${TAG}"

    TMP_DIR="$(mktemp -d)"

    log_info "Downloading ${ARCHIVE} (${TAG}, ${RID})..."
    download_file "${BASE_URL}/${ARCHIVE}" "${TMP_DIR}/${ARCHIVE}"
    download_file "${BASE_URL}/${CHECKSUM}" "${TMP_DIR}/${CHECKSUM}"

    log_info "Verifying SHA-256 checksum..."
    verify_checksum "$CHECKSUM"

    mkdir -p "${TMP_DIR}/extract"
    tar -xzf "${TMP_DIR}/${ARCHIVE}" -C "${TMP_DIR}/extract" || die "Failed to extract ${ARCHIVE}"

    EXTRACTED_BIN="${TMP_DIR}/extract/sheath"
    [ -f "$EXTRACTED_BIN" ] || die "Archive ${ARCHIVE} does not contain expected 'sheath' binary."
    chmod 0755 "$EXTRACTED_BIN"

    if ! mkdir -p "$INSTALL_DIR" 2>/dev/null; then
        die "Cannot create target directory '$INSTALL_DIR'. Re-run with sudo or specify a writable directory via --dir <path>."
    fi

    if [ ! -w "$INSTALL_DIR" ]; then
        die "Target directory '$INSTALL_DIR' is not writable. Re-run with sudo or specify a writable directory via --dir <path>."
    fi

    STAGED_BIN="${INSTALL_DIR}/.sheath.tmp.$$"
    if ! cp "$EXTRACTED_BIN" "$STAGED_BIN"; then
        rm -f "$STAGED_BIN"
        die "Failed to copy sheath binary into '$INSTALL_DIR'."
    fi
    chmod 0755 "$STAGED_BIN"
    if ! mv -f "$STAGED_BIN" "${INSTALL_DIR}/sheath"; then
        rm -f "$STAGED_BIN"
        die "Failed to install sheath binary into '${INSTALL_DIR}/sheath'."
    fi

    log_info "Installed sheath ${TAG} to ${INSTALL_DIR}/sheath"

    case ":${PATH:-}:" in
        *":${INSTALL_DIR}:"*)
            ;;
        *)
            printf '\nNote: %s is not in your PATH.\n' "$INSTALL_DIR"
            printf 'Add it to your shell profile:\n'
            printf '  export PATH="%s:%s"\n' "$INSTALL_DIR" "\$PATH"
            ;;
    esac

    if [ "$INSTALL_DIR" != "/usr/local/bin" ] && [ "$INSTALL_DIR" != "/usr/bin" ]; then
        printf '\nNote: sheath was installed to %s.\n' "$INSTALL_DIR"
        printf 'If you plan to use system-wide services (sudo sheath service install --scope system),\n'
        printf 'installing to /usr/local/bin (SHEATH_INSTALL_DIR=/usr/local/bin) or checking\n'
        printf 'sudo secure_path is recommended.\n'
    fi
}

main "$@"
