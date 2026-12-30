"""Loopback HTTP regressions for shared product-key markers using synthetic data only."""
import hashlib
import json
from pathlib import Path
import tempfile
import threading
import unittest
from urllib.error import HTTPError
from urllib.request import Request, urlopen
import sys
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "LanLauncher.Pi"))
import server

ADMIN = "synthetic-admin-fixture"
TEST_TARGET = r"\\nas\Daten\LAN"
GAME = "test-game"
OTHER = "other-game"


def fingerprint(text):
    return hashlib.sha256(text.replace("-", "").replace(" ", "").upper().encode()).hexdigest().upper()


class KeyFixture:
    """A real local HTTP listener with an isolated catalog and ZIP, no live NAS."""
    def __init__(self, root):
        self.root = root
        self.catalog = root / "catalog.json"
        self.store = root / "key-usage.json"
        self.package = root / "Games" / "demo.zip"
        self.package.parent.mkdir()
        (root / "Mods").mkdir()
        # Not actual product keys.
        self.demo_lines = ["SYNTHETIC-DEMO-0001", "SYNTHETIC-DEMO-0002"]
        with zipfile.ZipFile(self.package, "w") as archive:
            archive.writestr("demo keys.txt", "\n".join(self.demo_lines))
        self.catalog.write_text(json.dumps([
            {"id": GAME, "name": "Demo-Spiel", "relativePath": "Games/demo.zip", "version": "1.0"},
            {"id": OTHER, "name": "Anderes Spiel", "relativePath": "Games/missing.zip", "version": "1.0"}
        ]), encoding="utf-8")
        self.http = server.ThreadingHTTPServer(("127.0.0.1", 0), server.Handler)
        self.http.nas = None
        self.http.root = root
        self.http.catalog_path = self.catalog
        self.http.smb_share = TEST_TARGET
        self.http.admin_key = ADMIN
        self.http.admin_digest = hashlib.sha256(ADMIN.encode()).digest()
        self.http.https_port = None
        self.worker = threading.Thread(target=self.http.serve_forever, daemon=True)

    def __enter__(self):
        with server.LOCK:
            server.PLAYERS.clear()
        self.worker.start()
        return self

    def __exit__(self, *_):
        self.http.shutdown()
        self.worker.join(timeout=5)
        self.http.server_close()
        with server.LOCK:
            server.PLAYERS.clear()

    @property
    def url(self):
        return f"http://127.0.0.1:{self.http.server_port}"

    def api(self, path, payload=None, *, status=200, admin=None):
        body = json.dumps(payload).encode("utf-8") if payload is not None else None
        headers = {"Connection": "close"}
        if body is not None:
            headers.update({"Content-Type": "application/json", "Content-Length": str(len(body))})
        if admin is not None:
            headers["X-Admin-Key"] = admin
        request = Request(self.url + path, data=body, headers=headers)
        try:
            response = urlopen(request, timeout=5)
        except HTTPError as exc:
            response = exc
        with response:
            if response.status != status:
                raise AssertionError(f"{path}: HTTP {response.status}, expected {status}")
            return json.load(response)

    def join(self):
        for name in ("one", "two"):
            self.api("/api/join", {"name": name, "clientId": name})

    def usage(self, client="one", game=GAME, mark=None, status=200):
        return self.api(f"/api/games/{game}/key-usage",
                        {"clientId": client, **({"fingerprint": mark} if mark is not None else {})},
                        status=status)

    def rows(self, game=GAME, admin=ADMIN, status=200):
        return self.api(f"/api/admin/games/{game}/used-keys", admin=admin, status=status)

    def release(self, token, game=GAME, admin=ADMIN, status=200):
        return self.api(f"/api/admin/games/{game}/used-keys/release",
                        {"releaseId": token}, admin=admin, status=status)


class KeyUsageTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.fixture = KeyFixture(Path(temp.name))
        self.fixture.__enter__()
        self.addCleanup(self.fixture.__exit__, None, None, None)

    def test_confirmed_mark_is_shared_and_idempotent(self):
        f = self.fixture
        marker = fingerprint(f.demo_lines[0])
        f.usage(status=401)
        f.join()
        self.assertEqual(f.usage()["used"], [])
        self.assertFalse(f.store.exists())
        self.assertEqual(f.usage(mark=marker), {"used": [marker], "alreadyUsed": False})
        self.assertEqual(f.usage("two")["used"], [marker])
        self.assertTrue(f.usage("two", mark=marker)["alreadyUsed"])
        self.assertEqual(json.loads(f.store.read_text()), {GAME: [marker]})
        f.usage(mark="invalid", status=400)
        self.assertEqual(f.usage()["used"], [marker])

    def test_admin_release_updates_both_clients_and_preserves_packages(self):
        f = self.fixture
        f.join()
        one, two = map(fingerprint, f.demo_lines)
        for marker in (one, two):
            f.usage(mark=marker)
        f.usage(game=OTHER, mark=one)
        package_before = f.package.read_bytes()
        catalog_before = f.catalog.read_bytes()
        rows = f.rows()
        self.assertEqual([row["line"] for row in rows], [1, 2])
        self.assertEqual([row["suffix"] for row in rows], ["0001", "0002"])
        self.assertEqual(rows[0]["reference"], one[:12])
        self.assertNotIn(one, json.dumps(rows))
        self.assertNotIn(f.demo_lines[0], json.dumps(rows))
        self.assertNotEqual(rows[0]["releaseId"], rows[1]["releaseId"])

        self.assertEqual(f.release(rows[0]["releaseId"]), {"released": True})
        self.assertEqual(f.usage()["used"], [two])
        self.assertEqual(f.usage("two")["used"], [two])
        self.assertEqual(f.usage(game=OTHER)["used"], [one])
        self.assertEqual(json.loads(f.store.read_text()), {GAME: [two], OTHER: [one]})
        self.assertEqual([r["suffix"] for r in f.rows()], ["0002"])
        self.assertEqual(f.package.read_bytes(), package_before)
        self.assertEqual(f.catalog.read_bytes(), catalog_before)

        # A released fingerprint can be marked again by a different client.
        self.assertFalse(f.usage("two", mark=one)["alreadyUsed"])
        self.assertCountEqual(f.usage()["used"], [one, two])

    def test_release_requires_admin_valid_target_and_current_marker(self):
        f = self.fixture
        f.join()
        marker = fingerprint(f.demo_lines[0])
        f.usage(mark=marker)
        f.usage(game=OTHER, mark=marker)
        token = f.rows()[0]["releaseId"]
        f.rows(admin=None, status=401)
        f.release(token, admin=None, status=401)
        f.release(token, admin="wrong", status=401)
        f.release("invalid", status=400)
        f.release("0" * 64, status=409)
        f.release(token, game=OTHER, status=409)
        f.release(token, game="missing", status=404)
        # A token from the old NAS must not affect the new target.
        f.http.smb_share = r"\\new-nas\Daten"
        f.release(token, status=409)
        f.http.smb_share = TEST_TARGET
        # The existing transport policy guards this new admin endpoint too.
        f.http.https_port = 8443
        f.release(token, status=426)
        f.http.https_port = None
        self.assertEqual(f.usage()["used"], [marker])
        self.assertEqual(f.usage(game=OTHER)["used"], [marker])
        f.release(token)
        f.release(token, status=409)
        self.assertEqual(f.usage()["used"], [])
        self.assertEqual(f.rows(), [])

    def test_missing_package_and_colliding_display_references_remain_releasable(self):
        f = self.fixture
        f.join()
        # Synthetic fingerprints intentionally share the same 12-character display reference.
        first, second = "A" * 12 + "1" * 52, "A" * 12 + "2" * 52
        for marker in (first, second):
            f.usage(game=OTHER, mark=marker)
        rows = f.rows(game=OTHER)
        self.assertEqual(len(rows), 2)
        self.assertEqual(rows[0]["reference"], rows[1]["reference"])
        self.assertNotEqual(rows[0]["releaseId"], rows[1]["releaseId"])
        self.assertNotIn("line", rows[0])
        f.release(rows[0]["releaseId"], game=OTHER)
        self.assertEqual(len(f.usage(game=OTHER)["used"]), 1)
        f.release(f.rows(game=OTHER)[0]["releaseId"], game=OTHER)
        self.assertEqual(f.rows(game=OTHER), [])
        self.assertEqual(f.usage(game=OTHER)["used"], [])


if __name__ == "__main__":
    unittest.main(verbosity=2)
