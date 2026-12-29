"""Shared validation and the one managed CIFS entry. No SMB secrets here."""
import ipaddress
import json
import re
import socket
import threading
import time
from contextlib import contextmanager
from pathlib import Path
from typing import NamedTuple

ROOT = Path("/mnt/lanlauncher-nas")
FSTAB = Path("/etc/fstab")
CREDENTIALS = "/etc/lanlauncher/nas-credentials"
SOCKET = "/run/lanlauncher-nas.sock"
MOUNTINFO = Path("/proc/self/mountinfo")


class NasError(Exception):
    """Only these fixed, credential-free messages may cross the helper boundary."""


def component(name):
    # No fstab escapes, mount option delimiters, Windows device names or ADS.
    if (not name or name.strip() != name or name.endswith(".")
            or any(not (c.isalnum() or c in " _-.()$") for c in name)
            or len(name.encode()) > 255
            or re.fullmatch(r"CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]", name.split(".")[0], re.I)):
        raise NasError("Ungültiger Name. Nur Buchstaben, Ziffern, Leerzeichen und _-.()$ sind erlaubt.")
    return name


class Config(NamedTuple):
    ip: str
    share: str
    folder: str = ""

    @classmethod
    def parse(cls, data):
        if (not isinstance(data, dict) or set(data) - {"ip", "share", "folder"}
                or not all(isinstance(data.get(k), str) for k in ("ip", "share"))
                or not isinstance(data.get("folder", ""), str)):
            raise NasError("IP-Adresse, Freigabe und optionalen Unterordner als Text angeben.")
        try:
            ip = ipaddress.IPv4Address(data["ip"])
            if (str(ip) != data["ip"] or ip.is_loopback or ip.is_multicast or ip.is_link_local
                    or ip.is_reserved or ip.packed[0] == 0):
                raise ValueError
        except ValueError:
            raise NasError("Bitte eine gültige IPv4-Adresse für das NAS eingeben.") from None
        folder = data.get("folder", "").replace("\\", "/")
        if folder:
            for part in folder.split("/"):
                component(part)
            if len(folder.encode()) > 1024:
                raise NasError("Der Unterordner ist zu lang.")
        return cls(str(ip), component(data["share"]), folder)

    @property
    def source(self):
        # Modern kernels derive prefixpath from the device, ignoring a separate option.
        return "//" + self.ip + "/" + self.share + ("/" + self.folder if self.folder else "")

    @property
    def unc(self):
        return self.source.replace("/", "\\")


# Standalone mode without a managed fstab entry remains compatible with old CLI calls.
DEFAULT = Config("192.168.68.250", "Daten")


def entry(text):
    """Find exactly one matching line and retain its whitespace, dump fields and comments."""
    matches = []
    for line in text.splitlines(keepends=True):
        if line.lstrip().startswith("#"):
            continue
        fields = list(re.finditer(r"\S+", line))
        if len(fields) >= 2 and fields[1][0].rstrip("/") == str(ROOT):
            matches.append((line, fields))
    if len(matches) != 1:
        raise NasError("Genau ein fstab-Eintrag für /mnt/lanlauncher-nas ist erforderlich.")
    line, fields = matches[0]
    if len(fields) < 4 or fields[2][0] != "cifs":
        raise NasError("Der NAS-Mountpunkt muss in fstab als CIFS eingerichtet sein.")
    parts = fields[0][0].replace(r"\040", " ").rstrip("/").split("/", 4)
    if len(parts) < 4 or parts[:2] != ["", ""]:
        raise NasError("Ungültige CIFS-Quelle in fstab.")
    options = fields[3][0].replace(r"\040", " ").split(",")
    prefixes = [o.split("=", 1)[1] for o in options if o.startswith("prefixpath=")]
    if len(prefixes) > 1 or (prefixes and len(parts) == 5):
        raise NasError("Mehrdeutiger NAS-Unterordner in fstab.")
    config = Config.parse(dict(ip=parts[2], share=parts[3],
                               folder=next(iter(prefixes), parts[4] if len(parts) == 5 else "")))
    return config, options, line, fields


def current():
    try:
        return entry(FSTAB.read_text(encoding="utf-8"))[0]
    except (OSError, UnicodeError):
        raise NasError("NAS-Konfiguration in /etc/fstab ist nicht lesbar.") from None


