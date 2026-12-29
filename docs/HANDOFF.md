# Handoff — Kakapo Alpha 0.0.1 (ausführlich, Stand 29.12.2026)

Ziel: Clean-Room-Neubau eines autonomen Agenten in Unity nach `docs/UNITY_ALPHA_HANDOFF.md`
(Vorgänger BlenderMind `6ddc3477`). Produktname Kakapo; der Agent bleibt namenlos und ohne
vorgegebene Persönlichkeit. **Phase C (Gegenstände) und E (Modell) sind gesperrt**, bis der
STOP-Korrektur-Handoff vom 29.12. abgearbeitet ist (Weltjournal-Recovery, gemeinsame
Operationssemantik, echter Unity↔Python-Durchstich, Prozess-Kill-Fälle).

## Jetzt (bitte vor erneutem Handeln prüfen)

- Repo: https://github.com/mrstrxnge/kakapo · Arbeitsort `~/Developer/kakapo` (nicht iCloud).
- Gepusht bis `6c70f89` (STOP-Review C#-Teil). Der Python-Teil des STOP-Reviews
  (`accept`-Striktheit, `result.pose`, Flows-Tests, 78 Service-Tests) ist lokal committet;
  `main` ist ggf. 1–2 Commits vor `origin` → im User-Turn pushen (Subagenten-Turns blockieren `git push`).
- Verifiziert zuletzt: **EditMode 65/65**, **PlayMode 24/24** (Editor + echtes Metal; WorldLink-E2E-Dienst + synthetischer
  T-Pfad mit Pause/Resume gegen echten Python-Prozess), **Service 86/86** (Pflicht-Minima: 65 / 24 / 86 in `tools/`).
  Review 29.12. (P0-1…P0-4, P1-5): behoben, lokal committet — **nicht gepusht** (auf Wunsch von Lukas).
- Player `out/player/Kakapo.app`: Stamp **`87fa20c`**, dirty=false, 75 MB — mit WorldLink + Testtreiber
  als reiner Vorschlagsquelle, gestartet (open -g, PID 55355, Log sauber).
  Bedienung: WASD/Maus/Shift (Erste-Person-Beobachter), P Start/Pause, T Testtreiber (nur im isolierten
  Testmodus und nur wirksam, wenn der Link mit einem Dienst verbunden ist), F3 Pfad, F1 HUD, Esc Cursor.
  **Live-Durchstich von Hand**: `python3 service/run_deterministic_service.py --rundir /tmp/kakapo_run
  --profile-root /tmp/kakapo_profile --world alpha01 --revision r1 --line b1 --script "gehen:0.4,drehen:90"`
  starten, dann `open -g out/player/Kakapo.app --args -kakapoRunDir /tmp/kakapo_run` → HUD-Zeile 4 zeigt
  `LINK: verbunden … ops 1/1/1`, die Kapsel läuft 0,4 m und dreht sich (Dienst-Vorschläge). Ohne Dienst
  bzw. ohne `-kakapoRunDir`: `LINK: aus`; P startet dann die Simulation wie bisher, T bewirkt nichts.

## STOP-Korrektur-Handoff (29.12.2026) — Status der Punkte

Geprüfter Commit des Reviews: `ac68979`. 7 reproduzierte Fälle (4 C# unter Mono, 3 Python).

| Punkt | Bewertung | Stand | Beleg / Dateien |
| --- | --- | --- | --- |
| 1 · Weltjournal: unterminierte gültige Zeile wurde als Datensatz gelesen; Torn Tail blieb auf der Platte, nächster Append zerstörte das Journal | P0 | **C# behoben** | `FileWorldJournal.Open`: exklusiv (`FileShare.None` + `Lock`), `CreateNew`/`Open` statt `OpenOrCreate`, nur `\n`-abgeschlossene Zeilen zählen, Recovery parst komplette Zeilen (kaputte ⇒ Open-Fehler ohne Änderung) und entfernt das unvollständige Ende per `SetLength`+fsync **vor** dem ersten Append; Append-Fehler ⇒ Rollback auf alte Länge, fehlgeschlagenes Rollback ⇒ Writer `Poisoned`. Tests `FileJournal_UnterminatedValidLine_*`, `FileJournal_TornGarbageTail_*`, `FileJournal_MissingFile_*`, `FileJournal_CorruptCommittedLine_*` |
| 2 · `WorldGate.Restore` prüft nur Seq: doppeltes Resultat und zweiter Accept wurden akzeptiert | P0 | **C# behoben** | `WorldJournalRules.Validate` (gemeinsame Regeln): ein `accept` je Op, höchstens ein offener Op, `progress`/`result` nur mit passender Reservierung (base_seq/frame/generation), kein 2. Resultat, kein Progress nach Resultat, Zeitkette, Start-Tick; Konflikt ⇒ `Restore` false und **keine** Teil-Historie (`LastSeq` bleibt -1). Tests `Restore_RejectsDuplicateResult_AndConcurrentAccepts`, `Restore_RejectsProgressOrResultWithoutReservation` |
| 3 · Python: gleiche op unter neuer seq = „duplicate" (Seq verworfen ⇒ Folge-Lücke); Result ohne Accept und zwei offene Ops erlaubt | P0 | **Python behoben** (verifiziert: 78/78) | `journal.py`: akzeptiert nur identische Wiederzustellung **gleicher seq** als `duplicate`; `accept` für existierende op oder bei offenem Op ⇒ `ProtocolConflict` + Sperre; `progress`/`result` nur mit offener Reservierung; Kompatibilitätspfad entfernt, alle alten Journal-Tests um `accept` ergänzt |
| 3b · gemeinsame Ablauf-Fälle in C# und Python | Auftrag | **umgesetzt** | `docs/contract/flows/*.json` (7): valid_full_op, duplicate_accept_new_seq, result_without_accept, two_open_accepts, progress_after_result, duplicate_result, redelivery_same_seq_identical; C# `SharedFlows_EnforceTheSameOperationInvariants`, Python `service/tests/test_flows.py` |
| 4 · Testtreiber umgeht Gate | P0 | **umgesetzt** | `WorldLink` (`Alpha.Runtime`): Proposal-Quelle → Gate → durable accept → Motor → Messung → durable Result+Pose → Dienst → ACK; `TestDriver` ist nur noch synthetische Vorschlagsquelle über `WorldLink.InjectSyntheticAction` (nie Body/Outcome); Loopback-Transport `LoopbackChannel` (TCP 127.0.0.1, Token, 64-KiB-Framing) + deterministischer Python-Dienst (`service/alpha_life/deterministic.py`, `service/run_deterministic_service.py`); PlayMode-E2E `WorldLink_E2E_WithRealPythonService_FullCycle` grün (POV-Frame → observe → propose → accept → gehen 0,4 m → progress → result mit pose → ACK; Welt- und Python-Journal als Präfix identisch) |
| 5 · bestätigte Folge ohne atomar gesicherte Pose | P0 | **teilweise** | `result.pose` (`PoseFact`: x, y, z, body_yaw_deg, head_yaw_deg, head_pitch_deg) optional im Vertrag (C# + Python), Fixture `examples/result_with_pose.json` (15 valide/34 invalide), Gate-Overload `CompleteOperation(..., PoseFact)`, Journal speichert die Pose mit dem Resultat; im WorldLink muss die gemessene Pose + relevante Zustände je Resultat mitgeschrieben werden; „aborted" nur mit echtem Abbruchgrund, nie wegen Neustart |
| Arbeitsauftrag 1 · sieben Fälle als Regressionstests | — | **teilweise** | Fälle 1–3 als C#/Python-Tests dauerhaft; Fälle 4–5 erst mit WorldLink testbar |
| Arbeitsauftrag 2 · Journal-Recovery + Ops-Semantik grün | — | **umgesetzt** | EditMode 65/65, Service 78/78 |
| Arbeitsauftrag 3 · WorldLink + T über gemeinsamen Ausführungspfad | — | **umgesetzt** (PlayMode-E2E mit echtem Python-Prozess grün); Testtreiber-Syntheseweg über denselben Gate-Pfad vorhanden |
| Arbeitsauftrag 4 · echte Prozess-Kills + Neustart-Abgleich | — | **offen** | braucht Szenario-Harness mit isolierten Player-/Python-Prozessen |
| Arbeitsauftrag 5 · Observer-Layer/Kollision behalten; reale GUI-/Player-Abnahme | — | teilweise | Layer-Tests grün (PlayMode 21/22); Player-Abnahme durch Lukas steht aus |
| Arbeitsauftrag 6 · 20-min-Lauf (Speicher, I/O, Bildpuffer, Seq, Wiederanlauf), Doku konsistent | — | **offen** | Handoff/ALPHA_STATE/DECISIONS hier aktualisiert |
| Arbeitsauftrag 7 · Push (kein Force), Abschlussbericht mit Commit, Tree, Zahlen, Prozessabbrüchen, Build-ID | — | teilweise | C#-Teil gepusht; Abschlussbericht offen |

## Architektur (Loop)

```
Editor/Szene → Unity (Welt, Körper, Sensoren) → WorldGate/Weltjournal ──(Transport, offen)── Lebensdienst (Python) ↔ Modelladapter (offen)
               Beobachter (Erste Person, HUD) ← getrennte Kamera + Diagnose
```
- `Assets/Alpha/Contract` (engine-frei): `StrictJson.cs` (ErrorCode inkl. `StorageFailed`), `Messages.cs`
  (Vertrag v1: observe, propose, **accept**, result mit optionalem `pose`, progress, tick, ack,
  reconcile, replay; `PoseFact`, `Sensed`), `WorldGate.cs` (`GateState.Locked`, `IWorldJournalSink`,
  `GateConfig.Sink`, `WorldJournalRules/State`, `Restore`, `CompleteOperation(..., PoseFact)`,
  generations, Frist, ACK nur für `result`, Reconcile-Replay, defensive Klone).
- `Assets/Alpha/Runtime`: `SimClock.cs` (+`AlphaLayers`: World 6, Body 8, ObserverDebug 9,
  Interactable 10, Observer 11; EyeMask World|Interactable; ObserverMask ohne Observer;
  explizite Kollisionsmatrix), `BodyRig.cs`, `BodyController.cs`, `EyeSensor.cs`, `PoseCheckpoint.cs`,
  `WorldController.cs` (Testmodus-Physik `simulationMode=Script`, Fallschutz), `FileWorldJournal.cs`
  (durables Weltjournal, exklusiv, Heilung, Poison), `TestDriver.cs` (aktuell noch direkt am Motor →
  wird Vorschlagsquelle), `ObserverCameraController.cs` (Input System 6.7 Projekt-Actions
  Move/Look/Sprint, CharacterController), `ObserverHud.cs` (Status/Build/Testtreiber-Zeile),
  `PathTrail.cs`, `SmallRoom.cs` (Factory; baut auch `Assets/InputSystem_Actions.inputactions`-Bindung
  über `tools/setup_input_actions.sh`), `BuildStamp.cs`.
- `Assets/Alpha/Editor`: `AlphaCommands.cs` (Szene aus Factory, Projekt-Actions),
  `BuildTools.cs` (Stamp + macOS-Player).
- `service/alpha_life/` (Python 3.13 stdlib): `strict_json.py`, `contract.py` (inkl. `accept`, `Pose`),
  `journal.py` (`LifeJournal`: strenges Op-Lebenszyklus, `profile.id`, Commit-Punkt, flock+Registry,
  terminale Schließung, Reconcile, unveränderliche Ablage); `service/tests/` (78 Tests inkl. Flows).
- `docs/contract/`: `examples/` (15 valide), `invalid/` (34 invalide), `flows/` (7 gemeinsame Abläufe),
  `manifest.json`; `docs/DECISIONS.md`, `docs/ALPHA_STATE.md`, `docs/UNITY_ALPHA_HANDOFF.md`.

## Befehle

```
tools/run_editmode_tests.sh     # EditMode, headless; MANDATORY: min 65, keine skipped/inconclusive/fehlenden
tools/run_playmode_tests.sh     # PlayMode im Editor mit echtem Metal; MANDATORY: min 22
tools/run_service_tests.sh      # Python unittest + Mindestanzahl (default 78)
tools/build_scene.sh            # SmallRoom.unity aus der Factory neu erzeugen (macht Git dirty)
tools/setup_input_actions.sh    # InputSystem_Actions.inputactions (Projekt-Actions) sicherstellen
tools/build_player.sh           # out/player/Kakapo.app + eingebetteter Build-Stamp (vorher committen)
tools/check_test_results.py <xml> --min-total N   # skipped/missing/failed sind Fehler
python3 tools/… (scratch)       # Hilfsskripte unter ~/.hermes/cache/scratch/
```
Offizielle Unity-Skills (Unity-Technologies/skills, Unity Companion License) liegen unter `~/.hermes/skills/unity/`.

## Verifizierte Ergebnisse (Zahlen + was sie belegen)

- **EditMode 65/65**: Vertrags-Fixtures (15 valide/34 invalide), JSON/Regeln, Gate-Zustandsmaschine
  (Sitzung/Generation/op/seq, Frist, ACK/Reconcilie, Sperre, Start-Tick, Klone, ServicePaused),
  Review-Härtung P0-1…P0-6, `accept`-Reservierung und Journal-Commit-Punkt, Storage-Fehler-Sperre,
  Restore-Regeln (doppeltes Resultat/zweiter Accept/Result ohne Reservierung abgelehnt, keine
  Teil-Historie), `result.pose`, gemeinsame Flows (7), FileWorldJournal-Recovery (unterminierte
  gültige Zeile, Torn Garbage Tail, Fehlen, Zweitschreiber, kaputte Zeile).
- **PlayMode 22/22** (echtes Metal): POV nach 90°-Drehung ≠ Beobachterbild; Stop bei 0,4 m eines
  2,0-m-Auftrags → Checkpoint ohne Ziel, Restore stellt Pose/`pose_seq`/Uhr/`world_seq` her;
  Debug-Marker 0 Pixel im POV / >10 im Beobachterbild; async/sync-Readback bytegleich; dünne Wand
  blockiert (`aborted`,`blocked`); Pause friert Zeit/Pose/Bild/dynamische Kisten; CancelPending;
  Checkpoint-Backup/Fremdbindung/Yaw-Augenpose; Beobachter laufen/sprinten/kollidieren; HUD;
  Layer/Kollisionsmatrix + authored Layer im POV; **Beobachter kreuzt Agentenweg → identischer Lauf**;
  Testtreiber bewegt nur bei laufender Sim.
- **Service 78/78**: Vertrag inkl. `accept`/`pose`-Fixtures; Journal: Lücke/Duplikat/Konflikt/
  Zeitkonto/Reconcile/atomare Ablage/Corruption/flock+Registry/terminale Schließung/Start-Tick/
  Immutable/Lost-ACK; `profile.id`-Identitätsbindung (Sperre bei fehlend/ungültig/widersprüchlich);
  Append-/Snapshot-Fehlerfälle, Truncated-Tail, Middle-Corruption, Subprozess-Crash; strenge
  Op-Semantik (accept einmal, ein offener Op, progress/result nur mit Reservierung, redelivery nur
  gleiche seq); 7 Flow-Fälle.
- **Player**: gebaut mit Stamp `f84d260` (dirty=false, 75 MB, Bundle `com.mrstrxnge.Kakapo` 0.0.1)
  nach den STOP-Fixes, gestartet, Log sauber; GUI-Abnahme durch Lukas steht aus.

## Entscheidungen (nicht neu verhandeln)

- Unity **6000.7.1f1** (LTS), Built-in-RP, Gamma, `test-framework` 1.9.0, `ai.navigation` 2.0.17,
  **Input System 6.7.0** (eingebaut, `activeInputHandler: 1`).
- Produktname **Kakapo**, Bundle `com.mrstrxnge.Kakapo`, Repo `mrstrxnge/kakapo`, Arbeitsort `~/Developer/kakapo`.
- **Weltjournal** (`world_journal.jsonl`): nur newline-abgeschlossene Zeilen sind committet; Append+fsync
  ist der einzige Commit-Punkt; Gate wirkt erst nach `TryAppend==true`; Storage-Fehler ⇒ `StorageFailed`,
  Sperre, kein Datensatz, kein Erfolgsresultat; Retry von `CompleteOperation` hebt nur die Storage-Sperre;
  Recovery unter exklusiver Sperre entfernt das unvollständige Ende; kaputte vollständige Zeile ⇒
  Open-Fehler, Datei unverändert; kein `OpenOrCreate` für ein erwartetes Journal.
- **Gemeinsame Op-Invarianten** (C# `WorldJournalRules`, Python `Journal`): jeder Op genau ein `accept`
  (Seq-Verbrauch, Zeitdelta 0, `base_seq < seq`), höchstens ein offener Op, `progress`/`result` nur mit
  offener Reservierung und passender Bindung (base_seq/frame/generation), genau ein `result`, kein
  Progress nach Resultat; nur identische Wiederzustellung derselben seq ist ein No-op; jeder Konflikt
  sperrt; Restore ist atomar (keine Teil-Historie); `pendingResult` = letztes Resultat ohne späteres `accept`.
- **`result.pose`** (optional): physikalische Fakten der bestätigten Folge (x,y,z,body_yaw_deg,
  head_yaw_deg, head_pitch_deg), |v| ≤ 1e6; Welt speichert sie mit dem Resultat; nicht fürs Modell nötig.
- Python: `profile.id` (eine Zeile `<key>\n`, 0600, O_CREAT|O_EXCL+fsync, nie neu geschrieben) muss
  `snapshot.profile_key` gleichen; Abweichung/Fehlen/ungültig ⇒ Sperre „profile identity: …";
  Journal-Zeile (fsync) ist Commit-Punkt, Snapshot danach Cache; Append-OSError ⇒ Rollback+Truncate+fsync;
  O_APPEND-fd mit Inode/Größenprüfung; `close()` terminal; flock + In-Prozess-Registry; Schema 1 mit
  optionalem `ops`.
- Körper: CC 1,70/0,30 (Mitte 0,85, skin 0,02), Auge 1,60/0,08, Kopfgrenzen ±70°/±45°; Glance/Turn
  90°/s, Go 0,8 m/s; Blockade <25 % ×3. Beobachter: CC 1,8/0,3, Auge 1,65, 3 m/s, Shift ×2, 0,12°/px,
  Pitch ±89°; liest nur Projekt-Actions; kollidiert nur mit World.
- Uhr: Step 20 ms; Tick alle 5 Schritte; Pause = eigenes Flag; Physik `simulationMode=Script`
  (`Physics.Simulate` nur in `StepOnce`); Checkpoint ohne Ziel.
- Test-Harness: skipped/inconclusive/fehlgeschlagen/fehlend = Fehler (`--min-total` in den Skripten).
- Lukas' Prinzip: niemals das Rad neu erfinden (zuerst offizielle/fundierte Lösung). Subagenten erlaubt;
  deren Ergebnis-Turns blockieren `git push` → lokal committen, Push im User-Turn.

## Offene Fäden / nächster Schritt (Priorität)

1. **WorldLink + Transport + deterministischer Testdienst** (Auftrag 3; Kern):
   - Grenzfläche: `WorldLink` (Contract/Runtime) hält `WorldGate` + `FileWorldJournal` + `PoseCheckpoint`;
     lokaler Transport (z. B. TCP 127.0.0.1 mit Token-Datei im Run-Dir, zeilenweises JSON) zu einem
     deterministischen Python-Testdienst (`service`: nutzt `LifeJournal` + `contract`).
     Frames: control `auth`/`hello`(Offer)/`ready`(Session/Generation)/`error`, Daten = `WorldMessage`
     (`observe`, `replay{record}`, `propose`, `ack`, `reconcile`, `replay`).
   - Ablauf: Start-Tick → Handshake (`gate.Connect` + Replays + `ConfirmReconciled`) → Tick alle 5 Schritte
     (`AppendTick` → durable → `replay(tick)` senden) → Fenster öffnen (`EyeSensor`-Frame → `gate.OpenWindow`
     → `observe` senden) → `propose` empfangen → `gate.ReceivePropose` (persistiert `accept`) → **erst dann**
     `Body.TryStart` → `progress` (durable, gesendet) → gemessene Endpose + `PoseFact` →
     `gate.CompleteOperation(..., pose)` (durable) → `replay(result)` senden → `ack` → `gate.ReceiveAck`.
     Keine Übertragung vor der Durabilität; Disconnect/Pause/Stop: laufenden Auftrag mit echtem Grund
     abschließen (nie „aborted" wegen Neustart), Reconnect = neuer Handshake; Dienst reconnectet mit
     `reconcile(after_seq)`; verspätete Frames/Vorschläge lehnt das Gate ab (Session/Generation/Frist).
   - `TestDriver` umbauen: nur Vorschlagsquelle (synthetische, gelb markierte Vorschläge „§TESTTREIBER“),
     eigener isolierter Profilpfad, T aus/Pause/Stop/Verbindungsabbruch entwertet ausstehende Befehle,
     keine direkten `Body`-Aufrufe mehr; im freien Modus keine Loops. Modelladapter (später) nutzt
     denselben Pfad.
2. **Echte Prozess-Kill-Tests** (Auftrag 4): Szenarien vor Motorstart / während Bewegung / nach
   physischer Wirkung vor Sicherung / nach Sicherung vor ACK; Prozesse wirklich killen (kill -9),
   neu starten, Journal + Dienst abgleichen; offene/unklare Wirkung bleibt gesperrt (keine erfundene
   Bewegung). Als skriptbare Szenario-Tools (`tools/…`) mit Report, nicht nur Unit-Tests.
3. **20-Minuten-Lauf** (Auftrag 6): Speicher, I/O, Bildpuffer, Sequenz, Wiederanlauf messen
   (Soak-Modus im Player oder Szenario-Harness), Ergebnisse in ALPHA_STATE/HANDOFF.
4. **Player**: nach Push neu bauen (Stamp = neuer Commit, dirty=false), starten, HUD/Testtreiber prüfen;
   reale GUI-Abnahme (WASD/Maus/Shift/P/T/F3/F1).
5. **Abschlussbericht** (Auftrag 7): Commit, Tree-SHA, Testzahlen, Prozessabbrüche, Build-ID, offene Grenzen.
6. Erst danach **Phase C** (beweglicher/fester Gegenstand sichtgleich, Blickmitte+Reichweite+Sicht,
   Tragen/Ablage, T06/T07) und **Phase E** (Modelladapter, Chat, Kontextbudget), dann **F** (H4).

## Skills

`unity-cli-project` (+ `references/blendermind-alpha.md`), `unity-cli`, `unity-pipeline`,
`fix-3d-physics-collisions`, `light-scene`, `initialize-ai-navigation`, `create-ui`,
`new-unity-project`; für neue Features `superpowers:brainstorming` / `test-driven-development`;
`efficiency/handoff` für dieses Dokument.
