# Alpha 0.0.1 — Arbeitsstand

Stand 2026-12-28. Ausgangspapier: `docs/UNITY_ALPHA_HANDOFF.md` (BlenderMind `6ddc3477`).
Entscheidungen und Vertragsdetails: `docs/DECISIONS.md`.

## Phasen (Handoff Kapitel 15)

| Phase | Stand | Beleg |
| --- | --- | --- |
| A · Vertrag und Projekt | **Kern umgesetzt** — Unity 6000.7.1f1 fixiert, Built-in-RP, Testdomäne, reproduzierbarer Build, Vertrag v1 mit striktem JSON, Fixtures, Gate-Zustandsmaschine, virtuelle Uhr, Negativfälle | 40 EditMode-Tests grün; `docs/contract/`; `tools/build_player.sh` |
| B · Bewegung und Bilder | **umgesetzt** — Raum, validierter Spawn, Körper (CharacterController), Augenbild (AsyncGPUReadback + PNG), Beobachterkamera, Start/Pause/Stop, temporärer Pose-Checkpoint, einfache Wegdiagnose (F3) | 11 PlayMode-Tests grün (echte Physik, echtes Metal-Rendering) |
| C · Reale Folge | offen — beweglicher/fester Gegenstand, Tragvolumen, Ablage, `interagieren` | — |
| D · Lebensdienst und Persistenz | **teilweise** — Python-Kern unter `service/alpha_life` gehärtet (Vertrag v1 gegen gemeinsame Fixtures, `LifeJournal`: Zeitkonto, Reconcile, atomare Ablage, Einzelschreiber inkl. In-Prozess-Registry, geschlossener Schreiber ist terminal, ein Endergebnis je op, Start-Tick-Invariante, unveränderliche Ablage, ACK nur für Endergebnisse); **Gate noch nicht an die Szene verdrahtet**, kein Transport, keine echte Weltjournal-Persistenz | 48 Service-Tests grün |
| E · Freie Modellentscheidung | offen — Modelladapter, echtes Vision-Modell, Chat, Kontextbudget | — |
| F · Alpha-Abnahme | offen — Player-Test, Kontrollvarianten, Messbericht, Freigabe | Player baut (75 MB, Stamp `54fd026`, dirty=false) |

## Erster Arbeitsauftrag (Kapitel 15) — die zwei geforderten Prüfungen

1. *„Ein Test muss das Bild nach einer Drehung von der Beobachteransicht unterscheiden."*
   → `PhaseBWorldTests.Turn90_ChangesPov_AndPovDiffersFromObserverView_PoseAndImageBound`:
   dreht den Körper real um 90°, vergleicht POV vorher/nachher und mit einem echten
   Beobachter-Render (448×336, Metal), prüft zusätzlich die Bindung Frame ↔ Pose (`pose_seq`,
   `sim_ms`, Lage/Drehung der Augenkamera).
2. *„Ein zweiter muss mitten im Weg stoppen und die erreichte Pose ohne Zielvorgriff im
   temporären Checkpoint wiederfinden."*
   → `PhaseBWorldTests.Stop_MidWalk_SavesReachedPose_CheckpointRestoresIt_NoGoal`:
   stoppt nach ~0,4 m eines 2,0-m-Auftrags, prüft `aborted` mit gemessener Teilstrecke,
   liest den Checkpoint (nur Pose/Zeit/Sequenz; kein `goal`/`target`/`distance`), stört die
   Pose und lädt den Checkpoint zurück (Pose, `pose_seq`, Uhr, `world_seq` stimmen).

Zusätzlich abgedeckt: Debug-Marker nie im POV, aber im Beobachterbild (T03-Teil);
Beobachterbewegung ändert POV/Simulation nicht; Pause friert Zeit/Pose/Bild und ein
unterbrochener Auftrag läuft nicht weiter (T08-Teil); dünne Wand blockiert mit gemessener
Strecke, Folgeauftrag in anderer Richtung gelingt (T04-Teil); async/sync-Readback liefern
bytegleiche PNGs; begrenzter Bildpuffer verwirft veraltete Anfragen.

## Abnahme-Matrix (Kapitel 16) — was belegt ist

