#!/usr/bin/env bash
#
# install.sh — installer for computer-power-tracker (Linux x64 / arm64)
#
# One-liner (latest release):
#   curl -fsSL https://github.com/fassnacht/computer-power-tracker/releases/latest/download/install.sh | bash
#
# Pin a version (arguments are passed through with `bash -s --`):
#   curl -fsSL https://github.com/fassnacht/computer-power-tracker/releases/latest/download/install.sh | bash -s -- --version v0.2.0
#
# Also runnable directly from a repository checkout: ./install.sh [options]
#
# Options:
#   --version <tag>   Install a specific release tag, e.g. v0.2.0 (default: latest)
#   --prefix <dir>    Install directory (default: /usr/local/bin if writable,
#                     else ~/.local/bin; when /usr/local/bin is not directly
#                     writable, sudo may be used — and prompted for — to
#                     create the directory, move the binary into place, and
#                     remove it on uninstall)
#   --uninstall       Remove the installed binary (your config is never touched)
#   -h, --help        Show this help and exit
#
# Environment variables (all optional; command-line flags take precedence):
#   CPT_VERSION       Same as --version
#   CPT_INSTALL_DIR   Same as --prefix
#   GITHUB_TOKEN      Optional. Sent as a bearer token when talking to GitHub
#   GH_TOKEN          (private repositories / API rate limits). Anonymous by
#                     default — the one-liner works without any token.
#   CPT_FORCE_RID     TEST-ONLY override of OS/arch detection: install the given
#                     RID (e.g. linux-x64) regardless of the host platform. Used
#                     to exercise this script on macOS or in CI where the target
#                     RID cannot be detected natively. Not part of user docs.
set -euo pipefail

REPO="fassnacht/computer-power-tracker"
RELEASES_PAGE="https://github.com/${REPO}/releases"
LATEST_API="https://api.github.com/repos/${REPO}/releases/latest"
DOWNLOAD_BASE="https://github.com/${REPO}/releases/download"
SUMS_ASSET="SHA256SUMS.txt"
BIN_BASE="computer-power-tracker"

# Globals used by the cleanup trap.
work_dir=""
staged_file=""
sudo_cmd=""
# Mode-600 file holding the bearer-token header (see the eager block below
# and http_get). Created at startup when a token is set, removed by the
# EXIT trap — the token never appears in argv.
token_header_file=""

err()  { printf 'install.sh: error: %s\n' "$*" >&2; }
info() { printf 'install.sh: %s\n' "$*"; }
die()  { err "$@"; exit 1; }

