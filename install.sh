#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

SERVICE_NAME="quasar"
INSTALL_DIR=""
PACKAGED_INSTALL=false
CONFIGURATION="Release"
RUNTIME="linux-x64"
ENABLE_SERVICE=true
START_SERVICE=false
SKIP_BUILD=false
REPAIR_SUPERVISION=false
INSTALL_MODE="user"
INSTALL_RENICE_HELPER=false
INSTALL_DEPENDENCIES=false
MANAGED_RUNTIME=false
ASSUME_YES=false
RENICE_HELPER_PATH="/usr/local/bin/quasar-renice"
RUN_USER="${USER:-}"
RUN_USER_EXPLICIT=false
REQUIRED_DOTNET_MAJOR=10

usage() {
    cat <<EOF
Usage: ./install.sh [options]

Publishes Quasar and installs a systemd user service by default. Extracted
release installers install in place by default and keep Quasar state beside the
launcher. Next to the service it installs <service-name>-clusters.service, which
saves and stops the clusters on this PC at logout or shutdown.

For machine-wide service installation, pass --system and run with sudo.

The installer checks every prerequisite before it changes anything and lists all
missing ones together. A failed run ends with an ERROR block that repeats them.

If the required .NET 10 SDK/runtime is missing, the installer detects apt, dnf,
yum, pacman, or zypper, prints the exact install commands, and prompts before
running them. It never installs another major version: when the package manager
has no .NET 10 package, it says so and names the packages to install by hand. On
Debian 13, apt installs first add Microsoft's Debian 13 package feed. Packaged
installs need only the runtime, and the installer can download a pinned,
checksum-verified private copy from Microsoft into
<install-dir>/ManagedRuntime/Tools/DotNetRuntime instead. When an administrator later
installs a source-built UI plugin, Quasar prefers a suitable SDK on PATH and can
otherwise download a pinned private SDK into its managed data directory after
confirmation. The administrator can cancel and install the SDK manually instead.

Options:
  --install-dir <dir>       Install directory (default: extracted installer root; source installs use <run-user-home>/.local/share/Quasar)
  --service-name <name>     systemd service name (default: quasar)
  --user <user>             User to run Quasar as (system installs only; default: sudo caller)
  --user-service            Install a user systemd service (default)
  --system                  Install a system service under /etc/systemd/system
  --install-renice-helper   Build and install /usr/local/bin/quasar-renice as setuid root
  --install-dependencies    Install CA certificates, SteamCMD libraries, polkit and missing ICU using the system package manager
  --managed-runtime         Download a private .NET 10 runtime for Quasar when the system has none (release packages only)
  --configuration <name>    Build configuration (default: Release)
  --runtime <rid>           Publish runtime identifier (default: linux-x64)
  --no-enable               Do not enable the service at boot
  --start                   Restart/start the service after installing
  --repair-supervision      Repair supervisor wiring and update journal ownership; preserve installed files/config/data
  --no-build                Install from an existing publish directory
  --yes                     Run package install commands without confirmation; when they can't provide the .NET 10 runtime, download the private one
  -h, --help                Show this help
EOF
}

have() {
    command -v "$1" >/dev/null 2>&1
}

