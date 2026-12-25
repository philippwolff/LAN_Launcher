# Mods installieren und starten

Beide Server und der Client benötigen einen aktuellen Build. Auf dem Windows-Server liegen die Einstellungen in mod-configurations.json, auf dem Python-Server im jeweiligen Katalogeintrag. Der Client speichert bei der Installation die auf diesem Rechner verwendeten Einstellungen. Nach einer Änderung des Ziels oder der Startmethode den Mod erneut installieren.

## Star Wars Interregnum Beta 2.51

Zuerst Sins of a Solar Empire: Rebellion installieren und seine EXE in den Spieleinstellungen hinterlegen. Beim eigenen Bibliothekseintrag des Mods „Mod zuordnen (Admin)“ öffnen.

| Feld | Wert |
| --- | --- |
| Hauptspiel | Sins of a Solar Empire: Rebellion |
| Installationsziel | Windows-Dokumentenordner |
| Unterordner | My Games\Ironclad Games\Sins of a Solar Empire Rebellion\Mods-Rebellion v1.85 |
| Installationsart | ZIP direkt in den Zielordner entpacken |
| Startmethode | EXE des Hauptspiels verwenden |
| Aktivierungsdateien | EnabledMods.txt |
| Aktivierungsziel | leer lassen |

Im Stamm des ZIP liegen die Ordner „Enhanced 4X Mod 1.881“ und „Star Wars Interregnum Beta 2.51“ sowie „EnabledMods.txt“. Der Launcher fügt keinen Ordner mit dem Paketnamen hinzu. Der Dokumentenpfad stammt aus den Windows-Einstellungen des jeweiligen Benutzers.

## Weitere Optionen

- Bei einem eigenen Ziel sind absolute Pfade und Umgebungsvariablen wie %LOCALAPPDATA%\Mods möglich. Relative Pfade beziehen sich auf den Hauptspielordner. Die eigene Start-EXE wird relativ zum gewählten Installationsziel angegeben.
- Für klassische Installer die relativen EXE-Pfade im ZIP in Ausführungsreihenfolge eintragen. Im jeweiligen Assistenten das angezeigte Ziel auswählen. Fremde Installationsprogramme verwalten ihre Dateien selbst. Für diese Programme zuerst den offiziellen Deinstaller verwenden und dann die Zuordnung im Client entfernen.
- Bei manueller Aktivierung startet der Mod keine EXE. Das Hauptspiel öffnen und den Mod im Spiel aktivieren.
- Automatische Aktivierung kopiert die angegebenen Paketdateien unter ihrem Dateinamen vor dem Start ins Aktivierungsziel. Relative Aktivierungsziele beziehen sich auf das Installationsziel. Für mehrere Dateien je eine Zeile verwenden. Vor einem Wechsel das Spiel beenden. Beim normalen Hauptspielstart über den Launcher wird die gesicherte Konfiguration zurückgespielt. Beim Wechsel zu einem anderen Mod wird anschließend dessen Konfiguration eingesetzt.
- Lokale Installationslisten, Aktivierungsdateien und Sicherungen liegen unter %LOCALAPPDATA%\LANLauncher\Mods. Diesen Ordner aufbewahren. Bei ZIP-Installationen werden nur unveränderte, vom Launcher angelegte Dateien nach dem Entfernen des letzten Nutzers gelöscht. Bei abweichenden gleichnamigen Dateien bricht die Installation ab. Wenn eine aktivierte Konfiguration nachträglich geändert wurde, bleibt vor dem Wiederherstellen eines Originals eine .bak-Kopie im Ziel.
