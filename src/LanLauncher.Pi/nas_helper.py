#!/usr/bin/python3
"""Root-only systemd socket worker. Never accept paths, commands or options from HTTP."""
import fcntl
import json
import os
from pathlib import Path
import pwd
import secrets
import stat
import subprocess
import sys
import tempfile

import nas
from nas import Config, NasError

BACKUP = Path("/etc/lanlauncher/fstab.nas.bak")
LOCK = Path("/run/lanlauncher-nas.lock")
MOUNT = r"mnt-lanlauncher\x2dnas.mount"
AUTOMOUNT = r"mnt-lanlauncher\x2dnas.automount"
WORKER = ["/usr/bin/python3", "-EsB", str(Path(__file__).resolve())]
LIMIT = 8192


def options_for(options):
    # Keep local uid/gid, modes, timeouts and systemd policy. Never reuse an IP
    # override, a second UNC or an inline login from the previous mount.
    credentials = [o.split("=", 1)[1] for o in options if o.startswith(("credentials=", "cred="))]
    if (credentials != [nas.CREDENTIALS]
            or any(o.split("=")[0] in ("user", "username", "pass", "password", "guest",
                                       "users", "multiuser", "unc", "bind", "rbind")
                   for o in options)):
        raise NasError("CIFS muss die geschützte Datei /etc/lanlauncher/nas-credentials verwenden.")
    result = [o for o in options if o.split("=")[0] not in
              ("prefixpath", "ip", "addr", "vers", "ver", "port", "suid", "exec", "dev", "cred")]
    for item in ("nosuid", "nodev", "noexec", "nodfs", "x-systemd.automount", "_netdev",
                 "credentials=" + nas.CREDENTIALS, "vers=3.0", "port=445"):
        if item not in result:
            result.append(item)
    return result


def updated(text, config):
    _, options, line, fields = nas.entry(text)
    source = config.source.replace(" ", r"\040")
    flags = ",".join(options_for(options)).replace(" ", r"\040")
    replacement = (line[:fields[0].start()] + source + line[fields[0].end():fields[3].start()]
                   + flags + line[fields[3].end():])
    return "".join(replacement if row == line else row for row in text.splitlines(keepends=True))


def atomic_write(path, data, mode=0o600, gid=0):
    fd, temp = tempfile.mkstemp(dir=path.parent, prefix=".lanlauncher-")
    try:
        with os.fdopen(fd, "wb") as stream:
            os.fchown(fd, 0, gid)
            os.fchmod(fd, mode)
            stream.write(data)
            stream.flush()
            os.fsync(fd)
        os.replace(temp, path)
        directory = os.open(path.parent, os.O_DIRECTORY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)
    finally:
        if os.path.exists(temp):
            os.unlink(temp)


def check_access(root):
    """Run as the service account. Never write into catalog.json or existing packages."""
    for name in (".", "Games", "Mods"):
        label = "Zielordner" if name == "." else name
        try:
            directory = os.open(root / name, os.O_DIRECTORY | os.O_NOFOLLOW)
        except OSError:
            raise NasError(label + " fehlt, ist ein Link oder ist nicht zugänglich.") from None
        try:
            with os.scandir(directory) as entries:
                next(entries, None)
            probe = ".lanlauncher-test-" + secrets.token_hex(16)
            fd = os.open(probe, os.O_CREAT | os.O_EXCL | os.O_WRONLY | os.O_NOFOLLOW,
                         0o600, dir_fd=directory)
            try:
                with os.fdopen(fd, "wb") as stream:
                    stream.write(b"test")
                    stream.flush()
                    os.fsync(stream.fileno())
            finally:
                os.unlink(probe, dir_fd=directory)
        except OSError:
            raise NasError(label + " benötigt Lese- und Schreibrechte für lan-manager.") from None
        finally:
            os.close(directory)
    try:
        path = root / "catalog.json"
        if not stat.S_ISREG(path.lstat().st_mode):
            raise NasError("catalog.json muss eine reguläre Datei sein.")
        # No O_CREAT or O_TRUNC. Request write access, but only read the contents.
        fd = os.open(path, os.O_RDWR | os.O_NOFOLLOW | os.O_NONBLOCK)
        with os.fdopen(fd, "r", encoding="utf-8") as stream:
            games = json.load(stream)
        if not isinstance(games, list) or not all(isinstance(game, dict) for game in games):
            raise ValueError
    except FileNotFoundError:
        raise NasError("catalog.json fehlt im Zielordner.") from None
    except OSError:
        raise NasError("catalog.json ist nicht lesbar oder nicht beschreibbar.") from None
    except (ValueError, RecursionError):
        raise NasError("catalog.json enthält keine gültige Spieleliste.") from None


