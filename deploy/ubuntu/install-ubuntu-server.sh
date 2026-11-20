#!/usr/bin/env bash
# ==============================================================================
# FactoryBuilder v1.9.0 — Headless Ubuntu Server (22.04 / 24.04 LTS) Installer
# Usage:
#   sudo bash deploy/ubuntu/install-ubuntu-server.sh [--bind 0.0.0.0] [--port 5180] [--layout3d on|off|remote:<url>] [--with-kiosk]
#   --layout3d     : 3D 레이아웃 모듈 (기본 off). 엔지니어링/시운전 장비는 on.
#                    양산 장비에서 켜려면 먼저 scripts/jitter-bench 로 수락 기준을 확인한다.
# ==============================================================================
set -euo pipefail

BIND_HOST="0.0.0.0"
PORT="5180"
WITH_KIOSK="0"
LAYOUT3D="off"
INSTALL_DIR="/opt/factorybuilder"
SERVICE_USER="factorybuilder"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --bind) BIND_HOST="$2"; shift 2 ;;
    --port) PORT="$2"; shift 2 ;;
    --layout3d) LAYOUT3D="$2"; shift 2 ;;
    --with-kiosk) WITH_KIOSK="1"; shift ;;
    *) echo "[WARN] Unknown option: $1"; shift ;;
  esac
done

if [[ "${EUID}" -ne 0 ]]; then
  echo "[ERROR] Please run as root: sudo bash $0"
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BUNDLE_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"

echo "=== [1/6] Creating dedicated system account (${SERVICE_USER}) & directories ==="
if ! id -u "${SERVICE_USER}" >/dev/null 2>&1; then
  useradd --system --create-home --home-dir "${INSTALL_DIR}" --shell /usr/sbin/nologin "${SERVICE_USER}"
fi
mkdir -p "${INSTALL_DIR}/bin" "${INSTALL_DIR}/data" "${INSTALL_DIR}/deploy/ubuntu"

echo "=== [2/6] Applying Industrial Ubuntu Server Hardening (Disable Unattended Auto-Reboot) ==="
systemctl mask --now apt-daily.timer apt-daily-upgrade.timer >/dev/null 2>&1 || true
systemctl disable --now unattended-upgrades.service >/dev/null 2>&1 || true

cat >/etc/sysctl.d/90-factorybuilder-rt.conf <<'EOF'
net.core.rmem_max = 16777216
net.core.wmem_max = 16777216
vm.swappiness = 10
EOF
sysctl --system >/dev/null 2>&1 || true

echo "=== [3/6] Installing Runtime Binaries, Schemas, Templates & Web Studio/HMI ==="
if [[ -f "${BUNDLE_ROOT}/bin/FactoryBuilder.Host" ]]; then
  cp -rf "${BUNDLE_ROOT}/bin/"* "${INSTALL_DIR}/bin/"
  if [[ ! -f "${INSTALL_DIR}/bin/libfactory_hal.so" ]] && command -v cargo >/dev/null 2>&1 && [[ -f "${BUNDLE_ROOT}/src/hal-native/Cargo.toml" ]]; then
    cargo build --release --manifest-path "${BUNDLE_ROOT}/src/hal-native/Cargo.toml"
    cp -f "${BUNDLE_ROOT}/src/hal-native/target/release/libfactory_hal.so" "${INSTALL_DIR}/bin/"
  fi
elif command -v dotnet >/dev/null 2>&1; then
  echo "  -> Building from source on Ubuntu Server..."
  if command -v cargo >/dev/null 2>&1; then
    cargo build --release --manifest-path "${BUNDLE_ROOT}/src/hal-native/Cargo.toml"
    cp -f "${BUNDLE_ROOT}/src/hal-native/target/release/libfactory_hal.so" "${INSTALL_DIR}/bin/"
  fi
  if command -v go >/dev/null 2>&1; then
    (cd "${BUNDLE_ROOT}/src/bangdb" && CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o "${INSTALL_DIR}/bin/bangdb_historian" ./cmd/bangdb-historian)
  fi
  dotnet publish "${BUNDLE_ROOT}/src/runtime-dotnet/FactoryBuilder.Host/FactoryBuilder.Host.csproj" -c Release -o "${INSTALL_DIR}/bin"
else
  echo "[ERROR] Pre-built Linux binary not found in ${BUNDLE_ROOT}/bin and dotnet SDK is not installed."
  exit 1
fi

chmod +x "${INSTALL_DIR}/bin/FactoryBuilder.Host" || true
[[ -f "${INSTALL_DIR}/bin/bangdb_historian" ]] && chmod +x "${INSTALL_DIR}/bin/bangdb_historian"

