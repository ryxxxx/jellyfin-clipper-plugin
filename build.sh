#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_FILE="Jellyfin.Plugin.Clipper/Jellyfin.Plugin.Clipper.csproj"
PLUGIN_GUID="7e4c9a12-5b8d-4f63-9c2a-8f31d4e6b709"
TARGET_ABI="12.4.0.0"

USE_DOCKER=0
RUN_TESTS=1
VERSION=""

usage() {
    cat <<EOF
Usage: ./build.sh [options]

Options:
  --version <X.Y.Z.W>   Override plugin version (default: read from .csproj)
  --docker              Build inside mcr.microsoft.com/dotnet/sdk:10.0 container
  --skip-tests          Skip running unit tests
  -h, --help            Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --version)
            VERSION="${2:-}"
            shift 2
            ;;
        --docker)
            USE_DOCKER=1
            shift
            ;;
        --skip-tests)
            RUN_TESTS=0
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            usage >&2
            exit 1
            ;;
    esac
done

cd "$SCRIPT_DIR"

if [[ -z "$VERSION" ]]; then
    VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$PROJECT_FILE" | head -n 1 | tr -d '[:space:]')"
fi

if [[ -z "$VERSION" ]]; then
    VERSION="1.0.0.0"
fi

# Normalize 3-part semver (e.g. 1.0.0) to 4-part Jellyfin version (1.0.0.0)
DOT_COUNT="$(awk -F. '{print NF-1}' <<< "$VERSION")"
if [[ "$DOT_COUNT" -eq 2 ]]; then
    VERSION="${VERSION}.0"
fi

has_dotnet_10() {
    if ! command -v dotnet >/dev/null 2>&1; then
        return 1
    fi
    dotnet --list-sdks 2>/dev/null | grep -q '^10\.'
}

if [[ "$USE_DOCKER" -eq 0 ]] && ! has_dotnet_10; then
    echo "Local .NET 10 SDK not found; falling back to Docker (mcr.microsoft.com/dotnet/sdk:10.0)..."
    USE_DOCKER=1
fi

BUILD_OUT_REL="Jellyfin.Plugin.Clipper/bin/Release/net10.0"

if [[ "$USE_DOCKER" -eq 1 ]]; then
    if ! command -v docker >/dev/null 2>&1; then
        echo "Error: Neither .NET 10 SDK nor Docker is available." >&2
        exit 1
    fi

    echo "Building Jellyfin.Plugin.Clipper v${VERSION} using Docker (mcr.microsoft.com/dotnet/sdk:10.0)..."
    DOCKER_CMD="dotnet build Jellyfin.Plugin.Clipper.sln -c Release -p:Version=${VERSION} -p:AssemblyVersion=${VERSION} -p:FileVersion=${VERSION}"
    if [[ "$RUN_TESTS" -eq 1 ]]; then
        DOCKER_CMD="${DOCKER_CMD} && dotnet test Jellyfin.Plugin.Clipper.sln -c Release --no-build"
    fi

    docker run --rm \
        -v "${SCRIPT_DIR}:/src" \
        -w /src \
        mcr.microsoft.com/dotnet/sdk:10.0 \
        bash -lc "${DOCKER_CMD}"
else
    echo "Building Jellyfin.Plugin.Clipper v${VERSION} using local dotnet SDK..."
    dotnet build Jellyfin.Plugin.Clipper.sln \
        -c Release \
        -p:Version="${VERSION}" \
        -p:AssemblyVersion="${VERSION}" \
        -p:FileVersion="${VERSION}"

    if [[ "$RUN_TESTS" -eq 1 ]]; then
        dotnet test Jellyfin.Plugin.Clipper.sln -c Release --no-build
    fi
fi

DLL_PATH="${BUILD_OUT_REL}/Jellyfin.Plugin.Clipper.dll"
if [[ ! -f "$DLL_PATH" ]]; then
    echo "Error: Expected build output not found at ${DLL_PATH}" >&2
    exit 1
fi

DIST_ROOT="${SCRIPT_DIR}/dist"
PLUGIN_DIR="${DIST_ROOT}/Clipper_${VERSION}"
ZIP_PATH="${DIST_ROOT}/jellyfin-plugin-clipper_${VERSION}.zip"
TIMESTAMP="$(date -u +"%Y-%m-%dT%H:%M:%SZ")"

rm -rf "$PLUGIN_DIR" "$ZIP_PATH"
mkdir -p "$PLUGIN_DIR"

cp "$DLL_PATH" "${PLUGIN_DIR}/Jellyfin.Plugin.Clipper.dll"

cat > "${PLUGIN_DIR}/meta.json" <<EOF
{
  "category": "General",
  "changelog": "Release ${VERSION}",
  "description": "Native YouTube-style MP4 and GIF video clipper directly inside Jellyfin's web video player.",
  "guid": "${PLUGIN_GUID}",
  "name": "Clipper",
  "overview": "Create MP4 clips and GIFs directly from the Jellyfin web player with live looping, zoomed dual-handle scrubbing, subtitle burn-in, and Jellyfin-native authentication.",
  "owner": "Jellyfin.Plugin.Clipper",
  "status": "Active",
  "autoUpdate": true,
  "targetAbi": "${TARGET_ABI}",
  "timestamp": "${TIMESTAMP}",
  "version": "${VERSION}"
}
EOF

# Create release zip containing DLL + meta.json at archive root
(
    cd "$PLUGIN_DIR"
    if command -v zip >/dev/null 2>&1; then
        zip -q -r "$ZIP_PATH" Jellyfin.Plugin.Clipper.dll meta.json
    else
        python3 -m zipfile -c "$ZIP_PATH" Jellyfin.Plugin.Clipper.dll meta.json
    fi
)

if command -v md5sum >/dev/null 2>&1; then
    MD5_SUM="$(md5sum "$ZIP_PATH" | awk '{print $1}')"
elif command -v md5 >/dev/null 2>&1; then
    MD5_SUM="$(md5 -q "$ZIP_PATH")"
else
    MD5_SUM="$(python3 -c "import hashlib; print(hashlib.md5(open('${ZIP_PATH}','rb').read()).hexdigest())")"
fi

echo ""
echo "Build complete!"
echo "  Plugin folder : ${PLUGIN_DIR}"
echo "  Release zip   : ${ZIP_PATH}"
echo "  MD5 checksum  : ${MD5_SUM}"
echo ""
echo "Drop-in install: copy '${PLUGIN_DIR}' into your Jellyfin server's plugins directory and restart Jellyfin."