def as_manager(root):
    account = pwd.getpwnam("lan-manager")
    os.initgroups(account.pw_name, account.pw_gid)
    os.setgid(account.pw_gid)
    os.setuid(account.pw_uid)
    check_access(root)


def probe(config, target):
    # Called only in a private mount namespace. Exiting also unmounts on failure.
    try:
        credentials = Path(nas.CREDENTIALS).lstat()
    except OSError:
        raise NasError("Datei mit den SMB-Zugangsdaten fehlt oder ist nicht zugänglich.") from None
    if (not stat.S_ISREG(credentials.st_mode) or credentials.st_uid != 0
            or credentials.st_mode & 0o077):
        raise NasError("Die SMB-Zugangsdaten müssen root gehören und nur für root lesbar sein.")
    options = options_for(nas.entry(nas.FSTAB.read_text(encoding="utf-8"))[1])
    options = [o for o in options if not o.startswith(("x-", "X-"))
               and o not in ("_netdev", "nofail", "noauto", "auto", "defaults")]
    options.append("nosharesock")  # force a fresh SMB session, including authentication
    result = subprocess.run(["/usr/bin/mount", "-n", "-t", "cifs", config.source, str(target),
                             "-o", ",".join(options)], stdin=subprocess.DEVNULL,
                            stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    if result.returncode:
        if b"(13)" in result.stderr:
            raise NasError("SMB-Anmeldung oder Zugriff verweigert. Zugangsdaten und Rechte prüfen.")
        if b"(2)" in result.stderr or b"(20)" in result.stderr:
            raise NasError("SMB-Freigabe oder Unterordner fehlt. Pfad und Schreibweise prüfen.")
        raise NasError("SMB-Einbindung fehlgeschlagen. Freigabe, Unterordner, Anmeldung und SMB 3.0 prüfen.")
    if not nas.mounted(config, target):
        raise NasError("Die SMB-Einbindung verweist nicht auf den gewählten Unterordner.")
    as_manager(target)


def run_check(config, verify=False):
    target = None
    if verify:
        command = WORKER + ["--verify"]
    else:
        nas.reachable(config)
        target = tempfile.mkdtemp(dir="/run", prefix="lanlauncher-")
        command = ["/usr/bin/unshare", "--mount", "--propagation", "private",
                   *WORKER, "--probe", target]
    try:
        result = subprocess.run(command, input=json.dumps(config._asdict(), ensure_ascii=False).encode(),
                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=35)
    except subprocess.TimeoutExpired:
        raise NasError("Zeitüberschreitung bei der NAS-Prüfung.") from None
    finally:
        if target:
            os.rmdir(target)  # Only the empty mountpoint in the parent namespace.
    if result.returncode:
        raise NasError("NAS-Prüfdienst fehlgeschlagen. Installation und cifs-utils prüfen.")
    report = json.loads(result.stdout)
    if not report.get("ok"):
        raise NasError(report["error"])


def systemctl(*args):
    try:
        subprocess.run(["/usr/bin/systemctl", *args], check=True, timeout=45,
                       stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    except (OSError, subprocess.SubprocessError):
        raise NasError("systemd konnte die NAS-Einbindung nicht ändern. Mount und Automount prüfen.") from None


def start(automount):
    systemctl("daemon-reload")
    if automount:
        systemctl("start", AUTOMOUNT)
    systemctl("start", MOUNT)


def apply(config, original, replacement):
    previous, options, old_line, _ = nas.entry(original.decode("utf-8"))
    new_line = nas.entry(replacement.decode("utf-8"))[2]
    auto = "x-systemd.automount" in options
    info = nas.FSTAB.lstat()
    if (not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_mode & 0o022
            or nas.FSTAB.read_bytes() != original):
        raise NasError("fstab wurde geändert oder ist nicht sicher. Bitte neu laden.")
    permissions = stat.S_IMODE(info.st_mode), info.st_gid
    atomic_write(BACKUP, original)
    try:
        if auto:
            systemctl("stop", MOUNT, AUTOMOUNT)
        else:
            systemctl("stop", MOUNT)
        if nas.FSTAB.read_bytes() != original:
            raise NasError("fstab wurde während des Wechsels geändert.")
        atomic_write(nas.FSTAB, replacement, *permissions)
        start(True)
        run_check(config, verify=True)
    except Exception as failure:
        # Restore the file even when stopping the new units fails.
        try:
            # Do not revert unrelated edits made while systemd was working.
            live = nas.FSTAB.read_bytes().decode("utf-8")
            active_line = nas.entry(live)[2]
            if active_line == new_line:
                restored = "".join(old_line if row == new_line else row for row in live.splitlines(keepends=True))
                atomic_write(nas.FSTAB, restored.encode("utf-8"), *permissions)
            elif active_line != old_line:
                raise NasError("Der NAS-Eintrag wurde anderweitig geändert.")
            try:
                systemctl("stop", MOUNT, AUTOMOUNT)
            except NasError:
                systemctl("stop", MOUNT)
            start(auto)
            if not nas.mounted(previous):
                raise NasError("Alter Mount fehlt.")
        except Exception:
            raise NasError("Rückkehr zur bisherigen Einbindung unvollständig. "
                           "fstab und /etc/lanlauncher/fstab.nas.bak prüfen.") from None
        reason = str(failure) if isinstance(failure, NasError) else "Einbindung fehlgeschlagen."
        raise NasError(reason + " Bisherige Konfiguration wiederhergestellt.") from None


def handle(request):
    if not isinstance(request, dict) or set(request) != {"action", "config"} or request["action"] not in ("test", "apply"):
        raise NasError("Unzulässige NAS-Aktion.")
    config = Config.parse(request["config"])
    with LOCK.open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise NasError("Eine andere NAS-Prüfung oder Änderung läuft.") from None
        original = nas.FSTAB.read_bytes()
        replacement = updated(original.decode("utf-8"), config).encode("utf-8")
        run_check(config)
        if request["action"] == "apply":
            apply(config, original, replacement)


def main():
    try:
        if os.getuid() != 0:
            raise NasError("Nur als systemd-Hilfsdienst ausführen.")
        raw = sys.stdin.buffer.readline(LIMIT + 1)
        if len(raw) > LIMIT:
            raise NasError("Anfrage zu groß.")
        data = json.loads(raw)
        if sys.argv[1:] == ["--verify"]:
            if not nas.mounted(Config.parse(data)):
                raise NasError("Der aktive CIFS-Mount entspricht nicht dem gewählten Ziel.")
            as_manager(nas.ROOT)
        elif len(sys.argv) == 3 and sys.argv[1] == "--probe":
            probe(Config.parse(data), Path(sys.argv[2]))
        elif len(sys.argv) == 1:
            handle(data)
        else:
            raise NasError("Ungültige Aktion.")
        response = {"ok": True}
    except NasError as exc:
        response = {"error": str(exc)}
    except Exception:
        response = {"error": "NAS-Hilfsdienst fehlgeschlagen. Installation und fstab prüfen."}
    print(json.dumps(response), flush=True)


if __name__ == "__main__":
    main()
