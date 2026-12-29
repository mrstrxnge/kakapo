# WorldLink – lokaler Alpha-Vertrag (Audit-Kandidat)
 
Nur authentisierter Loopback. Keine externe Netzwerkfreigabe. Metadaten: strikt
validierte UTF-8-JSON-Zeilen, maximal 64 KiB inklusive Newline. Ein übergroßer
Frame oder Queue-Überlauf beendet die Verbindung; kein Teilstück wird als
separate Nachricht interpretiert. Ein neuer Socket erhält eine neue Queue.
Token, Port und `wire_version:1` in service.json (Dateimodus 0600 beim
Erzeugen). Wire-Version ist unabhängig von WorldMessage.v und Snapshot-Schema;
inkompatible alte Prozesse werden nicht still verbunden.
 
## Session/Abgleich
 
1. C# sendet auth (Token und `wire_version:1`); Python antwortet nur bei
   passender Wire-Version mit hello (`wire_version:1`) und Profil-/Welt-/Revisions-/
   Linienbindung, durablem seq, sim_ms, offenem op.
2. C# prüft Offer, reserviert eine neue Sitzung und sendet begin mit session
   und generation. Erst jetzt sind historisch eingebettete Replays zulässig.
3. C# sendet den gesamten gespeicherten Präfix zur Prüfung. Der äußere
   Replay-Umschlag trägt die aktuelle Sitzung, der eingebettete Record seine
   ursprüngliche Herkunft. Identische gleiche seq ist idempotent; abweichend
   ist Konflikt. Python wendet Replays in dieser Phase dauerhaft an, quittiert
   Endergebnisse aber noch nicht.
4. C# sendet sync mit session/generation/processed_seq/sim_ms/open_op. Python
   antwortet nur bei übereinstimmendem, dauerhaftem Journal mit synced.
5. C# prüft synced und ruft danach ConfirmReconciled auf. Eine ungeklärte
   offene op bleibt gesperrt. Erst dann ready. Falls eine Quittung fehlt,
   sendet C# das Resultat erneut; Python quittiert mit aktueller Bindung.
6. Start-Tick, Accept, Progress, Result, Tick folgen in der echten Reihenfolge.
   Bild-Metadaten und PNG-Bytes stammen aus derselben gebundenen fertiggestellten
   Aufnahme. Der deterministische Testdienst validiert den Transport, versteht
   jedoch keine Pixel und verwendet weiterhin nur seine explizite Testpolicy.

## Sensorbild auf derselben authentisierten Verbindung

Vor jedem observe: `image_begin` mit Session/Generation/Frame/Op, seq,
pose_seq, sim_ms, Breite/Höhe, Byte-Länge und SHA256. Danach exakt geordnete
`image_chunk`-Frames mit gleicher Session/Generation/Frame, Byte-Offset und
bis zu 3072 Rohbytes (Base64 maximal 4096 Zeichen). Maximal ein Bild im
Empfangspuffer, maximal 2 MiB PNG. 2 s Sendedauerbudget, 5 s Gültigkeit am
Empfänger; kein Akzeptieren einer Observation ohne vollständige passende
Bytes. PNG-Signatur, IHDR-Abmessungen, Chunk-CRC und exaktes IEND werden
validiert (keine Pixeldekompression). Transfer ist flüchtig, nicht Teil des
weltseitigen Journals, wird bei Disconnect und Verbrauch verworfen. Ein
Fehler sperrt die Verbindung; kein Vorschlag aus einem fehlenden oder
fremden Bild. Der spätere Modelladapter erhält die validierten PNG-Bytes
statt einer globalen Bilddatei oder einer erfundenen Beschreibung.
 
Pause: Aufnahme/Entscheidung entwerten, Körper stoppen, tatsächliche Teilfolge
sichern. Socket schließen; explizites Resume beginnt frische Sitzung
und Abgleich. Prozessneustart mit bestätigter Pose startet nie automatisch
neue Aktion. Isolierter Testmodus: ausschließlich service-Skript ODER
synthetischer T-Treiber (bei leerem Service-Skript), keine konkurrierenden
Vorschlagsquellen.
 
## Persistenz
 
World-Binding-Datei: Profil, Welt, Revision, Linie. Existierender Journalpfad
ohne passende Bindungsdatei wird nicht still zurückgesetzt. Im Link sind
Tick und Result jeweils mit tatsächlicher gemessener Pose und pose_seq
dauerhaft verbunden. Ein alter Testjournalstand ohne diese Fakten wird nicht
als rekonstruierter Weltzustand ausgegeben. Kein neues Aktionsziel aus Replay.
Noch offen: physikalischer Zustand dynamischer Objekte (Phase C), reale
Unity-Prozess-Kills, Player- und Langlauf-Abnahme.