cleanup() {
  if [ -n "$work_dir" ] && [ -d "$work_dir" ]; then
    rm -rf "$work_dir" || true
  fi
  if [ -n "$staged_file" ]; then
    if [ -n "$sudo_cmd" ]; then
      $sudo_cmd rm -f "$staged_file" >/dev/null 2>&1 || true
    else
      rm -f "$staged_file" >/dev/null 2>&1 || true
    fi
  fi
  if [ -n "$token_header_file" ]; then
    rm -f "$token_header_file" >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

# Bearer-token handling (M1: keep the token out of argv — it would be
# world-readable via ps / /proc/<pid>/cmdline). If a token is set, create the
# mode-600 header file NOW, in the main shell: http_get calls that run inside
# command substitutions would otherwise create it in a subshell, where the
# variable (and thus the trap cleanup) would not reach the parent.
active_token="${GITHUB_TOKEN:-}"
[ -n "$active_token" ] || active_token="${GH_TOKEN:-}"
if [ -n "$active_token" ]; then
  token_header_file="$(mktemp "${TMPDIR:-/tmp}/cpt-auth-header.XXXXXX")" \
    || die "could not create a temp file for the auth header"
  chmod 600 "$token_header_file" || die "could not set mode 600 on the auth header temp file"
  printf 'Authorization: Bearer %s' "$active_token" > "$token_header_file"
fi

usage() {
  cat <<'EOF'
install.sh — install computer-power-tracker (Linux x64/arm64)

Usage:
  curl -fsSL <url>/install.sh | bash            # latest release
  curl -fsSL <url>/install.sh | bash -s -- <options>
  ./install.sh [options]                        # from a repo checkout

Options:
  --version <tag>   Install a specific release tag (e.g. v0.2.0); default: latest
  --prefix <dir>    Install directory (default: /usr/local/bin if writable,
                    else ~/.local/bin)
  --uninstall       Remove the installed binary (config is never touched)
  -h, --help        Show this help and exit

Environment (command-line flags take precedence):
  CPT_VERSION       Same as --version
  CPT_INSTALL_DIR   Same as --prefix
  GITHUB_TOKEN / GH_TOKEN   Optional GitHub auth token (private repos / rate
                    limits); anonymous access is the default.

Examples:
  # Install the latest release
  curl -fsSL https://github.com/fassnacht/computer-power-tracker/releases/latest/download/install.sh | bash

  # Install a pinned version
  curl -fsSL https://github.com/fassnacht/computer-power-tracker/releases/latest/download/install.sh | bash -s -- --version v0.2.0

  # Install into a custom directory
  ./install.sh --prefix "$HOME/.local/bin"

  # Uninstall (keeps your configuration)
  curl -fsSL https://github.com/fassnacht/computer-power-tracker/releases/latest/download/install.sh | bash -s -- --uninstall
EOF
}

# ---------------------------------------------------------------------------
# Argument parsing
# ---------------------------------------------------------------------------
version_opt=""
prefix_opt=""
uninstall=0

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version)
      [ "$#" -ge 2 ] || die "--version requires a tag argument, e.g. --version v0.2.0"
      [ -n "$2" ] || die "--version requires a non-empty tag, e.g. --version v0.2.0"
      version_opt="$2"
      shift 2
      ;;
    --prefix)
      [ "$#" -ge 2 ] || die "--prefix requires a directory argument"
      [ -n "$2" ] || die "--prefix requires a non-empty directory"
      prefix_opt="$2"
      shift 2
      ;;
    --uninstall)
      uninstall=1
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      usage >&2
      die "unknown option: $1"
      ;;
  esac
done

# ---------------------------------------------------------------------------
# HTTP fetch: curl preferred, wget as fallback. Optional bearer token via
# GITHUB_TOKEN / GH_TOKEN (only needed for private repos / API rate limits).
#
# Token handling: the token is NEVER passed as a command-line argument (it
# would be world-readable via ps / /proc/<pid>/cmdline). It goes into a
# mode-600 temp file that curl reads via `-H @file` (needs curl >= 7.55);
# the file is removed by the EXIT trap. wget is NOT used for authenticated
# requests: it resends custom headers across redirects (which could leak the
# token to the CDN host) and has no netrc support — so with a token set and
# no curl available, we fail with a clear error instead.
# Usage: http_get <url> <destination> [accept_header]   ("-" = stdout)
# ---------------------------------------------------------------------------
http_get() {
  url="$1"
  dest="$2"
  accept="${3:-}"

  # Build header options (bash 3.2-safe: empty arrays expand to nothing).
  # The auth header (if any) lives in the mode-600 file created at startup —
  # never as a command-line argument.
  curl_hdr=()
  if [ -n "$active_token" ]; then
    curl_hdr+=(-H "@$token_header_file")
  fi
  if [ -n "$accept" ]; then
    # Not sensitive — safe as a plain argument.
    curl_hdr+=(-H "Accept: $accept")
  fi

  if command -v curl >/dev/null 2>&1; then
    if [ "$dest" = "-" ]; then
      curl -fsSL ${curl_hdr[@]+"${curl_hdr[@]}"} "$url"
    else
      curl -fsSL ${curl_hdr[@]+"${curl_hdr[@]}"} -o "$dest" "$url"
    fi
  elif command -v wget >/dev/null 2>&1; then
    if [ -n "$active_token" ]; then
      die "GITHUB_TOKEN/GH_TOKEN is set but only wget is available — wget cannot send the token safely (it resends custom headers across redirects, which could leak it to the CDN host, and it has no netrc support). Install curl, or unset the token to download anonymously."
    fi
    if [ "$dest" = "-" ]; then
      wget -q -O - "$url"
    else
      wget -q -O "$dest" "$url"
    fi
  else
    die "neither curl nor wget is available — install one of them and re-run"
  fi
}

