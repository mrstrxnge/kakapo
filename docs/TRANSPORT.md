# Kakapo Loopback-Transport (Alpha 0.0.1)

TCP 127.0.0.1, eine Verbindung, Zeilen-JSON (UTF-8, `\n`), max. 65536 B pro Rahmen (größere oder
kaputte Rahmen werden verworfen und gezählt, nie ausgeführt oder journalisiert). Token-Auth: erster
Rahmen `{"ctl":"auth","token":...}`; die Daten stehen in `<RunDir>/service.json`
(`{"port","token","pid","profile_key"}`), geschrieben atomar vom Dienst. Lokale Fristen werden monoton
gemessen (`MonoClock`), nicht über die Uhr des Dienstes.

## Rahmen

| Richtung | Rahmen | Bedeutung |
|---|---|---|
| Welt→Dienst | `{"ctl":"auth","token":…}` | muss der erste Rahmen sein |
| Dienst→Welt | `{"ctl":"hello","offer":{…}}` | HandshakeOffer aus dem Lebenstagebuch |
| Welt→Dienst | `{"ctl":"sync","seq":N}` | „bestätige, was du wirklich durable gespeichert hast" |
| Dienst→Welt | `{"ctl":"confirmed","processed_seq":…,"sim_ms":…,"open_op":…}` | Antwort auf `sync` (bei Rückstand erst `reconcile`) |
| Welt→Dienst | `{"ctl":"ready","session":S,"generation":G}` | aktive Bindung setzen; Dienst antwortet `ready_ok` + `reconcile` |
| Welt→Dienst | `{"ctl":"generation","session":S,"generation":G}` | kontrollierte Übergabe (Pause/Resume): gleiche Sitzung, G = alt+1 |
| Dienst→Welt | `{"ctl":"generation_ok","generation":G}` | bestätigte Übergabe |
| Welt→Dienst | `WorldMessage` `observe` / `replay{record}` | unter der aktiven Bindung; `replay`-Umschlag = aktive Bindung, Record behält Herkunft |
| Dienst→Welt | `WorldMessage` `propose` / `ack` / `reconcile` | unter der aktiven Bindung |
| Dienst→Welt | `{"ctl":"error","error":…}` | kontrollierte Ablehnung (Protocol/Journal), nie journalisiert |

## Regeln

- Nur `ready` / `generation` setzen die aktive Bindung (Session, Generation). `observe` ändert sie nie.
- Ein `replay`-Umschlag mit fremder Session/Generation wird abgelehnt; der Record wird nicht übernommen.
- ACK trägt immer die aktive Bindung (auch bei erneut zugestelltem Resultat), nie die des Records.
- Handshake: `hello` → `Connect` → Replays → `sync` → `confirmed` (Faktenvergleich mit dem Gate) →
  `ConfirmReconciled` → Start-Tick 0 → `ready`. Kein Ready ohne bestätigten Abgleich; Speicherfehler
  beim Start-Tick sperrt.
- Die Welt startet/ resumed nie automatisch; P gehört dem Menschen und überdauert Reconnects.
- Bei Pause/Stop/Resume wird die Gate-Generation über `generation` übergeben, bevor Nachrichten der
  neuen Generation gesendet werden.
- Das `observe` trägt Bild-Metadaten (Format/Breite/Höhe) und die bei der Aufnahme eingefrorene Bindung
  (Seq, PoseSeq, Frame, SimMs); Bild-**Bytes** werden im Alpha-Test nicht übertragen (offen).
