#!/usr/bin/env bash
# Build, test, license-audit, and package RP Hand Studio (.NET 10 LTS + Avalonia UI MIT)
# as a self-contained linux-x64 directory bundle (PublishSingleFile=false) and a
# zero-ROS2 Debian (.deb) package with udev rules and THIRD_PARTY_NOTICES.txt.

set -euo pipefail

CONFIGURATION="Release"
RUNTIME="linux-x64"
SKIP_TESTS=0
SKIP_DEB=0
NATIVE_LIB="${RPHAND_NATIVE_LIB:-}"
PREPUBLISHED_DIR=""
VISION_DEPS_DIR=""

usage() {
  cat <<'EOF'
Usage: scripts/package_linux.sh [options]
  --configuration <Debug|Release>   Build configuration (default: Release)
  --runtime <rid>                   Target RID (default: linux-x64)
  --native-lib <path>               Explicit path to librphand_c.so to bundle
  --prepublished-dir <path>         Package an existing self-contained publish directory (skip dotnet restore/test/publish)
  --vision-deps <path>              Directory with slim Apache-2.0 mediapipe/absl/flatbuffers to bundle into tools/vision_deps
  --skip-tests                      Skip dotnet test step
  --skip-deb                        Only build the self-contained directory bundle
  -h, --help                        Show this help
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --configuration)    CONFIGURATION="$2"; shift 2 ;;
    --runtime)          RUNTIME="$2"; shift 2 ;;
    --native-lib)       NATIVE_LIB="$2"; shift 2 ;;
    --prepublished-dir) PREPUBLISHED_DIR="$2"; shift 2 ;;
    --vision-deps)      VISION_DEPS_DIR="$2"; shift 2 ;;
    --skip-tests)       SKIP_TESTS=1; shift ;;
    --skip-deb)         SKIP_DEB=1; shift ;;
    -h|--help)          usage; exit 0 ;;
    *)                  echo "Unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
SLN_PATH="${REPO_ROOT}/RPHandStudio.sln"
STUDIO_PROJ="${REPO_ROOT}/src/RpHand.Studio/RpHand.Studio.csproj"
VERSION_FILE="${REPO_ROOT}/VERSION"
NOTICES_FILE="${REPO_ROOT}/THIRD_PARTY_NOTICES.txt"
CHECK_SCRIPT="${REPO_ROOT}/scripts/check_licenses.py"
UDEV_RULES="${REPO_ROOT}/packaging/udev/99-rphand-canfd.rules"

if [[ ! -f "${VERSION_FILE}" ]]; then
  echo "[ERROR] Missing VERSION file at ${VERSION_FILE}" >&2
  exit 1
fi
HOST_VERSION="$(tr -d '[:space:]' < "${VERSION_FILE}")"
if [[ -z "${HOST_VERSION}" ]]; then
  echo "[ERROR] VERSION file is empty" >&2
  exit 1
fi

DIST_DIR="${REPO_ROOT}/dist/RPHandStudio-Avalonia-${RUNTIME}"
DEB_ARCH="amd64"
case "${RUNTIME}" in
  linux-x64)   DEB_ARCH="amd64" ;;
  linux-arm64) DEB_ARCH="arm64" ;;
  *)           DEB_ARCH="$(dpkg --print-architecture 2>/dev/null || echo amd64)" ;;
esac

if [[ -n "${PREPUBLISHED_DIR}" ]]; then
  echo "=== [1-3/6] Using Prepublished Self-Contained Directory (${PREPUBLISHED_DIR}) ==="
  if [[ ! -d "${PREPUBLISHED_DIR}" ]]; then
    echo "[ERROR] Prepublished directory does not exist: ${PREPUBLISHED_DIR}" >&2
    exit 1
  fi
  if [[ "$(realpath "${PREPUBLISHED_DIR}")" != "$(realpath -m "${DIST_DIR}")" ]]; then
    rm -rf "${DIST_DIR}"
    mkdir -p "${DIST_DIR}"
    cp -a "${PREPUBLISHED_DIR}/." "${DIST_DIR}/"
  fi
  # Remove any stray Windows native DLLs that may have been copied during cross-publish
  rm -f "${DIST_DIR}/rphand_c.dll"
