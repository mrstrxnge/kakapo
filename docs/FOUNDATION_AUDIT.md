# Unabhängige Fundament-Abnahme – 29.12.2026
Basis: 5f32df0aeb988294a119a9627eebf2bd42f4ddc1. Dieser Zweig ist ein
**Korrektur- und Prüfstand, noch keine Freigabe zur Übernahme in main.**
 
## Befunde und Änderungen
- Der Python-Dienst behandelt Session/Generation jetzt als autorisierte
  Bindung; strikt validierte äußere Replays; ACK mit aktueller Sitzung.
  Reconciliation vor Ready bestätigt gespeicherten Stand und verifiziert
  den Präfix, nicht nur seq und Zeit. Begrenztes Framing und Token-Datei.
- Unity-Kanal verwirft übergroße Frames vollständig durch Socket-Abbruch,
  begrenzt Inbound-Queue, trennt Socket-Epochen und verwirft alte Nachrichten.
- WorldLink wartet auf synced statt blind ConfirmReconciled zu rufen.
  Er persistiert die gemessene Pose auch in Ticks; Welt-Bindung ist dauerhaft.
  Wiederanlauf stellt letzten bestätigten Zustand wieder her und wartet
  auf ausdrückliches Resume. Offene unklare Operationen bleiben blockiert.
- Linked WorldController lässt Physik nur mit zulässigem laufendem Gate zu;
  Pause entwertet Fenster, Aufnahmen und Verbindung. Fortschritts- oder
  Speicherfehler sperren. T-Aus unterbricht einen synthetischen Auftrag;
  T ist nur im expliziten isolierten Modus mit leerem Service-Skript erlaubt.
- PlayMode-E2E erweitert: vollständige Journalinhalte, Progress und
  Wiederaufbau der Szene aus bestätigter Pose/Zeit/Seq plus explizites Resume.
 
## Tatsächlich ausgeführte Nachweise (Cloud Linux)
- Ursprüngliche 83 Python-Tests bestanden. Neuer Stand: 90 Python-Tests,
  einschließlich strikter Sitzungs-/Generation-Bindung, tatsächlichem
  Socket-Framing, Sync-Bedingungen, gemessener Tick-Pose und Reload.
- .NET 8.0.428/Roslyn: originale engine-freie C#-Vertragsdateien,
  FileWorldJournal und AlphaTransport kompiliert. Reproduzierbarer
  tools/contract_probe/ContractProbe.csproj führt einen tatsächlichen
  TCP-Durchstich zum Python-Kindprozess aus: Handshake, durable Accept,
  synthetisches Resultat, verlorener ACK, **echter Python-Prozess-Kill und
  Neustart**, frische Bindung, Replay/ACK und vollständige Journalgleichheit.
  PASS. Dies ist keine Unity-Physik-Abnahme.
- WorldLink, WorldController, BodyRig, BodyController, SimClock,
  PoseCheckpoint und TestDriver mit Roslyn gegen minimale Unity-API-
  Platzhalter kompiliert. Lediglich zusätzlicher C#-Typsyntax-Nachweis,
  **kein Build gegen echte Unity-Assemblies und kein Metal-Test**.
 
## Vor Merge noch zwingend
1. Auf dem Mac isolierten Checkout dieses Branchs, Unity Editor öffnen/
   Compile, vorhandene EditMode/PlayMode/Service prüfen. Builds der
   tatsächlichen Szene (Factory-Änderung) verifizieren; keine Nutzerkarten
   neu erzeugen. Den erweiterten E2E-Test überprüfen, bei Fehlern korrigieren.
2. Echte Player-Prozess-Kills vor Motorstart, während Bewegung,
   nach Effekt vor Commit, nach Commit vor ACK. Der Prüfharness oben
   belegt Python-Process-Kill, nicht den Unity-Player-Prozess. Kontrollierte
   Blockade, keine erneute Bewegung und keine erfundene Erfahrung.
