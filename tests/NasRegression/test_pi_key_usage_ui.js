"use strict";
// Exercise the actual admin.js event handlers with a minimal DOM adapter,
// sending real requests to an isolated local server. No browser dependency.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const [base, admin, first, second] = process.argv.slice(2);
class Element {
  constructor(tag = "") {
    this.tag = tag;
    this.children = [];
    this.dataset = {};
    this.handlers = {};
    this.textContent = "";
    this.value = "";
    this.disabled = false;
    this.hidden = false;
    this.classList = {toggle() {}, remove() {}};
  }
  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this.children = children; }
  insertRow() { const row = new Element("tr"); this.append(row); return row; }
  insertCell() { const cell = new Element("td"); this.append(cell); return cell; }
  querySelectorAll(tag) {
    return this.children.flatMap(child =>
      [...(child.tag === tag ? [child] : []), ...child.querySelectorAll(tag)]);
  }
  addEventListener(event, callback) { (this.handlers[event] ??= []).push(callback); }
  scrollIntoView() {}
  async click() {
    if (this.disabled) return;
    if (this.onclick) await this.onclick();
    for (const callback of this.handlers.click ?? []) await callback();
  }
}
const elements = new Map();
const get = id => {
  if (!elements.has(id)) elements.set(id, new Element());
  return elements.get(id);
};
let confirmed = false;
const context = vm.createContext({
  document: {getElementById: get, createElement: tag => new Element(tag), hidden: false},
  location: {protocol: "http:", href: base + "/admin"},
  fetch: (url, opts) => fetch(new URL(url, base), opts),
  confirm: () => confirmed,
  setInterval: () => 0,
  URL
});
const source = path.join(__dirname, "../../src/LanLauncher.Pi/admin.js");
vm.runInContext(fs.readFileSync(source, "utf8"), context, {filename: source});

async function clientUsage(game = "test-game", clientId = "one") {
  const reply = await fetch(new URL("/api/games/" + game + "/key-usage", base), {
    method: "POST", headers: {"Content-Type": "application/json"}, body: JSON.stringify({clientId})
  });
  assert.equal(reply.status, 200);
  return (await reply.json()).used;
}
function gameButton(name) {
  const row = get("games").children.find(item => item.children[0].textContent === name);
  assert(row, "Game must be rendered");
  return row.querySelectorAll("button").find(button => button.textContent === "Genutzte Keys");
}
const rows = () => get("usedKeys").children;
const usageStatus = () => get("usageStatus").textContent;
const release = index => rows()[index].querySelectorAll("button")[0];

async function main() {
  get("key").value = admin;
  await vm.runInContext("refresh(false)", context);
  assert.equal(get("games").children.length, 2);
  await gameButton("Demo-Spiel").click();
  assert.equal(rows().length, 2);
  assert.match(usageStatus(), /2 als genutzt markiert/);
  assert.match(rows()[0].children[1].textContent, /0001/);
  assert.equal(release(0).textContent, "Freigeben");
  assert.equal(release(0).disabled, false);
  await release(0).click(); // canceled
  assert.equal(rows().length, 2);
  assert.deepEqual(await clientUsage(), [first, second]);

  confirmed = true;
  await release(0).click();
  assert.match(usageStatus(), /Schlüssel freigegeben/);
  assert.equal(rows().length, 1);
  assert.match(rows()[0].children[1].textContent, /0002/);
  assert.deepEqual(await clientUsage(), [second]);
  assert.deepEqual(await clientUsage("test-game", "two"), [second]);
  assert.deepEqual(await clientUsage("other-game"), [first]);

  // A stale row remains visible and reports a conflict rather than success.
  const list = await fetch(new URL("/api/admin/games/test-game/used-keys", base),
    {headers: {"X-Admin-Key": admin}}).then(r => r.json());
  const reply = await fetch(new URL("/api/admin/games/test-game/used-keys/release", base), {
    method: "POST", headers: {"X-Admin-Key": admin, "Content-Type": "application/json"},
    body: JSON.stringify({releaseId: list[0].releaseId})
  });
  assert.equal(reply.status, 200);
  await release(0).click();
  assert.match(usageStatus(), /Freigabe nicht bestätigt/);
  assert.equal(get("reloadUsage").disabled, false);
  await get("reloadUsage").click();
  assert.match(usageStatus(), /0 als genutzt markiert/);
  assert.equal(rows()[0].children[0].textContent, "Keine genutzten Produktschlüssel");
  assert.equal(rows()[0].children[0].colSpan, 4);

  await gameButton("Anderes Spiel").click();
  assert.equal(rows()[0].children[0].textContent, "–");
  await release(0).click();
  assert.match(usageStatus(), /Schlüssel freigegeben/);
  assert.deepEqual(await clientUsage("other-game"), []);
  console.log("PASS: actual admin.js click, cancel, release, shared client state, stale row, reload, missing ZIP.");
}
main().catch(error => { console.error(error); process.exitCode = 1; });
