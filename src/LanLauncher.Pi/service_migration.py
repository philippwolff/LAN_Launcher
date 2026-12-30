"""Migrate only known obsolete LAN Launcher systemd drop-in directives."""
import os
from pathlib import Path
import re
import stat
import tempfile

from nas_helper import atomic_write

DROPINS = Path("/etc/systemd/system/lanlauncher-pi.service.d")
OBSOLETE = {
    ("Unit", "ConditionPathIsMountPoint", "/mnt/lanlauncher-nas"),
    ("Unit", "RequiresMountsFor", "/mnt/lanlauncher-nas"),
    ("Service", "ReadWritePaths", "/mnt/lanlauncher-nas"),
}


def migrated(text):
    section = None
    continuation = False
    result = []
    for line in text.splitlines(keepends=True):
        stripped = line.strip()
        # Do not interpret or change parts of multiline statements.
        if not continuation:
            match = re.fullmatch(r"\[([^]]+)\]", stripped)
            if match:
                section = match[1]
            elif "=" in stripped and not stripped.startswith(("#", ";")):
                key, value = (part.strip() for part in stripped.split("=", 1))
                if (section, key, value) in OBSOLETE:
                    line = "# LAN Launcher NAS migration: " + line
        continuation = stripped.endswith("\\")
        result.append(line)
    return "".join(result)


def migrate(directory=DROPINS):
    if directory.is_symlink():
        raise RuntimeError("Das systemd-Drop-in-Verzeichnis bitte manuell prüfen.")
    if not directory.exists():
        return
    if not directory.is_dir():
        raise RuntimeError("Das systemd-Drop-in-Verzeichnis bitte manuell prüfen.")
    directory_info = directory.stat()
    if directory_info.st_uid != 0 or directory_info.st_mode & 0o022:
        raise RuntimeError("Unsicheres systemd-Drop-in-Verzeichnis.")
    changes = []
    for path in sorted(directory.glob("*.conf")):
        info = path.lstat()
        if not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_mode & 0o022:
            raise RuntimeError("Nicht reguläres oder nicht root-geschütztes systemd-Drop-in.")
        original = path.read_bytes()
        new = migrated(original.decode("utf-8")).encode("utf-8")
        if new != original:
            changes.append((path, info, original, new))
    for path, info, original, new in changes:
        if path.read_bytes() != original:
            raise RuntimeError("systemd-Drop-in wurde während des Updates geändert.")
        fd, backup = tempfile.mkstemp(prefix=path.name + ".pre-nas-", suffix=".bak", dir=directory)
        with os.fdopen(fd, "wb") as stream:
            stream.write(original)
            stream.flush()
            os.fsync(stream.fileno())
        atomic_write(path, new, stat.S_IMODE(info.st_mode), info.st_gid)
        print(f"NAS-Startbedingung in {path.name} migriert; Sicherung: {Path(backup).name}")


if __name__ == "__main__":
    if os.geteuid() != 0:
        raise SystemExit("systemd-Drop-ins müssen als root migriert werden.")
    migrate()