3. 20-Minuten-Lauf mit RAM/IO/Frame/Journal-Messwerten inklusive Reconnect.
   Neue Persistenzfelder nur für frische Alpha-Testprofile verwenden; keine
   stille Migration. Fehlende/inkonsistente Weltbindung sperrt.
4. Wirklicher begrenzter PNG-Transfer, Bildidentität und Sensorfrische vor
   Modellintegration beweisen. Momentan sendet observe nur Bildmetadaten.
5. GUI/Player und Build-Stamp-Check; Doku/T-Matrix aktualisieren, eine
   unabhängige erneute Freigabe vor Phase C.
 
## Reproduzieren
```bash
cd service && python3 -B -m unittest discover -s tests -q
# Projektwurzel; mit installiertem .NET 8 SDK:
dotnet run --project tools/contract_probe/ContractProbe.csproj -- "$PWD"
```
 
Der Probeprozess verwendet ausschließlich temporäre Testverzeichnisse und
einen lokal gestarteten Python-Dienst. Motorwirkung ist synthetisch und
ausdrücklich als solche gekennzeichnet.

## Mac-Abnahme 29.12.2026 (6000.7.1f1, Apple M4 Pro / Metal)
- Checkout 17c0a2d: 65/65 EditMode, 23/23 echte Metal-PlayMode (inklusive
  erweitertem Python-E2E), 90/90 Python. Tatsächlicher Standalone-Build
  erfolgreich, 75.638.003 Bytes, sauberer Stamp. **Player dennoch defekt:**
  explizites -kakapoRunDir konnte den Link nicht starten; vorgefertigte Szene
  ruft SmallRoom.Build nicht auf. Kein World-Journal im 8-Sekunden-Lauf.
- Korrektur: Argumentauswertung im Runtime-Start von WorldLink, Messung
  der realen initialen Pose vor dem Start-Tick (LastPose ist nicht serialisiert),
  minimale Verdrahtung der Testszene, isolierter Modus standardmäßig aus.
  Neu: reproduzierbarer tools/player_probe.py, der das tatsächlich gebaute
  Exe startet und eigene temporäre Journale/Prozesse verwendet.
- Nach Korrektur nochmals 65/65 EditMode, 23/23 Metal-PlayMode, Build OK.
  Echter Player-Kurzlauf vor finalem Commit: 12 s, 14 gemessene Resultate,
  230 identische Welt-/Service-Datensätze; Python-SIGKILL und Restart nach
  151. Seq, neuer Fortschritt 2,63 s nach Kill inklusive 2 s Wartezeit.
  Player-RSS 154–179 MiB, Service-RSS 24–26 MiB (Kurzlauf, nicht Soak).
- Reproduzierbar: `python3 -B tools/player_probe.py --seconds 12 --reconnect`.
  20-Minuten-Lauf: `python3 -B tools/player_probe.py --seconds 1200 --reconnect`.
  Noch offen: vier exakte Player-Kill-Fälle, Langlauf und PNG-Transfer.

## Exakte echte Player-Kill-Matrix (Development-Player, Metal)
Test-only: `KAKAPO_DEVELOPMENT_AUDIT=1 bash tools/build_player.sh`, dann
`python3 -B tools/player_crash_probe.py`. Opt-in nur Development Player,
explizites temporäres Run-Dir plus `-kakapoAudit`; normale Release-Player
kompilieren die Fault-Injection-Aufrufe nicht. Kein synthetischer Motor:
reale Kapselbewegung/Physik, tatsächlicher fsync und externe SIGKILLs.
Die Marker frieren den Player an der exakten Grenze, statt Glück beim Polling
auf eine Journalzeile zu benötigen. Alle vier Fälle bestanden am 29.12.:

| Grenzpunkt | Strecke bis Kill | Dauerhafter Stand | Neustart |
|---|---:|---|---|
| Accept vor Motorstart | 0 m | Accept, kein Result | gesperrt, kein erfundenes Result |
| Während Bewegung | 0,067 m | Progress, kein Result | gesperrt, kein erfundenes Result |
| Gemessene physische Wirkung vor Result-Commit | 0,4005 m | kein Result | gesperrt, kein erfundenes Result |
| Result-Commit vor Replay/ACK | 0,4005 m | Result inklusive gemessener Pose | vollständiges Replay, exakte Zeit/Pose, wartet explizit auf Resume |

