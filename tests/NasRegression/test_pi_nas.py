"""Linux NAS tests. Only temporary files, no root privileges, SMB server or systemd required."""
import hashlib
import contextlib
import io
import json
import os
from pathlib import Path
import socketserver
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import Request, urlopen

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "LanLauncher.Pi"))
import nas
import nas_helper as helper
import server
import service_migration

OLD = nas.DEFAULT
NEW = nas.Config("192.168.68.251", "LAN Daten", "LAN Party/Sommer 2026/Archiv")
OTHER = "# another disk\n//192.168.68.250/Daten /mnt/other cifs ro 0 0\n"
OPTIONS = "credentials=/etc/lanlauncher/nas-credentials,uid=1001,gid=1001,vers=3.0,_netdev,nofail,x-systemd.automount"


def fstab():
    return (OTHER + OLD.source + "\t" + str(nas.ROOT) + "  cifs " + OPTIONS + " 0 0 # keep\n"
            + "/dev/sda1 /srv ext4 defaults 0 2\n")


def library(root, game):
    (root / "Games").mkdir(parents=True)
    (root / "Mods").mkdir()
    (root / "catalog.json").write_text(json.dumps([
        {"id": game, "relativePath": "Games/game.zip"},
        {"id": "mod-" + game, "relativePath": "Mods/mod.exe"}
    ]), encoding="utf-8")
    (root / "Games/game.zip").write_bytes(b"game")
    (root / "Mods/mod.exe").write_bytes(b"mod")


def contents(root):
    return {str(p.relative_to(root)): p.read_bytes() for p in root.rglob("*") if p.is_file()}


