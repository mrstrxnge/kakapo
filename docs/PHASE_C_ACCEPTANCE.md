# C1 Abnahme – echte Interaktion mit dem Würfel

Datum: 29.12.2026 • Alpha 0.0.1 • eigene Unity-Weltrevision r2.

**Freigabe:** C1 für Alpha-Tests abgenommen. Statisches r1 und die
definierten Core-Verträge bleiben erhalten. Keine Aussage über beliebige
Rigidbodies, mehrere dynamische Objekte, 24/7-Betrieb oder autonome Modellskills.

## Exakter getesteter Stand

- Basis der Core-Freigabe: c8b59c41f46d15902f4dfb574e45b931d3cf6b25.
- Release- und Development-Runtime: f77d6fe147579643a8575b8aec5e08711e967855,
  Tree b6935b7f8120fe5432193868a899d4800ec8c47d, sauberer Build-Stamp
  Alpha 0.0.1 f77d6fe, Release 75.653.995 Bytes.
- Reines Testharness nach dieser Runtime: 106f2c5c986f19b858d8c95e13fcbdfec59d604b,
  Tree 6e5ed96a3ee2a51f21c541ea867068d1c3ef9196.
- Unity 6000.7.1f1, Apple M4 Pro / Metal, echte macOS-Player. Kein
  produktives Profil, keine App-Installation, keine fremde Arbeitskopie geändert.

## Prüfungen

| Prüfung | Ergebnis |
|---|---:|
| Python (95 bestehende und 1 Testtail-Regression) | 96/96 |
| Unity EditMode | 67/67 |
| Unity echter Metal PlayMode | 36/36 |
| Insgesamt automatische Tests | **199/199** |
| Tatsächliche C1-Interaktions-SIGKILL vor/nach Resultat, Aufnahme und Ablage | 4/4 |
| Tatsächliche Core-Player-SIGKILL, Motorstart/Bewegung/Effekt/Commit | 4/4 |
| Tatsächlicher Peer-SIGKILL nach erstem PNG-Chunk | 1/1 |
| Echte Release-Storage-Faults (Austausch, Entfernen, Edit gleicher Länge) | 3/3 |
| Unabhängige Mac-.NET TCP/Python-Reconcile- und Storage-Proben | bestanden |

PlayMode belegt echte Reichweite, Blick, Hindernis, Vergleichsobjekt, Tragen,
Gehen/Drehen, blockierte Ablage, Ablage und erneutes Aufnehmen. Die eigene
Kamera sah am ursprünglichen Tischpunkt 726 rote Pixel vor und 0 nach dem
Aufnehmen, 841 rote Pixel am getragenen Gegenstand. Ein verschwundener
Adapter/Kollider sperrt statt körperliche Effekte zu behaupten.

### Aktiver Langlauf (finaler PASS)

1200,4 s realer Prozesslauf, Simulationszeit von 2.700 bis 1.197.000 ms im
fortlaufenden Betrieb (kurze kontrollierte Verbindungstrennung berücksichtigt).
Jede Stichprobe erhöhte Sequenz **und** Simulationszeit.

- 2.479 bestätigte Aufnahmen, 2.478 bestätigte Ablagen, keine
  inkonsistente Lasttransition, keine falsche Neuausführung.
- 21.962 Welt-/21.960 Life-Ereignisse am Messende, vollständiger identischer
  Life-Welt-Präfix; maximale Stichproben-Lücke 3. Nach Stopp 21.965/21.963,
  weiterhin vollständiger identischer Präfix.
- 4.963 bestätigte Resultate, 4.963 Reservierungen.
- Echter Dienst-SIGKILL zur Halbzeit, Fortschritt nach 6,38 s,
  einschließlich absichtlich eingeplanter Wartezeit. Neues authentisiertes
  Bildfenster, kein Wiederverwenden eines alten Teilbildes.
- Mindestens 4.800 verifizierte Eigenkamera-PNGs, 448×336,
  zusammen 136.290.178 Bytes auf beiden Dienstverbindungen.
- RSS Stichproben Player 163.168–198.368 KiB, Life 25.856–54.848 KiB.
  Die Prozessdauer und die Simulationszeit sind unterschiedliche Größen.

Die Stresspolicy ist ausschließlich synthetischer Testtreiber: einmaliges
Setup bis zum ersten Ablegen, danach nur der Interaktions-Tail mit 150 ms
Test-Denkpause; beim Dienstneustart ausschließlich Interaktion. Keine
vorgegebene Bewohner-Biografie oder Modellentscheidung.

~~~bash
SCRIPT='gehen:2,gehen:0.95,schauen:0:-30,schauen:0:-15,interagieren,drehen:180,gehen:0.4,interagieren'
python3 -B tools/player_probe.py --seconds 1200 --script "$SCRIPT" \
   --repeat-from 7 --think-ms 150 --reconnect --reconnect-script interagieren \
   --min-interaction-cycles 15
~~~

### Reproduzierte Fehler, nicht verschwiegen

1. Ein vorheriger Langlauf hatte zwar 1200,3 s Prozesslebensdauer, aber eine
   ungeeignete wiederholte Setup-Route führte den Körper aus der offenen
   Testfläche. Der Fallwächter hielt sicher an (y=-2,019 m, Simulationszeit
   923.440 ms); das ist ein erfolgreicher Safety-Stop, **kein** durchgehend
   aktiver Langlauf. Der Test verlangt jetzt laufenden Zeit- und
   Sequenzfortschritt; die dauerhafte Testpolicy wiederholt allein den Tail.
2. Beim echten Dienstabsturz während der PNG-Übertragung wurde zu Unrecht
   dauerhaft gesperrt, obwohl keine Operation reserviert war. Fix
   bc76669d07eff699151ed28c362e3545f5516ef2: Transportverlust oder Deadline
   bei Teilbild bricht die alte Session sicher ab und nutzt die bestehende
   Reconcile-Logik. Ein lokaler ungültiger Bildaufbau bleibt Fehler/Sperre.
   Exakte Dev-Player-Probe nach erstem Chunk, echter Peer-SIGKILL -9:
   14/14 identische Präfix-Records; keine Reserve/kein Resultat des
   verworfenen OP, neue eigene Aufnahme und neues echtes Resultat.
3. Der alte Review-Branch review/worldlink-p0 (2ef0b66, Basis 5f32df0)
   wurde unabhängig gegen den freigegebenen Core geprüft. Die damaligen
   Fixes sind enthalten oder durch strengere Bindung, Recovery und PNG-
   Übertragung ersetzt. **Kein Merge des alten Runtime-Codes.** Der einzige
   fehlende spezielle positive Integrationstest für T/Pause/Resume und
   T-off wurde auf dem jetzigen Vertrag adaptiert (f77d6fe), bestanden.

## Grenzen

Die feste Boden-Ablage ist absichtlich für genau einen beweglichen Würfel
definiert. Kein allgemeiner Zustand mehrerer dynamischer Objekte; spätere
Erweiterungen benötigen explizit versionierte dauerhafte Weltfakten.
Keine Behauptung absoluter Fehlerfreiheit. Linux-/Windows-Player für diese
Erweiterung nicht abgenommen; unabhängige Mac-TCP-/Storage-Proben bestanden.
Der in C2 vorhandene Modell-/Erfahrungsadapter hat eine getrennte Abnahme.
