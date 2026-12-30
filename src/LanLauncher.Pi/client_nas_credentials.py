"""Local, service-owned storage for the single client SMB login.

The password must be recoverable for SMB authentication. Never store it in the
NAS catalogue, the source tree, command-line arguments, logs, or admin responses.
"""
import json
import os
import stat
import tempfile

ACCOUNT = "launcher_admin"
LOGIN_HEADER = "X-LANLauncher-NAS-Auth"


class CredentialError(Exception):
    pass


class Store:
    def __init__(self, path):
        self.path = path

    @staticmethod
    def validate_password(password):
        # Keep spaces and Unicode unchanged; NUL cannot be passed to Windows WNet.
        if (not isinstance(password, str) or not password or len(password) > 1024
                or any(ord(char) < 32 or ord(char) == 127 for char in password)):
            raise CredentialError("Ungültiges NAS-Passwort (1–1024 Zeichen, keine Steuerzeichen).")
        try:
            password.encode("utf-8")
            if len(password.encode("utf-16-le")) // 2 > 1024:
                raise CredentialError("NAS-Passwort ist zu lang.")
        except UnicodeError:
            raise CredentialError("Ungültige Passwortzeichen.") from None
        return password

    def load(self):
        try:
            fd = os.open(self.path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
        except FileNotFoundError:
            return None
        except OSError:
            raise CredentialError("NAS-Client-Zugangsdaten können nicht sicher gelesen werden.") from None
        try:
            info = os.fstat(fd)
            if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid()
                    or info.st_mode & 0o077 or info.st_size > 65536):
                raise CredentialError("NAS-Client-Zugangsdaten benötigen eine reguläre Datei mit Modus 0600.")
            with os.fdopen(fd, encoding="utf-8") as stream:
                fd = None
                data = json.load(stream)
            if (not isinstance(data, dict) or data.get("username") != ACCOUNT
                    or not isinstance(data.get("share"), str) or not data["share"].startswith("\\\\")):
                raise CredentialError("NAS-Client-Zugangsdaten sind ungültig.")
            self.validate_password(data.get("password"))
            return data
        except (OSError, ValueError, UnicodeError, RecursionError):
            raise CredentialError("NAS-Client-Zugangsdaten können nicht sicher gelesen werden.") from None
        finally:
            if fd is not None:
                os.close(fd)

    def save(self, share, password):
        self.validate_password(password)
        # systemd creates the private service-owned parent; a custom path must
        # likewise point to a dedicated local directory, not the NAS.
        self.path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        parent = self.path.parent.lstat()
        if (not stat.S_ISDIR(parent.st_mode) or parent.st_uid != os.geteuid()
                or parent.st_mode & 0o077):
            raise CredentialError("NAS-Client-Passwortablage benötigt einen privaten Dienstordner (0700).")
        fd, temp = tempfile.mkstemp(prefix=".client-nas-", dir=self.path.parent)
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as stream:
                os.fchmod(stream.fileno(), 0o600)
                json.dump({"username": ACCOUNT, "share": share, "password": password}, stream)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temp, self.path)
        finally:
            try:
                os.unlink(temp)
            except FileNotFoundError:
                pass

    def clear(self):
        self.path.unlink(missing_ok=True)

    @staticmethod
    def matches(data, share):
        return data is not None and data["share"].casefold() == share.casefold()