else
  echo "=== [1/6] Restoring & Checking NuGet License Compliance (host-v${HOST_VERSION}) ==="
  dotnet restore "${SLN_PATH}"
  python3 "${CHECK_SCRIPT}" "${REPO_ROOT}" --write-notices "${NOTICES_FILE}"

  if [[ "${SKIP_TESTS}" -eq 0 ]]; then
    echo ""
    echo "=== [2/6] Running xUnit Test Suite ==="
    dotnet test "${SLN_PATH}" -c "${CONFIGURATION}" --no-restore
  else
    echo ""
    echo "=== [2/6] Skipping xUnit Test Suite (--skip-tests) ==="
  fi

  echo ""
  echo "=== [3/6] Publishing Self-Contained Directory Bundle (${RUNTIME}, PublishSingleFile=false) ==="
  rm -rf "${DIST_DIR}"
  dotnet publish "${STUDIO_PROJ}" \
    -c "${CONFIGURATION}" \
    -r "${RUNTIME}" \
    --self-contained true \
    -p:PublishSingleFile=false \
    -p:PublishTrimmed=false \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -o "${DIST_DIR}"
fi

if [[ -f "${NOTICES_FILE}" ]]; then
  cp -f "${NOTICES_FILE}" "${DIST_DIR}/THIRD_PARTY_NOTICES.txt"
fi
cp -f "${VERSION_FILE}" "${DIST_DIR}/VERSION"
mkdir -p "${DIST_DIR}/packaging/udev"
cp -f "${UDEV_RULES}" "${DIST_DIR}/packaging/udev/99-rphand-canfd.rules"

echo ""
echo "=== [4/6] Bundling Native librphand_c.so ==="
if [[ -z "${NATIVE_LIB}" ]]; then
  for cand in \
    "${DIST_DIR}/librphand_c.so" \
    "${REPO_ROOT}/../build/librphand_c.so" \
    "${REPO_ROOT}/../build/Release/librphand_c.so" \
    "${REPO_ROOT}/../repository/roboparty_dexhand/build/librphand_c.so" \
    "${REPO_ROOT}/../repository/roboparty_dexhand/build/Release/librphand_c.so" \
    "/opt/roboparty/lib/librphand_c.so" \
    "/usr/local/lib/librphand_c.so" \
    "/usr/lib/librphand_c.so"; do
    if [[ -f "${cand}" ]]; then
      NATIVE_LIB="${cand}"
      break
    fi
  done
fi

if [[ -n "${NATIVE_LIB}" && -f "${NATIVE_LIB}" ]]; then
  if [[ "$(realpath "${NATIVE_LIB}")" != "$(realpath -m "${DIST_DIR}/librphand_c.so")" ]]; then
    cp -f "${NATIVE_LIB}" "${DIST_DIR}/librphand_c.so"
  fi
  chmod 0755 "${DIST_DIR}/librphand_c.so"
  echo "Bundled native library: ${NATIVE_LIB} -> ${DIST_DIR}/librphand_c.so"
else
  echo "[WARN] librphand_c.so not found; bundle will run in DryRun mode unless librphand_c.so is installed on target host." >&2
fi

if [[ -n "${VISION_DEPS_DIR}" && -d "${VISION_DEPS_DIR}" ]]; then
  echo ""
  echo "=== [4b/6] Bundling Slim Vision Dependencies (Apache-2.0 mediapipe/absl-py/flatbuffers) ==="
  rm -rf "${DIST_DIR}/tools/vision_deps"
  mkdir -p "${DIST_DIR}/tools/vision_deps"
  cp -a "${VISION_DEPS_DIR}/." "${DIST_DIR}/tools/vision_deps/"
  find "${DIST_DIR}/tools/vision_deps" -name "__pycache__" -type d -exec rm -rf {} + 2>/dev/null || true
  if [[ -f "${DIST_DIR}/THIRD_PARTY_NOTICES.txt" ]] && ! grep -q "mediapipe" "${DIST_DIR}/THIRD_PARTY_NOTICES.txt"; then
    cat >> "${DIST_DIR}/THIRD_PARTY_NOTICES.txt" <<'EOF'