def mounted(config, target=None):
    """Do not mistake an autofs stub or an unmounted local directory for the NAS."""
    for line in reversed(MOUNTINFO.read_text(encoding="utf-8", errors="replace").splitlines()):
        before, after = line.split(" - ", 1)
        fields = before.split()
        if fields[4] != str(target or ROOT):
            continue
        fs, source, options = after.split()[:3]
        if fs == "autofs":
            continue
        path = fields[3].lstrip("/")
        for option in options.split(","):
            if option.startswith("prefixpath="):
                path = option.split("=", 1)[1].lstrip("/")
        # Depending on kernel version the prefix appears in the source, root or both.
        source = source.rstrip("/").replace(r"\040", " ")
        path = path.replace(r"\040", " ")
        share = "//" + config.ip + "/" + config.share
        return (fs in ("cifs", "smb3") and source in (share, config.source)
                and path in ("", config.folder) and (source == config.source or path == config.folder))
    return False


def reachable(config):
    try:
        with socket.create_connection((config.ip, 445), timeout=3):
            pass
    except OSError:
        raise NasError("NAS auf TCP-Port 445 nicht erreichbar. IP-Adresse und Netzwerk prüfen.") from None


def helper(action, config):
    request = json.dumps({"action": action, "config": config._asdict()}, ensure_ascii=False)
    try:
        with socket.socket(socket.AF_UNIX) as sock:
            sock.settimeout(550)  # Keep the switch locked through the worker's 9-minute runtime limit.
            sock.connect(SOCKET)
            sock.sendall(request.encode() + b"\n")
            with sock.makefile("rb") as stream:
                reply = json.loads(stream.readline(8192))
        if not reply.get("ok"):
            raise NasError(reply["error"])
    except (OSError, ValueError, AttributeError, KeyError):
        raise NasError("Keine Antwort vom NAS-Hilfsdienst. lanlauncher-nas.socket und Mount prüfen.") from None


class Busy(NasError):
    pass


class Manager:
    """Coordinate multithreaded catalog requests, SMB transfer leases and remounts."""

    def __init__(self):
        self.lock = threading.Lock()
        self.switching = False
        self.users = 0
        self.transfers = {}

    def active(self):
        now = time.monotonic()
        self.transfers = {key: expiry for key, expiry in self.transfers.items() if expiry > now}
        return len(self.transfers)

    def transfer(self, client, token, active, share):
        if (not isinstance(token, str) or not re.fullmatch("[a-f0-9]{32}", token)
                or not isinstance(active, bool)):
            raise NasError("Ungültige Transfermeldung.")
        with self.lock:
            key = (client, token)
            if not active:
                self.transfers.pop(key, None)
                return
            if self.switching or share != current().unc:
                raise Busy("NAS-Ziel hat sich geändert. Übertragung erneut starten.")
            if self.active() >= 1024 and key not in self.transfers:
                raise Busy("Zu viele gleichzeitige Übertragungen.")
            self.transfers[key] = time.monotonic() + 90

    @contextmanager
    def access(self):
        with self.lock:
            if self.switching:
                raise Busy("NAS wird gerade neu eingebunden.")
            self.users += 1
        try:
            yield
        finally:
            with self.lock:
                self.users -= 1

    def apply(self, config):
        with self.lock:
            if self.active():
                raise Busy("Es laufen noch SMB-Übertragungen. Bitte deren Abschluss abwarten.")
            if self.switching or self.users:
                raise Busy("Das NAS wird gerade verwendet. Bitte erneut versuchen.")
            self.switching = True
        try:
            helper("apply", config)
        finally:
            with self.lock:
                self.switching = False

    def status(self):
        with self.access():
            config = current()
            with self.lock:
                count = self.active()
            try:
                reachable(config)
                ensure_mounted(config)
                if not all((ROOT / name).is_dir() for name in ("Games", "Mods")):
                    raise NasError("Games oder Mods fehlt.")
                if not (ROOT / "catalog.json").is_file():
                    raise NasError("catalog.json fehlt.")
                connected, message = True, "Verbunden"
            except OSError:
                connected, message = False, "NAS nicht erreichbar oder Zugriff verweigert."
            except NasError as exc:
                connected, message = False, str(exc)
            return dict(config._asdict(), unc=config.unc, connected=connected,
                        status=message, transfers=count)


def ensure_mounted(config):
    if not mounted(config):
        # A lookup *below* an idle autofs mount triggers it. Never write to the bare mountpoint.
        (ROOT / "Games").is_dir()
        if not mounted(config):
            raise NasError("NAS nicht am konfigurierten Ziel eingebunden.")
