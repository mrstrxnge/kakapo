# Phase C1 – erste physische Erfahrung (Alpha 0.0.1)

## Ziel

Ein namenloser Agent kann in einer Unity-Welt durch genau denselben generischen
Befehl interagieren einen sichtbaren erreichbaren Würfel aufnehmen, ihn real
mit dem Körper tragen und auf dem Boden ablegen. Ein optisch gleiches festes
Objekt kann ebenfalls angesprochen werden, bleibt aber unverändert. Kein
Objektkatalog, kein vorgegebenes Interesse, keine Aufgabe, kein LLM.

## Architektur und bewusste Grenze

Basis ist der abgenommene Core c8b59c4. Alpha.Contract, der Python-Dienst,
WorldGate, WorldMessage v1, Wire v1, Journalformat und FileWorldJournal bleiben
unverändert. Der Unity-Motor besitzt einen schmalen Anschluss
InteractionAdapter: Interact, TrySense, TryRestore und WorldRevision.
WorldLink nimmt weiterhin zuerst die durable Reservierung an und schreibt
ausschließlich tatsächliche Motorresultate in dasselbe Journal.

Die neue Szene InteractionRoom.unity hat die eigene Weltrevision r2.
SmallRoom.unity (r1) bleibt als alte, statische Referenz vorhanden. Alte
Profile oder Journale werden NICHT umgedeutet, importiert oder gelöscht.

C1 modelliert Kinematik, **keine frei fallenden/stapelbaren Rigidbodies**:
- Beim Aufnehmen: realer Sichtkegel (max. 28° zur Blickmitte, im Kamera-Frustum),
  Reichweite vom Körper, Raycast trifft zuerst die Oberfläche; ein festes oder
  verdecktes Objekt erzeugt keinen erfundenen Positionswechsel.
- Der getragene Gegenstand wird am Körper befestigt, bleibt für die eigene
  Kamera sichtbar und liegt innerhalb dessen Kollisionshülle. Die Kollisionsform
  des Würfels ist nur in diesem getragenen Zustand deaktiviert.
- Beim Ablegen: eindeutiger Platz 0,70 m vor dem Körper auf dem authored floor
  (y=0), vier reale Support-Rays; Überlappungsprüfung. Ein blockierter oder
  ungeeigneter Platz löst die Last nicht.
- Kontakt meint hier den erfolgreichen lokalen Oberflächen-/Interaktionstest,
  nicht die Simulation einer Hand mit Kraft- oder Tast-Sensoren.
- Nur echte Last (sensed.load=present/none) und Kontakt werden über dasselbe
  Protokoll gemeldet. Die Objekt-IDs, Szene, Kollisionslayer und Debugdaten
  verbleiben im Weltadapter. Die Test-Policy ist ausdrücklich synthetisch.

## Ein einziger Commit-Punkt

Für genau dieses eine bewegliche Objekt ist ein zweites Zustandsfile unnötig
und wäre bei einem Crash eine zusätzliche Inkonsistenzquelle. Die Weltrevision
r2 definiert eine deterministische Projektion aus dem bestätigten Journal:
Initialposition aus der gepinnten Szene; applied interagieren mit bestätigter
Last wechselt in den getragenen Zustand, die nächste solche Interaktion
legt anhand der **gemessenen, im selben Resultat atomar gespeicherten
Körperpose** an den fest definierten Platz. Normale Aktionen ändern die Last
nicht. Bei Wiederanlauf wird jede Lasttransition anhand der dazugehörenden
Reservierung überprüft; eine unmögliche Sequenz, fehlende Fakten oder eine
nicht passende Szene sperren statt zu resetten. Offene Reservierung nach
Crash bleibt wie im Core gesperrt: unbestätigte Wirkung wird nicht behauptet
oder erneut ausgeführt. Bestätigte Aufnahme/Ablage rekonstruiert die reale
Transform-/Collider-/Parent-Konfiguration und verlangt explizites Resume.