banner() {
    local red="" reset=""
    if [[ -t 2 && -z "${NO_COLOR:-}" ]]; then red=$'\033[1;31m'; reset=$'\033[0m'; fi
    {
        printf '\n%s%s\n%s%s\n' "$red" '======================================================================' "$1" "$reset"
        shift
        if (( $# )); then printf '%s\n' "$@"; fi
        printf '%s%s%s\n\n' "$red" '======================================================================' "$reset"
    } >&2
}

# Every failure ends here, so the reason is always the last thing on the screen and in the log.
FAILURE=()
INSTALL_STARTED=false
fail() {
    FAILURE=("$@")
    exit 1
}

finish() {
    local status=$? state="No Quasar files or services were changed."
    rm -rf -- "${PUBLISH_DIR:-}" "${PRIVATE_RUNTIME_STAGING:-}"
    (( status )) || return 0
    if [[ "$INSTALL_STARTED" == "true" ]]; then
        state="The installation stopped halfway. Fix the problem and run install.sh again."
    fi
    if (( ${#FAILURE[@]} == 0 )); then FAILURE=("A step failed with exit code $status. Its message is above."); fi
    banner "ERROR: QUASAR INSTALLATION FAILED" "${FAILURE[@]}" "" "$state"
}

privileged_prefix() {
    if [[ "${EUID}" -eq 0 ]]; then
        return
    fi

    if have sudo; then
        if [[ "$ASSUME_YES" == "true" ]]; then
            printf 'sudo -n '
        else
            printf 'sudo '
        fi
        return
    fi

    echo "sudo is required to install system packages or the renice helper." >&2
    exit 1
}

install_renice_helper() {
    local source_path="$SCRIPT_DIR/tools/quasar-renice.c"
    if [[ ! -f "$source_path" ]]; then
        source_path="$SCRIPT_DIR/quasar-renice.c"
    fi
    if [[ ! -f "$source_path" ]]; then
        fail "Renice helper source not found beside installer."
    fi
    if ! have cc; then
        fail "A C compiler (cc) is required to build the renice helper."
    fi

    local temp_binary
    temp_binary="$(mktemp /tmp/quasar-renice.XXXXXX)"
    cc -O2 -Wall -Wextra "$source_path" -o "$temp_binary"

    if [[ "${EUID}" -eq 0 ]]; then
        install -o root -g root -m 4755 "$temp_binary" "$RENICE_HELPER_PATH"
    else
        if ! have sudo; then
            rm -f "$temp_binary"
            fail "sudo is required to install the renice helper."
        fi
        sudo install -o root -g root -m 4755 "$temp_binary" "$RENICE_HELPER_PATH"
    fi
    rm -f "$temp_binary"
    echo "Installed setuid renice helper: $RENICE_HELPER_PATH"
}

normalize_version_component() {
    local value="${1:-0}"
    if [[ ! "$value" =~ ^[0-9]+$ ]]; then
        echo 0
        return
    fi
    if (( value > 65534 )); then
        value=$((value % 10000))
    fi
    echo "$value"
}

normalize_nuget_version() {
    local version="${1#v}"
    version="${version%%+*}"

    if [[ -z "$version" ]]; then
        echo "1.0.0"
        return
    fi

    if [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z][0-9A-Za-z.-]*)?$ ]]; then
        echo "$version"
        return
    fi

    local suffix="${version//[^0-9A-Za-z.-]/-}"
    suffix="${suffix#.}"
    suffix="${suffix#-}"
    if [[ -z "$suffix" ]]; then
        suffix="local"
    fi
    echo "1.0.0-${suffix}"
}

build_assembly_file_version() {
    local raw_version="${1#v}"
    raw_version="${raw_version%%-*}"
    raw_version="${raw_version%%+*}"

    if [[ ! "$raw_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?$ ]]; then
        echo "1.0.0"
        return
    fi

    IFS='.' read -r -a version_parts <<< "$raw_version"
    echo "$(normalize_version_component "${version_parts[0]}").$(normalize_version_component "${version_parts[1]}").$(normalize_version_component "${version_parts[2]}")"
}

resolve_build_version() {
    if [[ -n "${VERSION:-}" ]]; then
        echo "$VERSION"
        return
    fi

    git -C "$SCRIPT_DIR" describe --tags --exact-match 2>/dev/null \
        || git -C "$SCRIPT_DIR" rev-parse --short HEAD 2>/dev/null \
        || echo "1.0.0-local"
}

dotnet_has_sdk() {
    have dotnet \
        && dotnet --list-sdks 2>/dev/null \
        | grep -Eq "^$REQUIRED_DOTNET_MAJOR\."
}

dotnet_has_aspnet_runtime() {
    have dotnet || return 1
    local runtimes
    runtimes="$(dotnet --list-runtimes 2>/dev/null)" || return 1

    grep -Eq "^Microsoft\.NETCore\.App[[:space:]]+$REQUIRED_DOTNET_MAJOR\." <<< "$runtimes" \
        && grep -Eq "^Microsoft\.AspNetCore\.App[[:space:]]+$REQUIRED_DOTNET_MAJOR\." <<< "$runtimes"
}

# Quasar's PrivateDotNetRuntime reads the same folder and puts the newest complete copy on PATH and in
# DOTNET_ROOT for Magnetar and the cluster tools, so the service units need no extra settings.
private_runtime_dir() {
    printf '%s' "$INSTALL_DIR/ManagedRuntime/Tools/DotNetRuntime"
}

# Looks at the files only. The folder belongs to the service account, and a system install runs as root.
has_private_runtime() {
    local root core web
    for root in "$(private_runtime_dir)"/${1:-*}; do
        core=("$root/shared/Microsoft.NETCore.App/$REQUIRED_DOTNET_MAJOR."*)
        web=("$root/shared/Microsoft.AspNetCore.App/$REQUIRED_DOTNET_MAJOR."*)
        if [[ -x "$root/dotnet" && -d "${core[0]}" && -d "${web[0]}" ]]; then return 0; fi
    done
    return 1
}

# A release package needs the runtime. A source checkout runs dotnet publish, so it needs the SDK, and the
# private download can't stand in for that.
dotnet_ready() {
    if [[ "$SKIP_BUILD" == "false" ]]; then
        dotnet_has_sdk
    else
        dotnet_has_aspnet_runtime || has_private_runtime
    fi
}

dotnet_label() {
    if [[ "$SKIP_BUILD" == "false" ]]; then
        echo ".NET $REQUIRED_DOTNET_MAJOR SDK"
    else
        echo ".NET $REQUIRED_DOTNET_MAJOR ASP.NET Core runtime"
    fi
}

installed_dotnet_versions() {
    local found=""
    if ! have dotnet; then
        echo "no dotnet command on PATH"
        return
    fi
    if [[ "$SKIP_BUILD" == "false" ]]; then
        found="$(dotnet --list-sdks 2>/dev/null | awk '{ printf "%sSDK %s", sep, $1; sep = ", " }')" || true
    else
        found="$(dotnet --list-runtimes 2>/dev/null | awk '{ printf "%s%s %s", sep, $1, $2; sep = ", " }')" || true
    fi
    echo "found: ${found:-none}"
}

detect_package_manager() {
    if have apt-get; then echo apt; return; fi
    if have dnf; then echo dnf; return; fi
    if have yum; then echo yum; return; fi
    if have pacman; then echo pacman; return; fi
    if have zypper; then echo zypper; return; fi
    echo ""
}

is_debian_13() {
    [[ -r /etc/os-release ]] || return 1

    (
        # shellcheck disable=SC1091
        . /etc/os-release
        [[ "${ID:-}" == "debian" && "${VERSION_ID:-}" == "13" ]]
    )
}

pacman_version() {
    LC_ALL=C pacman -Si "$1" 2>/dev/null | awk -F ' *: *' '$1 == "Version" && !seen { print $2; seen = 1 }' || true
}

# Finds out what the package manager offers without installing anything. Sets:
#   DOTNET_PACKAGES       what this installer would install
#   DOTNET_HAND_PACKAGES  what to install by hand
#   DOTNET_PACKAGE_STATE  available, unknown (only the install can tell), none or unusable
#   DOTNET_PACKAGE_NOTE   why it isn't available
resolve_dotnet_packages() {
    local manager="$1" kind=runtime package output status
    if [[ "$SKIP_BUILD" == "false" ]]; then kind=sdk; fi
    DOTNET_PACKAGE_STATE=unknown
    DOTNET_PACKAGE_NOTE=""
    DOTNET_PACKAGES="aspnetcore-runtime-$REQUIRED_DOTNET_MAJOR.0"
    if [[ "$kind" == sdk ]]; then DOTNET_PACKAGES="dotnet-sdk-$REQUIRED_DOTNET_MAJOR.0"; fi
    DOTNET_HAND_PACKAGES="$DOTNET_PACKAGES"
    package="$DOTNET_PACKAGES"
    case "$manager" in
        apt)
            # Microsoft's feed is added first on Debian 13. Elsewhere the lists can be old or empty,
            # and the install refreshes them, so a missing package isn't final here.
            output="$(LC_ALL=C apt-cache policy "$package" 2>/dev/null)" || output=""
            if is_debian_13 || grep -Eq 'Candidate: [0-9]' <<< "$output"; then DOTNET_PACKAGE_STATE=available; fi
            ;;
        dnf|yum)
            status=0
            output="$(LC_ALL=C "$manager" -q list "$package" 2>&1 </dev/null)" || status=$?
            if (( status == 0 )); then
                DOTNET_PACKAGE_STATE=available
            elif grep -Eiq 'no matching packages' <<< "$output"; then
                DOTNET_PACKAGE_STATE=none
            fi
            ;;
        zypper)
            status=0
            zypper --non-interactive --quiet search --match-exact "$package" >/dev/null 2>&1 </dev/null || status=$?
            if (( status == 0 )); then DOTNET_PACKAGE_STATE=available; fi
            if (( status == 104 )); then DOTNET_PACKAGE_STATE=none; fi
            ;;
        pacman)
            # The plain packages follow the newest .NET. They only help while that is the required version;
            # afterwards the distribution keeps the older one under a versioned name.
            local names=(aspnet-runtime) name version plain=""
            if [[ "$kind" == sdk ]]; then names=(dotnet-sdk aspnet-runtime); fi
            DOTNET_PACKAGES=""
            DOTNET_HAND_PACKAGES="dotnet-runtime-$REQUIRED_DOTNET_MAJOR.0"
            if [[ "$kind" == sdk ]]; then DOTNET_HAND_PACKAGES="dotnet-sdk-$REQUIRED_DOTNET_MAJOR.0"; fi
            DOTNET_HAND_PACKAGES+=" aspnet-runtime-$REQUIRED_DOTNET_MAJOR.0"
            DOTNET_PACMAN_SYNC=-Sy
            if [[ -z "$(pacman_version pacman)" ]]; then
                # No package database yet. The versioned names can't bring in another major version.
                DOTNET_PACKAGES="${names[*]/%/-$REQUIRED_DOTNET_MAJOR.0}"
                return
            fi
            DOTNET_PACKAGE_STATE=available
            for name in "${names[@]}"; do
                version="$(pacman_version "$name")"
                if [[ -n "$(pacman_version "$name-$REQUIRED_DOTNET_MAJOR.0")" ]]; then
                    DOTNET_PACKAGES+=" $name-$REQUIRED_DOTNET_MAJOR.0"
                elif [[ "$version" =~ ^([0-9]+:)?$REQUIRED_DOTNET_MAJOR\. ]]; then
                    DOTNET_PACKAGES+=" $name"
                    # Refreshing the database first could turn this into the next major version.
                    DOTNET_PACMAN_SYNC=-S
                else
                    DOTNET_PACKAGE_STATE=none
                    plain+="${plain:+, }$name is ${version:-not available}"
                fi
            done
            DOTNET_PACKAGES="${DOTNET_PACKAGES# }"
            DOTNET_PACKAGE_NOTE="${plain:+ ($plain)}"
            ;;
        *)
            DOTNET_PACKAGE_STATE=unusable
            DOTNET_PACKAGE_NOTE="No supported package manager was found."
            ;;
    esac
    if [[ "$DOTNET_PACKAGE_STATE" == none ]]; then
        DOTNET_PACKAGE_NOTE="$manager has no .NET $REQUIRED_DOTNET_MAJOR package here$DOTNET_PACKAGE_NOTE. Another major version doesn't work, so nothing was installed."
    elif [[ "$DOTNET_PACKAGE_STATE" != unusable && "${EUID}" -ne 0 ]] && ! have sudo; then
        DOTNET_PACKAGE_STATE=unusable
        DOTNET_PACKAGE_NOTE="Installing packages needs root, and sudo is not available."
    fi
}

