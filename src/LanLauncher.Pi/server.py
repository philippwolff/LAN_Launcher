#!/usr/bin/env python3
"""ARMv6-compatible LAN Launcher metadata server. Python standard library only.

Game files are NEVER streamed by this process: Windows clients fetch them via SMB.
"""
import argparse
from contextlib import nullcontext
import shutil
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import secrets
import ssl
import threading
import time
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote, urlsplit

import nas
import client_nas_credentials

GAME_ID = re.compile(r"^[A-Za-z0-9_-]{1,100}$")
PLAYERS = {}
LOCK = threading.RLock()


def read_json(path, default):
    try:
        with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW), encoding="utf-8") as stream:
            return json.load(stream)
    except FileNotFoundError:
        return default


def write_json(path, data):
    temp = path.with_name(path.name + "." + secrets.token_hex(6) + ".tmp")
    stream = temp.open("x", encoding="utf-8")
    try:
        with stream:
            json.dump(data, stream, ensure_ascii=False, indent=2)
            stream.write("\n")
        os.replace(temp, path)
    finally:
        try:
            temp.unlink()
        except FileNotFoundError:
            pass


def safe_package(root, relative):
    if not isinstance(relative, str) or "\\" in relative:
        raise ValueError("Paketpfad muss relativ sein und '/' verwenden.")
    parts = relative.split("/")
    if len(parts) < 2 or parts[0] not in ("Games", "Mods") or any(
        not p or p.endswith((" ", ".")) or ":" in p or any(ord(c) < 32 for c in p) for p in parts
    ):
        raise ValueError("Ungültiger Paketpfad.")
    path = root.joinpath(*parts).resolve()
    path.relative_to(root.resolve())  # Raises ValueError for links outside the NAS root.
    if path.suffix.lower() not in (".zip", ".exe"):
        raise ValueError("Ungültiger Paketpfad.")
    if not path.is_file():
        raise FileNotFoundError("Paket auf der NAS nicht gefunden.")
    return path