==============================================================================
Bundled Linux Slim Vision Sidecar Python Packages (Apache-2.0)
==============================================================================
- mediapipe (Apache-2.0) — Google MediaPipe Tasks HandLandmarker runtime
- absl-py (Apache-2.0) — Abseil Python common libraries
- flatbuffers (Apache-2.0) — FlatBuffers Python runtime
(OpenCV & NumPy are consumed via OS packages python3-opencv / python3-numpy.)
EOF
  fi
  echo "Bundled slim vision_deps: $(du -sh "${DIST_DIR}/tools/vision_deps" | awk '{print $1}')"
fi

echo ""
echo "=== [5/6] Verifying Required Deliverables & Zero Forbidden Artifacts ==="
REQUIRED_FILES=(
  "RPHandStudio"
  "VERSION"
  "THIRD_PARTY_NOTICES.txt"
  "packaging/udev/99-rphand-canfd.rules"
  "tools/vision_sidecar.py"
  "assets/rphand.ico"
  "assets/config_params_DH116S.csv"
  "assets/config_params_sdo_address.csv"
  "assets/yaml_preset_gestures.yaml"
  "assets/urdf/right/hand.urdf"
  "assets/urdf/left/hand.urdf"
  "assets/models/hand_landmarker.task"
)
for rel in "${REQUIRED_FILES[@]}"; do
  if [[ ! -f "${DIST_DIR}/${rel}" ]]; then
    echo "[ERROR] MISSING REQUIRED ARTIFACT: ${rel}" >&2
    exit 1
  fi
done

FORBIDDEN_PATTERNS=(
  "libQt6*"
  "PySide6*"
  "shiboken6*"
  "libavcodec*"
  "libavformat*"
  "model_DH116S_model_config.yaml"
  "*Avalonia.Accelerate*"
  "msyh.ttc"
  "rphand_c.dll"
)
for pat in "${FORBIDDEN_PATTERNS[@]}"; do
  hits="$(find "${DIST_DIR}" -type f -name "${pat}" 2>/dev/null || true)"
  if [[ -n "${hits}" ]]; then
    echo "[ERROR] FORBIDDEN ARTIFACT DETECTED (${pat}): ${hits}" >&2
    exit 1
  fi
done
if [[ -d "${DIST_DIR}/assets/models/DH116S" ]]; then
  echo "[ERROR] FORBIDDEN LEGACY DIRECTORY DETECTED: assets/models/DH116S" >&2
  exit 1
fi

chmod 0755 "${DIST_DIR}/RPHandStudio"

if [[ "${SKIP_DEB}" -eq 0 ]]; then
  echo ""
  echo "=== [6/6] Building Zero-ROS2 Debian (.deb) Package ==="
  if ! command -v dpkg-deb >/dev/null 2>&1; then
    echo "[ERROR] dpkg-deb not found. Install dpkg (or re-run with --skip-deb)." >&2
    exit 1
  fi

  PKG_NAME="rphand-studio"
  DEB_STAGE="${REPO_ROOT}/dist/.deb_stage_${PKG_NAME}_${HOST_VERSION}_${DEB_ARCH}"
  DEB_OUT="${REPO_ROOT}/dist/${PKG_NAME}_${HOST_VERSION}_${DEB_ARCH}.deb"

  rm -rf "${DEB_STAGE}" "${DEB_OUT}"
  mkdir -p \
    "${DEB_STAGE}/DEBIAN" \
    "${DEB_STAGE}/opt/rphand-studio" \
    "${DEB_STAGE}/usr/bin" \
    "${DEB_STAGE}/usr/share/applications" \
    "${DEB_STAGE}/usr/share/doc/${PKG_NAME}" \
    "${DEB_STAGE}/etc/udev/rules.d"

  cp -a "${DIST_DIR}/." "${DEB_STAGE}/opt/rphand-studio/"
  ln -sf "/opt/rphand-studio/RPHandStudio" "${DEB_STAGE}/usr/bin/rphand-studio"
  install -m 0644 "${UDEV_RULES}" "${DEB_STAGE}/etc/udev/rules.d/99-rphand-studio-canfd.rules"
  install -m 0644 "${DIST_DIR}/THIRD_PARTY_NOTICES.txt" "${DEB_STAGE}/usr/share/doc/${PKG_NAME}/THIRD_PARTY_NOTICES.txt"
  if [[ -f "${REPO_ROOT}/CHANGELOG.md" ]]; then
    install -m 0644 "${REPO_ROOT}/CHANGELOG.md" "${DEB_STAGE}/usr/share/doc/${PKG_NAME}/CHANGELOG.md"
  fi

  cat > "${DEB_STAGE}/usr/share/applications/rphand-studio.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=RP Hand Studio