| ID | Beleg heute |
| --- | --- |
| T01 | teilweise: Einzelschreiber-Sperre im Python-Dienst (flock + In-Prozess-Registry, geschlossener Schreiber terminal); doppelte Öffnung in Unity offen (D) |
| T02 | teilweise: Pose/Bild gleiche Aufnahme nach Drehung; Gefälle, negative Koordinaten, Kamera während Bewegung offen |
| T03 | teilweise: Debug-Marker/Observer-Diagnose nicht im POV, Beobachterblick ohne Wirkung; HUD mit Status/Build-Stamp vorhanden (Chat offen, E) |
| T04 | teilweise: dünne Wand blockiert, gemessene Teilstrecke, Folgeauftrag; versetzter Collider/Teilpfad offen |
| T05 | offen (zwei Etagen, Treppen) |
| T06, T07 | offen (Phase C: Gegenstand, Tragen, Ablage, Negativfälle) |
| T08 | teilweise: Pause mitten im Schritt, verspäteter Abschluss unmöglich, kein Weiterlaufen nach Resume; Stop/Resume über Gate getestet (EditMode) |
| T09 | teilweise: Ergebnis-/ACK-Verlust, Reconcile-Replay, altes ACK ungültig, Pause bleibt (Gate-Tests) |
| T10 | teilweise: Journal/Gate in-memory, Duplikate/Konflikt; echter Prozessabsturz mit Persistenz offen (D) |
| T11 | offen (Domain-Reload-Test zweimal Play, echte Szene) |
| T12 | teilweise: falsche Sitzung/Generation/base_seq/Frame/Pose/Frist, doppelte Schlüssel, kaputtes JSON; Text-Injektion über Chat/Textur offen |
| T13 | offen (Kontextbudget 4.096, Zählfunktion, Retry, Neustart) |
| T14 | offen (Sprecherwechsel/Echo/Kanalduplikate im Dienst) |
| T15 | teilweise: Gate friert bei Trennung ein, Reconciling sperrt; Modell-/Prozessausfall offen |
| T16 | offen (echtes Vision-Modell) |
| T17 | offen (GUI, Chatfokus) |
| T18 | teilweise: atomare Ablage/Corruption-Isolation/Sperre im Dienst; Speicher voll/App-Update offen |
| T19 | teilweise: Bildpuffer-Zähler; Render-/Collider-Kosten getrennt messen offen |
| T20 | offen (Langlauf, Speicherwachstum) |
| T22 | offen (Selbstbezeichnung im Dienst noch nicht implementiert) |
| T23 | teilweise: Bindungskonflikt sperrt, Sequenz läuft über Neustart/neue Sitzung weiter; Revisionswechsel/Abzweig offen |
| T24 | teilweise: Zeitkonto im Dienst (200-ms-Beispiel, offline keine Zeit); Übertragung an Unity offen |
| T25 | teilweise: identischer Vorschlag = nur Status, Konflikt sperrt, Lücke sperrt Reconcile; widersprüchlicher Replay-Inhalt offen |

## Wie prüfen

```bash
tools/run_editmode_tests.sh     # Vertrag, Fixtures, Gate (headless)
tools/run_playmode_tests.sh     # Raum/Physik/Rendering (Editor, Metal)
tools/build_scene.sh            # Szene aus SmallRoom-Factory neu erzeugen
tools/build_player.sh           # macOS-Player mit eingebettetem Build-Stamp
cd service && python3 -m unittest discover -s tests -v   # Lebensdienst-Kern (48 Tests)
```

Ergebnisse: EditMode **65/65**, PlayMode **24/24**, Service **86/86** (Pflicht-Minima 65/24/86 in den Skripten; PlayMode inkl. WorldLink-E2E-Dienst und synthetischem T-Pfad mit Pause/Resume gegen echten Python-Dienst). Player: `out/player/Kakapo.app`
(Version 0.0.1, Stamp `87fa20c`, dirty=false, 75 MB — mit WorldLink/Testtreiber; gestartet, Log sauber; GUI-Abnahme ausstehend).

## Härtung nach unabhängiger Fundament-Abnahme (28.12.2026)