build_dotnet_install_commands() {
    local package_manager="$1"
    local packages="$2"

    DOTNET_INSTALL_COMMANDS=()
    local sudo_prefix
    sudo_prefix="$(privileged_prefix)"
    case "$package_manager" in
        apt)
            if is_debian_13; then
                DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}apt-get update")
                DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}apt-get install -y ca-certificates wget")
                DOTNET_INSTALL_COMMANDS+=("wget https://packages.microsoft.com/config/debian/13/packages-microsoft-prod.deb -O packages-microsoft-prod.deb")
                DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}dpkg -i packages-microsoft-prod.deb")
                DOTNET_INSTALL_COMMANDS+=("rm packages-microsoft-prod.deb")
                DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}apt-get update && ${sudo_prefix}apt-get install -y $packages")
            else
                DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}apt-get update")
                DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}apt-get install -y $packages")
            fi
            ;;
        dnf)
            DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}dnf install -y $packages")
            ;;
        yum)
            DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}yum install -y $packages")
            ;;
        pacman)
            DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}pacman $DOTNET_PACMAN_SYNC --needed --noconfirm $packages")
            ;;
        zypper)
            DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}zypper --non-interactive install $packages")
            ;;
    esac
    DOTNET_INSTALL_COMMANDS+=("${sudo_prefix}sh -c 'if ! command -v dotnet >/dev/null 2>&1; then for dotnet_path in /usr/share/dotnet/dotnet /usr/lib64/dotnet/dotnet /opt/dotnet/dotnet; do if [ -x \"\$dotnet_path\" ] && [ ! -e /usr/local/bin/dotnet ]; then mkdir -p /usr/local/bin && ln -s \"\$dotnet_path\" /usr/local/bin/dotnet; break; fi; done; fi'")
}

run_commands() {
    local command
    for command in "$@"; do
        echo "+ $command"
        bash -c "$command" || { echo "This command failed: $command" >&2; return 1; }
    done
    hash -r
}

# The private runtime is the same kind of pinned, checksum-verified download as the private SDK in
# QuasarManagedDotNetSdkService. Update the version and both SHA-512 values together from Microsoft's
# https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json (aspnetcore-runtime).
PRIVATE_RUNTIME_VERSION="10.0.16"
PRIVATE_RUNTIME_SHA512_X64="83b3fb5c730d118e3dfc23b3ec3bc52b3340bf793a73ed16c1e4d15fc8baf85ebe4b4d52f5ca2dc542dda67a55c060bc8911204ba2f3217d4b644b966cf1aa72"
PRIVATE_RUNTIME_SHA512_ARM64="8f7b6d3350e9c7387fa55dc8deb19c8a797462714d38343f016ef6c388cc78c38bc9fc5dfa5e317f2098dcd968a43dd1792dfdcdf25d29bd1587e6b1fbd3d0f6"
PRIVATE_RUNTIME_STAGING=""

private_runtime_offered() {
    [[ "$SKIP_BUILD" == "true" && "$(uname -m)" =~ ^(x86_64|aarch64)$ ]]
}

# Downloads and checks the runtime in a temporary folder. install_private_runtime moves it into place once
# the installation starts to change files.
stage_private_runtime() {
    local arch sha512 tool missing=()
    ! has_missing icu || fail "The private .NET runtime needs the ICU library, which is missing. Install it first: $(dependency_command)"
    [[ "$SKIP_BUILD" == "true" ]] || fail "--managed-runtime works with a release package only. A source checkout needs the .NET $REQUIRED_DOTNET_MAJOR SDK."
    case "$(uname -m)" in
        x86_64) arch=x64; sha512="$PRIVATE_RUNTIME_SHA512_X64" ;;
        aarch64) arch=arm64; sha512="$PRIVATE_RUNTIME_SHA512_ARM64" ;;
        *) fail "There is no private .NET runtime download for $(uname -m)." ;;
    esac
    for tool in tar gzip sha512sum; do have "$tool" || missing+=("$tool"); done
    have curl || have wget || missing+=("curl or wget")
    (( ${#missing[@]} == 0 )) || fail "Downloading the private .NET runtime needs: ${missing[*]}. Install that first."
    ! has_missing ca || fail "Downloading the private .NET runtime needs CA certificates. Install them first: $(dependency_command)"

    local name="aspnetcore-runtime-$PRIVATE_RUNTIME_VERSION-linux-$arch.tar.gz"
    local url="https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/$PRIVATE_RUNTIME_VERSION/$name"
    PRIVATE_RUNTIME_STAGING="$(mktemp -d /tmp/quasar-dotnet.XXXXXX)"
    local archive="$PRIVATE_RUNTIME_STAGING/$name" root="$PRIVATE_RUNTIME_STAGING/runtime" listed
    echo "Downloading the private .NET runtime $PRIVATE_RUNTIME_VERSION from $url..."
    if have curl; then
        curl --fail --location --proto '=https' --retry 3 --connect-timeout 30 --silent --show-error --output "$archive" "$url" \
            || fail "Could not download the private .NET runtime from $url."
    else
        wget -q -O "$archive" "$url" || fail "Could not download the private .NET runtime from $url."
    fi
    echo "$sha512  $archive" | sha512sum -c - >/dev/null 2>&1 \
        || fail "The downloaded .NET runtime failed SHA-512 verification and was deleted. Try again; if it repeats, something between this computer and Microsoft changes the download."
    mkdir -m 0755 "$root"
    tar -xzf "$archive" -C "$root" --no-same-owner || fail "Could not extract the private .NET runtime."
    rm -f -- "$archive"
    listed="$(DOTNET_ROOT='' "$root/dotnet" --list-runtimes 2>&1)" || listed="${listed:-no output}"
    if ! grep -Fq "Microsoft.NETCore.App $PRIVATE_RUNTIME_VERSION " <<< "$listed" \
        || ! grep -Fq "Microsoft.AspNetCore.App $PRIVATE_RUNTIME_VERSION " <<< "$listed"; then
        fail "The private .NET runtime does not work on this computer: $listed"
    fi
    echo "Verified the private .NET runtime $PRIVATE_RUNTIME_VERSION."
}

describe_runtime() {
    if dotnet_has_aspnet_runtime || ! has_private_runtime; then
        echo "the system's .NET $REQUIRED_DOTNET_MAJOR"
    else
        echo "private copy in $(private_runtime_dir); system updates don't cover it, rerun install.sh --managed-runtime to update it"
    fi
}

install_private_runtime() {
    [[ -n "$PRIVATE_RUNTIME_STAGING" ]] || return 0
    local target folder owner=()
    target="$(private_runtime_dir)/$PRIVATE_RUNTIME_VERSION"
    if [[ "${EUID}" -eq 0 ]]; then owner=(-o "$RUN_USER" -g "$RUN_GROUP"); fi
    for folder in "$INSTALL_DIR/ManagedRuntime" "$INSTALL_DIR/ManagedRuntime/Tools" "$(private_runtime_dir)"; do
        [[ -d "$folder" ]] || install -d -m 0755 "${owner[@]}" "$folder"
    done
    rm -rf -- "$target.new"
    cp -a -- "$PRIVATE_RUNTIME_STAGING/runtime" "$target.new"
    if [[ "${EUID}" -eq 0 ]]; then chown -R "$RUN_USER:$RUN_GROUP" "$target.new"; fi
    rm -rf -- "$target"
    mv -T -- "$target.new" "$target"
    echo "Installed the private .NET runtime $PRIVATE_RUNTIME_VERSION in $target."
}

# Package names for a list of missing prerequisites (ca lib32 polkit icu cc) with the detected manager.
dependency_packages() {
    local manager="$1" kind
    shift
    for kind in "$@"; do
        case "$manager:$kind" in
            *:ca) echo ca-certificates ;;
            apt:lib32) echo lib32gcc-s1 ;;
            dnf:lib32|yum:lib32) echo glibc.i686 libgcc.i686 ;;
            pacman:lib32) echo lib32-glibc lib32-gcc-libs ;;
            zypper:lib32) echo glibc-32bit libgcc_s1-32bit ;;
            apt:polkit) echo polkitd ;;
            *:polkit) echo polkit ;;
            # Debian and Ubuntu put the version in the package name. apt-get reads the pattern.
            apt:icu) echo "'^libicu[0-9]+$'" ;;
            pacman:icu) echo icu ;;
            *:icu) echo libicu ;;
            *:cc) echo gcc ;;
            *:curl) echo curl ;;
        esac
    done
}