Comment=Roboparty DH116S Dexterous Hand Host Studio (Zero-ROS2, CAN-FD)
Exec=/usr/bin/rphand-studio
Terminal=false
Categories=Utility;Science;Robotics;
StartupNotify=true
EOF
  chmod 0644 "${DEB_STAGE}/usr/share/applications/rphand-studio.desktop"

  INSTALLED_KB="$(du -sk "${DEB_STAGE}/opt/rphand-studio" | awk '{print $1}')"

  # Strictly zero ROS 2 runtime dependencies — runs on clean Ubuntu 22.04/24.04 desktop
  cat > "${DEB_STAGE}/DEBIAN/control" <<EOF
Package: ${PKG_NAME}
Version: ${HOST_VERSION}
Section: utils
Priority: optional
Architecture: ${DEB_ARCH}
Installed-Size: ${INSTALLED_KB}
Depends: libc6 (>= 2.35), libstdc++6, libgcc-s1, libicu70 | libicu72 | libicu74 | libicu-dev, libssl3t64 | libssl3 | libssl1.1, libfontconfig1, libx11-6, libice6, libsm6, libxrandr2, libxi6, libxcursor1, libgl1 | libegl1, python3, python3-opencv, python3-numpy
Recommends: fonts-noto-cjk
Maintainer: Roboparty SW BU <support@roboparty.io>
Description: RP Hand Studio cross-platform desktop host for DH116S dexterous hand
 Self-contained .NET 10 LTS + Avalonia UI 11.x desktop studio for configuring,
 monitoring, calibrating, and diagnosing Roboparty DH116S CAN-FD dexterous hands.
 Zero ROS 2 runtime dependencies; ships with 99-rphand-studio-canfd.rules udev policy.
EOF
  chmod 0644 "${DEB_STAGE}/DEBIAN/control"

  cat > "${DEB_STAGE}/DEBIAN/postinst" <<'EOF'
#!/usr/bin/env bash
set -e
if command -v udevadm >/dev/null 2>&1; then
  udevadm control --reload-rules >/dev/null 2>&1 || true
  udevadm trigger --subsystem-match=usb --subsystem-match=net >/dev/null 2>&1 || true
fi
EOF
  chmod 0755 "${DEB_STAGE}/DEBIAN/postinst"

  dpkg-deb --build --root-owner-group "${DEB_STAGE}" "${DEB_OUT}"
  rm -rf "${DEB_STAGE}"

  echo ""
  echo "=== Packaging Summary ==="
  echo "Version          : host-v${HOST_VERSION}"
  echo "Bundle Directory : ${DIST_DIR}"
  echo "Debian Package   : ${DEB_OUT}"
  echo "Compliance Audit : PASS (Zero Qt / Zero ROS 2 / Zero Commercial UI packages)"
else
  echo ""
  echo "=== [6/6] Skipping .deb build (--skip-deb) ==="
  echo "Bundle Directory : ${DIST_DIR}"
fi
