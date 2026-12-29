# Kakapo – C2: Wahrnehmen, erfahren, selbst Skills lernen

## Ausgangspunkt und Ziel

Stand C1: eigener Unity-Körper, echte Kamera, generische Körperaktionen,
ein beweglicher und ein äußerlich gleicher fester Gegenstand, bestätigte
Interaktionsfolgen mit Recovery. C1 wird separat abgenommen. Die Basis
c8b59c4 ist der stabile Core; C2 darf weder Gate, WorldMessage v1, Wire v1,
LifeJournal, Körpermotor noch seine Zeit-/Identitätsregeln umdeuten.

Der nächste Meilenstein ist ein lernender Bewohner, nicht eine Aufgaben-KI:
aus eigener Sicht wahrnehmen, selbst entscheiden oder nichts tun, die
tatsächliche Konsequenz erleben, eine wiederverwendbare Vorgehensweise
selbst formulieren, erneut ausprobieren und nötigenfalls korrigieren.
Kein vorgegebener Name, Geschlecht, Interesse, Ziel, Belohnung oder
Hinweis, dass Würfel beweglich sind. Es ist legitim, den Würfel zu ignorieren.

## Was Hermes tatsächlich macht (Quellenstudium)

Hermes unterscheidet kleine allgemeine Notizen von prozeduralen Skills.
Skills sind persistente Dokumente, die über eine Liste auffindbar sind und
erst bei Bedarf vollständig geladen werden. Der Agent baut und bearbeitet
sie mit einem verwalteten Werkzeug; er kann bestehende Verfahren gezielt
aktualisieren. Eine Nachbetrachtung kann relevante Lösungen und Fehler
als Verbesserungen festhalten. Nutzungs- und Änderungsverlauf sind
nachvollziehbar. Das ist Lernen über Kontext und Speicher, nicht laufendes
Nachtrainieren der Modellgewichte.

