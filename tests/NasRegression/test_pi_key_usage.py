"""Loopback HTTP regression for shared product-key markers using synthetic data only."""
import hashlib
import json
from pathlib import Path
import tempfile
import threading
import unittest
from urllib.error import HTTPError
from urllib.request import Request, urlopen
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "LanLauncher.Pi"))
import server


class KeyUsageTests(unittest.TestCase):
    def test_confirmed_mark_is_shared_and_idempotent(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            catalog = root / "catalog.json"
            catalog.write_text(json.dumps([{"id": "test-game", "name": "Demo"}]), encoding="utf-8")
            with server.LOCK:
                server.PLAYERS.clear()
            with server.ThreadingHTTPServer(("127.0.0.1", 0), server.Handler) as http:
                http.nas = None
                http.root = root
                http.catalog_path = catalog
                http.admin_key = ""
                http.https_port = None
                worker = threading.Thread(target=http.serve_forever, daemon=True)
                worker.start()

                def post(path, payload, expected=200):
                    body = json.dumps(payload).encode("utf-8")
                    request = Request(f"http://127.0.0.1:{http.server_port}{path}", data=body,
                                      headers={"Content-Type": "application/json",
                                               "Content-Length": str(len(body)), "Connection": "close"})
                    try:
                        response = urlopen(request, timeout=5)
                    except HTTPError as exc:
                        response = exc
                    with response:
                        self.assertEqual(response.status, expected)
                        return json.load(response)

                try:
                    path = "/api/games/test-game/key-usage"
                    fingerprint = hashlib.sha256(b"synthetic-marker-test").hexdigest().upper()
                    post(path, {"clientId": "one"}, expected=401)
                    for name in ("one", "two"):
                        post("/api/join", {"name": name, "clientId": name})
                    self.assertEqual(post(path, {"clientId": "one"})["used"], [])
                    self.assertFalse((root / "key-usage.json").exists())
                    result = post(path, {"clientId": "one", "fingerprint": fingerprint})
                    self.assertEqual(result, {"used": [fingerprint], "alreadyUsed": False})
                    self.assertEqual(post(path, {"clientId": "two"})["used"], [fingerprint])
                    self.assertTrue(post(path, {"clientId": "two", "fingerprint": fingerprint})["alreadyUsed"])
                    self.assertEqual(json.loads((root / "key-usage.json").read_text()), {"test-game": [fingerprint]})
                    post(path, {"clientId": "one", "fingerprint": "invalid"}, expected=400)
                    self.assertEqual(post(path, {"clientId": "one"})["used"], [fingerprint])
                finally:
                    http.shutdown()
                    worker.join(timeout=5)
                    with server.LOCK:
                        server.PLAYERS.clear()


if __name__ == "__main__":
    unittest.main(verbosity=2)
