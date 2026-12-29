# Entscheidungslog Alpha 0.0.1

Dieses Papier hält fest, was der Neubau **Kakapo** (Alpha 0.0.1) nach `docs/UNITY_ALPHA_HANDOFF.md` (Stand 2, Commit
`6ddc3477`) konkret entschieden hat. Konkrete Feldnamen und Grenzen sind ein erster gemeinsamer
Entwurf und durch `docs/contract/` + Tests belegt.

## Projekt und Umgebung

- **Arbeitsort** `~/Developer/kakapo` (GitHub `mrstrxnge/kakapo`) — bewusst außerhalb des iCloud-synchronisierten
  Desktops (dataless-Dateien, evtl. Eviction; die Unity-`Library` soll nicht synchronisiert werden).
- **Clean-Room**: Ausgangspapier ist nur `docs/UNITY_ALPHA_HANDOFF.md`; keine alten Module,
  Karten, Profile, Prompts oder Assets übernommen.
- **Editor**: Unity **6000.7.1f1** (Revision `d6f3d73be958`) — LTS-Stream (Unity-Release-API,
  veröffentlicht 2026-12-17), der einzige installierte Editor; headless verifiziert für
  Projektanlage, EditMode-/PlayMode-Tests und Player-Build.
- **Renderpipeline**: Built-in (kein URP/HDRP), Farbe **Gamma** (`m_ActiveColorSpace: 0`),
  keine Post-Effekte, keine MSAA/HDR. Kleinster reproduzierbarer Renderer für Pixelvergleiche (T03).
- **Pakete**: `com.unity.test-framework` (Manifest 1.4.6, Editor löst 1.9.0 auf),
  `com.unity.ai.navigation 2.0.17`, sonst Standardmodule. Kein Input System:
  Legacy Input Manager (`activeInputHandler: 0`) genügt für WASD/Maus.
  Fixierung: `Packages/packages-lock.json` wird versioniert.
- **Plattform**: macOS Standalone (arm64) + Editor PlayMode.
- **Assemblies**: `Alpha.Contract` (engine-frei, `noEngineReferences`), `Alpha.Runtime` (Welt),
  `Alpha.Editor` (Szenen-/Build-Werkzeuge), `Alpha.Tests.EditMode`, `Alpha.Tests.PlayMode`.
- **Lebensdienst**: eigener Prozess, Python 3 (stdlib), unter `service/` — getrennt von Unity,
  ohne Engine testbar (Kapitel 4).

## Vertrag v1 (Kapitel 9, eigener Entwurf + Tests)

Nachrichtentypen: `observe`, `propose`, `result`, `progress`, `tick`, `ack`, `reconcile`, `replay`.
Gemeinsame Bindung: `v=1`, `type`, `session`, `world`, `revision`, `line`, `generation`.

- **`progress`** (neu benannt): Zwischenstand einer Operation — gleiche `op`, eigene `seq`,
  `sim_ms`, `from_ms` (= letztes gesichertes Ende), `frame`, `pose_seq`, `sensed`.
  Kapitel 9 verlangt „mehrere Fortschrittsdatensätze" neben dem Endergebnis.
- **`tick`** (neu benannt): reine Zeitfolge ohne `op` (`seq`, `sim_ms`, `from_ms`) für
  „Zeit ohne Körperauftrag wird als eigene Folge ohne `op` verbucht".
- **`observe.seq`** = letzte gesicherte Sequenz bei Aufnahme. Damit die erste Aufnahme einen
  `seq` hat, existiert je Linie ein Start-Tick (`seq=0`, `sim_ms=0`, `from_ms=0`).
- **`ack`**: `{op, seq}` des Endergebnisses. **`reconcile`**: `{after_seq, op?}`.
  **`replay`**: `{record}`; `record` ∈ {result, progress, tick} mit eigener Herkunftsbindung
  (alte `session`/`generation` erlaubt), muss aber in `world`/`revision`/`line` zur äußeren
  Bindung passen. Steuerbefehle (`propose`, `observe`, `ack`, …) sind als `record` verboten.
- **Aktionen** (nur relative Größen, Kapitel 6/7):
  `schauen {yaw_deg ∈ [-60,60], pitch_deg ∈ [-30,30], nicht beide 0}` ·
  `drehen {degrees, |degrees| ∈ [0.5,180]}` · `gehen {distance_m ∈ [0.05,2.0]}` ·
  `interagieren {}` (keine Felder, keine Objekt-ID). `warten`/`erinnern`/`äußern` sind
  Lebensdienst-Entscheidungen ohne Körperauftrag (Fenster schließt ohne `propose`).
- **Status** `applied | no_effect | aborted`; **`sensed`** `{contact?: bool, load?: "none"|"present"}`
  (keine Objektnamen, Materialien oder Fähigkeiten).
- **IDs**: 1..32 Zeichen, `[A-Za-z0-9][A-Za-z0-9_-]*`.
- **Ganzzahlen**: JSON-Integer ohne Punkt/Exponent, ≥ 0, ≤ 2^53−1; `remaining_ms` 1..600000;
  Bild `png`, 16..4096 px je Seite.
