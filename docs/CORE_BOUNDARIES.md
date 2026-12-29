# Kakapo – stabile Core-Grenzen (Alpha 0.0.1)

Ziel: spätere Welten, Modelle, Körperfähigkeiten und selbst erlernte Skills
sind Erweiterungen; sie dürfen nicht die Identitäts-, Zeit- und Commitlogik
umgehen. „Stabil“ bedeutet nachweisbare Invarianten und stabile Verträge,
nicht die Garantie, dass nie wieder ein Fehler korrigiert werden muss.

## Eigentum und Fluss

| Schicht | Verantwortlich für | Nicht verantwortlich für |
|---|---|---|
| `Alpha.Contract` | Weltvertrag v1, strikte Nachrichten, Gate, Sequenzen, Zeit und reservierte Operationen | Unity, Grafiken, LLM-Prompts |
| `Alpha.Runtime` | Physik, echte Körpermessung, private Sensorbilder, WorldLink, exklusiver Weltjournal-Writer | Agentenpersönlichkeit, erfundene Effekte, direktes Ausführen fremder Entscheidungen |
| `service/alpha_life` | verifizierter Weltjournal-Präfix, Profilidentität, ACK-/Recovery-Logik, begrenzter authentisierter Transport | künstliche Weltzustände, Blender-/Unity-Objektlisten, direkte Physik |
| spätere Entscheidungsadapter | Vorschläge auf Basis eigener Wahrnehmung/Erfahrung und Fähigkeiten | Motoraufruf, Zeitänderung, Commit, Umgehung des Gate |
| Beobachter | freie Ansicht und Debugdaten mit eigener Eingabe | Wahrnehmung des Agenten verändern, Resultate erzeugen |

Die Welt ist die einzige Autorität über die gemessene physische Folge.
Die Life-Seite übernimmt ausschließlich bestätigte, sequenzierte Fakten.
Eine Bildbeobachtung ist flüchtig, sitzungs-/frame-/posegebunden und kein
Ereignis, das eigenständig Zeit oder Weltzustand fortschreibt.
Ein Vorschlag ist niemals direkt ein Effekt. Nur durable Reservierung → Motor
→ gemessener Effekt → durable Resultat → ACK ist der reguläre Pfad.

## Feste Verträge und Versionen

- `WorldMessage.v=1`: persistierte Weltfakten; jede Seq genau einmal, identische
  Wiederzustellung derselben Seq ist idempotent, abweichender Inhalt ist Konflikt.
- `wire_version=1`: authentisierte lokale Transport-/Handshake-Version samt
  verpflichtender gebundener PNG-Aufnahme vor observe. Abweichende Version
  darf nicht in denselben Run integriert werden. Keine implizite Abwärtskompatibilität.
- `snapshot.schema=1`: Profilidentität und aus Journal rekonstruierbarer Cache;
  ein fehlendes/abweichendes Identitätsmerkmal sperrt statt neu zu beginnen.
- Welt-Bindung (Profil, Welt, Revision, Linie) ist unveränderlich für ein Journal.
  Neues Weltdesign ist kein stiller Reset des alten Zustands.
- Offene Operation nach Prozessabsturz: keine automatisch behauptete
  Endpose, kein erfundenes Resultat, keine Wiederholung. Bestätigtes Resultat:
  bestätigte Pose/Zeit rekonstruieren, ACK wiederholen, ausdrückliches Resume.
- Schemaänderungen später explizit versionieren und mit dokumentierter,
  verlustfreier Migration plus alten Fixtures absichern. Persistierte Semantik
  nicht unter der bestehenden Versionsnummer neu definieren.

## Erweiterungsregeln

- Neue Welt- oder Körperfähigkeit implementiert ihren realen Effekt im
  Weltadapter; Persistenz dynamischer Zustände muss vor Freigabe bewiesen sein.
- Ein Modelladapter liefert Vorschläge über dasselbe Gate; kein direkter
  Zugang zu Objekthierarchie, Dateisystem oder Unity-Ausführung. Modelle können
  wechseln oder fehlen, ohne Identität/Commit-Zeitpfad zu verändern.
- Eine spätere Skill-Bibliothek ist deklarative prozedurale Erinnerung, kein
  ausführbares Fremdskript. Keine vorgegebenen Hobbys oder Identität.
- Änderungen an Core-Invarianten nur mit nachvollziehbarer Motivation,
  gemeinsamer C#/Python-Negativfixture, unabhängiger Regression und Abnahme.
  Keine neue Phase nur weil ein Build erfolgreich war.

Abnahmebelege und noch offene Tests stehen in `FOUNDATION_AUDIT.md`. Erst
nach tatsächlichem Langlauf und Wiederanlauf ist eine Integration in main
vertretbar; dieser Vertrag ist kein Versprechen ewiger Fehlerfreiheit.

# Anschlussanleitung: Wie entwickle ich etwas Neues auf dem Core?

## 1. Ist der Core eine API?

