#!/usr/bin/env bash
set -euo pipefail

if [[ "${EUID}" == 0 ]]; then
  echo "Update bitte als normaler Benutzer ohne sudo vor bash starten." >&2
  exit 1
fi
REPO_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
SOURCE_DIR="${REPO_DIR}/src/LanLauncher.Pi"
TARGET_DIR="/opt/lanlauncher-pi"
SERVICE="lanlauncher-pi.service"

if [[ ! -d "${REPO_DIR}/.git" ]]; then
  echo "Repository fehlt: ${REPO_DIR}" >&2
  exit 1
fi

cd "${REPO_DIR}"
if [[ -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "Lokale Änderungen vorhanden. Update abgebrochen, um nichts zu überschreiben." >&2
  exit 1
fi

git pull --ff-only
FILES=(server.py client_nas_credentials.py nas.py nas_helper.py service_migration.py admin.html admin.js)
UNITS=("$SERVICE" lanlauncher-nas.socket lanlauncher-nas@.service)
for file in "${FILES[@]}" "${UNITS[@]}"; do
  [[ -f "${SOURCE_DIR}/${file}" ]] || { echo "Datei fehlt: ${file}" >&2; exit 1; }
done

python3 -B - "${SOURCE_DIR}" <<'PY'
import ast
import pathlib
import sys

for source in pathlib.Path(sys.argv[1]).glob("*.py"):
    ast.parse(source.read_text(encoding="utf-8"), filename=str(source))
sys.path.insert(0, sys.argv[1])
import nas, nas_helper
try:
    config = nas.current()
    nas_helper.updated(nas.FSTAB.read_text(encoding="utf-8"), config)
except nas.NasError as exc:
    sys.exit(str(exc))
print("Python und NAS-Eintrag geprüft.")
PY
command -v mount.cifs >/dev/null || [[ -x /sbin/mount.cifs ]] || {
  echo "cifs-utils fehlt." >&2; exit 1;
}
command -v unshare >/dev/null || { echo "util-linux fehlt." >&2; exit 1; }
id lan-manager >/dev/null || { echo "Dienstbenutzer lan-manager fehlt." >&2; exit 1; }
for file in /etc/lanlauncher/{admin-key,nas-credentials}; do
  sudo test -f "$file" && sudo test ! -L "$file" || { echo "Reguläre Datei fehlt: $file" >&2; exit 1; }
done
# Do not replace executable code while a privileged NAS transaction is running.
if [[ -n "$(systemctl list-units 'lanlauncher-nas@*.service' --state=active,activating,deactivating --no-legend --plain)" ]]; then
  echo "NAS-Hilfsdienst arbeitet noch. Update nach Abschluss erneut starten." >&2
  exit 1
fi
getent group lanlauncher-nas >/dev/null || sudo groupadd --system lanlauncher-nas
sudo install -d -o root -g lanlauncher-nas -m 750 /etc/lanlauncher
sudo chown root:lanlauncher-nas /etc/lanlauncher/admin-key
sudo chmod 640 /etc/lanlauncher/admin-key
sudo chown root:root /etc/lanlauncher/nas-credentials
sudo chmod 600 /etc/lanlauncher/nas-credentials
sudo -u lan-manager test -r /etc/fstab || { echo "lan-manager benötigt Lesezugriff auf /etc/fstab." >&2; exit 1; }
sudo install -d -o root -g root -m 755 "${TARGET_DIR}"
for file in "${FILES[@]}"; do
  sudo install -o root -g root -m 644 "${SOURCE_DIR}/${file}" "${TARGET_DIR}/${file}"
done
for unit in "${UNITS[@]}"; do
  sudo install -o root -g root -m 644 "$SOURCE_DIR/$unit" "/etc/systemd/system/$unit"
done
# Migrate the exact old directives without dropping unrelated custom settings.
sudo /usr/bin/python3 -EsB "${TARGET_DIR}/service_migration.py"
sudo systemctl daemon-reload
# Refuse unfamiliar overrides instead of silently neutralizing them.
effective_user="$(systemctl show "${SERVICE}" -p User --value)"
effective_groups="$(systemctl show "${SERVICE}" -p SupplementaryGroups --value)"
effective_start="$(systemctl show "${SERVICE}" -p ExecStart --value)"
effective_mounts="$(systemctl show "${SERVICE}" -p RequiresMountsFor -p ReadWritePaths -p Conditions --value)"
if [[ "$effective_user" != lan-manager || " $effective_groups " != *" lanlauncher-nas "* ||
      "$effective_start" != *"--manage-nas"* || "$effective_mounts" == *"/mnt/lanlauncher-nas"* ]]; then
  echo "Veraltetes oder abweichendes systemd-Drop-in: sudo systemctl cat ${SERVICE} prüfen." >&2
  exit 1
fi
sudo systemctl enable lanlauncher-nas.socket
sudo systemctl restart lanlauncher-nas.socket
sudo systemctl restart "${SERVICE}"
sleep 2
sudo systemctl is-active --quiet lanlauncher-nas.socket
sudo systemctl --no-pager --full status "${SERVICE}" lanlauncher-nas.socket