Alle vier Prozesse endeten tatsächlich mit -9; vollständige Journalpräfixe
stimmten beim Neustart überein. Nach explizitem Resume im vierten Fall:
neuer Result-Datensatz, vorheriges Result genau einmal, ursprünglicher Präfix
unverändert. Bei den ersten drei Fällen ist die tatsächliche Endpose unklar;
keine Freigabe und kein künstliches Ergebnis. Keine produktiven Profile.

## Recovery-Skalierung und Vertragsparität
- Konkreter Recovery-Engpass: pro Journalrecord wurde eine tiefe Kopie ALLER
  bisherigen Ops aufbewahrt. Synthetischer Benchmark (500 Ops, 1001 Records,
  identische Ausgangsjournale, keine alten Nutzerprofile): 153.665.536 Bytes
  Peak-RSS und 0,85 s vor Korrektur; 27.754.496 Bytes und 0,15 s danach.
  Nur die höchstens zwei relevanten Snapshot-Offsets werden noch gespeichert.
  Außerdem entfällt die unnötige vollständige Kopie vor jedem fsync: der
  In-Memory-Zustand wird ohnehin erst NACH erfolgreichem durable Append geändert.
- Python akzeptierte Progress/Result mit falschem Frame bzw. Generation oder
  falschem Result-base_seq, obwohl C# solche Historien verweigert. Jetzt Abgleich
  mit der tatsächlich persistierten Reservierung. Fünf neue negative gemeinsame
  Flows, insgesamt 12; bestehende Hilfsfixtures korrigiert (base_seq ist die
  ursprüngliche Observation, nicht der vorherige Journalrecord).
- 91/91 Python, 65/65 Unity EditMode (12 gemeinsame Flows), 23/23 echte Metal
  PlayMode bestanden. Kein Snapshot-Formatwechsel. Langlauf noch offen.


## Tatsächlicher PNG-Sensordurchstich
- Authentifizierter gebundener Chunk-Transfer (2 MiB Limit, 3072 Bytes je
  Chunk, SHA256, Dimensions-/PNG-Chunk-CRC-Prüfung, Einmalverbrauch, keine
  Bildpersistenz, keine Modellinterpretation). Falsch gebundene, unvollständige,
  übergroße, abgelaufene und/oder beschädigte Bilder bekommen keinen Vorschlag.
- 94 Python, 65 EditMode, 23 Metal-PlayMode bestanden. Reale macOS-App: 12 s,
  225/225 identische Journalrecords, 14 echte Motorresultate; Python-Kill und
  Wiederverbindung 2,66 s inkl. 2 s Wartezeit. Echte Metal-POV-PNGs 448×336,
  vor Restart 61.730 Bytes, SHA d47c9756…, danach 52.279 Bytes, SHA 5f17bdb1….
  Beide vom Dienst anhand Bytes/CRC/Hash validiert. Der Prüfharness verlangt
  nun eine tatsächliche PNG-Empfangsbestätigung auf jeder Dienstverbindung.
- Enginefreier Probe mit Unity-gebündeltem .NET 10 auf Mac kompiliert, startet
  jedoch nicht: macOS .NET 10 unterstützt FileStream.Lock nicht. Kein
  stilles Abschalten der exklusiven Journal-Sperre. Unity-Mono unterstützt
  sie, die eigentlichen Mac-Player-/Editor-Tests sind grün. Linux .NET 8
  hatte vorher den echten TCP-Kill-Test bestanden; diese neue Wire-Version
  ist in echter Unity bereits geprüft, .NET-8-Standalone-Retest noch offen.

## Stabile Anschlussgrenze / explizite Wire-Version
- Neue inkompatible Transport-Clients werden bereits vor Handshake abgewehrt
  (`wire_version:1`, separat von WorldMessage.v=1 und snapshot.schema=1).
  Hello und synced strikt auf Feldmenge und nullable Op-ID prüfen, keine
  Übernahme eines falsch typisierten oder unvollständigen Abgleichs.