Primärquellen (eingesehen 29.12.2026):
- [Hermes Skills System](https://hermesagent.com/docs/user-guide/features/skills)
- [Skill-Manager](https://github.com/NousResearch/hermes-agent/blob/main/tools/skill_manager_tool.py)
- [Skill-Loader](https://github.com/NousResearch/hermes-agent/blob/main/tools/skills_tool.py)
- [Memory-Tool](https://github.com/NousResearch/hermes-agent/blob/main/tools/memory_tool.py)
- [Background Review](https://github.com/NousResearch/hermes-agent/blob/main/agent/background_review.py)
- [Skill-Nutzungsverlauf](https://github.com/NousResearch/hermes-agent/blob/main/tools/skill_usage.py)

Kakapo übernimmt das Architekturprinzip, nicht Hermes-Code, Shell-Zugriff,
Skill-Marktplatz, externe Dienste oder dessen persönliche Notizen. Der Bewohner
hat keine ausführbaren Fremdskripte; Skills sind begrenzte deklarative
Hypothesen über Handlungsmöglichkeiten innerhalb der eigenen Welt.

## Architektur und Datenhoheit

    Unity-Eigenkamera -> geprüfte PNG + aktuelle Observe-Bindung
                              |
                     vorhandener WorldLink / Lebensdienst
                              |
                      optionale LearningService-Policy
                   /              |                 \
            Vision-Provider  Erlebnisprojektion   Skill-Speicher
            lokal, optional  aus Core-Fakten      eigene Schema-Version
                   \              |                  /
                      Modellvorschlag (oder Stille)
                              |
              bestehendes WorldGate: Reserve -> Motor -> Resultat
                              |
                  bestätigtes Journal -> neue Erfahrung

Die neue Policy benutzt den bestehenden Entscheidungseinstieg _propose_for.
Die einzige notwendige Anschlussänderung am bestehenden Dienst ist eine
überschreibbare Angabe des Vorschlagsmodus; damit wird der synthetische
Testtreiber für echte Modell-Policies deaktiviert. Alle anderen Core-Dateien
bleiben unverändert. Kein direkter Zugriff des Modells auf Weltobjekte,
Koordinatenlisten, Physik, Journalschreiber, Dateisystem, Shell oder Zugangsdaten.

### Wahrnehmung und zeitbegrenzte Entscheidungen

- Nur vom Core bereits validierte, einmalig gebundene PNG-Bytes; keine
  Beobachterkamera. Der Provider erhält Bild, eigene bestätigte Aktionen
  und Folgen, und einen begrenzten Skill-Index. Keine verborgenen Objekt-IDs,
  Weltkoordinaten, Kartenmetadaten oder vordefinierten Affordanzen.
- Lokal konfigurierbarer OpenAI-kompatibler Vision-Endpunkt auf Loopback,
  kein Download, keine Credits, keine automatische externe API. Ein
  vorhandenes lokales Modell ist austauschbar; Modell ist kein Core-Bestandteil.
- Erstes Bild, neue bestätigte eigene Erfahrung oder ausreichend verstrichene
  Simulationszeit können eine Entscheidung auslösen. Mindestabstand und
  rollierendes Anfragelimit reduzieren Modelllast. Maximal ein laufender
  Aufruf, keine Warteschlange veralteter Bilder. Reserve innerhalb der
  vorhandenen Entscheidungsfrist. Antwort nach Frist wird verworfen;
  Ausfall, fehlerhafte Ausgabe oder ausbleibende Entscheidung = Stille.
  Core prüft weiterhin seine eigene, maßgebliche Frist.
- Kein autonomer Modell- oder Server-Download. Der Start/Stop des
  lokalen Inferenzprozesses ist zunächst separat; Pi-Lifecycle später.

### Erfahrungsgedächtnis

- Autorität ist ausschließlich LifeJournal. Die Policy projiziert nur
  vollständige, bestätigte Operationen mit ihrem zugehörigen Accept/Result.
- Eine eigene Erfahrung muss an den zuvor gespeicherten konkreten
  Modellvorschlag (Session, Generation, Frame, Op, Basisseq, PoseSeq, Aktion)
  gebunden sein. Keine synthetischen Testprofile als Lernquelle. Kein Accept
  ohne Resultat, keine Duplikate, keine nachträglich als Erfolg deklarierten
  Absichten. Unvollständige Operationen bleiben Core-Sperrfälle.
- Beobachtungstext des Modells ist eine **Interpretation** des geprüften
  eigenen Bildes, keine bestätigte Weltwahrheit. Gespeichert werden Bildhash
  und Bindung, kein Bildarchiv im Alpha. Ausgewählte aktuelle Erfahrungen
  enthalten eigene Aktion, Resultatstatus, Kontakt/Last, Zeit und ggf. den
  zugehörigen hypothetischen Wahrnehmungstext. Drei jüngste eigene
  Bildinterpretationen werden getrennt vorgelegt, auch wenn keine Aktion
  gewählt wurde. Sie können niemals als bestätigte körperliche Evidenz
  für Skill-Erstellung oder -Revision dienen. Keine absolute Weltpose im
  Modellkontext. Wenn bestätigte Anfangs-/Endposen vorhanden sind, werden
  nur körperrelative Nettoänderungen und gemessene relative Kopfhaltung
  weitergegeben (Propriozeption, keine Weltkoordinaten). Fehlende Messungen
  bleiben fehlend. Die gesamte lange Geschichte bleibt im Core-Journal.
- Die Modell-Entscheidung wird vor dem Senden separat protokolliert;
  erst ein exakt passender bestätigter Core-Effekt lässt sie zu einer
  Erfahrung werden. Der Lernspeicher ist kein zweiter Welt-Commit-Punkt.

### Skills und Rückkopplung

- Eine freiwillige Nachbetrachtung ist nach sechs neuen bestätigten eigenen
  Erfahrungen oder einer neuen fehlgeschlagenen/abgebrochenen Skill-Anwendung
  möglich. Sie ersetzt einen gewöhnlichen Modellaufruf im selben
  Anfragelimit; in diesem Aufruf sind physische Aktionen ausgeschlossen.
  Die KI kann einen Skill formulieren, laden, korrigieren, archivieren oder
  entscheiden, dass es nichts zu speichern gibt. Kein wiederholtes Erzwingen
  einer Reflexion nach Ausfall; die Taktung ist flüchtig, die Skills sind
  dagegen dauerhaft. Das ist die Kakapo-Entsprechung zum Hermes-Review.
- Start mit leerer Bibliothek. Der Agent entscheidet selbst, ob sich aus
  zwei oder mehr bestätigten Erfahrungen eine wiederverwendbare Methode
  ergibt. Ein Skill enthält ID, Titel, Auslöser, wenige deklarative Schritte
  und Evidenzreferenzen. Er bleibt eine Hypothese, nicht eine Garantie.
- Die Lernschicht überprüft jede Referenz gegen das unveränderliche
  Accept/Result-Paar, einschließlich Hash und der tatsächlichen Herkunft
  aus eigener Modellaktion. Kein Lernen aus bloß vorgeschlagenen Aktionen.
- Skill-Katalog kompakt; vollständige Anleitung wird erst auf Wunsch des
  Agenten geladen. Der Agent kann sie als Orientierung explizit auswählen,
  aber muss weiterhin genau eine zulässige Körperaktion durch das Gate
  vorschlagen. Kein Skill-Automat, kein Reward und kein Ausführen von Text.
- Nutzung ist erst nach der bestätigten eigenen Aktion belegt. Ein
  angewandter Motorbefehl ist nicht automatisch ein erfolgreicher Skill.
  Neue Resultate (auch Abbruch/keine Wirkung) können zu einer neuen Version
  oder zum Archivieren führen. Mindestens eine neue Evidenz bei Revision;
  alte Versionen bleiben als Historie erhalten. Keine stille Überschreibung.
- Ein Skill kann selbstständig entstehen und revidiert werden ohne
  menschliche Aufgaben-Vorgabe. Protokollierte Versionen erlauben einem
  Beobachter zu sehen, warum, wann und aus welchen Erlebnissen er entstand.
  Das Core-Journal und die Modellgewichte werden nicht verändert.

### Persistenz und Sicherheitsgrenzen

Separate SQLite-Datenbank (Schema 1, atomare Transaktionen, FULL-Sync),
gebunden an Profil/Welt/Revision/Linie. Ein Modell kann nur strukturierte
Anfragen abgeben, niemals SQL, Pfade oder Dateiinhalte. Bereits vorhandene
Testjournale werden nicht als neue Erlebnisbiografie importiert. Wenn
Store/Identität/Evidenz unbrauchbar werden, pausiert die Lernpolicy mit
klarer Diagnose statt zu resetten; Core verarbeitet weiterhin bestätigte
Fakten und ACKs. Keine unkontrollierten Retry-Schleifen, begrenzte
Ausgabefelder, Skillzahl und Kontextgröße, unveränderte Core-Aktionsparser.

## Umsetzung und Freigabe

1. Forschungs- und Architekturentscheidung dokumentieren; separater Branch.
2. Erfahrungsprojektion, SQLite-Skill-Versionen und Provenienz implementieren.
3. Lokalen Vision-Provider, bounded request policy, leere Skill-Bibliothek
   und progressive Offenlegung an den vorhandenen Vorschlagspfad anschließen.
4. Negativtests: fremde/fehlende/gefälschte Evidenz, Replay, falscher
   Session-/Framebezug, unerlaubte Felder, keine Wirkung, verspätete
   Antworten, doppelter Skill, falsche Versionsnummer, verlorener Store.
5. Positivtests: bestätigte Folgen -> eigener Skill -> erneute Nutzung ->
   neue bestätigte Erfahrung -> Revision oder Archivierung -> Neustart.
   Deterministische Provider-Fakes sind ausdrücklich Test-Fixtures und kein
   Beweis eines selbstständig gelernten Skills.
6. Reale macOS-Player-Abnahme am bestehenden C1-Release. Vorhandenes lokales
   Vision-Modell einsetzen, falls verfügbar; echtes Bild, echte
   Modellantwort, reguläres Gate und physische Folge nachweisen. Nicht
   vortäuschen, ein kurzer Lauf garantiere freie Entdeckung oder Skills.
7. Keine Integration in main vor C1-Freigabe und unabhängigen C2-Tests.
   Handoff mit exakten Versionen, Testbefunden und Grenzen veröffentlichen.

Nicht Teil von C2: freie Rigidbodies/Mehrfachobjekte, semantische Weltlisten,
fest vorgegebene Hobbys, unbegrenzte Hintergrundprozesse oder 24/7-Pi-Abnahme.

## Lokaler Start und Beobachtung

Ein vorhandener lokaler Vision-Server muss mit dem vorhandenen Modell und
seinem Bildprojektor auf einem Loopback-Port laufen. Keine Schlüssel und
kein Internet werden an die Policy übergeben. Neue temporäre Profile verwenden;
kein Testprofil des deterministischen Dienstes als gelerntes Leben wiederverwenden.

~~~bash
RUN="$(mktemp -d)"
echo "$RUN"
python3 -B service/run_learning_service.py --rundir "$RUN/run" \
  --profile-root "$RUN/profile" --revision r2 \
  --endpoint http://127.0.0.1:PORT/v1/chat/completions --model MODELLNAME
~~~

Im zweiten Terminal:

~~~bash
open -n out/player/Kakapo.app --args -kakapoRunDir "RUN-PFAD/run"
~~~

Observer-Werkzeug (read-only, auch nach Stopp; überprüft Skill-Evidenz):

~~~bash
python3 -B service/inspect_learning.py --profile-root "RUN-PFAD/profile"
~~~

Tests:

~~~bash
bash tools/run_service_tests.sh
python3 -B tools/player_learning_probe.py
python3 -B tools/player_learning_probe.py --endpoint http://127.0.0.1:PORT/v1/chat/completions --model MODELLNAME
~~~

Ohne Endpoint nutzt die letzte Prüfroutine einen ausdrücklich synthetischen
Provider-Fixture, nicht den Bewohner. Mit Endpoint wird das unabhängig
gestartete tatsächliche lokale Modell verwendet; die Prüfung verlangt
validierte Wahrnehmungen, berichtet aber ehrlich, ob es selbst eine
Körperaktion oder einen Skill gewählt hat.