# One line that installs the missing prerequisites, for the messages.
dependency_command() {
    local manager sudo="sudo " packages
    manager="$(detect_package_manager)"
    if [[ "${EUID}" -eq 0 ]]; then sudo=""; fi
    packages="$(dependency_packages "$manager" "${MISSING_KINDS[@]}" | tr '\n' ' ')"
    packages="${packages% }"
    case "$manager" in
        apt) echo "${sudo}apt-get update && ${sudo}apt-get install $packages" ;;
        dnf|yum) echo "$sudo$manager install $packages" ;;
        pacman) echo "${sudo}pacman -S --needed $packages" ;;
        zypper) echo "${sudo}zypper install $packages" ;;
        *) echo "install these with your distribution's package manager" ;;
    esac
}

install_download_dependencies() {
    local manager commands=() prefix packages kinds=(ca lib32 polkit "${MISSING_KINDS[@]}")
    # The private .NET runtime download may turn out to be needed.
    if [[ "$DOTNET_MISSING" == "true" ]] && ! have curl && ! have wget; then kinds+=(curl); fi
    manager="$(detect_package_manager)"
    if [[ -z "$manager" ]]; then
        (( ${#MISSING_KINDS[@]} )) || return 0
        fail "--install-dependencies found no supported package manager. Install these by hand:" "${MISSING_TEXT[@]}"
    fi
    prefix="$(privileged_prefix)"
    packages="$(dependency_packages "$manager" "${kinds[@]}" | awk '!seen[$0]++' | tr '\n' ' ')"
    packages="${packages% }"
    case "$manager" in
        apt) commands=("${prefix}apt-get update" "${prefix}apt-get install -y $packages") ;;
        dnf|yum) commands=("${prefix}$manager install -y $packages") ;;
        pacman) commands=("${prefix}pacman -S --needed --noconfirm $packages") ;;
        zypper) commands=("${prefix}zypper --non-interactive install $packages") ;;
    esac
    echo 'Required download and service authorization packages:'
    printf '  %s\n' "${commands[@]}"
    if [[ "$ASSUME_YES" != true ]]; then
        [[ -t 0 ]] || fail 'Use --yes to approve dependency installation in a non-interactive session.' "${MISSING_TEXT[@]}"
        local answer
        read -r -p 'Run these commands now? [y/N] ' answer
        [[ "$answer" =~ ^[Yy]([Ee][Ss])?$ ]] || fail 'Dependency installation cancelled.' "${MISSING_TEXT[@]}"
    fi
    run_commands "${commands[@]}" || fail 'The package manager could not install the prerequisites. Its message is above.' "${MISSING_TEXT[@]}"
}

has_icu() {
    [[ "${DOTNET_SYSTEM_GLOBALIZATION_INVARIANT:-}" =~ ^(1|true)$ ]] && return 0
    local cache
    cache="$(PATH="$PATH:/usr/sbin:/sbin" ldconfig -p 2>/dev/null)" || cache=""
    [[ "$cache" == *libicuuc.so.* ]] || compgen -G '/usr/lib*/libicuuc.so.*' >/dev/null || compgen -G '/usr/lib/*/libicuuc.so.*' >/dev/null
}

has_missing() {
    local kind
    for kind in "${MISSING_KINDS[@]}"; do if [[ "$kind" == "$1" ]]; then return 0; fi; done
    return 1
}

# Looks at every prerequisite and changes nothing. MISSING_KINDS can come from dependency_packages; .NET
# has its own path. MISSING_TEXT is the complete list for the user, MISSING_WARNINGS the part Quasar
# installs without.
check_prerequisites() {
    MISSING_KINDS=()
    MISSING_TEXT=()
    MISSING_WARNINGS=()
    DOTNET_MISSING=false
    if ! dotnet_ready; then
        DOTNET_MISSING=true
        MISSING_TEXT+=("  - $(dotnet_label) ($(installed_dotnet_versions))")
    fi
    if [[ "$INSTALL_MODE" == "system" && ! -d /etc/polkit-1/rules.d ]]; then
        MISSING_KINDS+=(polkit)
        MISSING_TEXT+=("  - polkit, which lets the updater restart the system service (/etc/polkit-1/rules.d is missing)")
    fi
    if ! has_icu; then
        MISSING_KINDS+=(icu)
        MISSING_TEXT+=("  - the ICU library, which Quasar needs to start (libicuuc.so is missing)")
    fi
    if [[ "$INSTALL_RENICE_HELPER" == "true" ]] && ! have cc; then
        MISSING_KINDS+=(cc)
        MISSING_TEXT+=("  - a C compiler for --install-renice-helper (no cc command on PATH)")
    fi
    # Quasar, Magnetar and SteamCMD download over HTTPS. SteamCMD's linux32/steamcmd is 32-bit
    # and exits 127 without the 32-bit loader. Without them Quasar can't download the Dedicated Server.
    if ! compgen -G '/etc/ssl/certs/*' >/dev/null; then
        MISSING_KINDS+=(ca)
        MISSING_WARNINGS+=("  - CA certificates for HTTPS downloads (nothing in /etc/ssl/certs)")
    fi
    if [[ ! -e /lib/ld-linux.so.2 ]]; then
        MISSING_KINDS+=(lib32)
        MISSING_WARNINGS+=("  - the 32-bit loader for SteamCMD (/lib/ld-linux.so.2 is missing)")
    fi
    MISSING_TEXT+=("${MISSING_WARNINGS[@]}")
}

