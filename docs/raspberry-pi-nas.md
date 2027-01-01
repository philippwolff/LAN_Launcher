# Linux-Server und direkte NAS-Transfers

Die [Installations- und Bedienungsanleitung](../src/LanLauncher.Pi/README.md)
beschreibt das Update einer bestehenden Ubuntu-Installation.

## Gemeinsames Ziel

Im verwalteten Betrieb liest `nas.py` die Konfiguration aus dem eindeutigen
CIFS-Eintrag für `/mnt/lanlauncher-nas` in `/etc/fstab`. Git-Updates und
Neustarts verwenden dieselbe Quelle. Der Server prüft über
`/proc/self/mountinfo`, ob das aktive Dateisystem und das Ziel übereinstimmen.
Ein autofs-Platzhalter allein reicht nicht aus.

| Ebene | Beispiel für den Unterordner `LAN Party/Archiv` |
| --- | --- |
| CIFS-Quelle in fstab | `//192.168.68.250/Daten/LAN\040Party/Archiv` |
| Linux-Paketpfad | `/mnt/lanlauncher-nas/Games/Demo.zip` |
| Relativer Pfad im Katalog | `Games/Demo.zip` |
| Windows-Paketpfad | `\\192.168.68.250\Daten\LAN Party\Archiv\Games\Demo.zip` |

Ältere `prefixpath=`-Einträge werden gelesen. Beim Speichern steht der
vollständige Pfad im ersten Feld. Damit erkennt auch die neuere Linux-CIFS-API
den Unterordner. Die bisherige UID/GID, Dateimodi und systemd-Optionen bleiben
erhalten. Der Hilfsdienst entfernt alte IP- und Versionsvorgaben, setzt SMB 3.0
auf Port 445 und ergänzt `_netdev`, `x-systemd.automount`, `nosuid`, `nodev`,
`noexec` und `nodfs`. Die Freigabe muss direkt erreichbar sein.

## HTTP-Schnittstellen

Alle `/api/admin/`-Routen erfordern `X-Admin-Key`. Eingaben bestehen aus
`ip`, `share` und optional `folder`. Namen erlauben Buchstaben, Ziffern,
Leerzeichen und `_-.()$` mit maximal 255 UTF-8-Bytes pro Komponente und
1024 Bytes für den Unterordner. Führende und abschließende Leerzeichen,
abschließende Punkte sowie Windows-Gerätenamen sind ausgeschlossen.

| Methode und Pfad | Wirkung |
| --- | --- |
| `GET/PUT/DELETE /api/admin/nas/credentials` | Status, Client-NAS-Passwort speichern bzw. entfernen; Änderungen nur über echtes HTTPS |
| `GET /api/admin/nas` | Gespeicherte Werte, `unc`, `connected`, `status` und Anzahl `transfers` |
| `POST /api/admin/nas/test` | Isolierte Verbindungs- und Rechteprüfung, ohne den aktiven Mount zu ändern |
| `POST /api/admin/nas/apply` | Erneute Prüfung, Sicherung, Wechsel und Kontrolle mit automatischem Rückfall |
| `GET /api/capabilities` | Downloadmodus, Protokollversion, UNC-Ziel und Unterstützung für Transfermeldungen |
| `GET /api/admin/games/{id}/used-keys` | Maskierte Nutzungsmarkierungen und eindeutige Freigabe-Referenzen |
| `POST /api/admin/games/{id}/used-keys/release` | Einzelne Markierung per `releaseId` freigeben; andere Markierungen bleiben erhalten |
| `GET /api/games/{id}/package-location` | Validierter relativer Paketpfad innerhalb von `Games` oder `Mods` |
| `POST /api/transfers` | Beginn, Erneuerung oder Ende einer Übertragung eines angemeldeten Clients |

Beispiel für die Antwort von `GET /api/capabilities` bei leerem Unterordner

```json
{
  "protocolVersion": 1,
  "downloadMode": "smb",
  "smbShare": "\\\\192.168.68.250\\Daten",
  "transferLeases": true
}
```

Windows meldet sich an der Freigabewurzel an und verwendet das vollständige
UNC-Ziel für Paket- und Rechtezugriffe. Der Client fragt die Fähigkeiten vor
der Paketvorbereitung neu ab. Die Paketbytes gehen direkt zwischen NAS und
Windows über SMB. Der Windows-Server bleibt beim HTTP-Protokoll. Ein älterer
Pi-Server ohne `transferLeases` erhält keine Transfermeldungen.

