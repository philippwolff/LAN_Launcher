#!/usr/bin/python3
"""Root-only systemd socket worker. Never accept paths, commands or options from HTTP."""
import fcntl
import json
import os
from pathlib import Path
import pwd
import re
import secrets
import signal
import stat
import subprocess
import sys
import tempfile
import traceback

import nas
from nas import Config, NasError

BACKUP = Path("/etc/lanlauncher/fstab.nas.bak")
LOCK = Path("/run/lanlauncher-nas.lock")
MOUNT = r"mnt-lanlauncher\x2dnas.mount"
AUTOMOUNT = r"mnt-lanlauncher\x2dnas.automount"
WORKER = ["/usr/bin/python3", "-EsB", str(Path(__file__).resolve())]
LIMIT = 8192
# The socket is a protocol, not a terminal. Do not inherit password variables,
# user PATHs, locale-specific messages or bus addresses into root commands.
COMMAND_ENV = {"PATH": "/usr/sbin:/usr/bin:/sbin:/bin", "LANG": "C", "LC_ALL": "C"}
GENERIC_ERROR = "NAS-Hilfsdienst fehlgeschlagen. Details im systemd-Journal."
DIAGNOSTIC_PREFIX = "NAS-DIAG"


class WorkerFailure(NasError):
    """The worker itself failed, not merely a rejected NAS configuration."""


def diagnostic(stage, event, **fields):
    # Only caller-defined stages/events and non-secret scalar fields are used.
    # No exception messages, source lines, local variables, request data, paths,
    # credentials, subprocess command lines or environment contents.
    print(DIAGNOSTIC_PREFIX, stage, event, *(
        f"{key}={value}" for key, value in fields.items()), file=sys.stderr, flush=True)


def log_exception(stage, exc):
    diagnostic(stage, "exception", type=type(exc).__name__,
               errno=exc.errno if isinstance(exc, OSError) else None)
    for frame in traceback.extract_tb(exc.__traceback__):
        # Filename basename and function from our code / stdlib, not frame locals.
        diagnostic(stage, "frame", file=Path(frame.filename).name, line=frame.lineno,
                   function=frame.name.replace(" ", "_"))


def context(stage):
    try:
        # Fixed allowlist, no environment dump or command arguments.
        allowed = {"CapInh", "CapPrm", "CapEff", "CapBnd", "CapAmb", "NoNewPrivs", "Seccomp"}
        fields = {}
        for line in Path("/proc/self/status").read_text().splitlines():
            key, _, value = line.partition(":")
            if key in allowed and re.fullmatch(r"[a-fA-F0-9]+", value.strip()):
                fields[key] = value.strip()
        diagnostic(stage, "context", uid=os.geteuid(), gid=os.getegid(),
                   stdin=stat.S_IFMT(os.fstat(0).st_mode),
                   stdout=stat.S_IFMT(os.fstat(1).st_mode), **fields)
    except OSError as exc:
        log_exception(stage, exc)


def command_diagnostics(stage, code, stderr):
    # Commands may echo mount options or passwords on error. Keep only the
    # numeric errno and known error categories, never arbitrary stderr text.
    raw = stderr or b""
    mount_errno = re.search(rb"mount error\((\d{1,4})\)", raw)
    categories = {
        b"operation not permitted": "EPERM",
        b"permission denied": "EACCES",
        b"no such file or directory": "ENOENT",
        b"invalid argument": "EINVAL",
        b"device or resource busy": "EBUSY",
        b"connection timed out": "TIMEOUT",
        b"unable to apply new capability set": "CAPABILITY_SET",
        b"failed to connect to bus": "SYSTEMD_BUS",
    }
    findings = ",".join(value for phrase, value in categories.items() if phrase in raw.lower())
    diagnostic(stage, "command", exit=code, stderr_bytes=len(raw),
               mount_errno=int(mount_errno[1]) if mount_errno else None,
               categories=findings or "none")


def worker_diagnostics(stderr):
    # Only our own tightly constrained diagnostics can be relayed from the
    # Python worker. All mount/systemctl output is already classified there.
    # unshare/runtime diagnostics outside this format get a safe summary.
    for line in (stderr or b"").splitlines():
        if re.fullmatch(rb"NAS-DIAG (?:request|lock|configuration|reachability|namespace|mount|identity|"
                        rb"access|verify|probe|cleanup|systemctl|apply|rollback|response)"
                        rb" (?:context|exception|frame|command|start|ok|rejected|timeout)"
                        rb"(?: (?:uid|gid|stdin|stdout|CapInh|CapPrm|CapEff|CapBnd|CapAmb|NoNewPrivs|Seccomp|type|errno|"
                        rb"file|line|function|exit|stderr_bytes|mount_errno|categories|seconds)"
                        rb"=[A-Za-z0-9_.,<>/+:-]{1,128}){0,14}", line):
            print(line.decode("ascii"), file=sys.stderr, flush=True)