Im Sprachgebrauch kann man Kakapos Core als Engine mit lokaler API bezeichnen.
Genauer sind es zwei Dinge: Der Core ist der Motor, der die Regeln erzwingt und
stabilen Zustand hält. Seine API ist der festgelegte Stecker, an dem Module
mit ihm sprechen. Die Wire-API ist derzeit authentifiziertes lokales TCP mit
strikt definierten JSON-Nachrichten und einem gebundenen PNG-Transfer;
keine HTTP-/REST-API und kein frei zugänglicher Endpunkt im Internet.

```text
                  +------------------------------+
                  | Erweiterung: Modell / Skills |
                  | Wahrnehmung -> Vorschlag     |
                  +---------------+--------------+
                                  | Vorschlag
                  +---------------v--------------+
                  | Core-Vertrag / WorldGate     |
                  | Prüfen, reservieren, speichern|
                  +---------------+--------------+
                                  | zulässige Operation
                  +---------------v--------------+
                  | Unity: Körper / Weltadapter  |
                  | Motor, Kollision, Interaktion|
                  +---------------+--------------+
                                  | gemessenes Resultat + Pose
                  +---------------v--------------+
                  | Core: dauerhaftes Journal     |
                  | Recovery und ACK             |
                  +---------------+--------------+
                                  | bestätigte Erfahrung
                  +---------------v--------------+
                  | Lebensdienst / Erinnerung    |
                  +------------------------------+
```

Das Ziel ist kein Core, in den wir jede Idee einbauen. Ziel ist eine stabile
kleine Schnittstelle, mit der möglichst viele unterschiedliche Ideen bereits
formulierbar sind.

## 2. Anschlussstellen im vorhandenen Code

| Ich möchte … | Wo ich ansetze | Was ich nicht ändere |
|---|---|---|
| Ein Modell statt des Testskripts nutzen | Dienstadapter an der Stelle der deterministischen Vorschlagsfunktion in `service/alpha_life/deterministic.py` | Gate, Journal, Motor, Zeit |
| Türen, Pflanzen, Möbel, Schalter hinzufügen | Unity-Szene und später Welt-Interaktionsadapter zu `interagieren` | Nachrichtenfolge und Identitätslogik |
| Eine neue erlernte Fähigkeit speichern | Auf dem Lebensdienst eine separate versionierte Skill-/Erfahrungsablage bauen | Weltjournal und die bereits bestätigten Weltfakten |
| Ein alternatives Sprachmodell laden | Einen Model-Provider hinter der Entscheidungslogik platzieren | Profil, Session und eigene Identität |
| Debug-UI oder Beobachter bauen | `ObserverHud`, Beobachterkamera; read-only Sicht auf veröffentlichte Diagnostik | Augenbild oder Motorentscheidungen |
| Weitere Weltkarten nutzen | Eigenes Unity-Szenen-Setup und klar deklarierte WorldId/Revision | Existierende Weltbindung eines alten Journals |

Die letztgenannten Erweiterungsadapter sind Entwicklungsgrenzen, nicht die
Behauptung, dass heute schon eine fertige Plugin-Verwaltung oder sämtliche
Objektzustände implementiert sind. Für den ersten Alpha-Stand sind nur die
konkreten Core- und Runtime-Mechanismen aus dem oberen Teil vorhanden.

## 3. Beispiel: Ein LLM anschließen

Der bestehende deterministische Dienst demonstriert bereits den echten
Vorschlagspfad. Seine `_propose_for(observe, png)` erhält die validierte
Beobachtung und die wirklichen PNG-Bytes. Der Testdienst ignoriert den Bildinhalt
bewusst und erzeugt deterministische Testaktionen. Ein Modelladapter ersetzt
später nur diese Policy, idealerweise als neues Modul mit einem kleinen
expliziten Interface. Beispiel (konzeptionell, noch kein fertiger Provider):

```python
class DecisionAdapter:
    def propose(self, observation, png_bytes, memory_view):
        # Wahrnehmen, verfügbare Körpermöglichkeiten abwägen.
        # Return: eine gültige ActionSpec oder None (kein Vorschlag).
        ...
```

Die konkrete Aktion enthält z. B. `{"kind":"gehen","distance_m":0.4}`.
Der Dienst erstellt den `propose`-Umschlag ausschließlich aus der ursprünglichen
Observation: aktuelle Session, Generation, world, revision, line, frame,
pose_seq, op und base_seq. Das LLM erzeugt nicht eigenständig IDs, Zeit oder
Quittungen. `WorldGate` validiert die Bindung und die Frist. Erst nach persistiertem
Accept startet `WorldLink` den Körper. Das tatsächliche Resultat kann Bewegung,
Blockade oder keine Wirkung sein. Nur daraus darf die Erinnerung lernen.

**Keine Entscheidung notwendig?** `None` bzw. Schweigen ist zulässig. Keine
LLM-Schleife in jedem Physics-Tick, keine automatische Entscheidung durch
Debug-UI. Die spätere eventbasierte Lebenslogik muss echte Zeit/Fakten nutzen.