def key_release_id(secret, target, game_id, fingerprint):
    # A stable, opaque identifier scoped to this library and game. Do not send
    # raw product keys or their full fingerprints to the admin table.
    data = json.dumps(["key-usage-release", target, game_id, fingerprint],
                      ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    return hmac.new(secret, data, hashlib.sha256).hexdigest().upper()


def used_keys(root, game, used, release_id):
    """Match the client's file selection and normalization without extracting the package."""
    matches = {}
    if used:
        try:
            path = safe_package(root, game.get("relativePath"))
            if path.suffix.lower() == ".zip":
                with zipfile.ZipFile(path) as archive:
                    names = ("key", "keys", "cdkey", "cdkeys", "serial", "serials",
                             "productkey", "produktschlüssel")
                    files = [f for f in archive.infolist() if f.filename.lower().endswith(".txt")
                             and re.split(r"[ /\\_.-]", f.filename[:-4].lower())[-1] in names]
                    entry = min(files, key=lambda f: (f.filename.replace("\\", "/").count("/"),
                                                       f.filename.upper()), default=None)
                    if entry and entry.file_size <= 65536 and entry.compress_size <= 131072:
                        with archive.open(entry) as stream:
                            raw = stream.read(65537)
                        encoding = "utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig"
                        for number, line in enumerate(raw.decode(encoding).splitlines(), 1):
                            key = re.sub(r"[\s-]", "", line).upper()
                            digest = hashlib.sha256(key.encode()).hexdigest().upper()
                            if digest in used:
                                matches.setdefault(digest, {"line": number,
                                    "suffix": key[-4:] if len(key) >= 8 else None})
        except (OSError, ValueError, RuntimeError, zipfile.BadZipFile, EOFError):
            pass  # The usage list remains useful even if the package is unavailable.
    rows = [dict(matches.get(digest, {}), reference=digest[:12], releaseId=release_id(digest))
            for digest in sorted(used)]
    return sorted(rows, key=lambda row: row.get("line", 65537))


class TlsHTTPServer(ThreadingHTTPServer):
    """Perform the TLS handshake on the per-client worker, not the accept loop."""
    def __init__(self, address, handler, context):
        self.tls_context = context
        super().__init__(address, handler)

    def get_request(self):
        raw, address = super().get_request()
        try:
            return self.tls_context.wrap_socket(raw, server_side=True, do_handshake_on_connect=False), address
        except OSError:
            raw.close()
            raise

    def process_request_thread(self, request, client_address):
        try:
            request.settimeout(15)
            request.do_handshake()
            request.settimeout(30)
        except OSError:
            self.shutdown_request(request)
            return
        super().process_request_thread(request, client_address)


class Handler(BaseHTTPRequestHandler):
    server_version = "LANLauncherPi/0.1"

    def send_json(self, status, data):
        payload = json.dumps(data, ensure_ascii=False).encode("utf-8")
        try:
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.send_header("Connection", "close")
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(payload)
        except (BrokenPipeError, ConnectionResetError, TimeoutError):
            # A disconnected client is not a NAS error; do not write a second response.
            self.close_connection = True
            self.log_error("Client connection closed while writing JSON response (%s)", status)

    def send_html(self, page):
        data = page.encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Security-Policy",
                         "default-src 'self'; style-src 'self' 'unsafe-inline'; "
                         "script-src 'self'; connect-src 'self'; object-src 'none'; "
                         "base-uri 'none'; frame-ancestors 'none'")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.end_headers()
        self.wfile.write(data)

    def body(self):
        # .NET HttpClient may send JSON with Transfer-Encoding: chunked instead
        # of Content-Length. Decode it with strict size and framing limits.
        max_size = 65536
        transfer_encoding = self.headers.get("Transfer-Encoding", "").lower().strip()
        content_length = self.headers.get("Content-Length")
        if transfer_encoding:
            if transfer_encoding != "chunked" or content_length is not None:
                raise ValueError("Nicht unterstützte HTTP-Übertragung.")
            data = bytearray()
            while True:
                line = self.rfile.readline(128)
                if not line.endswith(b"\r\n"):
                    raise ValueError("Ungültige Chunk-Kodierung.")
                try:
                    size = int(line[:-2].split(b";", 1)[0], 16)
                except ValueError as exc:
                    raise ValueError("Ungültige Chunk-Größe.") from exc
                if size < 0 or len(data) + size > max_size:
                    raise ValueError("Ungültige Anfragegröße.")
                if size == 0:
                    # Consume trailer fields, bounded to avoid hanging on malformed input.
                    for _ in range(16):
                        trailer = self.rfile.readline(1024)
                        if trailer == b"\r\n":
                            break
                        if not trailer.endswith(b"\r\n"):
                            raise ValueError("Ungültiger Chunk-Abschluss.")
                    else:
                        raise ValueError("Zu viele HTTP-Trailer.")
                    break
                data.extend(self.rfile.read(size))
                if self.rfile.read(2) != b"\r\n":
                    raise ValueError("Ungültiger Chunk-Abschluss.")
            return json.loads(data)
        try:
            size = int(content_length) if content_length is not None else -1
        except ValueError as exc:
            raise ValueError("Ungültige Anfragegröße.") from exc
        if size < 0 or size > max_size:
            raise ValueError("Ungültige Anfragegröße.")
        return json.loads(self.rfile.read(size))

    def authorized(self):
        supplied = self.headers.get("X-Admin-Key", "")
        expected = self.server.admin_key
        return bool(expected) and hmac.compare_digest(
            hashlib.sha256(supplied.encode()).digest(), self.server.admin_digest
        )

    def games(self):
        return read_json(self.server.catalog_path, [])

    def game(self, game_id):
        return next((g for g in self.games() if g.get("id") == game_id), None)

    def secure_transport(self):
        # Do not accept client-supplied forwarding headers as proof of TLS.
        return isinstance(self.connection, ssl.SSLSocket)

    def client_nas_share(self):
        manager = getattr(self.server, "nas", None)
        return nas.current().unc if manager else self.server.smb_share

    def client_nas_login(self):
        # Older clients never receive a password in their join response.
        if self.headers.get(client_nas_credentials.LOGIN_HEADER) != "1":
            return None
        store = getattr(self.server, "client_nas_credentials", None)
        if store is None:
            return {"mode": "manual"}
        manager = getattr(self.server, "nas", None)
        try:
            with manager.access() if manager else nullcontext():
                data = store.load()
                if data is None:
                    return {"mode": "manual"}
                if not self.secure_transport():
                    return {"mode": "httpsRequired", "httpsPort": getattr(self.server, "https_port", None)}
                if not store.matches(data, self.client_nas_share()):
                    return {"mode": "unavailable"}
                return {"mode": "automatic", "username": client_nas_credentials.ACCOUNT,
                        "share": data["share"], "password": data["password"]}
        except (client_nas_credentials.CredentialError, nas.NasError, nas.Busy, OSError):
            return {"mode": "unavailable"}

    def client_nas_admin(self):
        store = getattr(self.server, "client_nas_credentials", None)
        if store is None:
            return self.send_json(409, {"error": "Lokale NAS-Client-Passwortablage nicht eingerichtet."})
        if self.command not in ("GET", "PUT", "DELETE"):
            return self.send_json(405, {"error": "Unbekannte Aktion."})
        if self.command != "GET" and not self.secure_transport():
            return self.send_json(426, {"error": "NAS-Passwörter dürfen nur über HTTPS gespeichert werden."})
        manager = getattr(self.server, "nas", None)
        try:
            with manager.access() if manager else nullcontext():
                if self.command == "PUT":
                    body = self.body()
                    if not isinstance(body, dict) or set(body) != {"password"}:
                        return self.send_json(400, {"error": "NAS-Passwort erwartet."})
                    store.save(self.client_nas_share(), body["password"])
                elif self.command == "DELETE":
                    store.clear()
                try:
                    data = store.load()
                    matches = data is not None and store.matches(data, self.client_nas_share())
                    return self.send_json(200, {
                        "username": client_nas_credentials.ACCOUNT,
                        "configured": data is not None, "matchesCurrentNas": matches,
                        "secure": self.secure_transport(),
                        "httpsPort": getattr(self.server, "https_port", None)
                    })
                except (client_nas_credentials.CredentialError, nas.NasError):
                    return self.send_json(200, {
                        "username": client_nas_credentials.ACCOUNT,
                        "configured": False, "matchesCurrentNas": False, "invalid": True,
                        "secure": self.secure_transport(),
                        "httpsPort": getattr(self.server, "https_port", None)
                    })
        except client_nas_credentials.CredentialError as exc:
            return self.send_json(400, {"error": str(exc)})
        except OSError:
            return self.send_json(503, {"error": "Lokale NAS-Client-Passwortablage nicht erreichbar."})

    def nas_request(self, path, manager):
        if not manager:
            return self.send_json(409, {"error": "NAS-Verwaltung benötigt den installierten Linux-Dienst."})
        if self.command == "GET" and path == "/api/admin/nas":
            return self.send_json(200, manager.status())
        if self.command != "POST" or path not in ("/api/admin/nas/test", "/api/admin/nas/apply"):
            return self.send_json(404, {"error": "Unbekannte NAS-Aktion"})
        config = nas.Config.parse(self.body())
        if path.endswith("/test"):
            nas.helper("test", config)
            return self.send_json(200, {"unc": config.unc, "message":
                "SMB-Anmeldung, Zielordner, Games, Mods, catalog.json und Lese-/Schreibrechte geprüft."})
        manager.apply(config)
        return self.send_json(200, {"unc": config.unc, "message": "NAS-Konfiguration übernommen."})

    def dispatch(self):
        path = urlsplit(self.path).path
        manager = getattr(self.server, "nas", None)
        try:
            if path.startswith("/api/admin/"):
                if getattr(self.server, "https_port", None) and not self.secure_transport():
                    return self.send_json(426, {"error": "Der Server verlangt HTTPS für Admin-Funktionen."})
                if not self.authorized():
                    return self.send_json(401, {"error": "Admin-Schlüssel ungültig"})
            if path == "/api/admin/nas/credentials":
                return self.client_nas_admin()
            if path == "/api/admin/nas" or path.startswith("/api/admin/nas/"):
                return self.nas_request(path, manager)
            data = self.body() if self.command in ("POST", "PUT") else None
            if self.command == "POST" and not isinstance(data, dict):
                raise ValueError("JSON-Objekt erwartet.")
            if path == "/api/transfers" and self.command == "POST" and manager:
                client = data.get("clientId")
                with LOCK:
                    if not isinstance(client, str) or client not in PLAYERS:
                        return self.send_json(401, {"error": "Client nicht angemeldet."})
                manager.transfer(client, data.get("token"), data.get("active"), data.get("smbShare"))
                return self.send_json(200, {})
            # Keep the dashboard login and NAS controls available even when CIFS is offline.
            storage = manager and (path in ("/api/capabilities", "/api/games", "/api/admin/dashboard")
                                   or path.startswith(("/api/games/", "/api/admin/games/")))
            with manager.access() if storage else nullcontext():
                config = nas.current() if storage else None
                if config:
                    nas.ensure_mounted(config)
                if self.command == "POST":
                    return self.post(path, data)
                if self.command == "PUT":
                    return self.put(path, data)
                if self.command == "DELETE":
                    return self.delete(path)
                return self.get(path, config)
        except nas.Busy as exc:
            return self.send_json(409, {"error": str(exc)})
        except nas.NasError as exc:
            return self.send_json(400 if path.startswith("/api/admin/nas") else 503, {"error": str(exc)})
        except (ValueError, RecursionError):
            return self.send_json(400, {"error": "Ungültige JSON-Daten."})
        except OSError:
            return self.send_json(503, {"error": "NAS nicht erreichbar oder Zugriff verweigert."})

    do_GET = do_POST = do_DELETE = do_PUT = dispatch

    def get(self, path, config):
        usage_match = re.fullmatch(r"/api/admin/games/([^/]+)/used-keys", path)
        if usage_match:
            game_id = unquote(usage_match.group(1))
            with LOCK:
                game = self.game(game_id)
                if not game:
                    return self.send_json(404, {"error": "Spiel nicht gefunden"})
                store = self.server.catalog_path.with_name("key-usage.json")
                used = set(read_json(store, {}).get(game_id, []))
            target = self.client_nas_share()
            return self.send_json(200, used_keys(self.server.root, game, used,
                lambda digest: key_release_id(self.server.admin_digest, target, game_id, digest)))
        if path == "/admin":
            page = Path(__file__).with_name("admin.html")
            if not page.is_file():
                return self.send_json(404, {"error": "Weboberfläche fehlt"})
            return self.send_html(page.read_text(encoding="utf-8"))
        if path == "/admin.js":
            page = Path(__file__).with_name("admin.js")
            if not page.is_file():
                return self.send_json(404, {"error": "Weboberfläche fehlt"})
            payload = page.read_bytes()
            self.send_response(200)
            self.send_header("Content-Type", "text/javascript; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("X-Content-Type-Options", "nosniff")
            self.end_headers()
            self.wfile.write(payload)
            return
        if path == "/api/admin/dashboard":
            usage = shutil.disk_usage(self.server.root)
            with LOCK:
                now = time.monotonic()
                players = [{"clientId": key, "name": v["name"], "status": v["status"]}
                           for key, v in PLAYERS.items() if now - v["seen"] < 45]
            return self.send_json(200, {
                "status": "Online", "port": self.server.server_port,
                "serverType": "Linux-Server", "storage": {
                    "total": usage.total, "used": usage.used, "free": usage.free,
                    "path": str(self.server.root)},
                "players": players, "games": self.games(),
                "downloadRates": [],
                "note": "SMB-Downloads laufen direkt zwischen Client und NAS; Raten werden noch nicht gemeldet."
            })
        if path == "/api/health":
            return self.send_json(200, {"status": "ok", "service": "LAN Launcher Pi",
                                        "httpsPort": getattr(self.server, "https_port", None)})
        if path == "/api/tls/ca":
            # Public CA only. This endpoint intentionally works before TLS trust is established;
            # the launcher requires an independently supplied SHA-256 file hash before import.
            payload = getattr(self.server, "public_ca", None)
            if not payload:
                return self.send_json(404, {"error": "Kein öffentliches LAN-Launcher-CA-Zertifikat verfügbar."})
            self.send_response(200)
            self.send_header("Content-Type", "application/x-x509-ca-cert")
            self.send_header("Content-Disposition", 'attachment; filename="lanlauncher-ca.crt"')
            self.send_header("Content-Length", str(len(payload)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("X-Content-Type-Options", "nosniff")
            self.end_headers()
            self.wfile.write(payload)
            return
        if path == "/api/capabilities":
            return self.send_json(200, {
                "protocolVersion": 1, "downloadMode": "smb", "transferLeases": config is not None,
                "smbShare": config.unc if config else self.server.smb_share
            })
        if path == "/api/games":
            return self.send_json(200, [
                {k: g.get(k) for k in ("id", "name", "version", "description")}
                for g in self.games()
            ])
        if path == "/api/players":
            with LOCK:
                now = time.monotonic()
                return self.send_json(200, [
                    {k: v[k] for k in ("name", "role", "status", "gameId")}
                    for v in PLAYERS.values() if now - v["seen"] < 45
                ])
        if path == "/api/admin/check":
            return self.send_json(200, {"status": "authorized"})
        match = re.fullmatch(r"/api/games/([^/]+)/([^/]+)", path)
        if match:
            game_id, action = unquote(match.group(1)), match.group(2)
            game = self.game(game_id)
            if not game:
                return self.send_json(404, {"error": "Spiel nicht gefunden"})
            if action == "package-location":
                try:
                    safe_package(self.server.root, game["relativePath"])
                except (ValueError, FileNotFoundError) as exc:
                    return self.send_json(404, {"error": str(exc)})
                return self.send_json(200, {"relativePath": game["relativePath"]})
            if action == "test-status":
                return self.send_json(200, game.get("testStatus", {"tested": False, "operatingSystem": None}))
            if action == "start-notice":
                return self.send_json(200, {"text": game.get("startNotice", "")})
            if action == "tags":
                return self.send_json(200, game.get("tags", {"genres": [], "tags": []}))
            if action == "mod":
                return self.send_json(200, game.get("mod"))
            if action == "launch-options":
                return self.send_json(200, {"paths": game.get("launchPaths", [])}) if game.get("launchPaths") else self.send_json(404, {})
            if action == "launch-path":
                return self.send_json(200, {"path": game["launchPath"]}) if game.get("launchPath") else self.send_json(404, {})
            if action == "package":
                return self.send_json(409, {"error": "NAS-Server: Pakete ausschließlich per SMB abrufen"})
        return self.send_json(404, {"error": "Unbekannter Endpunkt"})

    def post(self, path, data):
        try:
            release = re.fullmatch(r"/api/admin/games/([^/]+)/used-keys/release", path)
            if release:
                game_id = unquote(release.group(1))
                token = data.get("releaseId")
                if not isinstance(token, str) or not re.fullmatch(r"[0-9A-F]{64}", token):
                    return self.send_json(400, {"error": "Ungültige Freigabe-Referenz."})
                target = self.client_nas_share()
                with LOCK:
                    if not self.game(game_id):
                        return self.send_json(404, {"error": "Spiel nicht gefunden"})
                    store = self.server.catalog_path.with_name("key-usage.json")
                    games = read_json(store, {})
                    used = games.get(game_id, [])
                    matches = {digest for digest in used if hmac.compare_digest(
                        key_release_id(self.server.admin_digest, target, game_id, digest), token)}
                    if len(matches) != 1:
                        return self.send_json(409, {"error":
                            "Markierung nicht mehr eindeutig vorhanden. Bitte die Liste neu laden."})
                    # Only remove the selected marker; preserve all other games
                    # and keys. No package or key text is accessed or changed.
                    selected = next(iter(matches))
                    games[game_id] = [digest for digest in used if digest != selected]
                    write_json(store, games)
                return self.send_json(200, {"released": True})
            if path == "/api/join":
                if (getattr(self.server, "https_port", None) and self.headers.get("X-Admin-Key")
                        and not self.secure_transport()):
                    return self.send_json(426, {"error": "Admin-Anmeldung benötigt HTTPS."})
                name, client_id = data.get("name"), data.get("clientId")
                if not isinstance(name, str) or not isinstance(client_id, str):
                    return self.send_json(400, {"error": "Ungültiger Name oder ClientId"})
                name = name.strip()
                if not 2 <= len(name) <= 32 or not client_id or len(client_id) > 128:
                    return self.send_json(400, {"error": "Ungültiger Name oder ClientId"})
                with LOCK:
                    if any(p["name"].casefold() == name.casefold() and key != client_id
                           and time.monotonic() - p["seen"] < 45 for key, p in PLAYERS.items()):
                        return self.send_json(409, {"error": "Name bereits online"})
                    PLAYERS[client_id] = {
                        "name": name, "role": ("Admin" if self.authorized() else "User"), "status": "Online",
                        "gameId": None, "seen": time.monotonic()
                    }
                result = {"name": name, "role": ("Admin" if self.authorized() else "User"), "clientId": client_id}
                login = self.client_nas_login()
                if login is not None:
                    result["nasLogin"] = login
                return self.send_json(200, result)
            usage = re.fullmatch(r"/api/games/([^/]+)/key-usage", path)
            if usage:
                game_id = unquote(usage.group(1))
                if not isinstance(data, dict) or not isinstance(data.get("clientId"), str):
                    return self.send_json(400, {})
                fingerprint = data.get("fingerprint")
                if fingerprint is not None and (not isinstance(fingerprint, str)
                                                or not re.fullmatch("[0-9A-F]{64}", fingerprint)):
                    return self.send_json(400, {})
                with LOCK:
                    player = PLAYERS.get(data["clientId"])
                    if not player or time.monotonic() - player["seen"] >= 45:
                        return self.send_json(401, {})
                    if not self.game(game_id):
                        return self.send_json(404, {})
                    store = self.server.catalog_path.with_name("key-usage.json")
                    games = read_json(store, {})
                    used = games.setdefault(game_id, [])
                    duplicate = fingerprint in used
                    if fingerprint and not duplicate:
                        used.append(fingerprint)
                        write_json(store, games)
                return self.send_json(200, {"used": used, "alreadyUsed": duplicate})
            if path == "/api/status":
                client_id, status = data.get("clientId"), data.get("status")
                if status not in ("Online", "Im Spiel"):
                    return self.send_json(400, {"error": "Ungültiger Status"})
                with LOCK:
                    if client_id not in PLAYERS:
                        return self.send_json(404, {"error": "Client unbekannt"})
                    PLAYERS[client_id].update(status=status,
                                              gameId=data.get("gameId") if status == "Im Spiel" else None,
                                              seen=time.monotonic())
                return self.send_json(200, {})
            if path == "/api/admin/games/register":
                game_id = data.get("id")
                if not isinstance(game_id, str) or not GAME_ID.fullmatch(game_id):
                    return self.send_json(400, {"error": "Ungültige Spiel-ID"})
                name, version, relative = data.get("name"), data.get("version"), data.get("relativePath")
                if not isinstance(name, str) or not 1 <= len(name) <= 150 or not isinstance(version, str) or not 1 <= len(version) <= 60:
                    return self.send_json(400, {"error": "Name oder Version ungültig"})
                safe_package(self.server.root, relative)
                with LOCK:
                    games = self.games()
                    if any(g["id"] == game_id for g in games):
                        return self.send_json(409, {"error": "Spiel-ID existiert bereits"})
                    game = {"id": game_id, "name": name, "version": version,
                            "description": str(data.get("description") or ""), "relativePath": relative}
                    games.append(game)
                    write_json(self.server.catalog_path, games)
                return self.send_json(201, game)
            return self.send_json(404, {"error": "Unbekannter Endpunkt"})
        except (ValueError, KeyError, TypeError, json.JSONDecodeError) as exc:
            return self.send_json(400, {"error": str(exc)})
        except FileNotFoundError as exc:
            return self.send_json(404, {"error": str(exc)})

    def delete(self, path):
        match = re.fullmatch(r"/api/admin/games/([^/]+)", path)
        if not match:
            return self.send_json(404, {"error": "Unbekannter Endpunkt"})
        game_id = unquote(match.group(1))
        with LOCK:
            games = self.games()
            remaining = [game for game in games if game.get("id") != game_id]
            if len(remaining) == len(games):
                return self.send_json(404, {"error": "Spiel nicht gefunden"})
            write_json(self.server.catalog_path, remaining)
        # Keep NAS packages untouched to avoid accidental irreversible deletion.
        return self.send_json(200, {"removed": game_id, "packageDeleted": False})

    def put(self, path, data):
        metadata_match = re.fullmatch(r"/api/admin/games/([^/]+)/metadata", path)
        if metadata_match:
            try:
                if not isinstance(data, dict):
                    raise ValueError("Ungültige Metadaten.")
                name, version, description = data.get("name"), data.get("version"), data.get("description")
                if not isinstance(name, str) or not 1 <= len(name.strip()) <= 150:
                    raise ValueError("Spielname muss 1 bis 150 Zeichen enthalten.")
                if not isinstance(version, str) or not 1 <= len(version.strip()) <= 60:
                    raise ValueError("Version muss 1 bis 60 Zeichen enthalten.")
                if not isinstance(description, str) or len(description) > 5000:
                    raise ValueError("Beschreibung darf höchstens 5000 Zeichen enthalten.")
                game_id = unquote(metadata_match.group(1))
                with LOCK:
                    games = self.games()
                    game = next((g for g in games if g.get("id") == game_id), None)
                    if game is None:
                        return self.send_json(404, {"error": "Spiel nicht gefunden"})
                    game.update(name=name.strip(), version=version.strip(), description=description)
                    write_json(self.server.catalog_path, games)
                return self.send_json(200, game)
            except (ValueError, TypeError, json.JSONDecodeError) as exc:
                return self.send_json(400, {"error": str(exc)})
        match = re.fullmatch(r"/api/admin/games/([^/]+)/(test-status|start-notice|tags|mod|launch-options|launch-path)", path)
        if not match:
            return self.send_json(404, {"error": "Unbekannter Endpunkt"})
        try:
            game_id, action = unquote(match.group(1)), match.group(2)
            field = {"test-status": "testStatus", "start-notice": "startNotice",
                     "tags": "tags", "mod": "mod", "launch-options": "launchPaths",
                     "launch-path": "launchPath"}[action]
            value = data.get("paths") if action == "launch-options" else data.get("path") if action == "launch-path" else data.get("text", "") if action == "start-notice" else data
            with LOCK:
                games = self.games()
                game = next((g for g in games if g["id"] == game_id), None)
                if not game:
                    return self.send_json(404, {"error": "Spiel nicht gefunden"})
                if action == "mod" and value is not None:
                    if (not isinstance(value, dict) or value.get("baseGameId") == game_id
                            or not any(g["id"] == value.get("baseGameId") for g in games)
                            or value.get("target", "Game") not in ("Game", "Documents", "Custom")
                            or value.get("installMode", "Installer") not in ("Installer", "Zip")
                            or value.get("launchMode", "Own") not in ("Own", "Base", "Manual")
                            or (value.get("target") == "Custom" and not value.get("targetPath"))
                            or (value.get("launchMode") == "Manual" and value.get("activationFiles"))):
                        raise ValueError("Ungültige Mod-Konfiguration")
                    value.setdefault("installerSteps", [])
                    value.setdefault("launcherExe", "")
                game[field] = value
                write_json(self.server.catalog_path, games)
            return self.send_json(200, data)
        except (ValueError, TypeError, json.JSONDecodeError) as exc:
            return self.send_json(400, {"error": str(exc)})


def read_public_ca(path):
    """Return one bounded public PEM certificate; never publish keys or arbitrary files."""
    try:
        with path.open("rb") as stream:
            payload = stream.read(64 * 1024 + 1)
        if len(payload) > 64 * 1024 or not re.fullmatch(
                rb"\s*-----BEGIN CERTIFICATE-----\s*[A-Za-z0-9+/=\s]+-----END CERTIFICATE-----\s*", payload):
            return None
        # Parse a real X.509 CA rather than merely decoding a PEM envelope.
        pem = payload.decode("ascii").strip()
        der = ssl.PEM_cert_to_DER_cert(pem)
        validation = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        validation.load_verify_locations(cadata=pem)
        if der not in validation.get_ca_certs(binary_form=True):
            return None
        return payload
    except (OSError, ValueError, UnicodeError):
        return None


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", default="0.0.0.0")
    parser.add_argument("--port", type=int, default=8080)
    parser.add_argument("--root", type=Path, default=nas.ROOT)
    parser.add_argument("--smb-share")
    parser.add_argument("--manage-nas", action="store_true")
    parser.add_argument("--admin-key-file", type=Path, required=True)
    parser.add_argument("--https-port", type=int, default=os.environ.get("LANLAUNCHER_HTTPS_PORT", "8443"))
    parser.add_argument("--tls-cert", type=Path, default=os.environ.get("LANLAUNCHER_TLS_CERT"))
    parser.add_argument("--tls-key", type=Path, default=os.environ.get("LANLAUNCHER_TLS_KEY"))
    parser.add_argument("--client-nas-credentials-file", type=Path,
                        default=Path("/var/lib/lanlauncher-pi/client-nas-credentials.json"))
    args = parser.parse_args()
    if args.manage_nas and os.geteuid() == 0:
        parser.error("Die NAS-Verwaltung muss unter einem unprivilegierten Benutzer laufen.")
    if args.manage_nas and (args.root != nas.ROOT or args.smb_share is not None):
        parser.error("--manage-nas nutzt ausschließlich den festen Mountpunkt und /etc/fstab.")
    if not args.manage_nas and (not (args.root / "Games").is_dir() or not (args.root / "Mods").is_dir()):
        parser.error("NAS nicht eingebunden oder Games/Mods fehlen. Server wird nicht gestartet.")
    if args.smb_share is not None and not args.smb_share.startswith("\\\\"):
        parser.error("SMB-Freigabe muss ein UNC-Pfad sein.")
    if not args.admin_key_file.is_file():
        parser.error("Admin-Schlüsseldatei fehlt.")
    key = args.admin_key_file.read_text(encoding="utf-8").strip()
    if len(key) < 8:
        parser.error("Admin-Schlüssel muss mindestens 8 Zeichen haben.")
    if bool(args.tls_cert) != bool(args.tls_key):
        parser.error("--tls-cert und --tls-key müssen gemeinsam konfiguriert sein.")
    context = None
    if args.tls_cert:
        if not 1 <= args.https_port <= 65535 or args.https_port == args.port:
            parser.error("HTTPS benötigt einen eigenen gültigen Port.")
        try:
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            context.minimum_version = ssl.TLSVersion.TLSv1_2
            context.load_cert_chain(args.tls_cert, args.tls_key)
        except (OSError, ssl.SSLError):
            parser.error("HTTPS-Zertifikat oder privater Schlüssel nicht lesbar/ungültig.")
    # Only the public CA created by setup-https.sh is offered automatically.
    # Do not expose a custom certificate's neighboring files or any configured private key.
    public_ca = None
    if (context and args.tls_cert == Path("/etc/lanlauncher/tls/server.crt")
            and args.tls_key == Path("/etc/lanlauncher/tls/server.key")):
        public_ca = read_public_ca(Path("/etc/lanlauncher/tls/ca.crt"))
    server = ThreadingHTTPServer((args.host, args.port), Handler)
    https_server = None
    https_thread = None
    try:
        # Both listeners share precisely the same catalog, transfer lock and admin state.
        manager = nas.Manager() if args.manage_nas else None
        store = client_nas_credentials.Store(args.client_nas_credentials_file)
        if context:
            https_server = TlsHTTPServer((args.host, args.https_port), Handler, context)
        for listener in (server, https_server):
            if listener is None:
                continue
            listener.daemon_threads = True
            listener.nas = manager
            listener.root = args.root if args.manage_nas else args.root.resolve()
            listener.catalog_path = args.root / "catalog.json"
            if not args.manage_nas:
                listener.smb_share = (args.smb_share or nas.DEFAULT.unc).rstrip("\\")
            listener.admin_key = True
            listener.admin_digest = hashlib.sha256(key.encode()).digest()
            listener.https_port = https_server.server_port if https_server else None
            listener.client_nas_credentials = store
            listener.public_ca = public_ca
        if https_server:
            https_thread = threading.Thread(target=https_server.serve_forever, daemon=True)
            https_thread.start()
            print(f"LAN Launcher HTTPS läuft auf {args.host}:{https_server.server_port}", flush=True)
        print(f"LAN Launcher Linux-Server läuft auf {args.host}:{args.port}; NAS: {args.root}", flush=True)
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
        if https_server:
            if https_thread:
                https_server.shutdown()
                https_thread.join()
            https_server.server_close()


if __name__ == "__main__":
    main()
