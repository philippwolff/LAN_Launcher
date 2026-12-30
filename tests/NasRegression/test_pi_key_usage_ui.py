"""Real admin JavaScript regression, plus an optional Chromium end-to-end test.

The Node test uses a small DOM adapter and the actual local HTTP server.
The optional Playwright test needs a working local Chromium installation.
Neither browser dependency is required for the standard Python API tests.
"""
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from test_pi_key_usage import ADMIN, GAME, OTHER, KeyFixture, fingerprint

try:
    from playwright.sync_api import sync_playwright, expect
except ImportError:
    sync_playwright = None

NODE = shutil.which("node")


def chromium_available():
    if sync_playwright is None:
        return None
    for name in ("chromium", "chromium-browser", "google-chrome"):
        executable = shutil.which(name)
        if executable:
            try:
                if subprocess.run([executable, "--version"], capture_output=True, timeout=5).returncode == 0:
                    return executable
            except (OSError, subprocess.TimeoutExpired):
                continue
    return None


CHROMIUM = chromium_available()


@unittest.skipUnless(NODE, "Optional Node.js not installed")
class KeyReleaseJavaScriptTests(unittest.TestCase):
    def test_actual_admin_js_against_real_http_api(self):
        with tempfile.TemporaryDirectory() as temp, KeyFixture(Path(temp)) as f:
            f.join()
            first, second = map(fingerprint, f.demo_lines)
            f.usage(mark=first)
            f.usage(mark=second)
            f.usage(game=OTHER, mark=first)
            result = subprocess.run([NODE, str(Path(__file__).with_suffix(".js")), f.url, ADMIN, first, second],
                                    capture_output=True, text=True, timeout=30)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            print(result.stdout.strip())


@unittest.skipUnless(CHROMIUM, "Optional Playwright + working Chromium not installed")
class KeyReleaseUiTests(unittest.TestCase):
    def test_select_cancel_release_reload_and_unmatched_reference(self):
        with tempfile.TemporaryDirectory() as temp, KeyFixture(Path(temp)) as f:
            f.join()
            first, second = map(fingerprint, f.demo_lines)
            f.usage(mark=first)
            f.usage(mark=second)
            f.usage(game=OTHER, mark=first)
            with sync_playwright() as playwright:
                browser = playwright.chromium.launch(executable_path=CHROMIUM, headless=True,
                    args=["--no-sandbox", "--disable-dev-shm-usage"])
                try:
                    page = browser.new_page(viewport={"width": 1440, "height": 900})
                    page_errors = []
                    page.on("pageerror", lambda error: page_errors.append(str(error)))
                    page.goto(f.url + "/admin", wait_until="networkidle")
                    expect(page.locator("#key")).to_be_enabled()
                    page.locator("#key").fill(ADMIN)
                    page.locator("#refresh").click()
                    expect(page.locator("#games tr")).to_have_count(2)

                    def open_game(name):
                        page.locator("#games tr").filter(has_text=name).get_by_role(
                            "button", name="Genutzte Keys", exact=True).click()

                    def release_button(row):
                        return row.get_by_role("button", name="Freigeben", exact=True)

                    open_game("Demo-Spiel")
                    rows = page.locator("#usedKeys tr")
                    expect(rows).to_have_count(2)
                    expect(page.locator("#usageStatus")).to_contain_text("2 als genutzt markiert")
                    expect(rows.first).to_contain_text("0001")
                    expect(release_button(rows.first)).to_be_enabled()
                    page.once("dialog", lambda dialog: dialog.dismiss())
                    release_button(rows.first).click()
                    expect(rows).to_have_count(2)
                    self.assertCountEqual(f.usage()["used"], [first, second])

                    page.once("dialog", lambda dialog: dialog.accept())
                    release_button(rows.first).click()
                    expect(page.locator("#usageStatus")).to_contain_text("Schlüssel freigegeben.")
                    expect(rows).to_have_count(1)
                    expect(rows.first).to_contain_text("0002")
                    self.assertEqual(f.usage()["used"], [second])
                    self.assertEqual(f.usage("two")["used"], [second])
                    self.assertEqual(f.usage(game=OTHER)["used"], [first])

                    # Another admin released the remaining key. A stale browser
                    # action must report that conflict rather than claim success.
                    f.release(f.rows()[0]["releaseId"])
                    page.once("dialog", lambda dialog: dialog.accept())
                    release_button(rows.first).click()
                    expect(page.locator("#usageStatus")).to_contain_text("Freigabe nicht bestätigt")
                    expect(page.locator("#reloadUsage")).to_be_enabled()
                    page.locator("#reloadUsage").click()
                    expect(page.locator("#usageStatus")).to_contain_text("0 als genutzt markiert")
                    expect(rows.first).to_contain_text("Keine genutzten Produktschlüssel")

                    open_game("Anderes Spiel")
                    expect(page.locator("#usageStatus")).to_contain_text("1 als genutzt markiert")
                    expect(rows.first.locator("td").first).to_have_text("–")
                    expect(release_button(rows.first)).to_be_enabled()
                    page.once("dialog", lambda dialog: dialog.accept())
                    release_button(rows.first).click()
                    expect(rows.first).to_contain_text("Keine genutzten Produktschlüssel")
                    self.assertEqual(f.usage(game=OTHER)["used"], [])
                    self.assertFalse(page_errors, "Unexpected JavaScript errors")
                finally:
                    browser.close()


if __name__ == "__main__":
    unittest.main(verbosity=2)
