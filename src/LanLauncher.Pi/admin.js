"use strict";
const byId = id => document.getElementById(id);
let currentGames = [];
let editingId = null;
const format = bytes => (bytes / 1073741824).toFixed(1) + " GiB";
function table(id, items, fields) {
  const target = byId(id);
  target.replaceChildren();
  if (!items.length) {
    const row = target.insertRow();
    const cell = row.insertCell();
    cell.colSpan = fields.length;
    cell.textContent = "Keine Einträge";
    return;
  }
  for (const item of items) {
    const row = target.insertRow();
    for (const field of fields) row.insertCell().textContent = String(item[field] ?? "–");
  }
}
function renderGames(games) {
  const target = byId("games");
  target.replaceChildren();
  if (!games.length) {
    const row = target.insertRow();
    const cell = row.insertCell();
    cell.colSpan = 3;
    cell.textContent = "Keine Einträge";
    return;
  }
  for (const game of games) {
    const row = target.insertRow();
    row.insertCell().textContent = game.name ?? "–";
    row.insertCell().textContent = game.version ?? "–";
    const actions = row.insertCell();
    actions.className = "manage-actions";
    const edit = document.createElement("button");
    edit.textContent = "Bearbeiten";
    edit.addEventListener("click", () => {
      editingId = game.id;
      byId("editName").value = game.name ?? "";
      byId("editVersion").value = game.version ?? "";
      byId("editDescription").value = game.description ?? "";
      byId("editor").hidden = false;
      byId("editor").scrollIntoView({ behavior: "smooth", block: "nearest" });
    });
    const remove = document.createElement("button");
    remove.textContent = "Entfernen";
    remove.className = "danger";
    remove.addEventListener("click", async () => {
      if (!confirm('Spiel "' + game.name + '" aus der Bibliothek entfernen? Die Paketdatei bleibt auf der NAS erhalten.')) return;
      try {
        await adminRequest("/api/admin/games/" + encodeURIComponent(game.id), "DELETE");
        if (editingId === game.id) closeEditor();
        await refresh();
        byId("message").textContent = "Spiel aus dem Katalog entfernt. NAS-Datei wurde nicht gelöscht.";
      } catch (error) { byId("message").textContent = error.message; }
    });
    const keys = document.createElement("button");
    keys.textContent = "Genutzte Keys";
    keys.addEventListener("click", () => showUsage(game));
    actions.append(keys, edit, remove);
  }
}
let usageRequest = 0;
let usageBusy = false;
function setUsageBusy(busy) {
  usageBusy = busy;
  byId("reloadUsage").disabled = busy;
  for (const button of byId("usedKeys").querySelectorAll("button")) {
    button.disabled = busy || button.dataset.releaseAvailable !== "true";
  }
}
function hideUsage() {
  usageRequest++;
  byId("usagePanel").hidden = true;
  byId("usedKeys").replaceChildren();
  byId("usageStatus").textContent = "";
  setUsageBusy(false);
}
function renderUsage(game, rows, request) {
  const target = byId("usedKeys");
  target.replaceChildren();
  if (!rows.length) {
    const cell = target.insertRow().insertCell();
    cell.colSpan = 4;
    cell.textContent = "Keine genutzten Produktschlüssel";
    return;
  }
  for (const item of rows) {
    const row = target.insertRow();
    row.insertCell().textContent = String(item.line ?? "–");
    row.insertCell().textContent = item.suffix ? "•••• " + item.suffix : "–";
    row.insertCell().textContent = String(item.reference ?? "–");
    const release = document.createElement("button");
    release.type = "button";
    release.textContent = "Freigeben";
    const available = typeof item.releaseId === "string" && /^[0-9A-F]{64}$/.test(item.releaseId);
    release.dataset.releaseAvailable = String(available);
    release.disabled = !available;
    if (!available) release.title = "Serverversion unterstützt das Freigeben noch nicht.";
    release.addEventListener("click", async () => {
      if (!available || usageBusy || request !== usageRequest) return;
      const label = item.suffix ? "•••• " + item.suffix : "Referenz " + item.reference;
      if (!confirm('Schlüssel ' + label + ' für "' + game.name +
        '" wieder freigeben? Nur die Nutzungsmarkierung im Launcher wird entfernt.')) return;
      setUsageBusy(true);
      byId("usageStatus").textContent = game.name + " · Schlüssel wird freigegeben …";
      try {
        const result = await adminRequest("/api/admin/games/" + encodeURIComponent(game.id) +
          "/used-keys/release", "POST", {releaseId: item.releaseId});
        if (result.released !== true) throw new Error("Freigabe wurde vom Server nicht bestätigt.");
        if (request === usageRequest) await showUsage(game, "Schlüssel freigegeben.");
      } catch (error) {
        if (request === usageRequest) {
          byId("usageStatus").textContent = "Freigabe nicht bestätigt: " + error.message;
          setUsageBusy(false);
        }
      }
    });
    row.insertCell().append(release);
  }
}
async function showUsage(game, notice = "") {
  const request = ++usageRequest;
  const panel = byId("usagePanel");
  panel.hidden = false;
  byId("usedKeys").replaceChildren();
  setUsageBusy(false);
  byId("usageStatus").textContent = game.name + " · Markierungen werden geladen …";
  byId("reloadUsage").onclick = () => showUsage(game);
  panel.scrollIntoView({block: "nearest"});
  try {
    const rows = await adminRequest("/api/admin/games/" + encodeURIComponent(game.id) + "/used-keys", "GET");
    if (request !== usageRequest) return;
    byId("usageStatus").textContent = game.name + " · " + rows.length + " als genutzt markiert" +
      (notice ? " · " + notice : "");
    renderUsage(game, rows, request);
  } catch (error) {
    if (request === usageRequest) byId("usageStatus").textContent = (notice ? notice + " " : "") + error.message;
  }
}
byId("hideUsage").onclick = hideUsage;
byId("key").addEventListener("input", hideUsage);
function closeEditor() {
  editingId = null;
  byId("editor").hidden = true;
}
async function adminRequest(path, method, body) {
  const key = byId("key").value;
  if (!key) throw new Error("Bitte Admin-Schlüssel eingeben.");
  const response = await fetch(path, {
    method,
    headers: { "X-Admin-Key": key, ...(body === undefined ? {} : { "Content-Type": "application/json" }) },
    ...(body === undefined ? {} : { body: JSON.stringify(body) }),
    cache: "no-store",
    redirect: "error"
  });
  if (!response.ok) {
    const data = await response.json().catch(() => ({}));
    throw new Error(data.error || "Serverfehler HTTP " + response.status);
  }
  return response.json();
}
byId("editCancel").addEventListener("click", closeEditor);
byId("editForm").addEventListener("submit", async event => {
  event.preventDefault();
  if (!editingId) return;
  try {
    await adminRequest("/api/admin/games/" + encodeURIComponent(editingId) + "/metadata", "PUT", {
      name: byId("editName").value,
      version: byId("editVersion").value,
      description: byId("editDescription").value
    });
    closeEditor();
    await refresh();
    byId("message").textContent = "Spieldaten gespeichert.";
  } catch (error) { byId("message").textContent = error.message; }
});
let clientNasRequest = 0;
let clientNasBusy = false;
function resetClientNas() {
  clientNasRequest++;
  clientNasBusy = false;
  byId("clientNasForm").reset();
  byId("clientNasFields").disabled = true;
  byId("clientNasStatus").textContent = "Status wird geladen …";
}
function renderClientNas(data) {
  const secure = location.protocol === "https:" && data.secure;
  byId("clientNasFields").disabled = !secure;
  byId("clientNasClear").disabled = !data.configured && !data.invalid;
  byId("clientNasStatus").textContent = !secure
    ? "HTTPS muss auf dem Server eingerichtet sein, bevor das Passwort gespeichert werden kann."
    : data.invalid ? "Die lokale Hinterlegung ist ungültig. Bitte das Passwort neu speichern."
    : !data.configured ? "Kein Client-Passwort hinterlegt."
    : data.matchesCurrentNas ? "Passwort hinterlegt – automatische Anmeldung aktiv."
    : "Passwort gehört zum vorherigen NAS-Ziel. Bitte für das aktuelle NAS neu hinterlegen.";
}
async function loadClientNas() {
  if (clientNasBusy || !byId("key").value) return;
  const request = ++clientNasRequest;
  try {
    const data = await adminRequest("/api/admin/nas/credentials", "GET");
    if (request === clientNasRequest) renderClientNas(data);
  } catch (error) {
    if (request !== clientNasRequest) return;
    byId("clientNasFields").disabled = true;
    byId("clientNasStatus").textContent = error.message;
  }
}
async function changeClientNas(remove) {
  if (clientNasBusy || byId("clientNasFields").disabled || location.protocol !== "https:") return;
  if (remove && !confirm("Automatische NAS-Anmeldung für neue Launcher-Anmeldungen deaktivieren? Bereits bestehende SMB-Sitzungen bleiben bestehen.")) return;
  if (!remove && !byId("clientNasForm").reportValidity()) return;
  const request = ++clientNasRequest;
  const password = remove ? null : byId("clientNasPassword").value;
  byId("clientNasPassword").value = "";
  clientNasBusy = true;
  byId("clientNasFields").disabled = true;
  try {
    const data = await adminRequest("/api/admin/nas/credentials", remove ? "DELETE" : "PUT",
      remove ? undefined : {password});
    if (request === clientNasRequest) renderClientNas(data);
  } catch (error) {
    if (request !== clientNasRequest) return;
    byId("clientNasFields").disabled = false;
    byId("clientNasStatus").textContent = error.message;
  } finally {
    if (request === clientNasRequest) clientNasBusy = false;
  }
}
byId("clientNasForm").addEventListener("submit", event => { event.preventDefault(); changeClientNas(false); });
byId("clientNasClear").addEventListener("click", () => changeClientNas(true));
byId("key").addEventListener("input", resetClientNas);

