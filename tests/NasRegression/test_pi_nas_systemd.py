#!/usr/bin/env python3
"""Opt-in integration test of the *installed* Linux service and real CIFS NAS.

Default: read current configuration, compare root and socket-activated probes,
and test the HTTP path. No remounts or writes except temporary NAS probe files.
Optional --switch-to performs a real switch and restores the original target.
Only use that option on a dedicated test NAS with no running transfers.
"""
import argparse
import json
import os
from pathlib import Path
import subprocess
import ssl
import sys
from urllib.error import HTTPError
from urllib.request import Request, build_opener, HTTPSHandler, HTTPRedirectHandler
from urllib.parse import urlsplit, urlunsplit

INSTALL = Path("/opt/lanlauncher-pi")


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--switch-to", nargs=2, metavar=("IP", "SHARE"),
                        help="Real switch to a second prepared test library and back")
    parser.add_argument("--folder", default="", help="Optional subfolder for --switch-to")
    parser.add_argument("--server-url", default="http://127.0.0.1:8080",
                        help="Server base URL, matching the TLS certificate if HTTPS is enabled")
    parser.add_argument("--ca-file", type=Path, help="Local TLS CA certificate (no validation bypass)")
    args = parser.parse_args()
    if args.folder and not args.switch_to:
        parser.error("--folder requires --switch-to")
    if os.geteuid() != 0:
        raise SystemExit("Run with sudo on the installed test server.")
    if not Path("/run/systemd/system").is_dir():
        raise SystemExit("SKIP: systemd is not running on this host.")
    for unit in ("lanlauncher-nas.socket", "lanlauncher-pi.service"):
        check(subprocess.run(["systemctl", "is-active", "--quiet", unit]).returncode == 0,
              "Required installed unit is not active: " + unit)
    # Test the deployed code, not a possibly newer source checkout.
    sys.path.insert(0, str(INSTALL))
    import nas
    import nas_helper

    key = Path("/etc/lanlauncher/admin-key").read_text(encoding="utf-8").strip()

    class NoRedirect(HTTPRedirectHandler):
        def redirect_request(self, req, fp, code, msg, headers, newurl):
            return None

    base = args.server_url.rstrip("/")
    parts = urlsplit(base)
    if parts.scheme not in ("http", "https") or not parts.hostname or parts.username or parts.query or parts.fragment:
        parser.error("--server-url must be a plain HTTP(S) base URL")
    if parts.scheme == "http":
        # Probe without the admin key, then upgrade to the advertised TLS listener.
        with build_opener(NoRedirect()).open(base + "/api/health", timeout=10) as response:
            https_port = json.load(response).get("httpsPort")
        if isinstance(https_port, int) and 1 <= https_port <= 65535:
            host = f"[{parts.hostname}]" if ":" in parts.hostname else parts.hostname
            base = urlunsplit(("https", f"{host}:{https_port}", parts.path, "", ""))
    local_ca = Path("/etc/lanlauncher/tls/ca.crt")
    ca = args.ca_file or (local_ca if local_ca.is_file() else None)
    context = ssl.create_default_context(cafile=str(ca) if ca else None)
    opener = build_opener(NoRedirect(), HTTPSHandler(context=context))

    def api(path, data=None, expected=200):
        request = Request(base + path,
                          data=None if data is None else json.dumps(data).encode(),
                          headers={"X-Admin-Key": key, "Content-Type": "application/json"})
        try:
            response = opener.open(request, timeout=555)
        except HTTPError as exc:
            response = exc
        with response:
            # Never include response body, request headers or secrets in diagnostics.
            check(response.status == expected, f"{path}: HTTP {response.status}, expected {expected}")
            return json.load(response)

    def verify(config):
        status = api("/api/admin/nas")
        check(status.get("connected") is True and status.get("unc") == config.unc,
              "Dashboard does not show the expected active NAS.")
        check(nas.mounted(config), "CIFS mount does not match the configured target.")
        caps = api("/api/capabilities")
        check(caps.get("downloadMode") == "smb" and caps.get("smbShare") == config.unc,
              "Direct SMB download advertisement changed.")
        check(api("/api/admin/dashboard").get("serverType") == "Linux-Server",
              "Linux dashboard still has the old device label.")

    previous = nas.current()
    original = nas.FSTAB.read_bytes()
    check(api("/api/admin/nas").get("transfers") == 0, "End all transfers before testing.")
    verify(previous)
    print("PASS: active mount and Linux dashboard", flush=True)
    nas_helper.run_check(previous)
    print("PASS: direct root probe", flush=True)
    # The earlier manual run_check bypassed these parent-side steps.
    nas_helper.handle({"action": "test", "config": previous._asdict()})
    check(nas.FSTAB.read_bytes() == original, "Direct helper test modified fstab.")
    print("PASS: complete direct root helper (lock and fstab parsing)", flush=True)
    for _ in range(2):
        check(api("/api/admin/nas/test", previous._asdict()).get("unc") == previous.unc,
              "Socket-activated probe returned the wrong target.")
    check(nas.FSTAB.read_bytes() == original, "Connection test modified fstab.")
    invalid = dict(previous._asdict(), folder="../invalid")
    api("/api/admin/nas/test", invalid, expected=400)
    check(nas.FSTAB.read_bytes() == original, "Rejected test modified fstab.")
    print("PASS: HTTP/systemd socket probe (twice), validation and unchanged fstab", flush=True)

    if args.switch_to:
        target = nas.Config.parse(dict(ip=args.switch_to[0], share=args.switch_to[1], folder=args.folder))
        check(target != previous, "The second test library must be a different target.")
        api("/api/admin/nas/test", target._asdict())
        try:
            api("/api/admin/nas/apply", target._asdict())
            verify(target)
            print("PASS: real CIFS switch and verification", flush=True)
        finally:
            # On failure the helper must already have restored the previous
            # target. If a switch succeeded, explicitly switch it back.
            if nas.current() != previous:
                api("/api/admin/nas/apply", previous._asdict())
            verify(previous)
            print("PASS: original target active again", flush=True)
    print("Systemd integration test passed.", flush=True)


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        # Own RuntimeError messages contain only static checks / HTTP status.
        message = str(exc) if type(exc) is RuntimeError else type(exc).__name__
        print("FAIL: " + message, file=sys.stderr)
        print("sudo journalctl -u 'lanlauncher-nas@*.service' -n 100 --no-pager", file=sys.stderr)
        sys.exit(1)
