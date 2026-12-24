<p align="center"><img src="src/logo.png" width="96" alt="KabelTV-Logo"></p>

# KabelTV

Einfacher TV- und Radio-Viewer für Windows, der die Live-TV-Streams einer FRITZ!Box Cable abspielt. Statt mit m3u-Dateien in VLC zu hantieren, gibt es eine Senderliste: anklicken, läuft.

| Hell | Dunkel |
|---|---|
| ![Radioansicht hell](docs/hell.png) | ![Radioansicht dunkel](docs/dunkel.png) |

## Funktionen

- Lädt die Senderliste direkt von der FRITZ!Box, alternativ aus m3u-Dateien
- Favoriten, Suche, Sender umbenennen, sortieren und eigene Links eintragen
- Pause für das laufende Programm (bis 60 Minuten) und zurück zu Live
- Teletext, Untertitel und Wahl der Tonspur
- Radioansicht, auf Wunsch mit eigenem Senderlogo
- Einstellbarer Puffer gegen Ruckler im WLAN
- Helles und dunkles Design
- Bedienung per Maus, Tastatur oder Fire-TV-Fernbedienung (siehe unten)

## Voraussetzungen

- Windows 10 oder 11
- [VLC media player](https://www.videolan.org/) 3.x, KabelTV nutzt ihn im Hintergrund als Abspieler
- FRITZ!Box Cable mit aktiviertem Live-TV (Menü „DVB-C“), entwickelt für die 6660 Cable

## Installation

1. KabelTV unter [Releases](https://github.com/Lowtec192/KabelTV/releases/latest) herunterladen und entpacken (oder selbst bauen).
2. Ordner auf den PC kopieren und `KabelTV.exe` starten. Eine Installation ist nicht nötig.
3. Beim ersten Start die Senderliste von der FRITZ!Box laden lassen.
4. Fragt die Windows-Firewall, „Private Netzwerke“ zulassen.

`KabelTV-32bit.exe` wird nur gebraucht, wenn VLC als 32-Bit-Version installiert ist. KabelTV wechselt dann von selbst dorthin, beide Dateien müssen im selben Ordner liegen.

Die Programme sind nicht signiert, SmartScreen kann deshalb beim ersten Start warnen.

## Tasten

| Taste | Funktion |
|---|---|
| Pfeil hoch / runter | Sender wechseln |
| Ziffern | Sendernummer, im Teletext die Seite |
| Pfeil links / rechts, Mausrad | Lautstärke |
| M | Ton aus / an |
| F, Enter, Doppelklick | Vollbild, zurück mit Esc |
| Leertaste / L | Pause / zurück zu Live |
| T | Teletext |
| Strg + F | Sender suchen |
| Rechtsklick ins Bild | Tonspur, Untertitel, eigenes Radiologo |

Im Vollbild erscheint die Senderliste, wenn die Maus an den linken Rand fährt. Eine Kurzanleitung liegt als [LIESMICH.txt](LIESMICH.txt) bei.

## Fernbedienung

Windows verweigert manche Fire-TV-Fernbedienungen (getestet: P4C6EN) mit einem Treiberfehler. Der Empfänger **FireRemote**, ein XIAO ESP32-C6 am USB-Anschluss, umgeht das. Er ist ein eigenes Projekt. KabelTV findet ihn selbst und zeigt unten den Batteriestand an.

![Tastenbelegung in den Einstellungen](docs/fernbedienung.png)

Die Tasten lassen sich unter **Einstellungen → Fernbedienung** frei belegen. Drückt man dort eine Taste auf der Fernbedienung, leuchtet sie im Bild auf. Unbekannte Tasten anderer Modelle kommen neu dazu.

KabelTV sucht dafür serielle Anschlüsse mit der USB-Kennung `303A:1001`, sendet `?` und erwartet `FR HELLO`. Meldet sich ein Board anders, lässt KabelTV es in Ruhe.

## Dateien

Senderliste (`sender.m3u`), Einstellungen und Logos liegen in `%APPDATA%\KabelTV`. Liegt eine `sender.m3u` neben der `KabelTV.exe`, benutzt das Programm stattdessen diesen Ordner.

## Selbst bauen

`src\build.bat` ausführen. Das Skript nutzt den C#-Compiler, der in Windows schon enthalten ist. Der Code muss deshalb bei C# 5 bleiben.

Für ein Release die Version in `src/KabelTV.cs` (`AssemblyVersion` und `AssemblyFileVersion`) erhöhen und einen passenden Tag pushen, zum Beispiel `v1.9`. GitHub Actions baut dann und legt das Release an.

## Lizenz

Der Code steht unter der [MIT-Lizenz](LICENSE).

## Senderlogos und Marken

- Dieses Projekt enthält **keine Senderlogos**. Die Bilder oben zeigen erfundene Testsender.
- KabelTV lädt **keine Senderlogos aus dem Internet**. Eigene Bilder lassen sich per Rechtsklick festlegen oder in den Ordner `%APPDATA%\KabelTV\logos` legen. Der Dateiname entspricht dem Sendernamen, zum Beispiel `NDR 90,3.png`.
- Logos und Sendernamen gehören den jeweiligen Rechteinhabern und fallen nicht unter die MIT-Lizenz.
- KabelTV ist ein privates Projekt und steht in keiner Verbindung zu FRITZ! (AVM), Amazon, VideoLAN oder den Sendern.

---
KabelTV · entwickelt von Lowtec zusammen mit Claude (Anthropic)