let savedNas = null;
let nasBusy = false;
let nasRequest = 0;
const nasData = () => ({
  ip: byId("nasIp").value, share: byId("nasShare").value,
  folder: byId("nasFolder").value.replaceAll("\\", "/")
});
function nasFeedback(message, ok = false) {
  byId("nasFeedback").textContent = message;
  byId("nasFeedback").classList.toggle("green", ok);
}
function previewNas() {
  const {ip, share, folder} = nasData();
  byId("nasPreview").textContent = ip && share ?
    "\\\\" + ip + "\\" + share + (folder ? "\\" + folder.replaceAll("/", "\\") : "") : "–";
  nasFeedback("");
}
function resetNas() {
  byId("nasIp").value = savedNas.ip;
  byId("nasShare").value = savedNas.share;
  byId("nasFolder").value = savedNas.folder;
  previewNas();
}
async function loadNas(reset = false) {
  if (nasBusy || !byId("key").value) return;
  const request = ++nasRequest;
  try {
    const data = await adminRequest("/api/admin/nas", "GET");
    if (request !== nasRequest) return;
    byId("nasPanel").hidden = false;
    byId("nasStatus").textContent = data.status + (data.transfers ?
      " · Aktive Übertragungen: " + data.transfers : "");
    byId("nasStatus").classList.toggle("green", data.connected);
    byId("nasCurrent").textContent = data.unc;
    const clean = !savedNas || savedNas.unc === byId("nasPreview").textContent;
    savedNas = data;
    if (reset || (clean && data.unc !== byId("nasPreview").textContent)) resetNas();
    byId("nasFields").disabled = false;
    byId("nasApply").disabled = data.transfers > 0;
  } catch (error) {
    if (request !== nasRequest) return;
    byId("nasPanel").hidden = false;
    byId("nasStatus").classList.remove("green");
    byId("nasStatus").textContent = error.message;
    byId("nasFields").disabled = !savedNas;
  }
}
async function changeNas(action) {
  if (nasBusy || !savedNas || !byId("nasForm").reportValidity()) return;
  const request = ++nasRequest;
  const apply = action === "apply";
  nasBusy = true;
  byId("nasFields").disabled = true;
  nasFeedback(apply ? "Ziel wird geprüft und eingebunden …" : "Verbindung und Rechte werden geprüft …");
  let success = false;
  let message;
  try {
    const result = await adminRequest("/api/admin/nas/" + action, "POST", nasData());
    success = true;
    message = result.message;
  } catch (error) {
    message = error.message;
  } finally {
    nasBusy = false;
  }
  if (request !== nasRequest) return;
  byId("nasFields").disabled = false;
  if (apply) {
    closeEditor();
    hideUsage();
    renderGames([]);
    await loadNas(success);
    if (savedNas) refresh(false);
    loadClientNas();
  }
  if (savedNas) nasFeedback(message, success);
}
byId("nasForm").addEventListener("input", previewNas);
byId("nasForm").addEventListener("submit", event => { event.preventDefault(); changeNas("test"); });
byId("nasApply").addEventListener("click", () => changeNas("apply"));
byId("nasReset").addEventListener("click", resetNas);
byId("key").addEventListener("input", () => {
  nasRequest++;
  savedNas = null;
  byId("nasPanel").hidden = true;
  byId("nasFields").disabled = true;
  byId("nasForm").reset();
  byId("nasCurrent").textContent = "–";
  previewNas();
});
setInterval(() => { if (savedNas && !document.hidden) loadNas(); }, 30000);