- `docs/CORE_BOUNDARIES.md` legt Eigentum, Invarianten, Schnittstellen und
  Erweiterungsregeln einschließlich Modell, Weltobjekten und Skills fest.
- 95/95 Python einschließlich fünf inkompatiblen Wire-Version-Auth-Fällen,
  65/65 EditMode, 23/23 echte Metal-PlayMode. Vier exakte Player-SIGKILL-Fälle
  nach PNG-/Wire-Änderung erneut 4/4 PASS. Development-Player kompiliert
  Prüfcode ausschließlich mit explizitem `KAKAPO_AUDIT_PROBE` Build-Define;
  kein versehentliches Aktivieren für normale Player.

## Dateisystem-Ownership: echter Release-Player-Fault
- Reproduzierter P0 auf c6c8998: extern im isolierten Run-Dir Journal umbenannt
  und gleich große Kopie unter altem Pfad angelegt. Player und Dienst schrieben
  weiter (5243 → 17332 Bytes im umbenannten Inode, alter sichtbarer Pfad blieb
  5243 Bytes). Ein fsync auf einem verwaisten Handle ist kein gültiger Commit
  des vorgesehenen Weltjournals.
- Dateiadapter isoliert gehärtet: native exklusive `flock`-Sperre auf Unix plus
  FileShare.None; Betriebssystem-Dateiidentität (Device+Inode, Dateityp, Länge)
  vor und nach Commit, Modifikations-/Änderungsstempel vor Append. Austausch,
  Entfernung oder unerwartete Änderung vergiftet den Writer und sperrt die Welt.
  Kein künstlicher Erfolg, keine Neuerzeugung eines verschwundenen Journals.
  Mac benutzt die vorhandene stat64/fstat64-ABI, Linux die stabile statx-UAPI
  (siehe Linux-Kernel `include/uapi/linux/stat.h`); Linux-Retest ausstehend.
  Windows bleibt ungetestet, FileShare.None schützt dort den offenen Pfad.
- Leere vollständige Journalzeile ist jetzt wie in Python Korruption; UTF-8
  strikt. Zwei neue Editor-Regressionen: blanke Zeile und gleichermaßen große
  Ersatzdatei. 67/67 EditMode, 23/23 echte Metal-PlayMode, 95/95 Python.
- Reale Release-Player-Fault-Matrix `tools/player_storage_probe.py`: Austausch,
  Entfernen, gleich große In-Place-Änderung **3/3 PASS**. Player blieb am Leben,
  Welt und Dienst stoppten nach StorageFailed, kein weiteres Commit und keine
  Wiedererzeugung der entfernten Datei. Normaler 12-s-Echtlauf 230/230 Journale,
  14 Motorresultate, reale 448×336 PNGs auf beiden Dienstverbindungen;
  Dienst-SIGKILL/Restart mit neuem Fortschritt 2,66 s. 4/4 exakte Player-SIGKILLs
  erneut PASS. Der unabhängige C#/.NET-10-Mac-TCP-Kill-Probe läuft jetzt ebenfalls
  durch (native flock statt nicht unterstütztem FileStream.Lock).

## Vollständiger 20-Minuten-Langlauf – Release b14b64f, Mac, 29.12.2026
Build: b14b64fd6c8acce6537f10cac854beaa9d5909e8, Tree
 dc7188279490ee255b34a843e2fabe9c119a6236, Stamp dirty=false, 75.644.147 Bytes.
`python3 -B tools/player_probe.py --seconds 1200 --reconnect` **PASS**, Exit 0,
Apple M4 Pro / Metal, 1200,4 s realer Lauf (keine Zeitraffung).

