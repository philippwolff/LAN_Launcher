"""Round-trip mod settings through the Python server with a disposable catalog."""
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import threading
import zipfile
from urllib.error import HTTPError
from urllib.request import Request, urlopen

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "LanLauncher.Pi"))
from server import Handler, ThreadingHTTPServer, write_json

with tempfile.TemporaryDirectory() as tmp, ThreadingHTTPServer(("127.0.0.1", 0), Handler) as http:
    http.catalog_path = Path(tmp) / "catalog.json"
    http.root = Path(tmp)
    package = http.root / "Games" / "test.zip"
    package.parent.mkdir()
    with zipfile.ZipFile(package, "w") as archive:
        archive.writestr("cod4 keys.txt", "UNUSED 1234\n\nDemo-Key 4321\n")
    write_json(http.catalog_path, [{"id": "sins", "relativePath": "Games/test.zip"}, {"id": "mod"}])
    http.smb_share = r"\\nas\Daten"
    http.admin_key = True
    http.admin_digest = hashlib.sha256(b"test").digest()
    threading.Thread(target=http.serve_forever, daemon=True).start()
    url = "http://127.0.0.1:%d/api/" % http.server_port
    try:
        for config in [
            dict(baseGameId="sins", launcherExe="launch.exe", installerSteps=["setup.exe"]),
            dict(baseGameId="sins", launcherExe="", installerSteps=[], target="Documents",
                 targetPath=r"My Games\Mods", installMode="Zip", launchMode="Base",
                 activationFiles=["EnabledMods.txt"], activationPath="%LOCALAPPDATA%\\config")
        ]:
            req = Request(url + "admin/games/mod/mod", data=json.dumps(config).encode(),
                          headers={"X-Admin-Key": "test", "Content-Type": "application/json"}, method="PUT")
            with urlopen(req, timeout=5) as response:
                assert response.status == 200
            with urlopen(url + "games/mod/mod", timeout=5) as response:
                assert json.load(response) == config
        print("PASS: Python server legacy and extended mod settings")
        def post(path, data):
            req = Request(url + path, data=json.dumps(data).encode(), headers={"Content-Type": "application/json"})
            with urlopen(req, timeout=5) as response:
                return json.load(response)
        for user in ["one", "two"]:
            post("join", dict(name=user, clientId=user))
        route = "games/sins/key-usage"
        assert not post(route, dict(clientId="one", fingerprint="A"*64))["alreadyUsed"]
        assert post(route, dict(clientId="two"))["used"] == ["A"*64]
        assert post(route, dict(clientId="two", fingerprint="A"*64))["alreadyUsed"]
        assert not post("games/mod/key-usage", dict(clientId="two"))["used"]
        print("PASS: Python key usage across two players and games")
        endpoint = url + "admin/games/sins/used-keys"
        try:
            urlopen(endpoint, timeout=5)
            raise AssertionError("Missing admin authorization")
        except HTTPError as error:
            assert error.code == 401
        fingerprint = hashlib.sha256(b"DEMOKEY4321").hexdigest().upper()
        post(route, dict(clientId="one", fingerprint=fingerprint))
        def overview():
            with urlopen(Request(endpoint, headers={"X-Admin-Key": "test"}), timeout=5) as response:
                return json.load(response)
        rows = overview()
        assert [{k: v for k, v in row.items() if k != "releaseId"} for row in rows] == [
            {"line": 3, "suffix": "4321", "reference": fingerprint[:12]}, {"reference": "A"*12}]
        assert len({row["releaseId"] for row in rows}) == 2
        package.unlink()
        assert all(set(row) == {"reference", "releaseId"} for row in overview())
        print("PASS: Python admin-only masked key view and missing ZIP")
    finally:
        http.shutdown()