cp -rf "${BUNDLE_ROOT}/schemas" "${INSTALL_DIR}/"
cp -rf "${BUNDLE_ROOT}/templates" "${INSTALL_DIR}/"
mkdir -p "${INSTALL_DIR}/src/studio-app"
cp -rf "${BUNDLE_ROOT}/src/studio-app/public" "${INSTALL_DIR}/src/studio-app/"
if [[ -d "${BUNDLE_ROOT}/layout-builder-3d/public" ]]; then
  mkdir -p "${INSTALL_DIR}/layout-builder-3d"
  cp -rf "${BUNDLE_ROOT}/layout-builder-3d/public" "${INSTALL_DIR}/layout-builder-3d/"
fi
cp -rf "${BUNDLE_ROOT}/deploy/ubuntu/"* "${INSTALL_DIR}/deploy/ubuntu/"
chown -R "${SERVICE_USER}:${SERVICE_USER}" "${INSTALL_DIR}"

echo "=== [4/6] Registering systemd Service (factorybuilder.service) ==="
# 엔지니어·관리자 PIN: 처음 설치할 때만 무작위로 만들고, 이미 있으면 그대로 둔다
ENV_DIR="/etc/factorybuilder"
ENV_FILE="${ENV_DIR}/factorybuilder.env"
NEW_PINS="0"
if [[ ! -f "${ENV_FILE}" ]]; then
  mkdir -p "${ENV_DIR}"
  ENG_PIN="$(tr -dc '0-9' </dev/urandom | head -c 6)"
  ADM_PIN="$(tr -dc '0-9' </dev/urandom | head -c 8)"
  umask 077
  cat >"${ENV_FILE}" <<ENVEOF
# FactoryBuilder 보안 설정 (root 전용). 변경 후: sudo systemctl restart factorybuilder
FB_PIN_ENGINEER=${ENG_PIN}
FB_PIN_ADMIN=${ADM_PIN}
ENVEOF
  chmod 600 "${ENV_FILE}"
  NEW_PINS="1"
fi

sed -e "s|FB_HOST=0.0.0.0|FB_HOST=${BIND_HOST}|g" \
    -e "s|FB_PORT=5180|FB_PORT=${PORT}|g" \
    -e "s|FB_LAYOUT3D=off|FB_LAYOUT3D=${LAYOUT3D}|g" \
    "${INSTALL_DIR}/deploy/ubuntu/factorybuilder.service" >/etc/systemd/system/factorybuilder.service

systemctl daemon-reload
systemctl enable --now factorybuilder.service

echo "=== [5/6] Configuring UFW Firewall Rules (if active) ==="
if command -v ufw >/dev/null 2>&1 && ufw status | grep -q "Status: active"; then
  ufw allow "${PORT}/tcp" comment "FactoryBuilder Studio & Touch HMI" || true
fi

if [[ "${WITH_KIOSK}" == "1" ]]; then
  echo "=== [6/6] Installing Minimal Wayland Touch HMI Kiosk (cage + chromium) ==="
  apt-get update && apt-get install -y --no-install-recommends cage chromium-browser fonts-noto-cjk
  chmod +x "${INSTALL_DIR}/deploy/ubuntu/kiosk-hmi.sh"
else
  echo "=== [6/6] Headless Ubuntu Server Mode Active (Skipping local GUI kiosk) ==="
fi

SERVER_IP="$(hostname -I 2>/dev/null | awk '{print $1}')"
if [[ "${NEW_PINS}" == "1" ]]; then
  echo ""
  echo " [보안] 엔지니어 PIN: ${ENG_PIN}   관리자 PIN: ${ADM_PIN}"
  echo "        이 화면에서 한 번만 보여 줍니다. 보관 위치: ${ENV_FILE} (root 전용)"
fi
echo ""
echo "=============================================================================="
echo " FactoryBuilder Ubuntu Server Daemon Installed & Running!"
echo " - Service Status : sudo systemctl status factorybuilder"
echo " - Studio IDE     : http://${SERVER_IP:-127.0.0.1}:${PORT}"
echo " - Operator HMI   : http://${SERVER_IP:-127.0.0.1}:${PORT}/hmi.html"
if [[ "${LAYOUT3D}" == "on" ]]; then
  echo " - 3D Layout      : http://${SERVER_IP:-127.0.0.1}:${PORT}/layout3d/  (Studio 설계 › 3D 레이아웃)"
else
  echo " - 3D Layout      : ${LAYOUT3D} (켜려면 --layout3d on 으로 재설치하거나 서비스 파일의 FB_LAYOUT3D 변경)"
fi
echo " - BangDB Console : http://${SERVER_IP:-127.0.0.1}:18080"
echo "=============================================================================="