warn_missing_downloads() {
    (( ${#MISSING_WARNINGS[@]} )) || return 0
    banner "WARNING: Quasar can't download or update the Dedicated Server on this computer. It lacks:" \
        "${MISSING_WARNINGS[@]}" "" "Install them before the first start: $(dependency_command)"
}

# What to do about .NET, for a run that can't or may not fix it.
dotnet_advice() {
    DOTNET_ADVICE=()
    if [[ "$DOTNET_PACKAGE_STATE" == none || "$DOTNET_PACKAGE_STATE" == unusable ]]; then
        DOTNET_ADVICE+=("$DOTNET_PACKAGE_NOTE")
    fi
    local manager feed=""
    manager="$(detect_package_manager)"
    if [[ "$DOTNET_PACKAGE_STATE" == none && "$manager" != pacman ]]; then
        feed=" (from Microsoft's package feed: https://learn.microsoft.com/dotnet/core/install/linux)"
    fi
    DOTNET_ADVICE+=("To get $(dotnet_label), do one of these and run install.sh again:"
        "  - install the package by hand: $DOTNET_HAND_PACKAGES$feed")
    if [[ "$DOTNET_PACKAGE_STATE" == available || "$DOTNET_PACKAGE_STATE" == unknown ]]; then
        DOTNET_ADVICE+=("  - add --yes, and install.sh installs $DOTNET_PACKAGES with $manager")
    fi
    if private_runtime_offered; then
        DOTNET_ADVICE+=("  - add --managed-runtime, and install.sh downloads a private copy for Quasar only")
    fi
    DOTNET_ADVICE+=("  - install it from https://dotnet.microsoft.com/download/dotnet/$REQUIRED_DOTNET_MAJOR.0")
}

# Tries the distribution's package, then offers the private runtime.
provide_dotnet() {
    local manager answer=n
    manager="$(detect_package_manager)"
    if [[ "$DOTNET_PACKAGE_STATE" == available || "$DOTNET_PACKAGE_STATE" == unknown ]]; then
        echo
        echo "Quasar can install $(dotnet_label) with the detected package manager: $manager"
        echo "Exact commands to run:"
        printf '  %s\n' "${DOTNET_INSTALL_COMMANDS[@]}"
        echo
        echo "These commands may add or update system packages. The final command only links dotnet onto PATH if the package manager did not."
        if [[ "$ASSUME_YES" == "true" ]]; then
            echo "Running commands without confirmation because --yes was passed."
            answer=y
        elif [[ ! -t 0 ]]; then
            fail "Non-interactive terminal; refusing automatic .NET installation." "" "Missing:" "${MISSING_TEXT[@]}" "" "${DOTNET_ADVICE[@]}"
        elif private_runtime_offered; then
            echo "Or answer m to download a private .NET runtime $PRIVATE_RUNTIME_VERSION for Quasar only, without system packages."
            read -r -p "Run these commands now? [y/m/N] " answer
        else
            read -r -p "Run these commands now? [y/N] " answer
        fi
        case "$answer" in
            y|Y|yes|YES|Yes) ;;
            m|M) if private_runtime_offered; then stage_private_runtime; return; fi ;;&
            *) fail "Cancelled: $(dotnet_label) is missing." "" "${DOTNET_ADVICE[@]}" ;;
        esac
        if run_commands "${DOTNET_INSTALL_COMMANDS[@]}" && dotnet_ready; then return; fi
        DOTNET_PACKAGE_STATE=none
        DOTNET_PACKAGE_NOTE="$manager did not provide $(dotnet_label) ($(installed_dotnet_versions))."
        dotnet_advice
    fi

    echo
    echo "$DOTNET_PACKAGE_NOTE"
    private_runtime_offered || fail "$(dotnet_label) is missing." "" "${DOTNET_ADVICE[@]}"
    if [[ "$ASSUME_YES" != "true" ]]; then
        [[ -t 0 ]] || fail "$(dotnet_label) is missing." "" "Missing:" "${MISSING_TEXT[@]}" "" "${DOTNET_ADVICE[@]}"
        echo "Quasar can download a private .NET runtime $PRIVATE_RUNTIME_VERSION from Microsoft into $(private_runtime_dir). Only Quasar uses it."
        read -r -p "Download it now? [y/N] " answer
        [[ "$answer" =~ ^[Yy]([Ee][Ss])?$ ]] || fail "Cancelled: $(dotnet_label) is missing." "" "${DOTNET_ADVICE[@]}"
    fi
    stage_private_runtime
}

ensure_prerequisites() {
    echo "Checking prerequisites..."
    check_prerequisites
    if (( ${#MISSING_TEXT[@]} )); then
        echo "Missing:"
        printf '%s\n' "${MISSING_TEXT[@]}"
    fi
    if [[ "$INSTALL_DEPENDENCIES" == true ]]; then
        install_download_dependencies
        check_prerequisites
    fi

    local blocking=() kind
    DOTNET_ADVICE=()
    if [[ "$DOTNET_MISSING" == "true" ]]; then
        resolve_dotnet_packages "$(detect_package_manager)"
        if [[ "$DOTNET_PACKAGE_STATE" == available || "$DOTNET_PACKAGE_STATE" == unknown ]]; then
            build_dotnet_install_commands "$(detect_package_manager)" "$DOTNET_PACKAGES"
        fi
        dotnet_advice
    fi
    for kind in "${MISSING_KINDS[@]}"; do
        case "$kind" in
            ca|lib32) ;;
            # The distribution's .NET packages bring ICU. The private runtime doesn't.
            icu) if [[ "$DOTNET_MISSING" == "false" || "$MANAGED_RUNTIME" == "true" \
                    || "$DOTNET_PACKAGE_STATE" == none || "$DOTNET_PACKAGE_STATE" == unusable ]]; then blocking+=("$kind"); fi ;;
            *) blocking+=("$kind") ;;
        esac
    done
    if (( ${#blocking[@]} )); then
        fail "This computer lacks:" "${MISSING_TEXT[@]}" "" \
            "Install the packages: $(dependency_command)" "or add --install-dependencies, and install.sh does it." \
            "${DOTNET_ADVICE[@]:+}" "${DOTNET_ADVICE[@]}"
    fi

    if [[ "$MANAGED_RUNTIME" == "true" ]]; then
        if dotnet_has_aspnet_runtime; then
            echo "The system has .NET $REQUIRED_DOTNET_MAJOR, which Quasar prefers; --managed-runtime downloads nothing."
        elif ! has_private_runtime "$PRIVATE_RUNTIME_VERSION"; then
            stage_private_runtime
        fi
    elif [[ "$DOTNET_MISSING" == "true" ]]; then
        provide_dotnet
        # A package can have brought ICU and CA certificates with it.
        check_prerequisites
        if has_missing icu; then
            fail "This computer lacks:" "${MISSING_TEXT[@]}" "" "Install the packages: $(dependency_command)"
        fi
    fi
    warn_missing_downloads
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --install-dir)
            INSTALL_DIR="${2:?Missing value for --install-dir}"
            shift 2
            ;;
        --service-name)
            SERVICE_NAME="${2:?Missing value for --service-name}"
            shift 2
            ;;
        --user)
            RUN_USER="${2:?Missing value for --user}"
            RUN_USER_EXPLICIT=true
            shift 2
            ;;
        --user-service)
            INSTALL_MODE="user"
            shift
            ;;
        --system|--system-service)
            INSTALL_MODE="system"
            if [[ "$RUN_USER_EXPLICIT" == "false" ]]; then
                if [[ -z "${SUDO_USER:-}" ]]; then
                    RUN_USER="${RUN_USER:-root}"
                else
                    RUN_USER="$SUDO_USER"
                fi
            fi
            shift
            ;;
        --install-renice-helper)
            INSTALL_RENICE_HELPER=true
            shift
            ;;
        --install-dependencies)
            INSTALL_DEPENDENCIES=true
            shift
            ;;
        --managed-runtime)
            MANAGED_RUNTIME=true
            shift
            ;;
        --configuration)
            CONFIGURATION="${2:?Missing value for --configuration}"
            shift 2
            ;;
        --runtime)
            RUNTIME="${2:?Missing value for --runtime}"
            shift 2
            ;;
        --no-enable)
            ENABLE_SERVICE=false
            shift
            ;;
        --start)
            START_SERVICE=true
            shift
            ;;
        --repair-supervision)
            REPAIR_SUPERVISION=true
            ENABLE_SERVICE=false
            shift
            ;;
        --no-build)
            SKIP_BUILD=true
            shift
            ;;
        --yes|-y)
            ASSUME_YES=true
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            usage >&2
            exit 2
            ;;
    esac
done