| Review-Punkt | Stand | Beleg |
| --- | --- | --- |
| P0-1 zentrale Gate-Sperre | umgesetzt | `HardeningGateTests.P0_1_*` |
| P0-2 unfertiger Auftrag nach Pause/Disconnect | umgesetzt (Confirm verweigert bis Finalisierung; ServicePaused beachtet) | `HardeningGateTests.P0_2_*` |
| P0-3 geschlossener Python-Schreiber terminal, In-Prozess-Registry, Serialisierung | umgesetzt | Service `test_closed_writer_is_terminal_and_writes_nothing`, `test_context_manager_exit_is_terminal_and_reopen_works`, `test_second_in_process_writer_raises`, `test_two_process_writer_lock`, `test_concurrent_applies_are_serialized` |
| P0-4 ein Endergebnis je op, Start-Tick-Invariante | umgesetzt (Gate + Python) | Service `test_first_record_must_be_zero_tick`, `test_progress_after_result_and_second_result_lock`; Gate `StartTick_FirstEventMustBeTickAtSimZero` |
| P0-5 ACK/Replay nur Endergebnisse, Lost-ACK-Replay | umgesetzt (C# + Python) | `HardeningGateTests.P0_5_*`; Service `test_ticks_and_progress_never_wait_for_ack`, `test_ack_for_and_apply_ack_reject_non_result_records`, `test_lost_ack_reconcile_replays_unacked_result_after_later_ticks`, `test_reconcile_returns_missing_and_repeats_open_result_delivery` |
| P0-6 defensive Kopien / unveränderliche Ablage | umgesetzt (C# + Python) | `HardeningGateTests.P0_6_JournalAndPendingResult_AreDefensiveCopies`; Service `test_stored_records_are_immutable` |
| P0-7 gemeinsamer Unity↔Python-Durchstich (H3) | offen | — |
| P1 Checkpoint atomar/validiert, Readback-Lifecycle, Physik-Pause, Abschluss-Pose, Gate-Validierung | umgesetzt (C#) | PlayMode-Tests (`Checkpoint_SaveTwice_*`, `Checkpoint_ForeignBinding_*`, `Checkpoint_Restore_KeepsBodyYawInEyePose`, `CancelPending_*`, `BoundedBuffers_RejectRequestsWhenPipelineIsFull`, `PausedWorld_AlsoFreezesDynamicPhysics`), `AppendProgress_WithNegativePose_IsRejected` |
| P1 Profilidentität/Journal-Commit-Punkt (Python), P2-Hygiene (Layer, Builder, CI-Exit) | offen | — |
| HUD (Status/Build-Stamp), Erste-Person-Beobachter (Input System DefaultActions, CharacterController, Shift-Sprint) | umgesetzt | `Hud_ShowsState_StartPauseStop`, `Observer_FirstPerson_StandsWalksLooksSprints_CollidesWithWalls` |

## Arbeitsblock „Fundament finalisieren" (29.12.2026) — Stand

| Auftragspunkt | Stand | Beleg |
| --- | --- | --- |
| Stand reproduzieren (EditMode/PlayMode/Python) | umgesetzt: EditMode 57/57, PlayMode 21/21, Service 48/48 (Basis) | `tools/run_*_tests.sh` |
| `accept`: Op dauerhaft vor Motorstart reservieren | umgesetzt (C#, Vertrag v1 + Fixtures 14/34) | `WorldJournalGateTests.Gate_PersistsAcceptReservation_BeforeExecution_AndResultAfter`, `ContractFixtureTests` |
| Weltjournal persistent, ein Commit-Punkt (fsync), Restore | umgesetzt | `FileWorldJournal`, `WorldGate.Restore`, `WorldJournalGateTests.Gate_Restore_*`, `FileJournal_AppendLoad_*` |
| Schreibfehler → kein falsches Erfolgsresultat, Sperre, Retry | umgesetzt | `Gate_StorageFailure_OnAccept_*`, `Gate_StorageFailure_OnComplete_*` |
| Beobachter strikt getrennt: Layer + explizite Kollisionsmatrix, authored Layer sichtbar | umgesetzt | `Layers_ExplicitMatrix_AndMasks_*`, `AuthoredObjectOnWorldLayer_StaysVisibleInPov`, `ObserverCrossingAgentPath_DoesNotChangeExperiment`, `DynamicsManager.asset` |
| Testskripte erkennen fehlende/übersprungene/fehlgeschlagene Pflichtprüfungen | umgesetzt | `check_test_results.py --min-total`, `run_service_tests.sh` |
| Python: Profil-ID dauerhaft an Journal binden, Commit-Punkt/Fehlerszenarien, `accept` | umgesetzt, geprüft (77/77) | `profile.id`-Sperre, Append-/Snapshot-/Crash-Tests (`service/tests/test_journal.py`), `accept`-Vertragstests |
| Unity↔Python-Durchstich (Transport, deterministischer Testdienst, WorldLink) | offen | — |
| Abnahmetests 1–12 (Verbindungsabbruch vor Motorstart, Prozessabsturz während Bewegung, Absturz nach Speicherung vor ACK, verlorenes ACK nach späteren Ticks, doppelte/widersprüchliche Op, falsches Profil/Revision/Sitzung, beschädigte Profil-ID/Snapshot, Schreibfehler, Pause während Bewegung/GPU, Beobachter kreuzt Weg, Neustart, 20-min-Lauf) | teilweise: Pause/Beobachter/Doppelte Op/Schreibfehler lokal belegt; Prozessabsturz-/Verbindungs-/Neustart-/20-min-Fälle offen | — |
| Sichtbarer Testtreiber (T, HUD-Zeile TESTTREIBER) | umgesetzt | `TestDriver_MovesAgentOnlyWhileRunning` (PlayMode 22) |
| Player neu bauen/starten/prüfen (Stamp `2a2b781`, läuft), Abschlussbericht | teilweise: Player gebaut/gestartet; Abnahme + Bericht offen | — |

## STOP-Korrektur-Handoff (29.12.2026) — Status

| Punkt | Stand | Beleg |
| --- | --- | --- |
| 1 Weltjournal-Recovery (unterminierte Zeile, Torn Tail, Truncate vor Append, kein OpenOrCreate, Exklusivsperre, Rollback/Poison) | C# umgesetzt | `JournalRulesAndFlowsTests.FileJournal_*` |
| 2 Restore-Invarianten (ein accept/Op, ein offener Op, progress/result nur mit Reservierung, kein 2. Resultat, atomar) | C# umgesetzt | `Restore_RejectsDuplicateResult_AndConcurrentAccepts`, `Restore_RejectsProgressOrResultWithoutReservation`, `SharedFlows_*` |
| 3 Python Accept-Semantik + Result ohne Accept/zwei offene Ops verboten | Python umgesetzt (78/78) | `service/tests/test_journal.py`, `test_flows.py` |
| 3b gemeinsame Ablauf-Fixtures | umgesetzt | `docs/contract/flows/` (7) in C# + Python |
| 4 Testtreiber nur über WorldLink/Gate | umgesetzt | `WorldLink` + `TestDriver` (nur Vorschlagsquelle), `WorldLink_E2E_WithRealPythonService_FullCycle`, `TestDriver_NeverMovesTheBodyDirectly_OnlyProposesThroughTheLink` |
| 5 result.pose + atomar gesicherte Pose je Folge | teilweise (Vertrag + Journal; WorldLink-Mitschnitt offen) | `PoseFact`, `examples/result_with_pose.json`, `Gate_ResultCarriesPose_*` |
| Prozess-Kills, 20-min-Lauf, Player-Neubau/-Abnahme, Abschlussbericht | offen | — |

## Nächste Schritte

1. **Phase C**: Gegenstand-Prefab mit `Beweglich`-Eigenschaft (beweglich/fest sichtgleich),
   Auswahl über Blickmitte + Reichweite + Sichtprüfung, kinematisch geführtes Tragen mit
   Tragvolumen, Ablage, `no_effect`/`unclear`-Fälle; Tests T06/T07.
2. **Gate an die Welt verdrahten**: `WorldGate` im `WorldController` (Start-Tick, Fenster,
   Vorschlag → `BodyCommand`, Fortschritt/Ergebnis, ACK, Pause/Resume/Stop), Weltjournal
   persistent, Zustellungen/Reconcile über den Dienst.
3. **Transport** (Prozesskanal oder authentisierter Loopback) + Handshake + Python-Dienst
   anbinden; gemeinsame Fixtures als Vertragstest beider Seiten.
4. **Phase E**: Modelladapter (lokales Vision-Modell), Kontextbudget, Chat, Diagnosezähler.
5. **F3/F4-Diagnose** vollständig, Player-Abnahme (F/G) — HUD mit Status/Build-Stamp vorhanden.
