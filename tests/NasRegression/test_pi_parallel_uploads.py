"""Parallel direct-NAS registrations (metadata only) through the real Pi HTTP API."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import threading
from urllib.request import Request, urlopen
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "LanLauncher.Pi"))
from server import Handler, ThreadingHTTPServer, write_json

with tempfile.TemporaryDirectory() as tmp, ThreadingHTTPServer(("127.0.0.1", 0), Handler) as http:
    http.root = Path(tmp)
    http.catalog_path = http.root / "catalog.json"
    http.smb_share = r"\\nas\Daten"
    http.admin_key = True
    http.admin_digest = hashlib.sha256(b"test-admin").digest()
    for folder in ("Games", "Mods"):
        (http.root / folder).mkdir()
    write_json(http.catalog_path, [{"id": "base", "name": "Base", "version": "1", "relativePath": "Games/base.zip"}])
    (http.root / "Games/base.zip").write_bytes(b"base")
    url = f"http://127.0.0.1:{http.server_port}/api/"
    headers = {"X-Admin-Key": "test-admin", "Content-Type": "application/json"}
    threading.Thread(target=http.serve_forever, daemon=True).start()

    def send(path, method, data=None):
        with urlopen(Request(url + path, data=None if data is None else json.dumps(data).encode(),
                             headers=headers, method=method), timeout=10) as response:
            return response.status, json.load(response)

    try:
        # Six separate admin jobs on the same connection/share. File content is never sent over HTTP.
        jobs = []
        for i in range(6):
            game_id = uuid4().hex
            is_mod = i % 2 == 1
            relative = ("Mods/" if is_mod else "Games/") + f"same_v1_{game_id}.zip"
            payload = f"distinct package {i}".encode()
            (http.root / relative).write_bytes(payload)
            jobs.append((dict(id=game_id, name=f"Upload {i}", version=str(i), relativePath=relative),
                         dict(playerCounts=[i + 1], genres=[f"genre-{i}"]),
                         dict(baseGameId="base", launcherExe=f"launch{i}.exe", installerSteps=[]) if is_mod else None,
                         payload))
        barrier = threading.Barrier(len(jobs))

        def register(job):
            data, tags, mod, _ = job
            barrier.wait(timeout=10)
            status, received = send("admin/games/register", "POST", data)
            assert status == 201 and received["id"] == data["id"]
            path = "admin/games/" + data["id"]
            if mod:
                assert send(path + "/mod", "PUT", mod)[0] == 200
            assert send(path + "/tags", "PUT", tags)[0] == 200

        with ThreadPoolExecutor(max_workers=len(jobs)) as pool:
            list(pool.map(register, jobs))

        catalog = {g["id"]: g for g in json.loads(http.catalog_path.read_text())}
        assert len(catalog) == len(jobs) + 1
        for data, tags, mod, payload in jobs:
            actual = catalog[data["id"]]
            assert all(actual[key] == value for key, value in data.items())
            assert actual["tags"] == tags and actual.get("mod") == mod
            assert (http.root / actual["relativePath"]).read_bytes() == payload
        print("PASS: Six simultaneous direct-NAS game/mod registrations preserve all packages, IDs, names, versions, tags and mod associations.")
    finally:
        http.shutdown()