trap finish EXIT
[[ "$SERVICE_NAME" =~ ^[A-Za-z0-9_.@-]+$ ]] || fail "Invalid service name: $SERVICE_NAME"
if [[ -x "$SCRIPT_DIR/Quasar" && ! -f "$SCRIPT_DIR/Quasar/Quasar.csproj" ]]; then
    PACKAGED_INSTALL=true
fi

if [[ "$SKIP_BUILD" == "false" && "$PACKAGED_INSTALL" == "true" ]]; then
    SKIP_BUILD=true
fi

if [[ "$(uname -s)" != "Linux" ]]; then
    fail "install.sh currently supports Linux/systemd only."
fi

if [[ "$INSTALL_RENICE_HELPER" == "true" && "$SKIP_BUILD" == "true" && "$ENABLE_SERVICE" == "false" && "$START_SERVICE" == "false" ]]; then
    install_renice_helper
    exit 0
fi

if ! command -v systemctl >/dev/null 2>&1; then
    fail "systemctl not found; systemd install cannot continue."
fi

if [[ "$INSTALL_MODE" == "system" && "${EUID}" -ne 0 ]]; then
    fail "System service install needs root. Run: sudo ./install.sh --system"
fi

if [[ "$INSTALL_MODE" == "user" && "${EUID}" -eq 0 ]]; then
    fail "User service install is the default; run install.sh without sudo." \
        "For a machine-wide service, rerun with: sudo ./install.sh --system"
fi

if [[ "$INSTALL_MODE" == "user" && "$RUN_USER" != "${USER:-}" ]]; then
    fail "--user is only supported with --system installs."
fi

if [[ -z "$RUN_USER" ]] || ! id "$RUN_USER" >/dev/null 2>&1; then
    fail "Install user '$RUN_USER' does not exist. Pass --user <user>."
fi

RUN_GROUP="$(id -gn "$RUN_USER")"
RUN_HOME="$(getent passwd "$RUN_USER" | cut -d: -f6)"
if [[ -z "$RUN_HOME" ]]; then
    fail "Could not resolve home directory for '$RUN_USER'."
fi
if [[ -z "$INSTALL_DIR" ]]; then
    if [[ "$PACKAGED_INSTALL" == "true" ]]; then
        INSTALL_DIR="$SCRIPT_DIR"
    else
        INSTALL_DIR="$RUN_HOME/.local/share/Quasar"
    fi
fi
INSTALL_DIR="$(realpath -m "$INSTALL_DIR")"
[[ "$INSTALL_DIR" != *$'\n'* && "$INSTALL_DIR" != *$'\r'* ]] || fail "Install path cannot contain line breaks"

case "$INSTALL_DIR" in
    ""|"/"|"/bin"|"/boot"|"/dev"|"/etc"|"/home"|"/lib"|"/lib64"|"/proc"|"/root"|"/run"|"/sbin"|"/sys"|"/tmp"|"/usr"|"/var")
        fail "Refusing unsafe install directory: $INSTALL_DIR"
        ;;
esac

ensure_prerequisites

CLUSTERS_UNIT="${SERVICE_NAME}-clusters.service"

systemd_value() {
    local value="$1"
    value="${value//\\/\\\\}"
    value="${value//\"/\\\"}"
    value="${value//%/%%}"
    printf '%s' "$value"
}

write_service_unit() {
    local unit_install unit_metadata
    unit_install="$(systemd_value "$INSTALL_DIR")"
    local scope_dir main_account updater_account updater_user metadata_path
    if [[ "$INSTALL_MODE" == "system" ]]; then
        scope_dir=/etc/systemd/system
        main_account="User=$RUN_USER
Group=$RUN_GROUP"
        updater_account="User=$RUN_USER
Group=$RUN_GROUP"
        updater_user="$RUN_USER"
        metadata_path="/etc/quasar/$SERVICE_NAME.json"
        install -d -m 0755 /etc/quasar
        if [[ ! -d /etc/polkit-1/rules.d ]]; then
            fail "System updater control needs polkit. Install polkit, then rerun repair-supervision."
        fi
        [[ "$SERVICE_NAME" =~ ^[A-Za-z0-9_.@-]+$ && "$RUN_USER" =~ ^[A-Za-z0-9_.@-]+$ ]] || fail "Unsupported service/account name"
        cat > "/etc/polkit-1/rules.d/60-quasar-$SERVICE_NAME.rules" <<EOF
polkit.addRule(function(action, subject) {
    if (action.id == "org.freedesktop.systemd1.manage-units" && subject.user == "$RUN_USER" &&
        action.lookup("unit") == "$SERVICE_NAME.service" &&
        ["start", "stop", "restart"].indexOf(action.lookup("verb")) >= 0) return polkit.Result.YES;
});
EOF
        chmod 0644 "/etc/polkit-1/rules.d/60-quasar-$SERVICE_NAME.rules"
    else
        scope_dir="$RUN_HOME/.config/systemd/user"
        main_account=""
        updater_account=""
        updater_user="$RUN_USER"
        metadata_path="$INSTALL_DIR/service-installation.json"
        install -d -m 0755 "$scope_dir"
    fi
    unit_metadata="$(systemd_value "$metadata_path")"
    # SE-2302: Quasar's temp folder and .NET's single-file extraction, on disk. /tmp can be tmpfs, and world
    # imports, restores and cluster prepares stage gigabytes there.
    local temporary
    for temporary in "$INSTALL_DIR/tmp" "$INSTALL_DIR/.net"; do
        install -d -m 0700 "$temporary"
        if [[ "$INSTALL_MODE" == "system" ]]; then chown "$RUN_USER:$RUN_GROUP" "$temporary"; fi
    done
    local user_flag=()
    if [[ "$INSTALL_MODE" == "user" ]]; then user_flag=(--user-service); fi
    "$INSTALL_DIR/Updater/Quasar.Updater" configure --install-dir "$INSTALL_DIR" --data-dir "$INSTALL_DIR" \
        --metadata "$metadata_path" --main-service "$SERVICE_NAME.service" --updater-service "$SERVICE_NAME-updater.service" \
        --account "$RUN_USER" --updater-account "$updater_user" "${user_flag[@]}"
    if [[ "$INSTALL_MODE" == "system" ]]; then
        chown "$RUN_USER:$RUN_GROUP" "$metadata_path" "$INSTALL_DIR/service-installation.json"
        chmod 0600 "$metadata_path" "$INSTALL_DIR/service-installation.json"
        # configure runs as root and can publish an owner-only journal during legacy migration.
        # Also fix journals left by an earlier installer without changing their mode or contents.
        local updates="$INSTALL_DIR/Updates"
        if [[ ! -L "$updates" && -f "$updates/operation.json" && ! -L "$updates/operation.json" ]]; then
            chown -h --from=+0 -- "$RUN_USER:$RUN_GROUP" "$updates/operation.json"
        fi
    fi
    cat > "$scope_dir/$SERVICE_NAME.service" <<EOF
[Unit]
Description=Quasar Space Engineers supervisor
Wants=network-online.target $SERVICE_NAME-updater.service
After=network-online.target

[Service]
Type=simple
$main_account
WorkingDirectory=$unit_install
ExecStart=/usr/bin/env "$unit_install/Quasar" serve --service
Restart=on-failure
RestartSec=5
KillMode=process
TimeoutStopSec=120
Environment="QUASAR_INSTALL_DIR=$unit_install"
Environment="QUASAR_HOST_STOP_UNIT=$scope_dir/$CLUSTERS_UNIT"
Environment="QUASAR_CONSOLE_LOGGING=true"
$([[ "$INSTALL_DIR" == *%* ]] && echo "# TMPDIR stays the default: .NET crashes at startup on a '%' in it" || echo "Environment=\"TMPDIR=$unit_install/tmp\"")
Environment="DOTNET_BUNDLE_EXTRACT_BASE_DIR=$unit_install/.net"
StandardOutput=journal
StandardError=journal

[Install]
WantedBy=$([[ "$INSTALL_MODE" == "system" ]] && echo multi-user.target || echo default.target)
EOF
    cat > "$scope_dir/$SERVICE_NAME-updater.service" <<EOF
[Unit]
Description=Quasar application updater
Wants=network-online.target
After=network-online.target

[Service]
Type=simple
$updater_account
WorkingDirectory=$unit_install
ExecStart=/usr/bin/env "$unit_install/Updater/Quasar.Updater" --installation "$unit_metadata"
Restart=on-failure
RestartSec=5
TimeoutStopSec=120

[Install]
WantedBy=$([[ "$INSTALL_MODE" == "system" ]] && echo multi-user.target || echo default.target)
EOF
    write_clusters_unit "$scope_dir/$CLUSTERS_UNIT" "$([[ "$INSTALL_MODE" == "system" ]] && echo multi-user.target || echo default.target)" "$main_account"
    write_needrestart_override
    if [[ "$INSTALL_MODE" == "system" ]]; then systemctl daemon-reload; else systemctl --user daemon-reload; fi
}