# ---------------------------------------------------------------------------
# Release asset download.
#
# Anonymous (public repos): plain github.com download URL.
# Authenticated (GITHUB_TOKEN / GH_TOKEN set, e.g. private repos or to avoid
# rate limits): resolve the asset id via the releases API, then download via
# the asset endpoint — the github.com URL does not accept bearer tokens.
# ---------------------------------------------------------------------------
tag_json_cache=""
download_asset() {
  asset="$1"
  dest="$2"

  if [ -z "$active_token" ]; then
    url="${DOWNLOAD_BASE}/${tag}/${asset}"
    info "downloading $url"
    http_get "$url" "$dest" || die "failed to download $url
  → check that release '$tag' exists and contains '$asset' (see ${RELEASES_PAGE})
  → for private repositories set GITHUB_TOKEN (or GH_TOKEN)"
    return 0
  fi

  if [ -z "$tag_json_cache" ]; then
    tag_json_cache="$(http_get "https://api.github.com/repos/${REPO}/releases/tags/${tag}" -)" \
      || die "could not fetch release info for '$tag' from the GitHub API — does release '$tag' exist? (see ${RELEASES_PAGE})"
  fi

  # Resolve the numeric asset id for $asset. GitHub's API pretty-prints the
  # JSON (one field per line, "id" before "name" within each asset object),
  # but commas/braces are normalized to newlines first so the parser also
  # copes with compact JSON. No jq dependency.
  asset_id="$(printf '%s\n' "$tag_json_cache" | tr ',{' '\n\n' | awk -v name="$asset" '
    /"id"[[:space:]]*:[[:space:]]*[0-9]+/ {
      match($0, /[0-9]+/)
      last = substr($0, RSTART, RLENGTH)
      next
    }
    index($0, "\"name\": \"" name "\"") || index($0, "\"name\":\"" name "\"") {
      if (last != "") { print last; exit }
    }
  ')"
  [ -n "$asset_id" ] || die "asset '$asset' not found in release '$tag' (see ${RELEASES_PAGE})"

  url="https://api.github.com/repos/${REPO}/releases/assets/${asset_id}"
  info "downloading $asset via the GitHub API (asset id ${asset_id})"
  http_get "$url" "$dest" "application/octet-stream" || die "failed to download '$asset' from release '$tag' via the GitHub API (see ${RELEASES_PAGE})"
}

# ---------------------------------------------------------------------------
# Platform detection (Linux only). Skipped when CPT_FORCE_RID is set (test).
# ---------------------------------------------------------------------------
rid=""
if [ -n "${CPT_FORCE_RID:-}" ]; then
  info "CPT_FORCE_RID='${CPT_FORCE_RID}' — bypassing platform detection (test-only override)"
  rid="$CPT_FORCE_RID"
else
  case "$(uname -s)" in
    Linux)
      ;;
    Darwin)
      err "macOS (Darwin) is not supported by this installer yet — macOS support is planned."
      err "Prebuilt binaries are listed on the releases page:"
      err "  ${RELEASES_PAGE}"
      exit 1
      ;;
    MINGW*|MSYS*|CYGWIN*|Windows_NT)
      err "Windows is not supported by this installer — download the .exe manually from:"
      err "  ${RELEASES_PAGE}"
      exit 1
      ;;
    *)
      err "unsupported operating system: $(uname -s) — this installer supports Linux only"
      err "  ${RELEASES_PAGE}"
      exit 1
      ;;
  esac

  case "$(uname -m)" in
    x86_64)
      rid="linux-x64"
      ;;
    aarch64|arm64)
      rid="linux-arm64"
      ;;
    *)
      err "unsupported CPU architecture: $(uname -m) — supported: x86_64, aarch64/arm64"
      exit 1
      ;;
  esac
fi

bin_name="${BIN_BASE}-${rid}"