Eine beliebige dynamische Welt mit mehreren beweglichen Objekten, beliebigen
Drehungen, Rigidbodies, Türen, Schaltern oder Ablagehöhen kann NICHT einfach
aus dem Load-Bit projiziert werden. Dafür ist später ein eigenständig
versionierter, transaktional an den Welt-Commit gebundener Objektzustandsvertrag
nötig. Keine versteckten Sidecars, keine Umdeutung von v1, kein zweiter
Commit-Punkt. Die Core-Gate-Invarianten bleiben als Referenz bestehen.

## Start und eigenständige Tests

Im Unity-Editor: Szene Assets/Alpha/Scenes/InteractionRoom.unity öffnen;
Alpha > Build Interaction Room erzeugt die kanonische Testszene erneut.
Standard-Player-Build nutzt r2; alter r1-Build bleibt möglich mit
KAKAPO_FOUNDATION_ROOM=1 bash tools/build_player.sh.

~~~bash
bash tools/run_service_tests.sh
bash tools/run_editmode_tests.sh
bash tools/run_playmode_tests.sh
bash tools/build_player.sh
python3 -B tools/player_probe.py --seconds 1200 --reconnect  # allgemeine Probe; aktives C1-Stressrezept siehe Abnahme
python3 -B tools/player_storage_probe.py
KAKAPO_DEVELOPMENT_AUDIT=1 bash tools/build_player.sh
python3 -B tools/player_crash_probe.py
python3 -B tools/player_interaction_probe.py
~~~

Alle Proben verwenden ein neues temporäres Profil, keinen produktiven
Spielstand. Für alte r1-Player bei allgemeinen Proben --revision r1 angeben.
Der Interaktionsprobe ist ausschließlich für r2 und Development-Builds.

Manuelle Demonstration (zwei Terminals, absichtlich synthetische Policy):

~~~bash
RUN="$(mktemp -d)"
echo "$RUN"
python3 -B service/run_deterministic_service.py --rundir "$RUN/run" \
  --profile-root "$RUN/profile" --world alpha01 --revision r2 --line b1 \
  --script 'gehen:2,gehen:0.95,schauen:0:-30,schauen:0:-15,interagieren,drehen:180,gehen:0.4,interagieren'
~~~

Dann im zweiten Terminal den ausgegebenen RUN-Pfad einsetzen:

~~~bash
open -n out/player/Kakapo.app --args -kakapoRunDir "RUN-PFAD/run"
~~~

Beobachter frei bewegen; HUD zeigt Version, Weltrevision und Link-Status.
P pausiert/autorisiert Resume. Der Skriptdienst demonstriert nur die Fähigkeit,
nicht selbstgewählte Interessen. Keine LLM-Verbindung, keine Downloads, keine
Credits.

## Abnahme vor Freigabe

- echte Unity PlayMode: Nah/Fern, falsche Blickrichtung, Hindernis, optisch
  gleiches festes Objekt, aufnehmen, gehen/drehen, blockierte Ablage,
  erfolgreiche Ablage und nochmaliges Aufnehmen, eigene POV-Pixel vor/nach
  dem Aufnehmen, Wiederherstellung und Verweigerung unmöglicher Lasttransition;
- alle vorhandenen Core-Tests unverändert;
- echte Player-SIGKILL-Proben beim Pickup und Placement vor/nach Resultat,
  kein wiederholtes Ergebnis, nach bestätigtem Effekt exakte Rekonstruktion,
  explizites Resume und weitere echte Operation;
- Storage-Fault/Crash-Regressionsproben und Langlauf auf dem tatsächlichen
  neuen Release-Build.

Die vollständige [C1-Abnahme](PHASE_C_ACCEPTANCE.md) ist separat dokumentiert. Keine Aussage über
unbegrenzte, komplexe dynamische Karten oder reale Modellentscheidungen.
