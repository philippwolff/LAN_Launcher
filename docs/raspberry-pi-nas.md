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
| `GET /api/admin/nas` | Gespeicherte Werte, `unc`, `connected`, `status` und Anzahl `transfers` |
| `POST /api/admin/nas/test` | Isolierte Verbindungs- und Rechteprüfung, ohne den aktiven Mount zu ändern |
| `POST /api/admin/nas/apply` | Erneute Prüfung, Sicherung, Wechsel und Kontrolle mit automatischem Rückfall |
| `GET /api/capabilities` | Downloadmodus, Protokollversion, UNC-Ziel und Unterstützung für Transfermeldungen |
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