# ---------------------------------------------------------------------------
# Uninstall: remove the installed binary; NEVER touch the user config.
# Handled before version resolution — uninstalling needs no network access.
# ---------------------------------------------------------------------------
run_uninstall() {
  # Candidate directories to look for the installed binary in.
  dirs=()
  if [ -n "$prefix_opt" ]; then
    dirs=("$prefix_opt")
  elif [ -n "${CPT_INSTALL_DIR:-}" ]; then
    dirs=("$CPT_INSTALL_DIR")
  else
    dirs=("/usr/local/bin" "${HOME}/.local/bin")
  fi

  target=""
  # The + idiom keeps the loop safe under bash 3.2 + set -u even if dirs
  # were ever empty.
  for d in ${dirs[@]+"${dirs[@]}"}; do
    if [ -e "$d/$bin_name" ] || [ -L "$d/$bin_name" ]; then
      target="$d/$bin_name"
      break
    fi
  done

  if [ -n "$target" ]; then
    if [ ! -w "$(dirname "$target")" ]; then
      command -v sudo >/dev/null 2>&1 || die "'$target' is not writable and sudo is unavailable — remove it manually"
      sudo_cmd="sudo"
      $sudo_cmd rm -f "$target" || die "could not remove $target"
    else
      rm -f "$target" || die "could not remove $target"
    fi
    info "removed $target"
  else
    info "no installed binary found (looked for $bin_name in: ${dirs[*]})"
  fi

  info "your configuration was NOT touched — remove it manually if you want:"
  info "  ${HOME}/.config/computer-power-tracker/config.yaml"
}

if [ "$uninstall" -eq 1 ]; then
  run_uninstall
  exit 0
fi

# ---------------------------------------------------------------------------
# Version resolution: --version flag > CPT_VERSION env > GitHub latest release.
# ---------------------------------------------------------------------------
tag="$version_opt"
if [ -z "$tag" ]; then
  tag="${CPT_VERSION:-}"
fi
if [ -z "$tag" ]; then
  info "resolving latest release from ${LATEST_API} ..."
  json="$(http_get "$LATEST_API" -)" || die "could not query the latest release from ${LATEST_API} — check your network / GitHub status
  → for private repositories set GITHUB_TOKEN (or GH_TOKEN)"
  # Parse "tag_name": "vX.Y.Z" without jq.
  tag="$(printf '%s\n' "$json" | awk -F'"' '/"tag_name"[[:space:]]*:/ { print $4; exit }')"
  [ -n "$tag" ] || die "could not parse tag_name from the latest-release API response"
  info "latest release: $tag"
fi