| Messgröße | Ergebnis |
|---|---|
| Weltrecords beim Prüfende | 26.578 |
| Life-Journal | 26.576, vollständiger kanonisch identischer Präfix; max. beobachteter Rückstand 2 Records |
| Motorzyklen | 1.568 Accept, 1.567 Result (laufender Op zum Messzeitpunkt) |
| Fortschritt | 11.492 Progress, 11.951 Tick |
| PNG-Witness | mindestens 1.400 echte 448×336 PNGs, 32.174.489 Rohbytes verifiziert |
| Player RSS (Stichproben) | 156.544–202.528 KiB (~153–198 MiB) |
| Dienst RSS (Stichproben) | 25.616–42.336 KiB (~25–42 MiB) |
| Welt-/Life-Journal nach Beenden | 7.702.776 / 7.753.078 Bytes; 26.581 / 26.579 Records; Präfix identisch |
| Dienst-SIGKILL nach 600 s | Seq 13.398; neuer verifizierter Fortschritt nach 6,24 s inklusive 2 s künstlicher Wartezeit |

Keine im Probe beobachtete Journaldivergenz, kein Prozessausfall außerhalb des
absichtlichen SIGKILLs. Lokale Dateigrößen sind logische Journal-I/O, keine
Messung des gesamten physischen SSD-Schreibvolumens. CPU/Modelleistung nicht
bewertet. Lin/OS-X-Flock- und Recovery-Tests wie oben. **Noch prüfen:**
Langlauf legt ein weiteres Body-Adapter-Problem offen: Körperwinkel sind
akkumulativ (letztes Resultat 70.470°); bei längeren Serien muss Winkelzustand
periodisch normalisiert werden, ohne relative Drehungen zu ändern. Keine
unbegrenzte Dauerbetriebs-Freigabe behauptet. Linux statx-Retest ausstehend.

## Dauerbetrieb: relative Körperdrehungen bleiben begrenzt
- Der 20-Minuten-Lauf zeigte 70.470° akkumulierten Körperyaw; das würde bei
  tagelangem Betrieb irgendwann den Pose-Zahlenbereich oder Float-Präzision
  sprengen. Korrektur ausschließlich im Körperadapter: signed yaw vor Beginn
  und nach Ende/Unterbrechung einer relativen Drehung normalisieren, beim
  Wiederherstellen und Platzieren ebenfalls. Während einer einzelnen Drehung
  bleibt das Ziel unwrapped, damit Drehrichtung und zurückgelegter Winkel
  beim Überschreiten von ±180° erhalten bleiben. Kein Protokollwechsel.
- Reale Unity-PlayMode-Regression ab 70.470°: 1000 relative Drehungen ±90°,
  jede gemessene Wirkung 90°, tatsächliche Pose modulo 360 exakt, abgeschlossene
  Heading-Werte im Bereich [-180°,180°]. 67/67 EditMode, 24/24 Metal-PlayMode,
  95/95 Python, Release-Build OK. Erneute reine Player-Abnahme folgt.

## Erneute Standalone- und Linux-Abnahme nach Winkelkorrektur
- Mac Release e857bab53254d1679b9111a8709aa06c64255554, Tree
  088ac0e7802220bb820540f84ed49662f21d3410, Stamp dirty=false: 12,1-s-Echter
  Player-Zyklus mit 232/232 identischen Journalrecords, 14 echten Motorresultaten,
  verifizierten realen PNGs auf beiden Dienstverbindungen. Dienst-Kill/Restart
  2,66s inkl. 2s Wartezeit. Letztes Ergebnis Body-Yaw -162°, nicht 558°.
  Speicherfault-Player-Matrix 3/3 erneut PASS; Development-Player-Kill-Matrix
  4/4 erneut PASS. Normale Regressionen 95 + 67 + 24 = 186 bestanden.
- Cloud Linux x86_64, .NET 8.0.428, tatsächlicher C#-Vertrag und
  FileWorldJournal inklusive Linux statx/native flock, reale TCP-Verbindung,
  synthetisches Resultat ausdrücklich ohne Unity-Physik, echte Python-Kill/
  Wiederanlauf-/ACK-Probe **PASS**; 95/95 Python ebenfalls bestanden.
