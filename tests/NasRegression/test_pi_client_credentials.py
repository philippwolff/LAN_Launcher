"""Client NAS-login security and persistence regression tests, no live sockets needed."""
import hashlib
import json
import os
import shutil
import ssl
import subprocess
import threading
from urllib.error import HTTPError, URLError
from urllib.request import Request as WebRequest, urlopen
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "LanLauncher.Pi"))
import client_nas_credentials as credentials
import server

SHARE = r"\\nas\Daten\LAN"
OTHER = r"\\other\Daten"
PASSWORD = "Synthetic-test-\u00e4 password "
ADMIN = "test-admin-key"


class Request(server.Handler):
    def __init__(self, state, command, path, *, secure=False, admin=False, opt_in=True, body=None):
        self.server = state
        self.command = command
        self.path = path
        self.connection = object()
        self.tls = secure
        self.headers = {"X-Forwarded-Proto": "https"}  # Cannot substitute for genuine TLS.
        if admin:
            self.headers["X-Admin-Key"] = ADMIN
        if opt_in:
            self.headers[credentials.LOGIN_HEADER] = "1"
        self.data = body
        self.read_body = False
        self.response = None

    def secure_transport(self):
        return self.tls

    def body(self):
        self.read_body = True
        return self.data

    def send_json(self, status, data):
        self.response = (status, data)
        return self.response


class ClientCredentialTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.directory = Path(self.temp.name)
        self.path = self.directory / "client-nas.json"
        self.store = credentials.Store(self.path)
        self.state = SimpleNamespace(
            nas=None, smb_share=SHARE, admin_key=True, https_port=8443,
            admin_digest=hashlib.sha256(ADMIN.encode()).digest(),
            client_nas_credentials=self.store
        )
        self.addCleanup(server.PLAYERS.clear)
        server.PLAYERS.clear()

    def api(self, command, path, **kwargs):
        request = Request(self.state, command, path, **kwargs)
        request.dispatch()
        return request

    def join(self, **kwargs):
        kwargs.setdefault("body", {"name": "player", "clientId": "client"})
        return self.api("POST", "/api/join", **kwargs).response

    def assert_no_password(self, response):
        self.assertNotIn(PASSWORD, json.dumps(response, ensure_ascii=False))
        self.assertNotIn("password", response[1])

    def test_secure_configuration_and_rotation(self):
        route = "/api/admin/nas/credentials"
        denied = self.api("PUT", route, secure=True, body={"password": PASSWORD})
        self.assertEqual(denied.response[0], 401)
        self.assertFalse(denied.read_body)
        insecure = self.api("PUT", route, secure=False, admin=True, body={"password": PASSWORD})
        self.assertEqual(insecure.response[0], 426)
        self.assertFalse(insecure.read_body)
        self.assertFalse(self.path.exists())
        saved = self.api("PUT", route, secure=True, admin=True, body={"password": PASSWORD})
        self.assertEqual(saved.response[0], 200)
        self.assertTrue(saved.response[1]["configured"])
        self.assertTrue(saved.response[1]["matchesCurrentNas"])
        self.assert_no_password(saved.response)
        self.assertEqual(self.path.stat().st_mode & 0o777, 0o600)
        self.assertEqual(self.store.load()["password"], PASSWORD)
        # Re-open persisted storage as on a server restart.
        self.state.client_nas_credentials = credentials.Store(self.path)
        status = self.api("GET", route, secure=True, admin=True).response
        self.assert_no_password(status)
        join = self.join(secure=True)
        self.assertEqual(join[1]["role"], "User")
        self.assertEqual(join[1]["nasLogin"], {
            "mode": "automatic", "username": "launcher_admin", "password": PASSWORD, "share": SHARE
        })
        admin_join = self.join(secure=True, admin=True)
        self.assertEqual(admin_join[1]["nasLogin"], join[1]["nasLogin"])
        self.assertEqual(admin_join[1]["role"], "Admin")
        newer = "Updated test password"
        updated = self.api("PUT", route, secure=True, admin=True, body={"password": newer})
        self.assertEqual(updated.response[0], 200)
        self.assertEqual(self.join(secure=True)[1]["nasLogin"]["password"], newer)
        clear = self.api("DELETE", route, secure=True, admin=True).response
        self.assertEqual(clear[0], 200)
        self.assertFalse(clear[1]["configured"])
        self.assertEqual(self.join(secure=True)[1]["nasLogin"], {"mode": "manual"})

    def test_join_only_discloses_to_opted_in_tls_client_and_correct_target(self):
        self.store.save(SHARE, PASSWORD)
        self.assertEqual(self.join(secure=False)[1]["nasLogin"]["mode"], "httpsRequired")
        self.assert_no_password(self.join(secure=False))
        self.assertEqual(self.join(secure=False, admin=True)[0], 426)
        self.assertNotIn("nasLogin", self.join(secure=True, opt_in=False)[1])
        invalid = self.join(secure=True, body={"name": "x", "clientId": "client"})
        self.assertEqual(invalid[0], 400)
        self.assert_no_password(invalid)
        self.join(secure=True)
        duplicate = self.join(secure=True, body={"name": "player", "clientId": "other"})
        self.assertEqual(duplicate[0], 409)
        self.assert_no_password(duplicate)
        self.state.smb_share = OTHER
        switched = self.join(secure=True)
        self.assertEqual(switched[1]["nasLogin"], {"mode": "unavailable"})
        self.assert_no_password(switched)
        # Real transport proof is not derived from forwarding headers.
        request = Request(self.state, "GET", "/api/health")
        self.assertFalse(server.Handler.secure_transport(request))

    def test_password_validation_file_permissions_and_no_symlink_follow(self):
        self.store.save(SHARE, PASSWORD)
        route = "/api/admin/nas/credentials"
        for value in (None, {}, "", "a\0b", "a\nb", "a" * 1025):
            result = self.api("PUT", route, secure=True, admin=True, body={"password": value}).response
            self.assertEqual(result[0], 400)
            self.assert_no_password(result)
        self.assertEqual(self.store.load()["password"], PASSWORD)
        self.path.chmod(0o644)
        self.assertEqual(self.join(secure=True)[1]["nasLogin"], {"mode": "unavailable"})
        self.path.unlink()
        target = self.directory / "other.json"
        target.write_text(json.dumps({"username": "launcher_admin", "share": SHARE, "password": PASSWORD}))
        self.path.symlink_to(target)
        self.assertEqual(self.join(secure=True)[1]["nasLogin"], {"mode": "unavailable"})
        self.assertTrue(target.exists())
        self.store.save(SHARE, "replacement")
        self.assertEqual(self.store.load()["password"], "replacement")
        self.assertTrue(target.exists())

    def test_http_only_server_never_accepts_password_even_if_admin(self):
        self.state.https_port = None
        response = self.api("PUT", "/api/admin/nas/credentials", admin=True, body={"password": PASSWORD})
        self.assertEqual(response.response[0], 426)
        self.assertFalse(response.read_body)
        self.assertFalse(self.path.exists())
        self.assertEqual(self.join()[1]["nasLogin"], {"mode": "manual"})