# Basic sanity: the tag ends up inside a URL path. (Empty tags are rejected
# at parse time or by the resolution steps above.)
case "$tag" in
  -*|*/*|*" "*|*$'\t'*)
    die "invalid version tag: '$tag' (expected e.g. v0.2.0)"
    ;;
esac

# ---------------------------------------------------------------------------
# Checksum verification (mandatory). Sums file format: "<hash>  <filename>"
# (sha256sum output; a leading "*" for binary mode is also tolerated).
# Hard-fails on a missing sums file, a missing entry, or a mismatch.
# ---------------------------------------------------------------------------
verify_checksum() {
  bin_path="$1"
  sums_path="$2"
  base="$(basename "$bin_path")"

  [ -s "$sums_path" ] || die "${SUMS_ASSET} is empty — cannot verify $base"

  expected="$(awk -v f="$base" '($2 == f || $2 == "*" f) { print $1; exit }' "$sums_path")"
  [ -n "$expected" ] || die "no checksum entry for '$base' in ${SUMS_ASSET} — refusing to install an unverified binary"

  case "$expected" in
    *[!0-9a-fA-F]*) die "malformed checksum entry for '$base' in ${SUMS_ASSET}" ;;
  esac
  [ "${#expected}" -eq 64 ] || die "malformed checksum entry for '$base' in ${SUMS_ASSET} (expected 64 hex chars)"
  # sha256sum prints lowercase — normalize so an uppercase-hex sums file
  # still compares correctly.
  expected="$(printf '%s' "$expected" | tr 'A-F' 'a-f')"

  if command -v sha256sum >/dev/null 2>&1; then
    actual="$(sha256sum "$bin_path" | awk '{print $1}')" || die "sha256sum failed on $bin_path"
  elif command -v shasum >/dev/null 2>&1; then
    actual="$(shasum -a 256 "$bin_path" | awk '{print $1}')" || die "shasum failed on $bin_path"
  else
    die "neither sha256sum nor shasum found — cannot verify the download"
  fi

  if [ "$actual" != "$expected" ]; then
    die "checksum MISMATCH for $base — the download is corrupt or tampered with; aborting
  expected: $expected
  actual:   $actual"
  fi

  info "checksum OK ($base): $actual"
}

# ---------------------------------------------------------------------------
# Install directory resolution:
#   --prefix > CPT_INSTALL_DIR > /usr/local/bin (writable, else sudo for
#   mkdir/move) > ~/.local/bin (with a PATH hint).
# ---------------------------------------------------------------------------
install_dir=""
resolve_install_dir() {
  sudo_cmd=""

  if [ -n "$prefix_opt" ]; then
    install_dir="$prefix_opt"
  elif [ -n "${CPT_INSTALL_DIR:-}" ]; then
    install_dir="$CPT_INSTALL_DIR"
  elif [ -d /usr/local/bin ] && [ -w /usr/local/bin ]; then
    install_dir="/usr/local/bin"
  else
    # No explicit directory and /usr/local/bin is not directly usable: try sudo
    # (non-interactive first, then an interactive prompt). sudo is only used
    # for creating the directory and moving the binary into place.
    if command -v sudo >/dev/null 2>&1; then
      if sudo -n true 2>/dev/null; then
        install_dir="/usr/local/bin"
        sudo_cmd="sudo"
        info "installing into /usr/local/bin via sudo (passwordless)"
      elif sudo -v 2>/dev/null; then
        install_dir="/usr/local/bin"
        sudo_cmd="sudo"
        info "installing into /usr/local/bin via sudo"
      else
        install_dir="${HOME}/.local/bin"
        info "/usr/local/bin is not writable and sudo is unavailable — falling back to $install_dir"
      fi
    else
      install_dir="${HOME}/.local/bin"
      info "/usr/local/bin is not writable and sudo is unavailable — falling back to $install_dir"
    fi
  fi

  # Make sure the chosen directory exists and is usable.
  if [ -n "$sudo_cmd" ]; then
    $sudo_cmd mkdir -p "$install_dir" || die "could not create $install_dir via sudo"
  else
    mkdir -p "$install_dir" 2>/dev/null || true
    if [ ! -d "$install_dir" ] || [ ! -w "$install_dir" ]; then
      die "install directory '$install_dir' is not writable — pick another --prefix / CPT_INSTALL_DIR, or free up access to it"
    fi
  fi
}

# ---------------------------------------------------------------------------
# Main install flow
# ---------------------------------------------------------------------------
info "installing $bin_name ($tag) for $rid"

# Work in a temp dir; cleaned up by the EXIT trap (also removes a staged file).
work_dir="$(mktemp -d "${TMPDIR:-/tmp}/cpt-install.XXXXXX")" || die "could not create a temp directory"
work_bin="$work_dir/$bin_name"
work_sums="$work_dir/$SUMS_ASSET"

download_asset "$bin_name" "$work_bin"
download_asset "$SUMS_ASSET" "$work_sums"

verify_checksum "$work_bin" "$work_sums"

# Resolve where to install (may prompt for sudo — after a successful download).
resolve_install_dir

final="$install_dir/$bin_name"

# Stage next to the final location, then mv into place: the rename is atomic
# on the same filesystem, and re-running simply replaces the old binary.
# mktemp creates the staged file exclusively with an unpredictable name —
# a pre-planted symlink in the directory cannot be written through.
if [ -n "$sudo_cmd" ]; then
  staged_file="$($sudo_cmd mktemp "$install_dir/.${bin_name}.tmp.XXXXXX")" \
    || die "could not create a staging file in $install_dir via sudo"
  $sudo_cmd cp "$work_bin" "$staged_file" || die "could not stage $staged_file via sudo"
  $sudo_cmd chmod 755 "$staged_file" || die "could not chmod $staged_file"
  $sudo_cmd mv -f "$staged_file" "$final" || die "could not move the binary into $final"
else
  staged_file="$(mktemp "$install_dir/.${bin_name}.tmp.XXXXXX")" \
    || die "could not create a staging file in $install_dir"
  cp "$work_bin" "$staged_file" || die "could not stage $staged_file"
  chmod 755 "$staged_file" || die "could not chmod $staged_file"
  mv -f "$staged_file" "$final" || die "could not move the binary into $final"
fi
staged_file=""  # moved successfully; nothing left for the trap to clean up

# PATH hint for the user-local fallback directory.
case ":${PATH:-}:" in
  *":$install_dir:"*)
    ;;
  *)
    info "note: $install_dir is not on your PATH — add it with:"
    info "  export PATH=\"$install_dir:\$PATH\""
    ;;
esac

info "installed $tag to $install_dir"
info "binary: $final"