class ConfigTests(unittest.TestCase):
    def test_roundtrip(self):
        self.assertEqual(nas.Config.parse(dict(ip=OLD.ip, share="Daten")), OLD)
        self.assertEqual(OLD.unc, r"\\192.168.68.250\Daten")
        self.assertEqual(NEW.unc, r"\\192.168.68.251\LAN Daten\LAN Party\Sommer 2026\Archiv")
        self.assertEqual(nas.Config.parse(dict(NEW._asdict(), folder=NEW.folder.replace("/", "\\"))), NEW)
        text = helper.updated(fstab(), NEW)
        self.assertIn(r"//192.168.68.251/LAN\040Daten/LAN\040Party/Sommer\0402026/Archiv", text)
        self.assertEqual(nas.entry(text)[0], NEW)
        self.assertTrue(text.startswith(OTHER))
        self.assertTrue(text.endswith(" 0 0 # keep\n/dev/sda1 /srv ext4 defaults 0 2\n"))
        self.assertIn("uid=1001,gid=1001", text)
        self.assertEqual(helper.updated(text, NEW), text)
        self.assertEqual(nas.entry(helper.updated(text, OLD))[0], OLD)
        legacy = fstab().replace("uid=1001", r"prefixpath=Alt\040Neu/Archiv,ip=192.168.68.250")
        self.assertEqual(nas.entry(legacy)[0].folder, "Alt Neu/Archiv")
        self.assertNotIn("prefixpath=", helper.updated(legacy, OLD))
        self.assertNotIn("ip=192", helper.updated(legacy, NEW))

    def test_input_rejected_on_both_sides(self):
        for key, values in {
            "ip": ["127.0.0.1", "localhost", "0.0.0.0", "224.1.1.1", "1.2.3.400", "1.2.3.4\n"],
            "share": ["", "LAN/data", "abc\\def", "guest,rw", "..", "a#bad", "name=bad", "a\nb", 5],
            "folder": [".", "..", "a/../b", "/a", r"\a", "C:/bad", "x//y", r"a\..\b", "a/",
                       "x/./y", "x/.. ", "NUL", "a. ", "a\0", "a,guest", "a%2fb", "a;" + "b",
                       "x" * 256, [], None],
            "credentials": ["secret"]
        }.items():
            for value in values:
                with self.subTest(key=key, value=value):
                    data = {**NEW._asdict(), key: value}
                    with self.assertRaises(nas.NasError):
                        nas.Config.parse(data)
                    with self.assertRaises(nas.NasError):
                        helper.handle({"action": "apply", "config": data})
        for request in [{"action": "restart", "config": NEW._asdict()},
                        {"action": "test", "config": NEW._asdict(), "path": "/etc"}]:
            with self.assertRaises(nas.NasError):
                helper.handle(request)

    def test_ambiguous_or_unsafe_fstab(self):
        for text in [OTHER, fstab() * 2, fstab().replace("cifs", "ext4"),
                     fstab().replace("nas-credentials", "other"), fstab().replace("nofail", "guest")]:
            with self.assertRaises(nas.NasError):
                helper.updated(text, NEW)

    def test_probe_permissions_and_no_data_changes(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            library(root, "first")
            before = contents(root)
            helper.check_access(root)
            self.assertEqual(contents(root), before)
            with patch.object(helper.secrets, "token_hex", return_value="existing"):
                previous = root / ".lanlauncher-test-existing"
                previous.write_bytes(b"keep")
                with self.assertRaisesRegex(nas.NasError, "Schreibrechte"):
                    helper.check_access(root)
                self.assertEqual(previous.read_bytes(), b"keep")
            for name in ("Games", "Mods", "catalog.json"):
                with self.subTest(name=name):
                    path = root / name
                    saved = root / (name + "-saved")
                    path.rename(saved)
                    with self.assertRaisesRegex(nas.NasError, name):
                        helper.check_access(root)
                    path.symlink_to(saved)
                    with self.assertRaisesRegex(nas.NasError, name):
                        helper.check_access(root)
                    path.unlink()
                    saved.rename(path)
            (root / "catalog.json").write_text("{}", encoding="utf-8")
            with self.assertRaisesRegex(nas.NasError, "Spieleliste"):
                helper.check_access(root)

    def test_probe_mount_uses_argument_vector_and_hides_diagnostics(self):
        with patch.object(nas, "FSTAB") as path, patch.object(subprocess, "run") as run, \
                patch.object(Path, "lstat") as info:
            info.return_value.st_uid = 0
            info.return_value.st_mode = 0o100600
            path.read_text.return_value = fstab()
            run.return_value.returncode = 32
            for code, error in ((13, "Anmeldung"), (2, "Unterordner")):
                run.return_value.stderr = ("mount error(%d): SECRET" % code).encode()
                with self.assertRaisesRegex(nas.NasError, error) as caught:
                    helper.probe(NEW, Path("/run/test"))
                self.assertNotIn("SECRET", str(caught.exception))
            cmd = run.call_args.args[0]
            self.assertIn(NEW.source, cmd)
            self.assertIn("credentials=" + nas.CREDENTIALS, cmd[-1])
            self.assertIn("nosharesock", cmd[-1])
            self.assertNotIn("x-systemd", cmd[-1])

    def test_connection_failure(self):
        with patch.object(nas.socket, "create_connection", side_effect=TimeoutError), \
                patch.object(helper, "run_worker") as run:
            with self.assertRaisesRegex(nas.NasError, "445"):
                helper.run_check(NEW)
            run.assert_not_called()

    def test_private_namespace_and_timeout_cleanup(self):
        with tempfile.TemporaryDirectory() as temp, patch.object(nas, "reachable"), \
                patch.object(helper, "run_worker", side_effect=nas.NasError("Zeitüberschreitung")) as run:
            target = Path(temp) / "probe"
            target.mkdir()
            with patch.object(tempfile, "mkdtemp", return_value=str(target)), \
                    self.assertRaisesRegex(nas.NasError, "Zeitüberschreitung"):
                helper.run_check(NEW)
            self.assertFalse(target.exists())
            command = run.call_args.args[0]
            self.assertEqual(command[:4], ["/usr/bin/unshare", "--mount", "--propagation", "private"])
            self.assertEqual(command[-2:], ["--probe", str(target)])
            self.assertEqual(json.loads(run.call_args.args[1]), NEW._asdict())

    def test_mountinfo_formats_and_stale_folder(self):
        source = NEW.source.replace(" ", r"\040")
        share = "//" + NEW.ip + r"/LAN\040Daten"
        folder = "/" + NEW.folder.replace(" ", r"\040")
        with patch.object(nas, "MOUNTINFO") as mountinfo:
            for root, device in [("/", source), (folder, source), (folder, share)]:
                mountinfo.read_text.return_value = f"1 0 0:23 {root} {nas.ROOT} rw - cifs {device} rw\n"
                self.assertTrue(nas.mounted(NEW))
                self.assertFalse(nas.mounted(NEW._replace(folder="Anderer Ordner")))
                self.assertFalse(nas.mounted(NEW._replace(folder="")))


class WorkerDiagnosticsTests(unittest.TestCase):
    def test_root_socket_unit_keeps_setuid_with_no_new_privileges(self):
        # Ubuntu systemd can remove CAP_SETUID from the effective and permitted
        # sets when an explicit User=root is combined with NoNewPrivileges.
        # The system service defaults to root; keep the bounding set intact.
        import configparser
        unit = Path(helper.__file__).with_name("lanlauncher-nas@.service")
        config = configparser.ConfigParser(interpolation=None)
        config.read(unit, encoding="utf-8")
        service = config["Service"]
        self.assertNotIn("User", service)
        self.assertNotIn("Group", service)
        self.assertEqual(service["NoNewPrivileges"], "true")
        self.assertEqual(set(service["CapabilityBoundingSet"].split()), {
            "CAP_SYS_ADMIN", "CAP_SETUID", "CAP_SETGID", "CAP_DAC_OVERRIDE",
            "CAP_DAC_READ_SEARCH", "CAP_CHOWN", "CAP_FOWNER", "CAP_SETPCAP", "CAP_KILL"
        })
        self.assertEqual(set(service["RestrictAddressFamilies"].split()),
                         {"AF_UNIX", "AF_INET", "AF_INET6", "AF_NETLINK"})
        self.assertEqual(service["StandardInput"], "socket")
        self.assertEqual(service["StandardOutput"], "socket")

    def test_worker_relays_all_capability_masks(self):
        message = (b"NAS-DIAG request context uid=0 gid=0 stdin=4096 stdout=4096 "
                   b"CapInh=0000000000000000 CapPrm=000000000020016f "
                   b"CapEff=000000000020016f CapBnd=00000000002001ef "
                   b"CapAmb=0000000000000000 NoNewPrivs=1 Seccomp=2")
        log = io.StringIO()
        with contextlib.redirect_stderr(log):
            helper.worker_diagnostics(message)
        self.assertEqual(log.getvalue().strip(), message.decode("ascii"))

    def test_sanitized_trace_and_command_errors(self):
        log = io.StringIO()
        with contextlib.redirect_stderr(log):
            try:
                raise PermissionError(13, "password=TOP_SECRET", "/private/TOP_SECRET")
            except PermissionError as exc:
                helper.log_exception("probe", exc)
            helper.command_diagnostics("mount", 32, b"mount error(13): Permission denied password=TOP_SECRET")
            helper.command_diagnostics("systemctl", 1, b"Failed to connect to bus. TOP_SECRET")
        self.assertIn("errno=13", log.getvalue())
        self.assertIn("type=PermissionError", log.getvalue())
        self.assertIn("function=test_sanitized_trace_and_command_errors", log.getvalue())
        self.assertIn("mount_errno=13", log.getvalue())
        self.assertIn("categories=SYSTEMD_BUS", log.getvalue())
        self.assertNotIn("TOP_SECRET", log.getvalue())

    def test_worker_stderr_and_timeout(self):
        code = ("import sys; sys.stderr.write('NAS-DIAG probe exception type=PermissionError errno=13\\n'); "
                "sys.stderr.write('password=TOP_SECRET\\n'); sys.stdout.write('{\"ok\": true}')")
        log = io.StringIO()
        with contextlib.redirect_stderr(log):
            result = helper.run_worker([sys.executable, "-c", code], b"{}", "probe")
            self.assertEqual(json.loads(result.stdout), {"ok": True})
            with self.assertRaisesRegex(nas.NasError, "Zeitüberschreitung"):
                helper.run_worker([sys.executable, "-c", "import time; time.sleep(20)"], b"", "probe", timeout=.2)
        self.assertIn("type=PermissionError errno=13", log.getvalue())
        self.assertIn("timeout", log.getvalue())
        self.assertNotIn("TOP_SECRET", log.getvalue())

    def test_accepted_socket_and_child_pipes(self):
        # Real connected AF_UNIX sockets, piped worker and protocol via fd 0/1
        # as in an Accept=yes systemd service. Only privileged operations are stubbed.
        source = str(Path(helper.__file__).parent)
        worker = ("import os, stat, sys, json; data=json.load(sys.stdin); "
                  "assert stat.S_ISFIFO(os.fstat(0).st_mode); assert stat.S_ISFIFO(os.fstat(1).st_mode); "
                  "assert stat.S_ISFIFO(os.fstat(2).st_mode); assert 'PASSWD' not in os.environ; "
                  "assert data['action']=='test'; print(json.dumps({'ok': True}))")
        script = ("import sys, json; sys.path.insert(0, " + repr(source) + "); import nas_helper as h; "
                  "h.os.getuid=lambda:0; "
                  "exec(" + repr("def handle(data):\n    result=h.run_worker([sys.executable, '-c', "
                                + repr(worker) + "], json.dumps(data).encode(), 'probe')\n"
                                "    assert json.loads(result.stdout)['ok']\n") + "); "
                  "h.handle=handle; sys.exit(h.main())")
        client, accepted = socket.socketpair()
        with client, accepted:
            process = subprocess.Popen([sys.executable, "-c", script], stdin=accepted, stdout=accepted,
                                       stderr=subprocess.PIPE, close_fds=True,
                                       env=dict(os.environ, PASSWD="TOP_SECRET"))
            try:
                accepted.close()
                client.settimeout(5)
                client.sendall(b'{"action":"test"}\n')
                with client.makefile("rb") as stream:
                    response = json.loads(stream.readline())
                _, stderr = process.communicate(timeout=5)
                self.assertEqual(response, {"ok": True}, stderr)
                self.assertEqual(process.returncode, 0)
                self.assertIn(b"stdin=49152", stderr)  # S_IFSOCK, not a terminal
                self.assertNotIn(b"TOP_SECRET", stderr)
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait()

    def test_unexpected_socket_failure_is_logged_and_nonzero(self):
        class Input:
            buffer = io.BytesIO(b'{"action":"test"}\n')

        with patch.object(helper.os, "getuid", return_value=0), \
                patch.object(sys, "stdin", Input()), patch.object(sys, "argv", ["nas_helper.py"]), \
                patch.object(helper, "handle", side_effect=RuntimeError("password=TOP_SECRET")), \
                contextlib.redirect_stderr(io.StringIO()) as err, \
                contextlib.redirect_stdout(io.StringIO()) as out:
            self.assertEqual(helper.main(), 1)
        self.assertIn("Details im systemd-Journal", json.loads(out.getvalue())["error"])
        self.assertIn("type=RuntimeError", err.getvalue())
        self.assertNotIn("TOP_SECRET", err.getvalue() + out.getvalue())

    def test_migration_preserves_custom_settings(self):
        original = ("[Unit]\nDescription=LAN Launcher NAS Management Server\n"
                    "ConditionPathIsMountPoint=/mnt/lanlauncher-nas\n"
                    "ConditionPathExists=/etc/lanlauncher/admin-key\n"
                    "RequiresMountsFor=/mnt/lanlauncher-nas\n"
                    "RequiresMountsFor=/mnt/custom /mnt/lanlauncher-nas\n"
                    "[Service]\nUser=lan-manager\nReadWritePaths=/mnt/lanlauncher-nas\n"
                    "ReadWritePaths=/srv/custom\n")
        result = service_migration.migrated(original)
        self.assertEqual(result.count("# LAN Launcher NAS migration:"), 3)
        self.assertIn("Description=LAN Launcher NAS Management Server", result)
        self.assertIn("ConditionPathExists=/etc/lanlauncher/admin-key", result)
        self.assertIn("RequiresMountsFor=/mnt/custom /mnt/lanlauncher-nas", result)
        self.assertIn("User=lan-manager", result)
        self.assertIn("ReadWritePaths=/srv/custom", result)
        self.assertEqual(service_migration.migrated(result), result)

    def test_cleanup_failure_does_not_mask_original(self):
        with patch.object(nas, "reachable"), patch.object(tempfile, "mkdtemp", return_value="/run/test-probe"), \
                patch.object(helper, "run_worker", side_effect=nas.NasError("original")), \
                patch.object(os, "rmdir", side_effect=PermissionError(13, "TOP_SECRET")), \
                contextlib.redirect_stderr(io.StringIO()) as log:
            with self.assertRaisesRegex(nas.NasError, "original"):
                helper.run_check(NEW)
            self.assertIn("cleanup exception", log.getvalue())
            self.assertNotIn("TOP_SECRET", log.getvalue())


class SocketWorker(socketserver.StreamRequestHandler):
    def handle(self):
        try:
            helper.handle(json.loads(self.rfile.readline(helper.LIMIT)))
            result = {"ok": True}
        except nas.NasError as exc:
            result = {"error": str(exc)}
        self.wfile.write(json.dumps(result).encode() + b"\n")


class SwitchTests(unittest.TestCase):
    """Use real HTTP, Unix socket, fstab parsing, atomic updates, guards and verification.
    Simulate only privileged operations and the two NAS directories behind the fixed mount.
    """
    def replace(self, module, name, *args, **kwargs):
        change = patch.object(module, name, *args, **kwargs)
        self.addCleanup(change.stop)
        return change.start()

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        self.replace(nas, "FSTAB", base / "fstab")
        self.replace(nas, "ROOT", base / "mount")
        self.replace(nas, "MOUNTINFO", base / "mountinfo")
        self.replace(nas, "SOCKET", str(base / "worker.sock"))
        self.replace(helper, "BACKUP", base / "backup")
        self.replace(helper, "LOCK", base / "lock")
        self.roots = {OLD: base / "old", NEW: base / "new"}
        for config, root in self.roots.items():
            library(root, root.name)
        self.files = [contents(root) for root in self.roots.values()]
        self.original = fstab().encode()
        nas.FSTAB.write_bytes(self.original)
        nas.FSTAB.chmod(0o644)
        self.mount(OLD)
        self.replace(helper.os, "fchown")
        lstat = Path.lstat

        def owner(path):
            result = lstat(path)
            if path == nas.FSTAB:
                return os.stat_result((*result[:4], 0, *result[5:]))
            return result
        self.replace(Path, "lstat", owner)
        self.commands = []
        self.failure = None
        self.replace(helper, "systemctl", self.systemctl)
        self.check = self.replace(helper, "run_check", side_effect=self.run_check)
        self.replace(server, "PLAYERS", {})
        self.replace(server.Handler, "log_message", lambda *_: None)
        self.serve(socketserver.UnixStreamServer(nas.SOCKET, SocketWorker))
        self.http = server.ThreadingHTTPServer(("127.0.0.1", 0), server.Handler)
        self.http.root = nas.ROOT
        self.http.catalog_path = nas.ROOT / "catalog.json"
        self.http.admin_key = True
        self.http.admin_digest = hashlib.sha256(b"test-key").digest()
        self.http.nas = nas.Manager()
        self.serve(self.http)

    def serve(self, service):
        self.addCleanup(service.server_close)
        self.addCleanup(service.shutdown)
        threading.Thread(target=service.serve_forever, args=(.02,), daemon=True).start()

    def mount(self, config):
        if nas.ROOT.is_symlink():
            nas.ROOT.unlink()
        nas.ROOT.symlink_to(self.roots[config])
        source = config.source.replace(" ", r"\040")
        nas.MOUNTINFO.write_text("22 1 0:33 / %s rw - cifs %s rw,vers=3.0\n" % (nas.ROOT, source))

    def run_check(self, config, verify=False):
        if verify:
            if self.failure == "verify" or not nas.mounted(config):
                raise nas.NasError("Falscher Mount.")
            helper.check_access(nas.ROOT.resolve())  # the simulated mount is a symlink
        else:
            helper.check_access(self.roots[config])

    def systemctl(self, *args):
        self.commands.append(args)
        if args[0] == "stop":
            nas.MOUNTINFO.write_text("")
        if args == ("start", helper.MOUNT):
            config = nas.current()
            if config == NEW and self.failure == "mount":
                raise nas.NasError("Mount fehlgeschlagen.")
            self.mount(config)

    def api(self, path, body=None, expected=200, key="test-key"):
        req = Request("http://127.0.0.1:%s/api/%s" % (self.http.server_port, path),
                      data=None if body is None else json.dumps(body).encode(),
                      headers={"X-Admin-Key": key, "Content-Type": "application/json"})
        try:
            response = urlopen(req, timeout=5)
        except HTTPError as exc:
            response = exc
        with response:
            result = json.load(response)
            self.assertEqual(response.status, expected, result)
            self.assertNotIn("credentials", str(result))
            return result

    def test_auth_validation_and_no_changes_during_test(self):
        for path, data in [("admin/nas", None), ("admin/nas/test", {}), ("admin/nas/apply", {})]:
            self.api(path, data, 401, key="invalid")
        self.api("admin/nas/apply", dict(NEW._asdict(), folder="../secret"), 400)
        self.check.assert_not_called()
        self.assertEqual(self.api("admin/nas/test", NEW._asdict())["unc"], NEW.unc)
        self.assertFalse(self.commands)
        self.assertFalse(helper.BACKUP.exists())
        self.assertEqual(nas.FSTAB.read_bytes(), self.original)
        self.assertEqual(self.files, [contents(root) for root in self.roots.values()])

    def test_success_and_restart(self):
        self.assertEqual(self.api("capabilities")["smbShare"], OLD.unc)
        self.api("admin/nas/apply", NEW._asdict())
        self.assertEqual(helper.BACKUP.read_bytes(), self.original)
        self.assertEqual(helper.BACKUP.stat().st_mode & 0o777, 0o600)
        self.assertEqual(nas.FSTAB.stat().st_mode & 0o777, 0o644)
        self.assertEqual(self.commands, [("stop", helper.MOUNT, helper.AUTOMOUNT),
                                         ("daemon-reload",), ("start", helper.AUTOMOUNT),
                                         ("start", helper.MOUNT)])
        self.assertEqual(nas.current(), NEW)
        self.http.nas = nas.Manager()
        self.assertEqual(self.api("capabilities")["smbShare"], NEW.unc)
        self.assertEqual(self.api("games")[0]["id"], "new")
        self.assertEqual(self.api("games/new/package-location")["relativePath"], "Games/game.zip")
        self.assertEqual(self.api("games/mod-new/package-location")["relativePath"], "Mods/mod.exe")
        self.api("games/old/package-location", expected=404)
        self.api("games/new/package", expected=409)
        self.assertEqual(self.files, [contents(root) for root in self.roots.values()])
        self.api("admin/nas/apply", OLD._asdict())
        self.assertEqual(self.api("capabilities")["smbShare"], OLD.unc)
        self.assertEqual(self.api("games")[0]["id"], "old")

    def test_failed_mount_and_failed_verification_restore_previous_target(self):
        for failure in ("mount", "verify"):
            with self.subTest(failure=failure):
                self.failure = failure
                msg = self.api("admin/nas/apply", NEW._asdict(), 400)["error"]
                self.assertIn("wiederhergestellt", msg)
                self.assertEqual(nas.FSTAB.read_bytes(), self.original)
                self.assertEqual(self.api("capabilities")["smbShare"], OLD.unc)
                self.assertTrue(nas.mounted(OLD))
                self.assertEqual(self.files, [contents(root) for root in self.roots.values()])

    def test_invalid_target_keeps_previous_mount(self):
        (self.roots[NEW] / "Mods").rename(self.roots[NEW] / "other")
        self.assertIn("Mods", self.api("admin/nas/apply", NEW._asdict(), 400)["error"])
        self.assertFalse(self.commands)
        self.assertEqual(nas.FSTAB.read_bytes(), self.original)

    def test_rollback_keeps_other_fstab_changes(self):
        def verify(config, verify=False):
            if verify:
                with nas.FSTAB.open("ab") as stream:
                    stream.write(b"# unrelated edit\n")
                raise nas.NasError("Falscher Mount.")
        self.check.side_effect = verify
        self.api("admin/nas/apply", NEW._asdict(), 400)
        self.assertEqual(nas.FSTAB.read_bytes(), self.original + b"# unrelated edit\n")
        self.assertTrue(nas.mounted(OLD))

    def test_rollback_reloads_fstab_even_if_new_mount_cannot_stop(self):
        def systemctl(*args):
            if args[0] == "stop" and nas.current() == OLD and nas.mounted(NEW):
                self.commands.append(args)
                raise nas.NasError("Mount noch in Benutzung.")
            return self.systemctl(*args)

        self.failure = "verify"
        with patch.object(helper, "systemctl", side_effect=systemctl):
            message = self.api("admin/nas/apply", NEW._asdict(), 400)["error"]
        self.assertIn("unvollständig", message)
        self.assertEqual(nas.FSTAB.read_bytes(), self.original)
        self.assertEqual(self.commands[-1], ("daemon-reload",))
        self.assertTrue(nas.mounted(NEW))  # never force-unmount or pretend rollback succeeded
        self.assertEqual(self.files, [contents(root) for root in self.roots.values()])

    def test_existing_entry_without_automount(self):
        nas.FSTAB.write_bytes(self.original.replace(b",x-systemd.automount", b""))
        self.api("admin/nas/apply", NEW._asdict())
        self.assertEqual(self.commands[0], ("stop", helper.MOUNT))
        self.assertIn("x-systemd.automount", nas.entry(nas.FSTAB.read_text())[1])
        self.assertTrue(nas.mounted(NEW))

    def test_unmounted_or_wrong_mount_never_serves_local_data(self):
        nas.MOUNTINFO.write_text("22 1 0:33 / %s rw - autofs systemd-1 rw\n" % nas.ROOT)
        self.api("games", expected=503)
        self.mount(NEW)
        self.api("games", expected=503)
        self.api("admin/games/register", dict(id="extra", name="demo", version="1", relativePath="Games/game.zip"), 503)
        with patch.object(nas, "reachable", side_effect=nas.NasError("Offline")):
            self.assertFalse(self.api("admin/nas")["connected"])
        self.api("admin/nas/apply", NEW._asdict())
        with patch.object(nas, "reachable"):
            status = self.api("admin/nas")
            self.assertEqual(status["unc"], NEW.unc)
            self.assertTrue(status["connected"])
        self.assertEqual(self.files, [contents(root) for root in self.roots.values()])

    def test_transfer_lock_and_expiry(self):
        transfer = dict(clientId="player", active=True, token="a" * 32, smbShare=OLD.unc)
        self.api("transfers", transfer, 401)
        self.api("join", dict(clientId="player", name="test"))
        self.api("transfers", transfer)
        other = dict(transfer, token="b" * 32)
        self.api("transfers", other)
        self.api("transfers", dict(transfer, active=False))
        self.api("admin/nas/apply", NEW._asdict(), 409)
        self.check.assert_not_called()
        with patch.object(nas.time, "monotonic", return_value=time.monotonic() + 100):
            self.http.nas.active()
        self.api("admin/nas/apply", NEW._asdict())
        self.api("transfers", transfer, 409)

    def test_switch_and_requests_are_mutually_exclusive(self):
        with self.http.nas.access():
            self.api("admin/nas/apply", NEW._asdict(), 409)
        self.api("join", dict(clientId="player", name="test"))

        def while_switching(*_):
            self.api("games", expected=409)
            self.api("transfers", dict(clientId="player", active=True, token="a" * 32, smbShare=OLD.unc), 409)
            self.api("admin/nas/apply", OLD._asdict(), 409)
        with patch.object(nas, "helper", side_effect=while_switching):
            self.http.nas.apply(NEW)
        self.assertEqual(self.api("games")[0]["id"], "old")


if __name__ == "__main__":
    unittest.main(verbosity=2)