Bei `transferLeases: true` meldet der Client vor dem ersten SMB-Zugriff
`clientId`, `smbShare`, eine eindeutige `token`-ID aus 32 Hexzeichen und
`active: true`. Der Server prüft den Pfad erneut, auch nach einem längeren
Speichern-Dialog. Während des Kopierens erneuert der Client seine Meldung
alle 20 Sekunden. Abschluss und Abbruch melden `active: false`. Nach 90 Sekunden
ohne Erneuerung verfällt eine Meldung. Die Sperre gilt für bekannte Transfers
im laufenden Serverprozess. Ein Neustart, ein längerer Ausfall der
HTTP-Verbindung oder ein älterer Client kann einen laufenden Transfer für den
Server unsichtbar machen.

## Ein gemeinsames NAS-Konto im Windows-Client

Download und Upload verwenden unabhängig von der Launcher-Rolle ausschließlich
`launcher_admin` als SMB-Konto. Die automatische Anmeldung ist auf dem Linux-Server
optional konfigurierbar: Ein Administrator hinterlegt im HTTPS-Dashboard das
Client-NAS-Passwort. Bei einer erfolgreichen `POST /api/join`-Anmeldung mit
`X-LANLauncher-NAS-Auth: 1` erhält der aktuelle Client das Passwort ausschließlich
über TLS und nur für das aktuelle UNC-Ziel. Es verbleibt für diese Launcher-
Anmeldung im Arbeitsspeicher; es wird weder in Client-Einstellungen noch im
Windows-Credential-Manager abgelegt. Das Passwort kann zentral geändert werden;
nach einer erneuten Launcher-Anmeldung verwendet der Client die neue Hinterlegung.

Der Linux-NAS-Mount behält seine eigenen unveränderten Zugangsdaten. Das
Client-Passwort liegt in einer separaten lokalen Dienstdatei (Modus 0600,
übergeordneter Ordner 0700), nicht auf dem NAS oder in GitHub. Eine
Admin-Abfrage gibt nur den Hinterlegungsstatus zurück. Die HTTPS-Antwort mit
dem Passwort wird für normale und Admin-Clients nur nach erfolgreichem Join
erzeugt, nie über HTTP oder für andere NAS-Ziele.