async function refresh(withNas = true) {
  hideUsage();
  const key = byId("key").value;
  if (!key) { byId("message").textContent = "Bitte Admin-Schlüssel eingeben."; return; }
  if (withNas) { loadNas(); loadClientNas(); }
  byId("message").textContent = "Daten werden geladen …";
  try {
    const data = await adminRequest("/api/admin/dashboard", "GET");
    if (key !== byId("key").value) return;
    byId("status").textContent = data.status;
    byId("status").className = "value green";
    byId("server").textContent = data.serverType + " · Port " + data.port;
    byId("storage").textContent = format(data.storage.free) + " frei";
    byId("storageDetail").textContent = format(data.storage.used) + " belegt von " +
      format(data.storage.total) + " · " + data.storage.path;
    byId("clients").textContent = data.players.length;
    byId("count").textContent = data.games.length;
    table("players", data.players, ["name", "status"]);
    currentGames = data.games;
    renderGames(currentGames);
    byId("message").textContent = "Daten aktualisiert.";
  } catch (error) { byId("message").textContent = error.message; }
}
byId("refresh").addEventListener("click", refresh);
byId("key").addEventListener("keydown", event => { if (event.key === "Enter") refresh(); });


// Upgrade the administration page before accepting an admin key. A valid,
// trusted TLS certificate is still required by the browser.
async function initializeTransport() {
  if (location.protocol === "http:") {
    try {
      const response = await fetch("/api/health", {cache: "no-store", redirect: "error"});
      const health = response.ok ? await response.json() : {};
      if (Number.isInteger(health.httpsPort) && health.httpsPort >= 1 && health.httpsPort <= 65535) {
        const target = new URL(location.href);
        target.protocol = "https:";
        target.port = health.httpsPort.toString();
        location.replace(target.href);
        return;
      }
    } catch { /* Older HTTP-only installations remain usable, without automatic passwords. */ }
  }
  byId("key").disabled = false;
  byId("refresh").disabled = false;
}
initializeTransport();