# needrestart (Debian, Ubuntu) restarts services after library upgrades, and unattended-upgrades
# runs it daily. It restarted Quasar several times within seconds, each stop arriving mid-startup,
# until systemd's start limit left Quasar down. Keep Quasar's units out of it; restart Quasar in a
# maintenance window instead. The clusters run on in the Host either way (KillMode=process).
write_needrestart_override() {
    [[ "$INSTALL_MODE" == "system" && -d /etc/needrestart ]] || return 0
    local path="/etc/needrestart/conf.d/50-quasar-$SERVICE_NAME.conf"
    echo "Writing $path..."
    install -d -m 0755 /etc/needrestart/conf.d
    cat > "$path" <<EOF
# Written by the Quasar installer: needrestart lists these units but does not restart them.
\$nrconf{override_rc}{qr(^\Q$SERVICE_NAME\E(-updater|-clusters)?\.service\$)} = 0;
EOF
}

# Quasar runs the local Host executor itself, and a Quasar stop or restart leaves its running
# clusters alone. This unit saves and stops them at logout or shutdown instead: systemd stops
# it before Quasar's service, while the Host still runs. Keep TimeoutStopSec in sync with
# HostShutdown.StopTimeoutSeconds in Quasar.Host.
write_clusters_unit() {
    local path="$1" wanted_by="$2" account="$3" unit_install
    unit_install="$(systemd_value "$INSTALL_DIR")"
    echo "Writing $path..."
    cat > "$path" <<EOF
[Unit]
Description=Save and stop the clusters on this PC at logout or shutdown ($SERVICE_NAME)
After=$SERVICE_NAME.service

[Service]
Type=oneshot
RemainAfterExit=yes
${account:+$account
}ExecStart=/bin/true
ExecStop=/bin/sh -c 'test ! -x "\$1" || exec "\$1"' sh "$unit_install/LocalHost/stop-clusters"
TimeoutStopSec=110

[Install]
WantedBy=$wanted_by
EOF
}

enable_service() {
    if [[ "$INSTALL_MODE" == "system" ]]; then
        systemctl enable "$SERVICE_NAME.service" "$SERVICE_NAME-updater.service"
        systemctl enable --now "$CLUSTERS_UNIT"
    else
        systemctl --user enable "$SERVICE_NAME.service" "$SERVICE_NAME-updater.service"
        systemctl --user enable --now "$CLUSTERS_UNIT"
    fi
}

restart_service() {
    if [[ "$INSTALL_MODE" == "system" ]]; then
        systemctl restart "$SERVICE_NAME-updater.service"
        systemctl restart "$SERVICE_NAME.service"
    else
        systemctl --user restart "$SERVICE_NAME-updater.service"
        systemctl --user restart "$SERVICE_NAME.service"
    fi
}

copy_if_different() {
    local source="$1"
    local destination="$2"
    if [[ ! -f "$source" ]]; then
        return
    fi

    if [[ "$(realpath -m "$source")" == "$(realpath -m "$destination")" ]]; then
        return
    fi

    cp -a "$source" "$destination"
}

publish_quasar() {
    local build_version="$1"
    local nuget_version="$2"
    local assembly_file_version="$3"
    local publish_project="$SCRIPT_DIR/Quasar/Quasar.csproj"

    if [[ "${EUID}" -eq 0 && "$RUN_USER" != "root" ]]; then
        chown "$RUN_USER:$RUN_GROUP" "$PUBLISH_DIR"
        if have runuser; then
            runuser -u "$RUN_USER" -- \
                env HOME="$RUN_HOME" \
                dotnet publish "$publish_project" \
                    -c "$CONFIGURATION" \
                    -r "$RUNTIME" -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
                    -p:Version="$nuget_version" \
                    -p:AssemblyVersion="$assembly_file_version" \
                    -p:FileVersion="$assembly_file_version" \
                    -p:InformationalVersion="$build_version" \
                    -o "$PUBLISH_DIR" \
                    -v minimal
            return
        fi

        sudo -u "$RUN_USER" \
            env HOME="$RUN_HOME" \
            dotnet publish "$publish_project" \
                -c "$CONFIGURATION" \
                -r "$RUNTIME" -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
                -p:Version="$nuget_version" \
                -p:AssemblyVersion="$assembly_file_version" \
                -p:FileVersion="$assembly_file_version" \
                -p:InformationalVersion="$build_version" \
                -o "$PUBLISH_DIR" \
                -v minimal
        return
    fi

    env HOME="$RUN_HOME" \
        dotnet publish "$publish_project" \
            -c "$CONFIGURATION" \
            -r "$RUNTIME" -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
            -p:Version="$nuget_version" \
            -p:AssemblyVersion="$assembly_file_version" \
            -p:FileVersion="$assembly_file_version" \
            -p:InformationalVersion="$build_version" \
            -o "$PUBLISH_DIR" \
            -v minimal
}

if [[ "$REPAIR_SUPERVISION" == "true" && "$INSTALL_MODE" == "system" && "$RUN_USER_EXPLICIT" == "false" ]]; then
    previous_user="$(systemctl show "$SERVICE_NAME.service" --property=User --value)"
    if [[ -n "$previous_user" ]]; then
        fail "Repairing a system service requires --user $previous_user to preserve its execution account."
    fi
fi

# Repair mode migrates native supervision without replacing binaries or user data.
if [[ "$REPAIR_SUPERVISION" == "true" ]]; then
    [[ -x "$INSTALL_DIR/Quasar" && -x "$INSTALL_DIR/Updater/Quasar.Updater" && -f "$INSTALL_DIR/launcher-files.txt" ]] || fail "Replace the complete current package before repairing native services."
    INSTALL_STARTED=true
    install_private_runtime
    write_service_unit
    if [[ "$START_SERVICE" == "true" ]]; then restart_service; fi
    echo "Native services repaired; application configuration and data retained."
    exit 0
fi

PUBLISH_DIR="$(mktemp -d /tmp/quasar-publish.XXXXXX)"

