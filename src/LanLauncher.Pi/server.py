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
import threading
import time
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote, urlsplit

import nas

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


def used_keys(root, game, used):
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
    rows = [dict(matches.get(digest, {}), reference=digest[:12]) for digest in sorted(used)]
    return sorted(rows, key=lambda row: row.get("line", 65537))


class Handler(BaseHTTPRequestHandler):
    server_version = "LANLauncherPi/0.1"

    def send_json(self, status, data):
        payload = json.dumps(data, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(payload)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(payload)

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
            if path.startswith("/api/admin/") and not self.authorized():
                return self.send_json(401, {"error": "Admin-Schlüssel ungültig"})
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
            game = self.game(game_id)
            if not game:
                return self.send_json(404, {"error": "Spiel nicht gefunden"})
            store = self.server.catalog_path.with_name("key-usage.json")
            used = set(read_json(store, {}).get(game_id, []))
            return self.send_json(200, used_keys(self.server.root, game, used))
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
            return self.send_json(200, {"status": "ok", "service": "LAN Launcher Pi"})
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
            if path == "/api/join":
                name, client_id = str(data.get("name", "")).strip(), str(data.get("clientId", ""))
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
                return self.send_json(200, {"name": name, "role": ("Admin" if self.authorized() else "User"), "clientId": client_id})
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


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", default="0.0.0.0")
    parser.add_argument("--port", type=int, default=8080)
    parser.add_argument("--root", type=Path, default=nas.ROOT)
    parser.add_argument("--smb-share")
    parser.add_argument("--manage-nas", action="store_true")
    parser.add_argument("--admin-key-file", type=Path, required=True)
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
    server = ThreadingHTTPServer((args.host, args.port), Handler)
    server.daemon_threads = True
    server.nas = nas.Manager() if args.manage_nas else None
    server.root = args.root if args.manage_nas else args.root.resolve()
    server.catalog_path = args.root / "catalog.json"
    if not args.manage_nas:
        server.smb_share = (args.smb_share or nas.DEFAULT.unc).rstrip("\\")
    server.admin_key = True
    server.admin_digest = hashlib.sha256(key.encode()).digest()
    print(f"LAN Launcher Linux-Server läuft auf {args.host}:{args.port}; NAS: {args.root}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