- **Striktheit**: unbekannte Felder, doppelte Schlüssel, nicht-endliche Zahlen (auch Overflow wie
  `1e999`), führende Nullen, Trailing-Content, > 32 Ebenen, > 64 KiB Eingabe, Strings > 4096 →
  Ablehnung. Fehlercodes (Strings, identisch in C# und Python):
  `MalformedJson, DuplicateKey, NonFiniteNumber, TooLarge, TooDeep, UnknownVersion, UnknownType,
  UnknownField, MissingField, WrongType, BadValue, BindingMismatch, StaleSession,
  StaleGeneration, StaleWindow, DeadlineExpired, ProtocolConflict, InvalidState,
  ReconcileConflict, NoPendingAck`.
- **Frische/Frist**: `observe` bindet `frame`, `pose_seq`, `seq`; `propose.base_seq` muss darauf
  zeigen. Frist lokal: Vorschlag gültig solange `now ≤ Fensteröffnung + remaining_ms`.
  Abgelaufene/linke Vorschläge verbrauchen keine Weltsequenz.
- **op-Wiederverwendung**: `op` wird je Fenster reserviert und nie wiederverwendet; gleiche `op`
  mit identischem Inhalt = idempotenter Status, mit anderem Inhalt = Protokollkonflikt →
  Gate sperrt bis zum nächsten Handshake.
- **Fenster**: höchstens ein offenes; Schließen ohne Körperwahl ist ausdrücklich
  (`CloseWindowWithoutProposal`) und erzeugt keine fingierte Bewegung.
- **Generation/Sitzung**: `session` je Verbindung neu; `generation` +1 bei Pause, Resume, Stop;
  alte Sitzung/Generation wird abgewiesen (auch alte ACKs). Pause merkt sich den Zustand über
  Disconnect; Resume führt über `Reconciling` + Bestätigung; ein alter Vorschlag wird nie
  wiederverwendet.
- **Pause/Stop während `Executing`**: op-Kontext bleibt; die Welt schließt sie mit `aborted`
  (tatsächlicher Fortschritt) in der Generation, in der sie begonnen wurde. Quittungen danach
  tragen die aktuelle Generation. Stop hebt Pause nicht auf (und umgekehrt).
- **Disconnect**: Wahlfenster entwertet; akzeptierte Operation bleibt zum Abschluss offen.
  Neuer Handshake: `ServiceProcessedSeq`, `ServiceSimMs`, `ServiceOpenOp` werden gegen das
  Journal geprüft; Widerspruch (Service voraus, Zeitbruch, unbekannte op, fremdes Profil) sperrt
  `Reconciling`. Fehlende Folgen werden als `replay` in Reihenfolge geliefert; bei verlorener
  Quittung wird der offene Datensatz auf `reconcile(after_seq=seq)` erneut geliefert.
- **Weltjournal im Gate**: in-memory (`WorldGate.Journal`); `seq` lückenlos ab 0, `sim_ms`
  nie fallend, zwei Ereignisse mit gleicher Zeit sind erlaubt (Zeit wird nur einmal gezählt).
  Persistenz/Transport macht die Welt-Runtime bzw. der Lebensdienst (Phase D).

## Phase B: Welt, Körper, Augenbild, Beobachter

- **Metrik**: 1 Unity-Einheit = 1 m, +Y oben, +Z vorwärts.
- **Körper** (`BodyRig`): CharacterController Höhe 1,70 / Radius 0,30 / Mitte y 0,85 /
  stepOffset 0,2 / skinWidth 0,02; Auge y 1,60, vor 0,08; Reichweite 1,10; Kopfgrenzen
  ±70° Yaw, ±45° Pitch. Alles in einer Konfiguration.
- **Ein Motor** (`BodyController`): genau ein angenommener Auftrag, ausgeführt auf dem festen
  Simulationsschritt; Glance 90°/s, Turn 90°/s, Go 0,8 m/s, Schwerkraft −9,81 m/s². Kein Sprung
  zum Ziel: Fortschritt = gemessene Verschiebung entlang der Körperrichtung via
  `CharacterController.Move`; Blockade = Ist < 25 % des Schritts in 3 Schritten →
  `no_effect` (0 Strecke) bzw. `aborted` (Teilstrecke), Grund `blocked`. Abbruch bei Pause/Stop
  liefert nur die gemessene Teilstrecke. `interagieren` ist in Phase B abgelehnt (Phase C).
- **Messung**: Nach jedem Physikschritt `Rig.Measure(simMs)` → `pose_seq++`, `PoseSample`
  {pose_seq, sim_ms, feet, body_yaw, head_yaw, head_pitch, eye position, eye rotation}.
- **Uhr** (`SimClock`): fester Schritt 20 ms (50 Hz); `sim_ms = step × 20`, unabhängig von
  `Time.timeScale`. `WorldSeq` je Linie: Start-Tick 0 bei `sim_ms 0`, danach alle 5 Schritte
  (100 ms) ein Tick.
- **Pause/Stop** (`WorldController`): Pause friert Physik, Zeit und Pose; laufender Auftrag
  endet `aborted`; nach Resume wird er nicht fortgesetzt. Stop bricht ab, misst die Pose und
  schreibt den Checkpoint atomar (`.tmp` + Umbenennen).
- **Checkpoint** (`PoseCheckpoint`): JSON v1
  `{v, kind:"pose_checkpoint", world, line, sim_ms, seq, pose_seq, feet{x,y,z},
  body_yaw_deg, head_yaw_deg, head_pitch_deg}`. Kein Ziel, kein Auftrag, keine Distanz.
  Laden prüft das Schema, setzt Pose, `pose_seq`, Uhr und `WorldSeq`; CharacterController wird
  für den Teleport kurz deaktiviert.
- **Augenbild** (`EyeSensor`): private RenderTexture (448×336, ARGB32, 24 Bit Depth) je Aufnahme;
  Augenkamera wird exakt auf die gebundene Pose gesetzt und manuell gerendert. Frame-ID,
  `pose_seq`, `sim_ms`, `seq` und Pose werden bei der Anfrage reserviert (nie umetikettiert).
  Primär `AsyncGPUReadback` → RGBA32 → PNG; die gelieferten Zeilen sind bereits identisch mit
  `ReadPixels` (per Test belegt, kein Flip). Synchroner Fallback: `ForceSynchronousReadback`
  oder fehlende Plattformunterstützung. Puffer begrenzt: max 2 pending (ältestes wird als
  veraltet verworfen), max 4 ready. Fehlschlag ist ein Frame-Fehler, kein dunkles Bild.
- **Sicht/Leaking** (T03): Augenkamera `cullingMask = Layer 0 (Default)` — Körper-Mesh (Layer 8
  `Body`), Debug-Marker und Pfadlinie (Layer 9 `ObserverDebug`), HUD/OnGUI fehlen im POV.
  Beobachterkamera sieht alles. Die Körperkapsel liegt auf Layer 8, damit der Kopf den POV nicht
  von innen verdeckt.
- **Raum** (`SmallRoom`): Boden 6×6 (Oberkante y=0), Rückwand z=+3, Seitenwände x=±3, offene
  Seite z=−3; niedriger Tisch (Platte 1,2×0,06×0,6, Oberkante y=0,45) bei (0,0,2,0); kleiner
  Gegenstand 0,12³ auf dem Tisch; Spawn (0,0,−1,8) mit Yaw 0; Sonne direktional (50°, −35°),
  Ambient flach 0,36. Beobachterkamera (2,2, 2,2, −2,6), FOV 55; Augenkamera FOV 65.
  Debug-Marker 0,18³ magenta auf Layer 9 bei (0,1,45,−0,55) — nur für den Beobachter.
- **Wegdiagnose**: `PathTrail` zeichnet die tatsächlich gemessenen horizontalen Schritte
  (LineRenderer auf Layer 9, F3-Schalter in der Beobachterkamera); `WalkedDistance` = Summe der
  gemessenen Abschnitte.
- **Beobachter** (`ObserverCameraController`): WASD + Q/E, Shift schneller, rechte Maustaste
  fängt die Maus, Escape löst; P = Pause/Weiter, F3 = Pfad. Kameraeingaben bewegen nie die Figur.
- **Szenenbau**: `Alpha/Build Small Room Scene` bzw. Batch
  `-executeMethod Alpha.EditorTools.AlphaCommands.BuildSmallRoomSceneBatch` erzeugt
  `Assets/Alpha/Scenes/SmallRoom.unity` aus derselben `SmallRoom`-Factory, die die
  PlayMode-Tests benutzen.
- **Build**: `tools/build_player.sh` schreibt vor dem Build `Assets/Alpha/Resources/BuildStamp.txt`
  (Version 0.0.1, Git-Kurz-SHA, dirty-Flag, UTC-Zeit; gitignored), das per
  `Resources.Load<TextAsset>("BuildStamp")` im Player liegt (`BuildStamp.cs`). Kein Git zur
  Laufzeit nötig.

## Lebensdienst-Kern (Python, `service/alpha_life`)

- Python 3.13, nur Standardbibliothek, getrennter Prozess (Transport folgt in Phase D).
- `strict_json.py` + `contract.py`: Port des strikten JSON und aller Nachrichtenregeln
  (gleiche Fehlercodes wie C#), getestet gegen dieselben Fixtures (`docs/contract/manifest.json`:
  13 gültige, 33 ungültige Fälle).
- `journal.py` (`LifeJournal`): frisches Profil nur mit undurchsichtigem `profile_key`;
  Bindung `(profile, world, revision, line)` wird mit dem ersten angenommenen Ereignis
  festgelegt; Ereignisse `seq` 0,1,2… lückenlos, `from_ms` = vorheriges `sim_ms`; **erstes
  Ereignis ist der Start-Tick `seq 0`, `from_ms 0`, `sim_ms 0`**; Zeitkonto += `sim_ms − from_ms`
  je Ereignis, genau einmal, nie aus Wanduhr. **Pro `op` genau ein `result`**, `progress` nur
  davor (sonst `JournalError` + Sperre); `tick` hat keine op.
- Idempotent: gleicher `seq` mit identischem Inhalt → `"duplicate"` ohne Zustandsänderung;
  anderer Inhalt, Lücke, Zeitbruch oder fremde Bindung → `JournalError` + Sperre (persistiert).
- **ACK nur für Endergebnisse**: nur `result` öffnet eine Zustellung; `tick`/`progress` sind nie
  quittungspflichtig, `ack_for` lehnt sie ab. `apply_ack` prüft world/revision/line/seq/op
  (Sitzung/Generation dürfen neu sein) und schließt nur die Zustellung. `reconcile(after_seq)`
  liefert alle Folgen `> after_seq` in Reihenfolge und danach jedes noch unquittierte `result`
  mit `seq ≤ after_seq` erneut (verlorenes ACK, auch bei späteren Ticks); `after_seq` voraus →
  Sperre.
- **Ablage unveränderlich**: Datensätze liegen als kanonische JSON-Strings; `record_at`,
  `reconcile`, `snapshot` liefern frische Kopien; Mutation an Eingabe oder Rückgabe ändert den
  Zustand nicht.
- **Schreiber**: `writer.lock` (`flock LOCK_EX|LOCK_NB`) plus In-Prozess-Registry (zweiter
  Schreiber im selben Prozess → `WriterLockError`); mutierende Aufrufe je Instanz serialisiert
  (`RLock`); `close()` ist terminal (weitere Schreibversuche → `JournalClosedError`/`JournalLockedError`);
  alle Schreibpfade setzen aktiven Besitz voraus.
- Dateien: `journal.jsonl` (append-only, fsync), `snapshot/profile.json` (tmp + fsync +
  `os.replace`), `.bak` (letzter intakter Stand). Abgeschnittener Journal-Schweif wird verworfen;
  andere Korruption oder kaputter Snapshot → letzter intakter Stand + Sperre, nie stiller Reset.
- Offen: Profilidentität gegen Journal binden (P1-5), Commit-Punkt/Fehlerszenarien (P1-6),
  Transport/Handshake zum Gate, Verdichtung, Selbstbezeichnung (T22), Modelladapter.

## Review 29.12.2026 (WorldLink P0-1…P0-4, P1-5) — behoben

- **P0-1 Bindung**: `deterministic.py` hält genau eine aktive Bindung (Session/Generation), gesetzt
  nur durch `ctl ready` bzw. kontrolliertes `ctl generation` (gleiche Session, Generation = alt+1).
  Jede Weltnachricht wird strikt über `contract.parse_message` validiert; der Replay-Umschlag muss die
  aktive Bindung tragen, der eingebettete Record behält seine historische Herkunft. ACK und alle
  ausgehenden Nachrichten tragen die aktive Bindung. `observe` ändert nie die Bindung. Unity
  `SendReplay` adressiert den Umschlag mit `gate.Session`/`gate.Generation`, nie mit dem Record.
- **P0-2 Handshake**: `hello` → `Connect` → Replays → `ctl sync{seq}` → Python antwortet
  `ctl confirmed{processed_seq,sim_ms,open_op}` (bei Rückstand erst `reconcile`) → Unity vergleicht mit
  `gate.LastSeq/LastSimMs/OpenOp` → `ConfirmReconciled` → Start-Tick 0 (nur nach Bestätigung; Speicher-
  fehler = Sperre) → `ctl ready`. Kein automatischer Start/Resume; Pause bleibt über Reconnect erhalten.
- **P0-3 Restore = Welt-Restore**: `WorldController.RestoreStateFromJournal(simMs, gate.LastSeq, Pose aus
  letztem Result)` stellt Uhr, Steps, autoritative Sequenz und die gemessene Pose her (kein
  Phantomschritt, bestätigtes Resultat nie erneut ausgeführt). `world_binding.json` bindet Profil-ID,
  Welt, Revision und Linie dauerhaft an das Verzeichnis; ein fremdes `service.json` wird abgewiesen.
- **P0-4 Motorgrenze**: zentraler Pausen-/Resume-Pfad (`HandlePauseTransitions`): Gate zuerst pausieren
  (Generation++, Akzeptanz zu, Fenster entwertet), laufender Auftrag aus echtem Messergebnis abschließen;
  Resume = explizite Generation-Übergabe + `ready`. `HandlePropose`/`InjectSyntheticAction` akzeptieren
  nur bei laufender Simulation und offenem Fenster; Speicherfehler bei Tick/Progress/Result, Gate-Lock
  oder Abgleichsfehler sperren den Link (Simulation steht). `CancelSyntheticOp` bricht einen laufenden
  synthetischen Auftrag gemessen ab; `InjectSyntheticAction` liefert true nur bei Annahme. Synthetik ist
  nur mit Marker-Datei `TESTPROFILE` im Run-Verzeichnis erlaubt (kein Default-Bool).
- **P1-5 Aufnahme**: Bindung (Seq, PoseSeq, Frame, SimMs) wird bei der Anfrage eingefroren; verspätete
  Bilder werden verworfen, ausstehende Anfragen bei Pause/Stop/Linkverlust entwertet. Bild **bytes**
  werden im Alpha-Test nicht übertragen (offen für die Modellintegration, keine Behauptung).
  E2E-Test vergleicht das ganze gemeinsame Journal-Präfix kanonisch (alle Felder) und fordert Progress
  und Result-Pose ausdrücklich.

## WorldLink und deterministischer Testdienst (29.12.2026)

- **Ein Ausführungspfad** (`Assets/Alpha/Runtime/WorldLink.cs`): Vorschlagsquelle (Testtreiber T oder
  später Modelladapter/Dienst) → `WorldGate.ReceivePropose` (persistiert `accept` zuerst) → Körpermotor →
  gemessene Pose → `CompleteOperation(..., PoseFact)` (durable) → `replay(result)` → Dienst-ACK →
  `ReceiveAck`. Ticks (alle 5 Schritte) und Progress (alle 5 Schritte während der Fahrt) werden
  ebenfalls erst durable geschrieben, dann gesendet. `WorldController.StepCompleted` treibt Tick/
  Progress/Abschluss im selben Fixed-Step wie die Messung. Deadline über `MonoClock` (lokal monoton).
  Solange der Link nicht `Ready` ist, steht die Simulation (Pause); Beobachter bleibt bedienbar.
- **Transport** (`AlphaTransport.cs`, `LoopbackChannel`): TCP 127.0.0.1, Zeilen-JSON (UTF-8),
  64-KiB-Framing (zu große/ungültige Frames werden verworfen und gezählt, nie ausgeführt), Token-Auth
  (`service.json` im Run-Verzeichnis: port, token, profile_key), Reader-Thread nur für Zeilen-Split,
  gesamte Protokoll-Logik im Main-Thread. Kontrollrahmen: `auth`, `hello`(Offer), `ready`(Session/Generation),
  `blocked`; Datenrahmen sind `WorldMessage` (`observe`, `replay{record}`, `reconcile`, `propose`, `ack`).
  Ein verspätetes Bild wird verworfen, nie neu etikettiert; ein Fenster ohne Antwort verfällt mit der
  Frist; Pause schließt ein offenes Wahlfenster (`CloseWindowWithoutProposal`).
- **Link-Verlust / Pause**: Link weg ⇒ Simulation pausiert, laufender Auftrag wird aus dem echten
  Messergebnis des Motors abgeschlossen (nie erfunden), `Disconnect`, Reconnect mit neuem Handshake
  (Offer-Fakten des Dienstes, Replays). Absturz mit offenem angenommenem Auftrag ⇒ `Restore` hält ihn
  offen, `ConfirmReconciled` verweigert, Gate bleibt `Blocked` (keine fingierte Folge).
- **Deterministischer Testdienst** (`service/alpha_life/deterministic.py`,
  `service/run_deterministic_service.py`): nutzt `LifeJournal` + `contract`; Policy: je `observe` der
  nächste Skript-Vorschlag (`gehen:0.4,drehen:90,…`) oder Schweigen; wendet alle Replays in
  Sequenzreihenfolge an, quittiert jedes `result` (auch Wiederzustellung), sendet nach `ready`
  `reconcile(after_seq=last_seq)`. Kein Modell.
- **Testtreiber**: `TestDriver` ruft nie mehr `Body`/`TryTakeOutcome`; nur `WorldLink.InjectSyntheticAction`
  bei offenem Fenster (Antwort einmal je Fenster), nur im isolierten Testmodus (`IsolatedTestMode`).
- **E2E-Nachweis**: PlayMode-Test startet den echten Python-Dienst als Prozess, wartet auf `service.json`,
  baut die Welt mit `WorldLink`, wartet auf `Ready` und einen vollen Zyklus; prüft `world_journal.jsonl`
  (Start-Tick, accept, progress, result mit pose) und dass das Python-Journal exakt dasselbe Präfix ist.

## STOP-Review 29.12.2026: Recovery, gemeinsame Op-Invarianten, `result.pose`

- **Weltjournal-Recovery** (`FileWorldJournal`): exklusive Schreibhoheit (`FileShare.None` + `Lock`
  über die ganze Writer-Lebensdauer); `CreateNew` für neu, `Open` (nie `OpenOrCreate`) für bestehend;
  nur `\n`-abgeschlossene Zeilen sind committet; beim Öffnen werden alle vollständigen Zeilen
  geparst (kaputte ⇒ Open-Fehler, Datei unverändert), danach wird das unvollständige Ende nach der
  letzten `\n` per `SetLength`+fsync entfernt, bevor ein Append kommt; eine unterminierte (auch
  syntaktisch gültige) Zeile ist nie ein Datensatz. Append-Fehler ⇒ `SetLength` auf alte Länge +
  fsync; scheitert das Rollback ⇒ `Poisoned`, alle weiteren Appends abgelehnt.
- **Gemeinsame Op-Invarianten** (`WorldJournalRules.Validate` in C#; `LifeJournal` in Python):
  jede op genau ein `accept` (Seq-Verbrauch, Zeitdelta 0, `base_seq < seq`); höchstens ein offener
  Op; `progress`/`result` nur für die offene Reservierung und mit deren Bindung (`frame`,
  `generation`; `result.base_seq` = Reservierung); genau ein `result` je op; kein `progress` nach
  `result`; nur die identische Wiederzustellung derselben `seq` ist ein No-op (`duplicate`), jede
  andere Wiederholung/Kollision sperrt. `Restore` validiert alles vor der Übernahme (atomar; bei
  Fehler bleibt das Gate leer). `pendingResult` = letztes `result` ohne späteres `accept`.
- **`result.pose`** (optional): `PoseFact` x,y,z,body_yaw_deg,head_yaw_deg,head_pitch_deg
  (finite, |v| ≤ 1e6), kanonisch als letztes Feld; Fixture `examples/result_with_pose.json`
  (15 valide/34 invalide). Gate: `CompleteOperation(..., PoseFact)`; mit dem Resultat im
  Weltjournal gespeichert; Python `contract.py` spiegelt das Feld.
- **Gemeinsame Ablauf-Fixtures**: `docs/contract/flows/*.json` (7 Fälle) werden von C# und Python
  gegen die Regeln geprüft (gleiche Semantik beider Seiten).
- **Konsequenz für den Testtreiber**: er darf nie mehr direkt `Body.TryStart`/`TryTakeOutcome`
  nutzen; er wird Vorschlagsquelle über `WorldLink`/`WorldGate` (offen bis WorldLink steht).

## Fundament finalisieren: Weltjournal, Commit-Punkt, `accept`, Layer (29.12.2026)

- **Weltjournal mit einem Commit-Punkt**: `FileWorldJournal` (`Assets/Alpha/Runtime`, Datei
  `world_journal.jsonl`, eine kanonische JSON-Zeile je Datensatz). Schreiben + `Flush(true)` (fsync)
  ist der einzige Commit-Punkt der Welt. `WorldGate` bekommt den Sink über `GateConfig.Sink`
  (`IWorldJournalSink`) und ruft ihn für **jeden** Journal-Datensatz vor der Wirkung:
  Start-Tick/Ticks, `accept` (Op-Reservierung), `progress`, `result`. Ein Schreibfehler setzt
  `ErrorCode.StorageFailed`, sperrt das Gate und erzeugt **keinen** Datensatz und kein
  Erfolgsresultat; ein erfolgreicher `CompleteOperation`-Retry hebt nur die Storage-Sperre auf,
  Konflikt-Sperren bleiben. `WorldGate.Restore(records)` stellt ein Gate aus dem Journal wieder
  her (lückenlose `seq 0..N`, Bindung, Start-Tick, Zeitkette); ein angenommener Auftrag ohne
  Ergebnis bleibt offen (Confirm verweigert, nie automatische Wiederholung) und das letzte
  `result` bleibt pending (Lost-ACK-Replay → erneutes ACK). Laden: ein abgeschnittener letzter
  Zeilenrest ohne `\n` (Torn Write) wird verworfen; eine vollständige kaputte Zeile oder
  Korruption davor lässt den Load scheitern (Welt bleibt gesperrt, kein stiller Reset).
- **Vertrag `accept` (Welt-Event mit seq)**: Felder `seq, sim_ms, from_ms, op, base_seq, frame,
  pose_seq, action`; Regeln `base_seq < seq`, `from_ms ≤ sim_ms`, IDs/Action wie `propose`.
  Der akzeptierte Auftrag wird damit **vor dem Motorstart** dauerhaft reserviert (Seq wird
  verbraucht, Zeitdelta 0). Gültiges Fixture `examples/accept.json`, ungültiges
  `invalid/accept_base_seq.json` (BadValue) → 14 valide / 34 invalide Fixtures. Python-Spiegel
  (`MESSAGE_TYPES`, `WORLD_EVENT_TYPES`, Parser/Serializer, Journal-Ops) siehe Service-Abschnitt.
- **Python-Seite (Lebensdienst), umgesetzt und geprüft (77 Service-Tests)**:
  - `profile.id` im Profilwurzelverzeichnis: genau eine Zeile `<key>\n` mit gültiger ID, einmalig
    bei `create` (`O_CREAT|O_EXCL`, mode 0600) mit Datei- und Verzeichnis-fsync geschrieben, nie
    neu geschrieben. Beim Laden muss `snapshot.profile_key` gleich `profile.id` sein und beide
    gültige IDs sein; fehlt `profile.id` bei bestehendem Profil, ist sie leer/ungültig oder
    widersprüchlich, sperrt das Journal mit Begründung „profile identity: …" (persistiert) —
    nie stiller Reset, keine Übernahme eines fremden Schlüssels.
  - Commit-Punkt im Dienst: die fsync'te `journal.jsonl`-Zeile; der Snapshot ist ein Cache danach.
    Snapshot-Schreibfehler (inkl. Verzeichnis-fsync nach `os.replace`) wirft `JournalError`, der
    Datensatz bleibt aber committet und wird beim Laden aus dem Journal rekonstruiert.
    Append-`OSError`: Speicher-Rollback, Datei auf alte Größe zurückgesetzt + fsync, weiter
    beschreibbar für Retry. Der Schreiber hält einen `O_APPEND`-fd und prüft Inode/Größe: Datei
    verschwunden/ersetzt/verändert ⇒ Sperre statt Neuanlage. Verzeichnis-fsync-Fehler werden
    ausgewiesen (nie stillschweigend als dauerhaft gemeldet).
  - `accept` im Journal: Ops-Zustand `(base_seq, action, frame, pose_seq)`; identischer Retry
    (auch späterer seq) = `duplicate` ohne Zeitänderung; abweichende Reservierung oder `accept`
    nach `result` ⇒ `ProtocolConflict` + Sperre; `accept` nach `progress` erlaubt (bleibt offen);
    `progress`/`result` ohne `accept` bleiben wie bisher gültig. Snapshot-Schema 1 bleibt,
    `ops` ist optionales Feld (beim Laden aus dem Journal-Replay abgeleitet, mitgeschrieben wenn
    nicht leer).
- **Layer und ausdrückliche Kollisionsmatrix**: World=6, Body=8, ObserverDebug=9,
  Interactable=10, Observer=11 (Namen in `ProjectSettings/TagManager.asset`). Regeln in
  `AlphaLayers.Rules`/`ConfigureCollisionMatrix()` (bei `SmallRoom.Build`) und persistiert in
  `ProjectSettings/DynamicsManager.asset`: Beobachter kollidiert nur mit World; nicht mit Body,
  Interactable, ObserverDebug oder sich selbst; ObserverDebug ohne jede Physik. Sichtbarkeit:
  `EyeMask = World | Interactable` (authored objects sind im Augenbild, egal auf welchem
  Welt-Layer; nie Body, Observer, Debug), `ObserverMask = World | Body | Interactable |
  ObserverDebug`. Boden/Wände/Tisch → World, Gegenstand → Interactable, Körper-GO → Body,
  Beobachter-GO und `ObserverView` → Observer. Abnahmetest:
  `ObserverCrossingAgentPath_DoesNotChangeExperiment` (gleicher Agentenlauf mit/ohne Beobachter,
  der den Weg kreuzt: Status, erreichte Strecke, Pose, `world_seq`, Sim-Zeit, Schrittanzahl gleich).
- **Test-Harness streng**: `tools/check_test_results.py --min-total N` wertet übersprungene,
  inkonklusive, fehlgeschlagene oder fehlende Pflichtprüfungen als Fehler; `run_editmode_tests.sh`
  (min 57), `run_playmode_tests.sh` (min 21), `tools/run_service_tests.sh` (min 48, wird mit den
  neuen Service-Tests angehoben).

## Beobachter: Erste-Person-Steuerung (Input System + CharacterController)

- Der Mensch steht als normaler Erste-Person-Läufer im Raum: `CharacterController` (Höhe 1,8 m,
  Radius 0,3 m) als Unity-Standardmotor — dasselbe Bauteil wie beim Agentenkörper — mit Kind
  `ObserverView` auf Augenhöhe (1,65 m). Gehen 3 m/s (WASD relativ zur Blickrichtung), Sprint
  6 m/s (Shift), Schwerkraft −9,81 m/s², Kollision mit Boden, Tisch, Wänden und Körper; Absturz
  unter −2 m → Respawn am Startpunkt.
- Eingabe über das offizielle **Input System** (`com.unity.inputsystem`, in Unity 6.7 eingebaut,
  `activeInputHandler: 1` = nur neues System; kein `UnityEngine.Input` mehr) und die
  dokumentierte Standard-Action-Datei des Pakets: `Assets/InputSystem_Actions.inputactions`
  (Player-Map: Move, Look, Jump, Sprint, …), erzeugt aus dem Paket-Template und als
  projektweite Actions gesetzt (`InputSystem.actions`; Menüpunkt „Create and assign a default
  project-wide Action Asset" entspricht `tools/setup_input_actions.sh`). Gelesen wird über
  `InputSystem.actions.FindAction("Move"/"Look"/"Sprint")` (Input System Quickstart).
- Mausblick: Cursor beim Start gefangen; Maus-Delta × 0,12°/px; Pitch auf ±89° begrenzt;
  Esc löst den Cursor, Linksklick fängt ihn wieder. P Start/Pause, F3 Pfad, F1 HUD.
- HUD (`ObserverHud`, IMGUI auf dem Bildschirm, nie im Augenbild): Statuszeile
  „Kakapo 0.0.1 · BEREIT/LÄUFT/PAUSIERT/GESTOPPT · sim … s · seq … · pose …" plus Build-Stamp
  und Tastenhinweis — damit ist sichtbar, ob P die Simulation gestartet hat.
- Trennung bleibt: Beobachterbewegung ändert weder Augenbild noch Körperpose noch Sim-Zeit
  (`ObserverMovement_DoesNotChangePov_OrSimulation`);
  `Observer_FirstPerson_StandsWalksLooksSprints_CollidesWithWalls` prüft Stehen, 3 m/s, 6 m/s
  Sprint, Wandkollision, Yaw/Pitch-Regel.
- Quellen: Input System Quickstart/Standard-Actions (`docs.unity3d.com/Packages/com.unity.inputsystem`),
  Starter Assets First-Person (Unity, Asset Store; nur als Referenz für Aufbau und Werte, nicht
  eingebunden, da nicht per UPM verfügbar), CharacterController-Motor (Unity ScriptReference).

## Härtung nach unabhängiger Fundament-Abnahme (28.12.2026)

- **Eine Gate-Sperre** (`_lockCode` ∈ {None, ProtocolConflict, ReconcileConflict}; `GateState.Locked`):
  bei Protokollkonflikt (gleiche op, anderer Inhalt) oder Abgleichkonflikt (`after_seq` voraus) sind
  Aufnahmefenster, Vorschläge, Zeitfortschritt und Fortschrittsmeldungen gesperrt. Zulässig bleiben
  nur: laufenden angenommenen Auftrag abschließen (`CompleteOperation`), Ergebnis quittieren,
  Pause/Stop, Disconnect und ein frischer Handshake (Connect → Confirm). Ein neuer Handshake mit
  konsistenten Fakten hebt die Sperre auf; solange sie besteht, verweigert `ConfirmReconciled`.
- **Unfertiger Auftrag wird nie wieder ausgeführt**: `ConfirmReconciled` liefert `InvalidState`,
  solange ein angenommener Auftrag ohne Endergebnis existiert (nach Pause/Resume oder
  Disconnect/Connect). Die Welt muss ihn zuerst mit `CompleteOperation` (Status `aborted`,
  tatsächlicher Fortschritt, Ursprungs-Generation) abschließen; erst danach folgt
  `ConfirmReconciled` → `AwaitingAck`. `CompleteOperation` ist dafür in
  `Executing/Paused/Stopped/Reconciling/Locked` erlaubt.
- **ServicePaused** aus dem Handshake wird nicht ignoriert: nach `ConfirmReconciled` ist der Zustand
  `Paused` (kein neues Fenster), bis `Resume` + Reconciling + Confirm ihn freigeben.
- **Start-Tick-Invariante**: je Linie ist das erste gesicherte Ereignis `tick` mit `seq 0`,
  `from_ms 0`, `sim_ms 0` (Gate lehnt andere erste Ticks mit `BadValue` ab; das Python-Journal ebenso).
- **ACK nur für Endergebnisse**: `ack` quittiert ausschließlich ein `result`; `tick`/`progress` sind
  bestätigte Fakten ohne Quittung. `reconcile(after_seq)` liefert alle Folgen `seq > after_seq` in
  Reihenfolge und hängt ein noch nicht quittiertes `result` (auch mit `seq ≤ after_seq`) zur
  Gegenprüfung hinten an; `Connect` liefert in `outcome.Replays` ebenso das offene Ergebnis, wenn der
  Dienst spätere Ticks schon verarbeitet hat (verlorenes ACK).
- **Defensive Kopien**: `WorldGate.Journal`/`PendingResult` liefern tiefe Klone (`WorldMessage.Clone()`
  inkl. `ImageInfo`, `ActionSpec`, `Sensed`, `Record`); das Gate speichert Klone. Mutationen am
  Aufrufer-Objekt (z. B. `proposal.Action` nach Annahme) ändern den Gate-Zustand nicht.
- **Ausgehende Validierung**: jede vom Gate erzeugte Nachricht (observe, tick, progress, result,
  replay) wird vor dem Hinausgeben durch den eigenen Parser geprüft (`ValidateGenerated`); ungültige
  Erzeugung wird abgelehnt statt gesendet. `AppendProgress` verlangt `pose_seq ≥ 0`.
- **Checkpoint**: eindeutiger Temp-Dateiname (GUID), `Flush(true)`, atomarer Ersatz (`File.Replace`
  mit `.bak`; Fallback Kopie + Umbenennen). `LoadCheckpoint` prüft Bindung (`world`/`line`), `seq ≥ 0`,
  `pose_seq > 0`, Sim-Raster, keinen laufenden Auftrag und Boden unter den Füßen (Raycast, CC kurz
  aus); die Augenpose wird aus dem tatsächlich wiederhergestellten Rig gemessen (Body-Yaw dreht den
  Vorwärtsversatz des Auges mit). `PoseCheckpoint` begrenzt Float-Werte auf |x| ≤ 1e6.
- **Physik/Pause**: `Physics.simulationMode = Script`; `WorldController.StepOnce` ruft
  `Physics.Simulate(0.02 s)` je festem Schritt — die Pause stoppt damit auch dynamische Rigidbodies.
  `OnDestroy` stellt `SimulationMode.FixedUpdate` wieder her. Fallschutz: Füße unter −2 m → `Pause`,
  `FallDetected = true`.
- **Abschluss-Pose**: `BodyController.AfterMeasure(PoseSample)` aktualisiert das Ergebnis eines im
  Schritt beendeten Auftrags auf die nach der Physik gemessene Pose. `TryStart` verlangt einen
  CharacterController; der direkte Transform-Fallback ohne Collider ist entfernt.
- **Readback-Lifecycle** (`EyeSensor`): harte Obergrenze für gleichzeitig laufende Async-Readbacks
  (`MaxPending` = 2) — weitere Anfragen werden abgelehnt (`RejectedBacklog++`) statt anzustauen;
  `CancelPending()` (Pause/Stop/Disable) entwertet laufende Aufnahmen, die im Callback als
  `DroppedPending` verworfen werden (nie veröffentlicht); die RT wird erst im Callback freigegeben;
  `FailedReadbacks` zählt genau einmal je Fehler; `OnDestroy` gibt verbliebene RTs frei.

## Bewusst offen (nicht in A/B)

- Gegenstand: beweglich/fest, Tragen, Ablage, `interagieren` → Phase C (inkl. Prefab-Assets
  für Körper und Gegenstand; die Szene entsteht derzeit aus der Code-Factory).
- Gate an die Szene verdrahten, Weltjournal/Checkpoint-Persistenz, Handshake-Transport
  (Prozesskanal/Loopback), Modelladapter, Chat → Phase D/E.
- F4-Geometriediagnose, HUD, Zustandsanzeige, Build-Stamp-Anzeige, Diagnoseexport → E/F.
- T21 (getrennter Rechner) bleibt außerhalb der Alpha.