if [[ "$SKIP_BUILD" == "true" ]]; then
    if [[ -x "$SCRIPT_DIR/Quasar" ]]; then
        SOURCE_DIR="$SCRIPT_DIR"
    else
        SOURCE_DIR="$SCRIPT_DIR/Quasar.Bootstrap/bin/$CONFIGURATION/net10.0/$RUNTIME/publish"
    fi
    if [[ ! -x "$SOURCE_DIR/Quasar" ]]; then
        fail "Existing publish output not found: $SOURCE_DIR"
    fi
    if [[ "$(realpath -m "$SOURCE_DIR")" == "$INSTALL_DIR" ]]; then
        if [[ ! -f "$SOURCE_DIR/launcher-files.txt" ]]; then fail "Use the complete current platform package."; fi
        while IFS= read -r source_entry; do
            [[ "$source_entry" != /* && "/$source_entry/" != */../* ]] || fail "Use the complete current platform package: launcher-files.txt names a path outside it."
            mkdir -p "$PUBLISH_DIR/$(dirname "$source_entry")"
            cp -a -- "$SOURCE_DIR/$source_entry" "$PUBLISH_DIR/$source_entry"
        done < "$SOURCE_DIR/launcher-files.txt"
        cp -a "$SOURCE_DIR/Updater" "$SOURCE_DIR/launcher-files.txt" "$PUBLISH_DIR/"
        if [[ -f "$SOURCE_DIR/appsettings.json" ]]; then cp -a "$SOURCE_DIR/appsettings.json" "$PUBLISH_DIR/"; fi
    else
        find "$SOURCE_DIR" -mindepth 1 -maxdepth 1 \
            ! -name "quasar-*.tar.gz" \
            ! -name "quasar-*.zip" \
            -exec cp -a -- {} "$PUBLISH_DIR/" \;
    fi
else
    BUILD_VERSION="$(resolve_build_version)"
    NUGET_VERSION="$(normalize_nuget_version "$BUILD_VERSION")"
    ASSEMBLY_FILE_VERSION="$(build_assembly_file_version "$BUILD_VERSION")"
    echo "Publishing Quasar ($CONFIGURATION, $RUNTIME, version $NUGET_VERSION)..."
    publish_quasar "$BUILD_VERSION" "$NUGET_VERSION" "$ASSEMBLY_FILE_VERSION"
fi

if [[ "$SKIP_BUILD" != "true" ]]; then
    for component in Quasar.Updater Quasar.Host; do
        component_dir=Updater
        if [[ "$component" == Quasar.Host ]]; then component_dir=Host; fi
        dotnet publish "$SCRIPT_DIR/$component/$component.csproj" -c "$CONFIGURATION" -r "$RUNTIME" \
            -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
            -p:Version="$NUGET_VERSION" -o "$PUBLISH_DIR/$component_dir" -v minimal
    done
fi
if [[ "$SKIP_BUILD" != true ]]; then
    release_version="$("$PUBLISH_DIR/Quasar" --version)"
    printf '{"version":"%s","updaterProtocol":1}\n' "$release_version" > "$PUBLISH_DIR/release.json"
fi
[[ -x "$PUBLISH_DIR/Updater/Quasar.Updater" ]] || fail "Use a complete unified package containing Updater/Quasar.Updater."
"$PUBLISH_DIR/Updater/Quasar.Updater" check-stopped --root "$INSTALL_DIR" --data-dir "$INSTALL_DIR"
echo "Installing Quasar to $INSTALL_DIR..."
INSTALL_STARTED=true
if [[ "${EUID}" -eq 0 ]]; then
    install -d -m 0755 -o "$RUN_USER" -g "$RUN_GROUP" "$INSTALL_DIR"
else
    install -d -m 0755 "$INSTALL_DIR"
fi
if [[ -f "$INSTALL_DIR/appsettings.json" ]]; then
    rm -f -- "$PUBLISH_DIR/appsettings.json"
fi
cp -a "$PUBLISH_DIR/." "$INSTALL_DIR/"
install_private_runtime
# Updaters before this release kept their private package copy in .update-cache. With both
# services stopped nothing reads it: recovery restores from Updates/LauncherTransaction and the
# updater copies a package to Updates/Package again when it applies one.
if [[ -d "$INSTALL_DIR/.update-cache" && ! -L "$INSTALL_DIR/.update-cache" ]]; then
    rm -rf -- "$INSTALL_DIR/.update-cache" || echo "Could not remove $INSTALL_DIR/.update-cache; the updater service removes it when it starts." >&2
fi
copy_if_different "$SCRIPT_DIR/install.sh" "$INSTALL_DIR/install.sh"
copy_if_different "$SCRIPT_DIR/uninstall.sh" "$INSTALL_DIR/uninstall.sh"
if [[ -f "$SCRIPT_DIR/tools/quasar-renice.c" ]]; then
    copy_if_different "$SCRIPT_DIR/tools/quasar-renice.c" "$INSTALL_DIR/quasar-renice.c"
elif [[ -f "$SCRIPT_DIR/quasar-renice.c" ]]; then
    copy_if_different "$SCRIPT_DIR/quasar-renice.c" "$INSTALL_DIR/quasar-renice.c"
fi
# Track the complete application tree, excluding updater, defaults and mutable data.
if [[ ! -f "$PUBLISH_DIR/launcher-files.txt" ]]; then
    (cd "$PUBLISH_DIR"; find . -type f ! -path './Updater/*' ! -name appsettings.json ! -name service-installation.json ! -name launcher-files.txt -printf '%P\n' | LC_ALL=C sort) > "$INSTALL_DIR/launcher-files.txt"
fi
if [[ "${EUID}" -eq 0 ]]; then
    chown -R "$RUN_USER:$RUN_GROUP" "$INSTALL_DIR"
fi
chmod +x "$INSTALL_DIR/Quasar"
if [[ -f "$INSTALL_DIR/install.sh" ]]; then
    chmod +x "$INSTALL_DIR/install.sh"
fi
if [[ -f "$INSTALL_DIR/uninstall.sh" ]]; then
    chmod +x "$INSTALL_DIR/uninstall.sh"
fi
if [[ -f "$INSTALL_DIR/WebService/Quasar" ]]; then
    chmod +x "$INSTALL_DIR/WebService/Quasar"
fi

if [[ "$INSTALL_RENICE_HELPER" == "true" ]]; then
    install_renice_helper
fi

write_service_unit

if [[ "$ENABLE_SERVICE" == "true" ]]; then
    enable_service
fi

if [[ "$START_SERVICE" == "true" ]]; then
    restart_service
fi

cat <<EOF
Installed Quasar.

Service:     $SERVICE_NAME.service ($INSTALL_MODE)
Clusters:    $CLUSTERS_UNIT saves the clusters on this PC at logout or shutdown
Install dir: $INSTALL_DIR
Run user:    $RUN_USER
.NET:        $(describe_runtime)

Post-install setup (after starting Quasar):
  Open http://localhost:8080/setup (use your configured Quasar port).
  From another machine, use a trusted private LAN or an SSH tunnel:
    ssh -L 8080:127.0.0.1:8080 <user>@<quasar-host>
  Set the first administrator, then choose Self-deploy or Use hosted panel.
  Self-deploy opens Security for proxy/domain/certificate settings.
  Nebula confirms Steam enrollment and any billing; wait for hosted readiness.
  Resume cancelled or failed setup at /setup. Completed setup is saved.
  Reopen later with Security > Manage access setup.

Renice helper:
  $RENICE_HELPER_PATH
  Install when needed: $INSTALL_DIR/install.sh --install-renice-helper --no-build --no-enable

UI plugin SDK:
  No SDK is downloaded by this installer for packaged installs. When an admin
  first installs a source-built UI plugin, Quasar uses a .NET 10 SDK on PATH or
  offers a confirmed private download into
  $INSTALL_DIR/ManagedRuntime/Tools/DotNetSdk.
  The admin can cancel and install .NET 10 with the system package manager.

Start/restart when ready:
EOF
if [[ "$INSTALL_MODE" == "system" ]]; then
    echo "  sudo systemctl restart $SERVICE_NAME.service"
else
    echo "  systemctl --user restart $SERVICE_NAME.service"
    echo
    echo "To run the user service before login, enable linger once:"
    echo "  sudo loginctl enable-linger $RUN_USER"
fi
echo
echo "UI Shutdown Quasar drains the worker; run the restart command above to bring it back."
warn_missing_downloads