@unittest.skipUnless(shutil.which("openssl"), "OpenSSL is required for the TLS wire test")
class TlsWireTests(unittest.TestCase):
    def test_authentication_over_real_tls_and_http(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            cert, key = root / "test.crt", root / "test.key"
            subprocess.run([
                "openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                "-keyout", str(key), "-out", str(cert), "-subj", "/CN=TLS regression fixture",
                "-addext", "subjectAltName=IP:127.0.0.1"
            ], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            context.minimum_version = ssl.TLSVersion.TLSv1_2
            context.load_cert_chain(cert, key)
            client_context = ssl.create_default_context(cafile=str(cert))
            store = credentials.Store(root / "client-nas.json")
            listeners, workers = [], []
            try:
                http = server.ThreadingHTTPServer(("127.0.0.1", 0), server.Handler)
                listeners.append(http)
                tls = server.TlsHTTPServer(("127.0.0.1", 0), server.Handler, context)
                listeners.append(tls)
                for listener in listeners:
                    listener.nas = None
                    listener.root = root
                    listener.catalog_path = root / "catalog.json"
                    listener.smb_share = SHARE
                    listener.admin_key = True
                    listener.admin_digest = hashlib.sha256(ADMIN.encode()).digest()
                    listener.https_port = tls.server_port
                    listener.client_nas_credentials = store
                    worker = threading.Thread(target=listener.serve_forever, daemon=True)
                    worker.start()
                    workers.append((listener, worker))

                def api(secure, path, body=None, admin=False, method=None, trust=True, expected=200):
                    port = tls.server_port if secure else http.server_port
                    scheme = "https" if secure else "http"
                    request = WebRequest(f"{scheme}://127.0.0.1:{port}{path}",
                                         data=json.dumps(body).encode() if body is not None else None,
                                         method=method,
                                         headers={"Content-Type": "application/json",
                                                  credentials.LOGIN_HEADER: "1",
                                                  **({"X-Admin-Key": ADMIN} if admin else {})})
                    try:
                        reply = urlopen(request, timeout=5, context=client_context if secure and trust else None)
                    except HTTPError as exc:
                        reply = exc
                    with reply:
                        self.assertEqual(reply.status, expected)
                        self.assertEqual(reply.headers.get("Cache-Control"), "no-store")
                        self.assertEqual(reply.headers.get("Connection"), "close")
                        self.assertIsNotNone(reply.headers.get("Content-Length"))
                        return json.load(reply)

                self.assertEqual(api(False, "/api/health")["httpsPort"], tls.server_port)
                # Simulate the client heartbeat and loss of volatile player state on restart.
                join = {"name": "heartbeat", "clientId": "presence-regression"}
                heartbeat = {"clientId": join["clientId"], "status": "Im Spiel", "gameId": "game"}
                for secure in (False, True):
                    with server.LOCK:
                        server.PLAYERS.clear()
                    api(secure, "/api/status", heartbeat, expected=404)
                    result = api(secure, "/api/join", join, admin=secure)
                    self.assertEqual(result["role"], "Admin" if secure else "User")
                    for _ in range(3):
                        self.assertEqual(api(secure, "/api/status", heartbeat), {})
                    players = api(secure, "/api/players")
                    self.assertEqual(players[0]["status"], "Im Spiel")
                    self.assertEqual(players[0]["gameId"], "game")
                with server.LOCK:
                    server.PLAYERS.clear()
                with self.assertRaises(URLError):
                    api(True, "/api/health", trust=False)
                route = "/api/admin/nas/credentials"
                api(False, route, {"password": PASSWORD}, admin=True, method="PUT", expected=426)
                self.assertFalse(store.path.exists())
                response = api(True, route, {"password": PASSWORD}, admin=True, method="PUT")
                self.assertTrue(response["configured"])
                self.assertNotIn("password", response)
                login = {"name": "tls-fixture", "clientId": "tls-fixture"}
                self.assertEqual(api(False, "/api/join", login)["nasLogin"]["mode"], "httpsRequired")
                self.assertEqual(api(True, "/api/join", login)["nasLogin"]["password"], PASSWORD)
                self.assertEqual(api(True, "/api/capabilities")["downloadMode"], "smb")

                # Product-key release is also available on the real TLS listener.
                (root / "catalog.json").write_text(json.dumps([{"id": "test-key-game", "name": "Demo"}]))
                mark = hashlib.sha256(b"synthetic-tls-marker").hexdigest().upper()
                usage = "/api/games/test-key-game/key-usage"
                admin_usage = "/api/admin/games/test-key-game/used-keys"
                client = {"clientId": login["clientId"]}
                api(True, usage, {**client, "fingerprint": mark})
                rows = api(True, admin_usage, admin=True)
                self.assertEqual(len(rows), 1)
                release = {"releaseId": rows[0]["releaseId"]}
                api(False, admin_usage + "/release", release, admin=True, expected=426)
                api(True, admin_usage + "/release", release, expected=401)
                self.assertEqual(api(True, admin_usage + "/release", release, admin=True), {"released": True})
                self.assertEqual(api(True, usage, client)["used"], [])
                self.assertEqual(api(True, admin_usage, admin=True), [])
            finally:
                for listener, worker in workers:
                    listener.shutdown()
                    worker.join(timeout=5)
                for listener in listeners:
                    listener.server_close()
                server.PLAYERS.clear()


if __name__ == "__main__":
    unittest.main(verbosity=2)