def run_worker(command, data, stage, timeout=35):
    # All stdio is replaced with private pipes; the accepted socket and lock
    # cannot survive exec. A new process group also covers mount.cifs on timeout.
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, close_fds=True, start_new_session=True,
                          cwd="/", env=COMMAND_ENV) as process:
        try:
            stdout, stderr = process.communicate(data, timeout=timeout)
        except subprocess.TimeoutExpired:
            diagnostic(stage, "timeout", seconds=timeout)
            try:
                os.killpg(process.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            stdout, stderr = process.communicate()
            worker_diagnostics(stderr)
            command_diagnostics(stage, process.returncode, stderr)
            raise NasError("Zeitüberschreitung bei der NAS-Prüfung.") from None
        worker_diagnostics(stderr)
        if process.returncode or stderr:
            command_diagnostics(stage, process.returncode, stderr)
        return subprocess.CompletedProcess(command, process.returncode, stdout, stderr)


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
        except OSError as exc:
            log_exception("access", exc)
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
        except OSError as exc:
            log_exception("access", exc)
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
    except OSError as exc:
        log_exception("access", exc)
        raise NasError("catalog.json ist nicht lesbar oder nicht beschreibbar.") from None
    except (ValueError, RecursionError):
        raise NasError("catalog.json enthält keine gültige Spieleliste.") from None


def as_manager(root):
    diagnostic("identity", "start")
    try:
        account = pwd.getpwnam("lan-manager")
        os.initgroups(account.pw_name, account.pw_gid)
        os.setgid(account.pw_gid)
        os.setuid(account.pw_uid)
    except (OSError, KeyError) as exc:
        log_exception("identity", exc)
        raise NasError("Benutzerwechsel zu lan-manager fehlgeschlagen. systemd-Journal prüfen.") from None
    context("identity")
    if (account.pw_uid == 0 or os.getresuid() != (account.pw_uid,) * 3
            or os.getresgid() != (account.pw_gid,) * 3):
        raise NasError("Rechte des Prüfprozesses konnten nicht sicher reduziert werden.")
    diagnostic("access", "start")
    check_access(root)
    diagnostic("access", "ok")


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
    diagnostic("mount", "start")
    result = subprocess.run(["/usr/bin/mount", "-n", "-t", "cifs", config.source, str(target),
                             "-o", ",".join(options)], stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, close_fds=True,
                            cwd="/", env=COMMAND_ENV)
    if result.returncode:
        command_diagnostics("mount", result.returncode, result.stderr)
        if b"(13)" in result.stderr:
            raise NasError("SMB-Anmeldung oder Zugriff verweigert. Zugangsdaten und Rechte prüfen.")
        if b"(2)" in result.stderr or b"(20)" in result.stderr:
            raise NasError("SMB-Freigabe oder Unterordner fehlt. Pfad und Schreibweise prüfen.")
        raise NasError("SMB-Einbindung fehlgeschlagen. Freigabe, Unterordner, Anmeldung und SMB 3.0 prüfen.")
    if not nas.mounted(config, target):
        raise NasError("Die SMB-Einbindung verweist nicht auf den gewählten Unterordner.")
    diagnostic("mount", "ok")
    as_manager(target)


def run_check(config, verify=False):
    target = None
    stage = "verify" if verify else "probe"
    if verify:
        command = WORKER + ["--verify"]
    else:
        diagnostic("reachability", "start")
        nas.reachable(config)
        diagnostic("namespace", "start")
        target = tempfile.mkdtemp(dir="/run", prefix="lanlauncher-")
        command = ["/usr/bin/unshare", "--mount", "--propagation", "private",
                   *WORKER, "--probe", target]
    try:
        result = run_worker(command, json.dumps(config._asdict(), ensure_ascii=False).encode(), stage)
        if result.returncode:
            raise WorkerFailure("NAS-Prüfdienst fehlgeschlagen. Details im systemd-Journal.")
        try:
            report = json.loads(result.stdout)
        except (ValueError, UnicodeError) as exc:
            log_exception(stage, exc)
            raise WorkerFailure("Ungültige Antwort des NAS-Prüfdienstes. systemd-Journal prüfen.") from None
        if not isinstance(report, dict) or report.get("ok") is not True:
            if isinstance(report, dict) and isinstance(report.get("error"), str):
                raise NasError(report["error"])
            raise WorkerFailure("Ungültige Antwort des NAS-Prüfdienstes. systemd-Journal prüfen.")
        diagnostic(stage, "ok")
    except BaseException:
        # A cleanup error must not replace the original diagnostic.
        if target:
            try:
                os.rmdir(target)
            except OSError as exc:
                log_exception("cleanup", exc)
        raise
    else:
        if target:
            try:
                os.rmdir(target)  # Only the empty mountpoint in the parent namespace.
            except OSError as exc:
                log_exception("cleanup", exc)
                raise WorkerFailure("Temporärer NAS-Mountpunkt konnte nicht entfernt werden.") from None


def systemctl(*args):
    diagnostic("systemctl", "start", action=args[0])
    try:
        result = subprocess.run(["/usr/bin/systemctl", "--system", "--no-ask-password", *args],
                                timeout=45, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE, close_fds=True, cwd="/", env=COMMAND_ENV)
        if not result.returncode:
            return
        command_diagnostics("systemctl", result.returncode, result.stderr)
    except (OSError, subprocess.SubprocessError) as exc:
        log_exception("systemctl", exc)
        if isinstance(exc, subprocess.TimeoutExpired):
            command_diagnostics("systemctl", "timeout", exc.stderr)
    raise NasError("systemd konnte die NAS-Einbindung nicht ändern. Mount und Automount prüfen.")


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
        if not isinstance(failure, NasError):
            log_exception("apply", failure)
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
                try:
                    systemctl("stop", MOUNT, AUTOMOUNT)
                except NasError:
                    systemctl("stop", MOUNT)
            except NasError:
                # The old fstab is already on disk; make systemd use it even
                # when the new mount is busy. Never force or lazy-unmount.
                systemctl("daemon-reload")
                raise
            start(auto)
            if not nas.mounted(previous):
                raise NasError("Alter Mount fehlt.")
        except Exception as exc:
            log_exception("rollback", exc)
            raise WorkerFailure("Rückkehr zur bisherigen Einbindung unvollständig. "
                           "fstab und /etc/lanlauncher/fstab.nas.bak prüfen.") from None
        reason = str(failure) if isinstance(failure, NasError) else "Einbindung fehlgeschlagen."
        error = NasError if isinstance(failure, NasError) and not isinstance(failure, WorkerFailure) else WorkerFailure
        raise error(reason + " Bisherige Konfiguration wiederhergestellt.") from None


def handle(request):
    if not isinstance(request, dict) or set(request) != {"action", "config"} or request["action"] not in ("test", "apply"):
        raise NasError("Unzulässige NAS-Aktion.")
    config = Config.parse(request["config"])
    diagnostic("lock", "start")
    with LOCK.open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise NasError("Eine andere NAS-Prüfung oder Änderung läuft.") from None
        diagnostic("configuration", "start")
        original = nas.FSTAB.read_bytes()
        replacement = updated(original.decode("utf-8"), config).encode("utf-8")
        run_check(config)
        if request["action"] == "apply":
            apply(config, original, replacement)


def main():
    stage = "request"
    exit_code = 0
    try:
        if os.getuid() != 0:
            raise NasError("Nur als systemd-Hilfsdienst ausführen.")
        context(stage)
        raw = sys.stdin.buffer.readline(LIMIT + 1)
        if len(raw) > LIMIT:
            raise NasError("Anfrage zu groß.")
        try:
            data = json.loads(raw)
        except (ValueError, RecursionError):
            raise NasError("Ungültige NAS-Anfrage.") from None
        if sys.argv[1:] == ["--verify"]:
            stage = "verify"
            if not nas.mounted(Config.parse(data)):
                raise NasError("Der aktive CIFS-Mount entspricht nicht dem gewählten Ziel.")
            as_manager(nas.ROOT)
        elif len(sys.argv) == 3 and sys.argv[1] == "--probe":
            stage = "probe"
            probe(Config.parse(data), Path(sys.argv[2]))
        elif len(sys.argv) == 1:
            handle(data)
        else:
            raise NasError("Ungültige Aktion.")
        response = {"ok": True}
    except WorkerFailure as exc:
        log_exception(stage, exc)
        response = {"error": str(exc)}
        exit_code = 1
    except NasError as exc:
        # Known failures are protocol replies, not crashed services. Log the
        # call site without the message (it can include input on future changes).
        diagnostic(stage, "rejected")
        response = {"error": str(exc)}
    except Exception as exc:
        log_exception(stage, exc)
        response = {"error": GENERIC_ERROR}
        exit_code = 1
    try:
        print(json.dumps(response), flush=True)
    except OSError as exc:
        log_exception("response", exc)
        return 1
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
