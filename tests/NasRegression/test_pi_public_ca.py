"""A public CA can be downloaded before HTTPS trust without exposing any credentials."""
import hashlib
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
from urllib.error import HTTPError
from urllib.request import urlopen

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "LanLauncher.Pi"))
from server import Handler, ThreadingHTTPServer, read_public_ca

if not shutil.which("openssl"):
    raise SystemExit("OpenSSL is needed for the public CA regression")

with tempfile.TemporaryDirectory() as tmp:
    ca = Path(tmp) / "ca.crt"
    private = Path(tmp) / "ca.key"
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-keyout", str(private), "-out", str(ca), "-subj", "/CN=LAN Launcher Test CA",
                    "-addext", "basicConstraints=critical,CA:TRUE",
                    "-addext", "keyUsage=critical,keyCertSign"], check=True,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    payload = ca.read_bytes()
    assert read_public_ca(ca) == payload
    assert read_public_ca(private) is None
    mixed = Path(tmp) / "mixed.crt"
    mixed.write_bytes(payload + private.read_bytes())
    assert read_public_ca(mixed) is None
    mixed.write_bytes(payload + payload)
    assert read_public_ca(mixed) is None
    assert read_public_ca(Path(tmp) / "missing.crt") is None
    mixed.write_bytes(b"x" * (64 * 1024 + 1))
    assert read_public_ca(mixed) is None
    print("PASS: public CA loader rejects missing, oversized, private-key and multiple-PEM files")

    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as http:
        http.public_ca = payload
        http.https_port = 8443
        thread = threading.Thread(target=http.serve_forever, daemon=True)
        thread.start()
        url = f"http://127.0.0.1:{http.server_port}/api/tls/ca"
        try:
            with urlopen(url, timeout=5) as reply:
                downloaded = reply.read()
                assert downloaded == payload
                assert hashlib.sha256(downloaded).digest() == hashlib.sha256(payload).digest()
                assert b"PRIVATE KEY" not in downloaded
                assert reply.headers["Cache-Control"] == "no-store"
                assert reply.headers["Content-Disposition"] == 'attachment; filename="lanlauncher-ca.crt"'
            print("PASS: actual unauthenticated HTTP endpoint returns byte-exact public CA, no key or credentials")
            http.public_ca = None
            try:
                urlopen(url, timeout=5)
                raise AssertionError("Server returned a nonexistent CA")
            except HTTPError as error:
                assert error.code == 404
            print("PASS: no CA configured returns 404, manual file selection remains available")
        finally:
            http.shutdown()
