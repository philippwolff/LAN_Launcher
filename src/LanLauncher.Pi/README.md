# LAN Launcher auf Ubuntu und Raspberry Pi

Der Python-Server verwaltet Katalog, Spielerdaten und die Weboberfläche. Die
Windows-Clients lesen und schreiben Pakete direkt über SMB. Der Windows-Server
behält seinen bisherigen HTTP-Transport. Windows-Clients nutzen für beide
Richtungen das gemeinsame NAS-Konto `launcher_admin`; Details zur
[Anmeldung und Migration](../../docs/raspberry-pi-nas.md#ein-gemeinsames-nas-konto-im-windows-client).

## Bestehende Ubuntu-Installation aktualisieren

Vor dem ersten Update laufende Uploads und Downloads beenden. Im Checkout
`~/LAN_Launcher` als bisheriger Update-Benutzer ausführen. Der erste Pull holt
auch die neue Fassung des Update-Skripts.

```bash
cd ~/LAN_Launcher
git switch feature/raspberry-pi-nas-downloads
git pull --ff-only
bash src/LanLauncher.Pi/update-pi.sh
```

Vorausgesetzt sind Python 3.8 oder neuer mit Standardbibliothek, systemd,
`cifs-utils`, `util-linux`, der Benutzer `lan-manager` und ein vorhandener,
für ihn lesbarer CIFS-Eintrag in `/etc/fstab`. Der Eintrag für
`/mnt/lanlauncher-nas` muss eindeutig sein. Hier ist ein Beispiel für die
bestehende Installation. Einen vorhandenen Eintrag **nicht doppelt anlegen**.
UID, GID und Dateimodi müssen zum lokalen Dienstkonto passen.

```fstab
//192.168.68.250/Daten /mnt/lanlauncher-nas cifs credentials=/etc/lanlauncher/nas-credentials,vers=3.0,uid=lan-manager,gid=lan-manager,file_mode=0660,dir_mode=0770,nosuid,nodev,noexec,_netdev,nofail,x-systemd.automount 0 0
```

| Datei oder Dienst | Verwendung |
| --- | --- |
| `/etc/fstab` | Dauerhafte Quelle für NAS-IP, Freigabe und optionalen Unterordner |
| `/etc/lanlauncher/nas-credentials` | Bestehende CIFS-Zugangsdaten, `root:root`, Modus `0600` |
| `/var/lib/lanlauncher-pi/client-nas-credentials.json` | Optionale lokale Client-Zugangsdaten (Dienstbenutzer, 0600; Ordner 0700) |
| `/etc/lanlauncher/https.env` | Optionale Zertifikat-/Schlüsselpfade und HTTPS-Port (keine Passwörter) |
| `/etc/lanlauncher/admin-key` | Bestehender Admin-Schlüssel, `root:lanlauncher-nas`, Modus `0640` |
| `/etc/lanlauncher/fstab.nas.bak` | Letzte Sicherung vor einem Wechsel, nur für root |
| `lanlauncher-pi.service` | Webserver unter `lan-manager` ohne Linux-Capabilities |
| `lanlauncher-nas.socket` | Lokaler Unix-Socket für die dedizierte Gruppe `lanlauncher-nas` |
| `lanlauncher-nas@.service` | Kurzlebiger root-Hilfsdienst für Prüfung und Übernahme |

Das Skript prüft die Installation, installiert den Code unter `/opt/lanlauncher-pi`
und die Units unter `/etc/systemd/system`, setzt die Dateirechte und startet
Socket und Server. Es belässt die Inhalte beider Schlüsseldateien und die
NAS-Einstellungen in `/etc`. Nur der Update-Benutzer benötigt für die
Installation `sudo`. Keine sudoers-Regel für den Webserver einrichten.
Die Gruppe `lanlauncher-nas` ist dem Dienst vorbehalten. Alte, alleinstehende
`ConditionPathIsMountPoint=/mnt/lanlauncher-nas`, `RequiresMountsFor=/mnt/lanlauncher-nas`
und `ReadWritePaths=/mnt/lanlauncher-nas` in lokalen Service-Drop-ins werden
automatisch auskommentiert. Die jeweiligen Originale bleiben als root-geschützte
`.bak`-Dateien im Drop-in-Verzeichnis erhalten. Andere Anweisungen bleiben
unverändert. Wenn weitere abweichende Einstellungen in der effektiven Unit
gefunden werden, bricht das Skript mit einem Hinweis ab, statt eigene
Administratoreinstellungen zu überschreiben. Eine ältere Installation mit
einer anderen SMB-Zugangsdaten-Datei oder einem anderen Dienstbenutzer muss
vorab auf die oben dokumentierten Pfade bzw. `lan-manager` migriert werden.

## Automatische NAS-Client-Anmeldung mit HTTPS

Die automatische Anmeldung ist standardmäßig nicht aktiviert. Der HTTP-Port
8080 bleibt erhalten; der optionale HTTPS-Port 8443 nutzt dieselbe Bibliothek,
denselben Admin-Schlüssel und dieselben Transfermeldungen. Sobald HTTPS
eingerichtet ist, akzeptiert der Server Admin-API-Aufrufe nur noch über HTTPS.
Die aktuelle Weboberfläche und der aktuelle Windows-Client wechseln anhand
von `/api/health` automatisch auf den HTTPS-Port desselben Hosts. Der Client
verwendet die reguläre Windows-Zertifikatsprüfung; es gibt keinen
unverschlüsselten Rückfall, wenn die TLS-Verbindung scheitert.

### 1. Einmalig HTTPS auf dem Linux-Server einrichten

Nach dem Update alle laufenden Übertragungen beenden. Einen DNS-Namen bzw.
die feste IP des **Launcher-Servers** (nicht die des NAS) verwenden. Beispiel
für den Rechner `lanlauncherserver`, dessen IP hier nur beispielhaft ist:

```bash
cd ~/LAN_Launcher
sudo bash src/LanLauncher.Pi/setup-https.sh lanlauncherserver lanlauncherserver.local 192.168.68.10
```

Die Beispiel-IP durch die tatsächliche IP ersetzen; nur Namen/IPs verwenden,
unter denen die Windows-Clients den Server erreichen. Das Skript benötigt OpenSSL
und erstellt eine lokale CA sowie ein Server-Zertifikat mit den angegebenen
Namen/Adressen und localhost/127.0.0.1. Bestehende Zertifikate werden nicht
überschrieben. Der private CA-Schlüssel bleibt root-geschützt, der Server-
Schlüssel ist nur für root und die Dienstgruppe lesbar. Das Skript aktiviert
HTTPS über `/etc/lanlauncher/https.env` und startet den Server neu. Bei eigener
Firewall TCP-Port 8443 im vertrauenswürdigen LAN zulassen. Überprüfen:

```bash
sudo curl --cacert /etc/lanlauncher/tls/ca.crt https://127.0.0.1:8443/api/health
```

Der Dienstbenutzer oder root kann die Datei lesen; für einen normalen
Update-Benutzer ggf. das unten exportierte Zertifikat verwenden.

Alternativ vorhandene vertrauenswürdige TLS-Zertifikate (inkl. Zwischen-
zertifikaten in der PEM-Datei) und einen lesbaren privaten Schlüssel über
`LANLAUNCHER_TLS_CERT`, `LANLAUNCHER_TLS_KEY` und optional
`LANLAUNCHER_HTTPS_PORT` in der root-geschützten Datei
`/etc/lanlauncher/https.env` konfigurieren; keine Zertifikatsprüfung deaktivieren.

### 2. Öffentliches CA-Zertifikat an Windows-Clients verteilen

Im aktuellen Launcher **Zertifikat einrichten** öffnen. Bei einem HTTPS-
Verbindungsfehler wird der Dialog ebenfalls angeboten. Die gewählte
Serveradresse bestimmt den Download-Host. Über **Vom Server laden** kann
das öffentliche Zertifikat der Einrichtung mit `setup-https.sh` auf dem
HTTP-Port (standardmäßig 8080) ohne Zugangsdaten geladen werden. Alternativ
**Zertifikatdatei auswählen** verwenden, auch mit älteren Servern.

Der Administrator teilt den SHA-256-**Dateihash** unabhängig vom Download mit:

```bash
sudo sha256sum /etc/lanlauncher/tls/ca.crt
```

Diesen Wert in den Dialog einfügen, **Prüfen und installieren** wählen und
die ausdrückliche Vertrauensabfrage bestätigen. Ohne übereinstimmenden
Hash und gültiges selbstsigniertes CA-Zertifikat wird nichts importiert.
Der Import erfolgt im Root-Vertrauensspeicher des aktuellen Windows-
Benutzers und wirkt auch außerhalb des Launchers. Die normale HTTPS-
Prüfung bleibt aktiv. Keine privaten Schlüssel verteilen und niemals
den Hash aus einem unbestätigten Download als Vertrauensnachweis verwenden.
Nach der Einrichtung erneut mit dem Launcher-Server verbinden.

Für die manuelle Einrichtung ohne neuen Launcher kann man weiterhin nur
das **öffentliche** CA-Zertifikat exportieren, niemals den privaten
CA-/Server-Schlüssel oder das NAS-Passwort:

```bash
sudo install -m 644 /etc/lanlauncher/tls/ca.crt "$HOME/lanlauncher-ca.crt"
sha256sum "$HOME/lanlauncher-ca.crt"
```

Die Datei über einen vertrauenswürdigen Weg an die Freunde geben. Vor dem
Import den SHA-256-Dateihash über einen unabhängigen Kanal mit dem auf dem
Server vergleichen. Auf jedem Windows-Rechner im Konto, das den Launcher
nutzt, PowerShell im Ordner der CA-Datei öffnen:

```powershell
Get-FileHash .\lanlauncher-ca.crt -Algorithm SHA256
certutil -user -addstore Root .\lanlauncher-ca.crt
```

Der zweite Befehl fügt die **eigene** CA dem Vertrauensspeicher des aktuellen
Windows-Nutzers hinzu. Nur bei übereinstimmendem Hash und eigener vertrauens-
würdiger CA bestätigen. Bei Zertifikatsproblemen Namen/IP, Port, Uhrzeit und
Vertrauensspeicher prüfen; keine Zertifikatswarnungen umgehen.

### 3. NAS-Passwort zentral hinterlegen

Im Browser `https://lanlauncherserver:8443/admin` öffnen (denselben Namen
verwenden, der im Zertifikat steht). Admin-Schlüssel eingeben, **Aktualisieren**
wählen. Unter **NAS-Konfiguration → Automatische NAS-Anmeldung der Clients**
das Passwort für `launcher_admin` eingeben und **NAS-Passwort speichern**
wählen. Bereits gespeicherte Passwörter werden nicht im Browser angezeigt.
Beim Ändern der NAS-Freigabe muss das Passwort für das neue Ziel bewusst neu
hinterlegt werden. Mit **Hinterlegung entfernen** kann die automatische
Anmeldung für zukünftige Logins wieder abgeschaltet werden.

Danach den aktualisierten Windows-Client starten und Serveradresse sowie
Benutzernamen eingeben. Empfohlen ist die explizite HTTPS-Adresse
`https://lanlauncherserver:8443`; die alte HTTP-Adresse wird normalerweise
automatisch auf HTTPS umgestellt, die HTTP-Erkennung selbst ist nicht authentifiziert. Beim erfolgreichen Join ruft er den aktuell
hinterlegten SMB-Zugang über HTTPS ab und verbindet sich automatisch direkt
mit dem NAS. Der bisherige Windows-Credential-Manager wird bei konfigurierter
automatischer Anmeldung nicht verwendet. Alte HTTP-Server/Installationen ohne
Hinterlegung behalten den bisherigen Anmeldedialog. Bestehende Windows-
SMB-Sitzungen werden nicht erzwungen getrennt; nach einer Passwortänderung
ggf. die alte Sitzung gezielt schließen und neu im Launcher anmelden.

Das Passwort ist serverseitig wieder abrufbar und deshalb in einer lokal
geschützten Datei gespeichert (nicht gehasht, nicht im NAS-Katalog oder im
Repository). Es ist kein Schutz vor dem angemeldeten Benutzer: Jeder Client,
der beim Launcher nur mit einem Namen angemeldet ist, erhält die Schreibrechte
dieses gemeinsamen Kontos auch außerhalb der Anwendung. Konto auf die
Spielefreigabe begrenzen und nur in einem vertrauenswürdigen LAN betreiben.
Der Admin-Schlüssel bleibt getrennt und weiterhin für Upload-Freigabe und
Server-Verwaltungsaktionen erforderlich. Die eigentlichen Paketdaten fließen
weiterhin direkt per SMB zwischen Client und NAS.

## NAS-Konfiguration verwenden

1. `http://LanLauncherServer.local:8080/admin` öffnen, Admin-Schlüssel eingeben
   und **Aktualisieren** wählen. HTTP schützt diesen Schlüssel nicht vor
   Mitlesen. Für die Verwaltung einen geschützten Zugang wie einen SSH-Tunnel
   oder HTTPS verwenden. Die Zugangsdaten des Linux-Mounts bleiben auf dem
   Linux-Rechner; die optionale Client-Anmeldung nutzt eine separate Ablage.
2. Unter **NAS-Konfiguration** die IPv4-Adresse und den einzelnen Freigabenamen
   eingeben. Nur vertrauenswürdige NAS-Ziele wählen. Bei `192.168.68.250` und
   `Daten` ergibt ein leeres Unterordnerfeld `\\192.168.68.250\Daten`.
   `LAN Party/Sommer 2026` ergibt `\\192.168.68.250\Daten\LAN Party\Sommer 2026`.
   Es funktionieren beide Schrägstriche. Absolute Pfade, leere Zwischenstücke,
   `.`, `..`, Laufwerksangaben sowie Mount-Optionen sind gesperrt.
3. **Verbindung testen** prüft TCP-Port 445, eine frische SMB-3.0-Anmeldung,
   das genaue Ziel und die Rechte von `lan-manager`. `Games` und `Mods` müssen
   Verzeichnisse sein. `catalog.json` muss als lesbare und beschreibbare
   JSON-Liste vorliegen. Die Prüfung legt ausschließlich eigene temporäre
   Dateien im Ziel und in beiden Verzeichnissen an und entfernt sie wieder.
   Der Katalog wird ohne Schreibvorgang geöffnet.
4. **Speichern und übernehmen** wiederholt die Prüfung, sichert die fstab,
   ersetzt gezielt die CIFS-Quelle, lädt systemd neu und startet Automount und
   Mount. Danach prüft der Dienst den aktiven Mount und die Rechte erneut.
   Der Linux-Pfad bleibt `/mnt/lanlauncher-nas`. Dort liegen nun direkt
   `Games`, `Mods`, `catalog.json` und ggf. `key-usage.json` des neuen Ziels.
   Ein Wechsel kopiert, verschiebt oder überschreibt keine Bibliotheksdaten.
5. **Zurücksetzen** verwirft die Eingaben und zeigt die aktuell gespeicherten
   Werte. Für die Rückkehr nach einer erfolgreichen Änderung das frühere Ziel
   erneut eingeben und übernehmen.

Der Status zeigt das tatsächlich konfigurierte Ziel getrennt von der Vorschau.
Das geöffnete Dashboard aktualisiert den NAS-Status alle 30 Sekunden. Auch bei
fehlendem Mount bleibt die NAS-Verwaltung erreichbar. Der Server verweigert
Katalogzugriffe auf einen falschen Mount oder das darunterliegende lokale
Verzeichnis.

Aktualisierte Clients melden laufende SMB-Übertragungen. Solange mindestens
eine Meldung aktiv ist, lehnt der Server einen Wechsel ab. Ältere Clients
unterstützen weiter direkte Downloads. Deren Transfers und Kopien im Explorer
sind für den Server unsichtbar. Diese vor einem Wechsel beenden. Details zum
[Protokoll und zu den Tests](../../docs/raspberry-pi-nas.md).

## Genutzte Produktschlüssel wieder freigeben

In der Serververwaltung unter **Spiele auf dem Server → Genutzte Keys**
wird für jeden Eintrag **Freigeben** angeboten. Nach der Sicherheitsabfrage
entfernt der Server nur diese Nutzungsmarkierung aus `key-usage.json`.
Die ZIP-Datei, der Produktschlüssel und die übrigen Markierungen bleiben
unverändert. Auch Referenzen, deren passende Zeile im ZIP fehlt, können
freigegeben werden. Die Clients übernehmen den neuen Status bei ihrer
nächsten erfolgreichen Abfrage (normalerweise alle fünf Sekunden).
Das setzt keine externe Lizenzaktivierung zurück.

Die Freigabe erfordert einen gültigen Admin-Schlüssel und bei aktiviertem
HTTPS eine echte TLS-Verbindung. Die bestehende Client-API bleibt unverändert.

## Fehlerdiagnose

Bei einer fehlgeschlagenen Einbindung stellt der Hilfsdienst den bisherigen
Eintrag wieder her, lädt systemd neu und startet den bisherigen Mount. Wenn
auch das alte NAS nicht erreichbar ist oder ein Mount noch anderweitig verwendet
wird, zeigt das Dashboard den Fehler an; die Sicherung bleibt erhalten.
Es gibt keinen erzwungenen oder Lazy-Unmount. Ein Stromausfall oder ein vom
Kernel dauerhaft blockierter Mount ist nicht durch einen Python-Fehlerhandler
absicherbar und kann manuelle Wiederherstellung benötigen.

Der Hilfsdienst protokolliert jetzt `NAS-DIAG`-Einträge mit Phase, UID/GID,
Capability-Masken, NoNewPrivs, Seccomp, Typ der Protokoll-Dateideskriptoren,
Exit-Code, bekannten Fehlerkategorien und bereinigten Stackframes.
Weder SMB-Zugangsdaten noch Request-Inhalte, Admin-Schlüssel, rohe
Fehlerausgaben oder die gesamte Prozessumgebung werden ausgegeben.
Ein erwarteter NAS-Fehler ist weiterhin eine reguläre JSON-Antwort; bei einem
unerwarteten Workerfehler endet auch der systemd-Hilfsdienst mit Fehlerstatus.
Vor einer manuellen Wiederherstellung nur den betroffenen Eintrag mit der
Sicherung vergleichen. Andere fstab-Änderungen erhalten.

```bash
systemctl status lanlauncher-pi.service lanlauncher-nas.socket --no-pager
systemctl status 'mnt-lanlauncher\x2dnas.automount' 'mnt-lanlauncher\x2dnas.mount' --no-pager
sudo journalctl -u lanlauncher-pi.service -u 'lanlauncher-nas@*' -n 50 --no-pager
findmnt --mountpoint /mnt/lanlauncher-nas --output SOURCE,TARGET,FSTYPE
curl http://127.0.0.1:8080/api/capabilities
curl http://127.0.0.1:8080/api/games
```


### Integrationstest auf dem installierten Linux-Server

Nach dem Update und ohne laufende Transfers:

```bash
cd ~/LAN_Launcher && sudo python3 -B tests/NasRegression/test_pi_nas_systemd.py
```

Bei aktivem HTTPS wird automatisch über den TLS-Port mit dem lokalen CA-
Zertifikat geprüft. Falls ein eigenes Zertifikat ohne localhost/127.0.0.1
verwendet wird, die passende Adresse und bei Bedarf `--ca-file` angeben,
z. B. `--server-url https://lanlauncherserver:8443`.

Dieser Test verwendet die installierte Version, prüft dieselbe Konfiguration
direkt als root (Probe und vollständiger Helper inklusive Sperre) und zweimal
über die echten HTTP- und systemd-Socket-Pfade und vergleicht die fstab. Er verändert den Mount nicht. Wie die Web-Prüfung
erzeugt und löscht er kleine Testdateien auf der NAS. Die optionale Übernahme
eines zweiten vorbereiteten Testziels erfolgt mit
`--switch-to IP FREIGABE --folder UNTERORDNER` und stellt das vorherige Ziel
anschließend wieder her. Diese Option ausschließlich auf einer Testinstallation
und mit beendeten (auch nicht gemeldeten) Transfers nutzen.

Bei einem Fehler die bereinigten Einträge abrufen:

```bash
sudo journalctl -u 'lanlauncher-nas@*.service' --since '10 minutes ago' --no-pager -l
```

## Neue Testinstallation

Zuerst die Pakete installieren und ein eigenes Dienstkonto einrichten.
Die beiden Schlüsseldateien nur bei einer **Neuinstallation** anlegen.
In `nas-credentials` jeweils eine Zeile für `username=…` und `password=…`
eintragen. Der Admin-Schlüssel sollte lang und zufällig sein.

```bash
sudo apt install git python3 cifs-utils util-linux
sudo useradd --system --user-group --no-create-home --shell /usr/sbin/nologin lan-manager
sudo install -d -m 0750 /etc/lanlauncher
sudo install -d -m 0755 /mnt/lanlauncher-nas
sudo sh -c 'umask 077; set -C; python3 -c "import secrets; print(secrets.token_urlsafe(36))" > /etc/lanlauncher/admin-key'
sudoedit /etc/lanlauncher/nas-credentials
sudo chmod 600 /etc/lanlauncher/nas-credentials
sudoedit /etc/fstab
sudo systemctl daemon-reload
sudo systemctl start 'mnt-lanlauncher\x2dnas.automount'
git clone --branch feature/raspberry-pi-nas-downloads https://github.com/philippwolff/LAN_Launcher.git ~/LAN_Launcher
cd ~/LAN_Launcher
bash src/LanLauncher.Pi/update-pi.sh
sudo systemctl enable lanlauncher-pi.service
```

Für manuelle Tests ohne Mount-Verwaltung unterstützt `server.py` weiterhin
`--root`, `--smb-share` und `--admin-key-file`. Die installierte Unit nutzt
`--manage-nas` und erhält das Ziel ausschließlich aus der fstab.
