# BlenderMind Alpha 0.0.1

Neues Unity-Projekt nach `docs/UNITY_ALPHA_HANDOFF.md` (BlenderMind, Commit `6ddc3477`).
Clean-Room: keine alten Python-Module, Karten, Profile, Prompts oder Assets übernommen.

## Stand

- Editor fixiert: **Unity 6000.7.1f1** (Revision `d6f3d73be958`, LTS, 2026-12-17)
- Renderpipeline: **Built-in** (kein URP/HDRP), Farbe: Gamma (`m_ActiveColorSpace: 0`)
- Pakete: `com.unity.test-framework 1.4.6`, `com.unity.ai.navigation 2.0.17`
- Plattform: macOS Standalone (arm64), Editor-Workflow
- Projektsprache: C# (Assembly `Alpha.Contract` engine-frei), Lebensdienst später als separater Prozess

Details: `docs/DECISIONS.md`, `docs/ALPHA_STATE.md`.

## Tests (headless)

```
tools/run_editmode_tests.sh
```

## Bauen

```
tools/build_player.sh
```