Ohne konfigurierte automatische Anmeldung bleibt der bisherige Passwortdialog
bzw. der Windows-Credential-Manager nutzbar. Ein altes gespeichertes
`launcher_admin`-Passwort wird dann weiterverwendet; der alte
`launcher_reader`-Eintrag bleibt unbenutzt. Die [HTTPS-Einrichtung](../src/LanLauncher.Pi/README.md#automatische-nas-client-anmeldung-mit-https)
beschreibt die Zertifikatsprüfung und den Wechsel.

Wenn noch eine Windows-SMB-Sitzung mit einem anderen Konto (z. B. `launcher_reader`)
offen ist oder Windows Fehler 1219 meldet, versucht der Client einmal, ausschließlich
die Verbindungen zum konfigurierten NAS-Host (auch dessen andere Freigaben und
verbundene Laufwerke) zu trennen und sich als `launcher_admin` neu anzumelden.
Die Zugangsdaten müssen dafür zuerst verfügbar sein. Eine erfolgreich geprüfte
Anmeldung an der Zielfreigabe wird ohne Trennen weiterverwendet; andere Hosts und
dauerhaft gespeicherte Laufwerkszuordnungen bleiben erhalten. Offene Dateien
werden nicht zwangsweise geschlossen. Falls der Konflikt bestehen bleibt, offene
NAS-Dateien bzw. Explorer-Fenster schließen, `net use` prüfen und erneut verbinden.

Das gemeinsame Konto benötigt Lese- und Schreibrechte in `Games` und `Mods`.
Die Admin-Berechtigung im Launcher bleibt für Upload und Registrierung zwingend.
Die SMB-Rechte selbst gelten jedoch für alle Nutzer dieses Kontos, auch außerhalb
des Launchers. Daher das Konto auf die Spielefreigabe begrenzen und nur in einem
vertrauenswürdigen LAN verwenden. Ein Benutzer kann bei der in diesem Projekt
verwendeten Anmeldung nur per Name auch selbst ein Join-API-Programm schreiben
und das gemeinsame Passwort abrufen; TLS schützt gegen Mitlesen unterwegs,
nicht gegen den angemeldeten Empfänger. Der Linux-Mount bleibt separat konfiguriert.

## Rechte und Fehlerfälle

Der Webserver nimmt die Admin-Prüfung vor dem Lesen der NAS-Anfrage vor.
Eine gemeinsame Sperre verhindert Wechsel während Katalogzugriffen und
Transfers. Gleichzeitige Wechsel und Transferstarts mit veraltetem UNC-Ziel
erhalten HTTP 409. Ein falscher oder fehlender Mount sperrt den Katalog mit
HTTP 503. Das Dashboard kann weiterhin die NAS-Konfiguration abrufen.

Nur der lokale Unix-Socket nimmt die Aktionen `test` und `apply` an. Der
root-eigene Worker validiert die drei Felder erneut. Der Browser kann keine
Befehle, Zugangsdaten, Mount-Optionen oder lokalen Pfade vorgeben. Die Probe
läuft in einem privaten Mount-Namespace mit neuer SMB-Sitzung. Vor allen
Dateiprüfungen wechselt der Prüfprozess zu `lan-manager`. Die Testdateien
werden exklusiv erzeugt. Auch der Produktiv-Mount wird vor der Freigabe
überprüft. Ein Dateilock serialisiert die Worker.

Die Sicherung `/etc/lanlauncher/fstab.nas.bak` enthält den Stand vor dem
letzten Wechsel. Sie ist nur für root lesbar. Die fstab wird atomar ersetzt.
Schlägt die Übernahme fehl, stellt der Worker die ursprüngliche NAS-Zeile
wieder her und lädt die bisherigen Units. Bei einem Konflikt mit einer
gleichzeitigen externen Änderung derselben Zeile wird eine manuelle Prüfung
angefordert.

## Regressionstests

Im Wurzelverzeichnis des Repositorys ausführen

```bash
python3 -B tests/NasRegression/test_pi_nas.py
python3 -B tests/NasRegression/test_pi_client_credentials.py
python3 -B tests/NasRegression/test_pi_key_usage.py
python3 -B tests/NasRegression/test_pi_key_usage_ui.py   # optional: Node.js / Chromium + Playwright
python3 -B tests/ModRegression/pi_mod.py
node --check src/LanLauncher.Pi/admin.js
bash -n src/LanLauncher.Pi/update-pi.sh
dotnet run --project tests/NasRegression/NasRegression.csproj -- --nas-config-only
```

Die Linux-Tests nutzen temporäre Kataloge, HTTP, Unix-Sockets und eine eigene
fstab. Sie simulieren privilegierte Aktionen und SMB. Sie prüfen insbesondere
Unterordner mit Leerzeichen, fehlende Pfade, Rechte, unveränderte Bestandsdaten,
Anmeldung, Transferkonflikte, Neustart und Rückfall. Die vollständige .NET-Suite
ohne `--nas-config-only` benötigt Windows und das .NET-10-SDK.

Für den abschließenden Integrationstest zwei vorbereitete Testbibliotheken
verwenden. Einen Download starten und die Wechselsperre prüfen. Nach dessen
Ende wechseln, `findmnt`, `/api/capabilities` und beide Pakettypen prüfen.
Nach einem Neustart und einem Update dieselben Prüfungen wiederholen.


## Untersuchung des systemd-Hilfsdienstes (Ausgangsstand 193a500)

Die manuelle Probe mit root erreichte das NAS, während HTTP-Test und -Übernahme
den generischen Fehler zurückgaben. Der manuelle Aufruf von `run_check` umgeht
jedoch insbesondere den Socket, die Dateisperre und das Lesen/Umschreiben der
fstab im Elternprozess. Er reproduziert die Unit-Beschränkungen nicht.
Die konkrete erste Ausnahme auf dem Ubuntu-Laptop ist aus den bisherigen
Journalmeldungen nicht nachweisbar, da der bisherige Helper sie verschluckte.
Auch die Meldung über die erfolgreiche Beendigung des Dienstes ist kein Beweis
für einen erfolgreichen Test: Der alte Helper schrieb eine Fehlerantwort und
beendete Python trotzdem mit 0.

Korrigiert wurden unabhängig davon mehrere Fehlerpfade:

- Die ursprünglichen stdin/stdout-Pipes waren bereits getrennt. Dies wurde
  mit einem echten Socketpair bestätigt. Der neue Worker definiert alle drei
  Standard-Streams, close_fds, Arbeitsverzeichnis und eine kleine Umgebung
  ohne Passwortvariablen ausdrücklich; ein Socket-FD-Problem ist nicht bewiesen.
- `stderr` von mount, unshare, Worker und systemctl wird nicht mehr verworfen,
  sondern nach numerischem Fehlercode / bekannten Kategorien ausgewertet.
  Stackframes enthalten nur Modulbasename, Funktion und Zeile, Ausnahmetyp
  und ggf. errno; keine Exception-Nachricht, lokalen Werte, Befehlsargumente
  oder Credentials.
- Die Probe bleibt in einem privaten Mount-Namespace. Ein Timeout beendet die
  gesamte Prüfprozessgruppe (auch nach dem UID/GID-Wechsel), nicht lediglich
  einen einzelnen Elternprozess. Der ursprüngliche Fehler bleibt erhalten,
  wenn auch das Entfernen des temporären Mountpunkts fehlschlägt.
- Die bisherige CapabilityBoundingSet-Liste, NoNewPrivileges und
  RestrictAddressFamilies bleiben erhalten. Nur CAP_KILL kommt hinzu, damit
  der Root-Helper den zu lan-manager heruntergestuften Prüfprozess im Timeout
  tatsächlich beenden kann. Die Mount- und Identitäts-Capabilities sind
  unverändert. Ein schneller HTTP-400-Fehler ist damit noch nicht kausal erklärt.
- Bei unerwarteten Fehlern sendet der Helper weiterhin eine strukturierte
  Antwort, beendet sich aber mit Status 1. Bei normalen, erwarteten NAS-Fehlern
  bleibt die Antwort die maßgebliche Erfolgskontrolle.
- Die Übernahme behält die frühere fstab-Zeile und Mount-Prüfung im Fehlerfall;
  auch wenn das Stoppen des neuen Mounts scheitert, wird nach Wiederherstellung
  der fstab ein daemon-reload versucht. Kein Force-Unmount.
- Der Updater installiert alle benötigten Dateien und migriert bekannte alte
  Startbedingungen in lokalen Drop-ins mit Sicherung. Unbekannte
  Administratoreinstellungen werden nicht pauschal gelöscht.

Der [Integrationstest](../src/LanLauncher.Pi/README.md#integrationstest-auf-dem-installierten-linux-server)
vergleicht root-Probe und HTTP über den tatsächlich installierten
socket-aktivierten Dienst. Die vollständige Reproduktion erfordert weiterhin
einen echten systemd-Host, CIFS und die Test-NAS. Der Python- und
Socketpair-Test allein ersetzt diese Prüfung nicht. Der Windows-Server und
der direkte SMB-Transport werden nicht geändert.


### Ergebnis des Tests auf dem Ubuntu-Laptop (30.12.2026)

Nach dem Diagnose-Update `bb393ea` waren die direkte Root-Prüfung, der
vollständige direkte Hilfsdienst-Aufruf, der private Mount und die
SMB-Berechtigungen erfolgreich. Der socket-aktivierte Worker scheiterte
nach dem Mount bei `os.setuid(account.pw_uid)` mit `PermissionError: errno=1`.
Die Capability-Masken zeigten:

- `CapEff=000000000020016f`
- `CapBnd=00000000002001ef`

Die Differenz `0x80` entspricht ausschließlich CAP_SETUID. Es gibt einen
passenden [systemd-Fehlerbericht #44778](https://github.com/systemd/systemd/issues/44778):
Auf betroffenen Versionen fehlt bei explizitem `User=root` zusammen mit
`NoNewPrivileges=true` CAP_SETUID im effektiven/permitted Set, obwohl die
Capability zur Bounding Set gehört. Ein Systemdienst läuft ohne
`User=` standardmäßig als root. Die redundante Angabe wird deshalb aus
der Helper-Unit entfernt. Die Prüfung auf UID 0 im Helper sowie
`NoNewPrivileges`, alle bisherigen Capabilities und die
Adressfamilienbeschränkung bleiben unverändert.

Der Journal-Kontext enthält nun auch CapPrm, CapInh und CapAmb. Die
Korrektur ist anhand des realen Ubuntu-Befunds begründet; die Bestätigung
erfolgt durch einen erneuten Test auf dem installierten systemd-Dienst.
Falls dort ein eigenes Drop-in `User=root` setzt, ist auch dieses gezielt
zu prüfen (keine Änderung des Benutzerkontos des Webservers).
