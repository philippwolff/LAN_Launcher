"""Round-trip mod settings through the Python server with a disposable catalog."""
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import threading
from urllib.request import Request, urlopen

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "LanLauncher.Pi"))
from server import Handler, ThreadingHTTPServer, write_json

with tempfile.TemporaryDirectory() as tmp, ThreadingHTTPServer(("127.0.0.1", 0), Handler) as http:
    http.catalog_path = Path(tmp) / "catalog.json"
    write_json(http.catalog_path, [{"id": "sins"}, {"id": "mod"}])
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
    finally:
        http.shutdown()