## 4. Beispiel: Einen Gegenstand anschließen

Angenommen, du platzierst in Unity eine Tür. Die Karte enthält die reale Geometrie,
Kollision und ein Welt-seitiges Verhalten. Der Agent bekommt weder die globale
Objektliste noch den Hinweis „du kannst die Tür öffnen“. Er sieht das Bild,
kann sich nähern und `interagieren` wählen. Der **Weltadapter** prüft tatsächliche
Reichweite, Blick und Kollision, entscheidet mechanisch, welche lokale Wirkung
das Objekt hat, und meldet das Ergebnis. Wenn die Tür ihren Zustand ändert,
muss dieser zusammen mit dem Weltzustand dauerhaft und wiederherstellbar sein.
Erst danach ist diese Fähigkeit freigabefähig. Dies ist Phase C, noch nicht
Bestandteil der aktuellen statischen Testwelt.

Das gleiche generische Körperwerkzeug kann später z. B. eine bewegliche Tasse,
einen Schalter oder eine Schublade bedienen. So entstehen dutzende
Weltmöglichkeiten, ohne dutzende neue Core-API-Befehle zu benötigen.

## 5. Beispiel: Skills und Gedächtnis anschließen

Ein Skill ist eine optionale, vom Agenten aus Erfahrung entwickelte Anleitung.
Er liest bestätigte Ereignisse und Wahrnehmung; er darf niemals die Welt direkt
manipulieren. Die Skill-Ablage ist getrennt vom Weltjournal, hat eigene Versionen
und verweist auf reale Erfahrungs-IDs. Ein Skill kann etwa eine selbst entdeckte
Vorgehensweise zum Erreichen einer Tür beschreiben. Er liefert der Policy einen
Vorschlag, der bei einer aktuellen Beobachtung genauso durch das Gate geht wie
jeder andere. Fehlgeschlagene Versuche können zur Revision führen, nicht zur
Umschreibung vergangener Ereignisse.

## 6. Was ist tatsächlich erweiterbar, was braucht eine neue Version?

- **Ohne Core-Änderung:** neue Modelle, Entscheidungsstrategien, Skill- und
  Gedächtnismodule, neue Weltobjekte mit denselben Körperaktionen, Beobachter-UI,
  neue Karten über definiertes World/Revision-Setup.
- **Über den Weltadapter:** neue konkrete Wirkungen der generischen Interaktion,
  später dynamische Objektzustände. Diese brauchen eigene Physik-/Recovery-Tests,
  keine Änderung an den grundlegenden Commit-Invarianten.
- **Bewusste Vertragsänderung:** eine völlig neue physische Grundaktion, die sich
  nicht in den bestehenden ActionSpecs ausdrücken lässt, zusätzliche persistierte
  Fakten oder ein inkompatibler Transport. Das ist eine eigene Schema-Version bzw.
  kompatible, explizit dokumentierte Erweiterung. Nicht still in v1 hineinschreiben.

Es gibt bewusst keinen „beliebigen JSON-Befehl“, den eine KI unkontrolliert
zur Ausführung schicken kann. Ein offener Codeausführungs-Endpunkt wäre zwar
flexibel, würde aber die gerade getesteten Sicherheits- und Recovery-Garantien
zerstören. Neue Erweiterungen müssen sich an den stabilen Stecker halten.

## 7. Checkliste für eine neue Erweiterung

1. Beschreibe die neue Funktion als Modul mit Eingaben, Ausgaben und eigener
   Verantwortung. Prüfe, ob die bestehende Aktionssprache genügt.
2. Implementiere zuerst einen deterministischen Adapter oder eine Test-Policy;
   teste unabhängig vom LLM.
3. Nutze das normale Gate und echte Welt-/Sensor-Fakten. Kein Test-Shortcut im
   Produktionspfad; `InjectSyntheticAction` ist ausschließlich Testmodus.
4. Teste Erfolg, Keine-Wirkung, ungültigen Vorschlag, Pause, Disconnect,
   doppelte Nachricht und Prozessneustart. Bei einer neuen dauerhaften Wirkung
   muss die tatsächlich gemessene Welt nach Neustart stimmen.
5. Prüfe bestehende Python-/Unity-Regressionen, den realen Player und die
   gemeinsame C#/Python-Vertragssuite. Füge neue Negativfälle hinzu.
6. Pushen und mit exaktem Commit/Tree/Build-Stamp dokumentieren. Eine Änderung
   am Core benötigt ausdrücklich eine begründete Architekturentscheidung.

**Arbeitsregel für alle zukünftigen Entwickler/KIs:** Erst an die vorhandene API
anschließen. Den Core nicht „der Einfachheit halber“ umgehen, umschreiben oder
seine Version still ändern. Fehler im Core sind begründet zu korrigieren;
neue Produkteigenschaften gehören in getrennte Module.