- Separater unabhängiger Linux-.NET-StorageProbe: drei reale externe
  Dateifehler (ersetzen, entfernen, gleich große In-Place-Änderung) **3/3 PASS**
  und jeweils tatsächlich zweiter .NET-Prozess am exklusiven Writer abgewiesen.
  Kein Linux-Unity-Grafiktest behauptet. Reproduzierbar mit .NET 8:
  `dotnet run --project tools/contract_probe/StorageProbe.csproj`.

# Abschluss: Core-Alpha-0.0.1 freigegeben (29.12.2026)

**Finaler vollständiger realer Release-Player-Langlauf PASS, Exit 0.**
Getesteter Commit `11f4fde67350351affa58d737c5e1daf139118c4`, Tree
`ff76f70e9df46dce3b481269c25270bc85a52b1b`, sauberer Build-Stamp
`11f4fde`, dirty=false, 75.644.147 Bytes, Unity 6000.7.1f1, Apple M4 Pro / Metal.
Der letzte Runtime-Code ist e857bab53254d1679b9111a8709aa06c64255554;
11f4fde enthält lediglich zusätzliche unabhängige Linux-Prüfdoku/-tests.
`python3 -B tools/player_probe.py --seconds 1200 --reconnect` lief 1200,3 s.

| Messgröße | Ergebnis |
|---|---|
| Weltrecords beim Prüfende | 26.628 |
| Life-Journal | 26.626, vollständiger identischer Präfix; max. beobachteter Rückstand 2 Records |
| Motorzyklen | 1.575 Accept, 1.574 Result zum Messzeitpunkt |
| Tick / Progress | 11.948 / 11.531 |
| Verifizierte PNG-Witness | mindestens 1.400 reale 448×336 PNGs, 32.786.236 Rohbytes |
| Player RSS (Stichproben) | 159.664–200.688 KiB (~156–196 MiB) |
| Service RSS (Stichproben) | 25.408–42.864 KiB (~25–42 MiB) |
| Dienst-SIGKILL nach 600 s | Seq 13.424, neuer Fortschritt nach 6,02 s inkl. 2 s künstlicher Wartezeit |
| Nach Beenden | 26.633 Welt-/26.631 Life-Records, vollständiger identischer Präfix; 7.736.348 / 7.783.403 Bytes |
| Körperyaw aller gemessenen Posen | -180° bis +178,20015°, alle 1.575 finalen Resultate -180° bis +90° |

**Abnahmeumfang:** 95/95 Python, 67/67 EditMode, 24/24 real Metal-PlayMode;
1.000 relative Drehungen; 4/4 exakte echte Unity-Player-SIGKILL-Grenzen;
3/3 reale macOS Speicherfaults; 3/3 unabhängige Linux-Storagefaults und
zweiter Writer jeweils abgewiesen; unabhängige reale C#/Python-TCP-Kill/ACK-Probe
auf macOS .NET 10 und Linux .NET 8; zwei vollständige 20-Minuten-Läufe auf dem
jeweils dokumentierten Stand. Keine noch offenen reproduzierten P0-Fehler im
geprüften Core-Umfang. Keine Produktivprofile, Nutzerdateien oder installierten
Apps verändert. Testprozesse beendet.

**Entwicklungsentscheidung:** Alpha-0.0.1 Core-Verträge als Basis für weitere
Adapter/Module einfrieren; `CORE_BOUNDARIES.md` als Anschlussanleitung und
`TRANSPORT.md` als Wire-Vertrag. `main` kann auf diesen unabhängig geprüften
Prüfbranch fast-forwarden. Neue Features gehören an die Schnittstelle, nicht
in die garantierenden Core-Invarianten. Freigabe bedeutet nicht unbeschränkten
24/7-Dauerbetrieb, komplexe dynamische Weltobjekte oder bewiesene LLM-Integration;
diese sind getrennte künftige Abnahmen (UI-Bedienung durch Nutzer, Phase C/E,
24h/Raspberry-Pi- oder weitere Plattformtests). Keine erfundenen Testbelege.
