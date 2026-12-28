# Blueprints aus der Bauliste: Machbarkeit

Stand: 26.12.2026, Factorio 2.1.28, Pyanodons, Save `pY.zip` vom 25.12.2026 23:37.
Untersucht auf einer isolierten Kopie des Saves.

**Stufe 1 und Stufe 2 sind eingebaut** (Mod ab 0.5.0 bzw. 0.6.0): Knopf „Blueprint“ in der Bauliste, Code in
`src/Fdash.Analysis/Blueprints`. Der Text in den Abschnitten 1 bis 7 ist der Stand der Untersuchung davor. Was seitdem
entschieden und geprüft wurde, steht in Abschnitt 8 (Stufe 1) und Abschnitt 9 (Stufe 2). Ganze Rezeptketten in einem
Block beschreibt Abschnitt 12.

## Kurzfassung

| Stufe | Aussage | Kern der Begründung |
|---|---|---|
| 1. Stationen samt Zügen | **Geht** (Einschränkungen siehe unten) | Die Blöcke sind ein Baukasten. Ein außerhalb des Spiels erzeugter String wurde importiert, gebaut und befahren. |
| 2. Fertig gerechneter Block | **Geht nur für einen Teil der Items** | Etwa ein Drittel der offenen Rezepte ist einfach genug für ein festes Reihenlayout. Kein Prototyp gebaut. |
| 3. Mehrere Blöcke (z. B. Kicalk) | **Nur notiert** | Gleisring und Fläche weichen vom Standard ab, jeder Fall ist anders. |

Empfehlung: Stufe 1 bauen, mit eigenem Encoder im C#-Server. Der Mod muss dafür nur die Zuggruppen
zusätzlich exportieren. Über Stufe 2 erst danach entscheiden, mit einem Versuch an einem einzelnen Item.

Begriffe: **Lieferstation** = `[…][virtual-signal=signal-input]` (Produkt geht ins Zugnetz),
**Abnahmestation** = `[…][virtual-signal=signal-output]` (Zutat kommt in den Block).

---

## 1. Befunde aus dem Save

### 1.1 Blockmaß und Raster

- Eine Zelle ist **128 × 128 Tiles** (4 × 4 Chunks). Die meisten liegen auf Vielfachen von 128, ausgerichtet an (0, 0),
  42 Zellen mit Ring sind in x oder y um 64 versetzt. Blueprints rasten deshalb alle 64 Tiles ein.
- Jede Zelle hat ihren eigenen Gleisring, 5 Tiles innerhalb der Zellkante (relativ bei 5 und 123). Mit dem Ring
  der Nachbarzelle ergibt das ein Doppelgleis mit 10 Tiles Abstand.
- Alle Maße unten sind relativ zur linken oberen Zellecke.

| Zelle | Zellecke | Stationen (y der Haltestelle) | Maschinen |
|---|---|---|---|
| Stone Wool | (-384, -1024) | Lieferung 63, Steam 69, Coke 77, Stone 85, Stone 93 | 2 × `hpf` (7×7) |
| Retrovirus | (-384, -1152) | Lieferung 47, Hot Air 53, dann 61, 69, 77, 85, 93 | 2 × `incubator-mk01` (7×7) |
| Methanol | (-384, -1280) | Lieferung 71, Syngas 77, Copper 85, Zinc 93 | 2 × `methanol-reactor` (6×6) |
| Kicalk | (0, -768) und Zelle darüber | 43, 51 (Lieferung), 59 (Abnahme) bei x = 37 | 72 × Plantage (13×13), 8 × Nursery |

Von 148 Zellen mit Haltestellen haben 38 das Vollblock-Muster (Haltestellen bei x = 55), bei 30 davon liegt die
unterste Haltestelle bei y = 93. Diese 30 Zellen sind die Grundlage der Vorlagen. Daneben gibt es Halbblöcke mit
Haltestellen bei x = 37 (45 Zellen) und Sonderformen.

### 1.2 Aufbau eines Vollblocks

- Die Stationsschleife liegt zwischen x = 41 (Ausfahrt) und x = 87 (Einfahrt). Die Züge fahren nach Westen durch.
- Reihenfolge von oben nach unten: **Lieferung, Fluid-Abnahme, Item-Abnahme**. Die unterste Haltestelle liegt bei y = 93.
- Abstand zur nächsten Haltestelle: **6 Tiles**, wenn die untere ein Fluid führt, sonst **8 Tiles**.
- Die Anbindung kreuzt beide Ringgleise (y = 123 und 133), reicht also in die Nachbarzelle hinein.
- Signale: je Station eines an der Haltestelle und eines am Zugende, dazu eines an der Einfahrspur. Auf der Ausfahrspur
  steht bei Item-Stationen oft eines 14,5 Tiles unter der Haltestelle. An den Ringanschlüssen stehen Kettensignale.
- Rechts der Schleife bleiben etwa 32 × 110 Tiles für Maschinen, dazu die Fläche über der obersten Station.

### 1.3 Stationsmodule

| Modul | Aufbau | In der Fabrik identisch |
|---|---|---|
| Item-Abnahme | 12 Inserter (6 je Seite), Band beidseitig, keine Kisten, Zuglimit fest | 238 von 302 |
| Fluid-Abnahme | 3 Pumpen am Waggon, 2 Tanks, 1 Ausgangspumpe | 56 + 30 von 105 (zwei Varianten) |
| Item-Lieferung | 12 Inserter, Schaltung, Überlaufpuffer aus 6 Kisten (Bar 10) mit Splittern | 162 von 225 |
| Fluid-Lieferung | 3 Pumpen, 2 Tanks, Schaltung | 85 + 27 von 124 (zwei Varianten) |

Verglichen wurde der Stationskern (Haltestelle, Inserter, Bänder, Pumpen, Tanks, Combinators) auf gleiche
Position und Richtung. Mitgezählt sind alle Stationen der Fabrik, auch außerhalb der Vollblöcke.

**Schaltung der Lieferstation:** Das Zuglimit kommt über Signal `T` und ist 0 oder 1.

- Item: Menge auf Bändern und in Kisten, geteilt durch die Stapelgröße (Selector Combinator), geteilt durch 20
  (Waggon-Slots), gedeckelt auf 1. Ein Zug kommt also erst, wenn eine volle Ladung bereitliegt.
- Fluid: Tankinhalt geteilt durch 25.000 (Waggongröße), gedeckelt auf 1.
- Die Schaltung erkennt das Item selbst. **Sie muss je Item nicht angepasst werden.**

Die Priorität ist fast immer Standard (748 von 838 Haltestellen auf 50).

### 1.4 Züge

- Alle 495 Züge bestehen aus **1 Lok + 1 Waggon** (360 Cargo, 135 Fluid).
- Es gibt eine Zuggruppe je Ware, benannt nach dem Tag, z. B. `[item=stone]`.
- 421 Züge haben denselben Fahrplan: Lieferstation bis „voll“, Abnahmestation bis „leer“.
- 180 der 192 Gruppen haben dieselben zwei Interrupts: Tanken bei weniger als 45 `raw-fiber`, und Warten im Depot
  `[virtual-signal=signal-hourglass]`.
- Faustregel des Benutzers, aus den Daten abgeleitet: **ein Zug je Abnahmestation**. Das trifft bei 129 von 170 Waren
  exakt zu, bei weiteren 22 ist es ein Zug mehr.
- Lieferstationen ohne Abnehmer haben fast nie einen Zug (4 von 58 Waren).

### 1.5 Strom und Roboports

- `medium-electric-pole` (Reichweite 9, Versorgung 3,5) entlang der Gleise und in jedem Modul.
- Roboports (`py-roboport-mk01` oder `py-ze`) stehen am Ring, z. B. bei (125,5 | 19,5) und (55,5 | 125,5).
- Die freien Zellen (2,-9), (3,-9) und (6,-9) liegen im Baubereich des großen Roboternetzes, **ihre Mitte aber nicht**.
  Ein Blueprint braucht deshalb einen eigenen Roboport, sonst bleibt der obere Teil liegen.

### 1.6 Immer gleich oder vom Item abhängig

| Immer gleich | Hängt vom Item ab |
|---|---|
| Zellgröße, Raster, Gleisring | Anzahl der Stationen (Zutaten + Produkte) |
| Schleife, Kurven, Anbindung, Signale | Art je Station: Item oder Fluid |
| Reihenfolge und Abstände der Stationen | Stationsname, **mit Ausnahmen** (siehe unten) |
| Inserter, Pumpen, Tanks, Puffer | Waggontyp und Zuggruppe |
| Schaltung und Zuglimit-Logik | Zuglimit 1 oder 2, doppelte Station bei hohem Bedarf (Stone Wool: 2 × Stone) |
| Zug 1+1, Fahrplanmuster, Interrupts | Gesamter Maschinenbereich |

**Achtung bei Namen:** 39 der 407 Abnahmestationen weichen vom Standard ab. Beispiel `steel-plate`: Alle 4 Züge der
Gruppe fahren `[recipe=steel-from-barrels][virtual-signal=signal-output]` an, auch im Retrovirus-Block. Eine Station
mit dem Standardnamen bekäme nie einen Zug. Der Name muss aus den vorhandenen Fahrplänen kommen.

### 1.7 Vorhandene Blueprints des Benutzers

Im Save liegt ein Buch „Trains“ mit genau diesen Bausteinen: Gleisring, Schleifenanschluss und parametrisierte
Stationen (`[item=parameter-0]…`), dazu ein Zug mit Gruppe und Fahrplan. Stufe 1 automatisiert also einen
bestehenden Handgriff: alle Parameter auf einmal füllen und die Module richtig stapeln.

---

## 2. Können Blueprint-Strings Züge enthalten?

Ja. Laut API-Doku und Export aus dem Spiel stehen im String Fahrplan, Gruppe, Interrupts, Kupplung und
Treibstoff-Anforderung. Auf der Kopie geprüft:

| Frage | Ergebnis |
|---|---|
| Kommt alles beim Import an? | Ja, `import_stack` = 0, je Lok Gruppe, 2 Fahrplaneinträge, 2 Interrupts |
| Was passiert, wenn die Gruppe schon existiert? | Der **vorhandene** Fahrplan gewinnt. Ein abweichender Fahrplan im Blueprint änderte weder die alten Züge noch blieb er am neuen Zug. |
| Bauen Roboter die Züge? | Ja, komplett mit Kupplung |
| Fahren sie selbst los? | Ja, sobald die Treibstoff-Anforderung **voll** erfüllt ist. Vorher stehen sie auf manuell. Deshalb wenig Treibstoff anfordern (Benutzer: 20, Prototyp: 50). |

**Stolperfalle im Format:** Im String stehen `schedules`, `stock_connections` und `wires` auf oberster Ebene des
Blueprints. Die Runtime-API zeigt Fahrplan und Kupplung dagegen an der einzelnen Entity.

### Encoder im Server oder Export über den Mod?

| | Encoder im C#-Server | Export über den Mod |
|---|---|---|
| Aufwand | Klein: `0` + Base64 + zlib + JSON, alles in .NET enthalten | Entities in Lua zusammensetzen, Antwort über Datei oder RCON |
| Spiel muss laufen | Nein | Ja |
| Testbar ohne Spiel | Ja | Nein |
| Belastet das Spiel | Nein | Ja |
| Prüfung durch das Spiel | Fehlt, einmalig per Headless-Test nachholen | Eingebaut |

**Empfehlung: Encoder im Server.** Der Beweis-String entstand auf genau diesem Weg (als Python-Skript).

---

## 3. Stufe 1: Stationen und Züge

### 3.1 Beweis

Beispiel `gearbox-mk01`: 4 Items + 1 Fluid, alle Zutaten am Zug, Produkt noch nicht, Zutat von `mechanical-parts-01`.
Die Module wurden aus den 30 Vollblöcken als gemeinsame Schnittmenge gewonnen. Bei der Item-Lieferung stehen
139 der 142 übernommenen Entities in allen 31 Stationen an derselben Stelle.

| Prüfung | Ergebnis |
|---|---|
| Import | Fehlerfrei, 640 Entities, 6 Stationen, 6 Loks, 6 Waggons, 8.853 Zeichen |
| Einrasten | Rastet unabhängig vom Klickpunkt richtig in der Zelle ein |
| Bau per Skript | Keine Ghosts übrig, ein gemeinsames Stromnetz, kein Inserter und keine Pumpe ohne Anschluss |
| Bau per Roboter | Vollständig gebaut, inklusive Züge (Material und Roboter lagen für den Test in der Nähe) |
| Fahrt | `fish-oil`-Zug: hingefahren, 25.000 geladen, im neuen Block entladen, wieder losgefahren. Vier Item-Züge fuhren zur Lieferstation und luden. |
| Lieferschaltung | Limit 0 bei leerem Puffer, 1 nach Befüllen der Kisten, Zug belädt |
| Gegenprobe mit echten Blöcken | Retrovirus 709 von 713, Stone Wool 541 von 543, Methanol 372 von 373 generierte Entities deckungsgleich, Stationsnamen und Positionen überall richtig |

Die Gegenprobe ist nicht völlig unabhängig, weil die drei Blöcke auch in die Vorlagen eingeflossen sind.

### 3.2 Einschränkungen und Risiken

1. **Falscher Stationsname** (siehe 1.6). Größtes Risiko, weil der Block fertig aussieht und trotzdem nichts ankommt.
2. **Zug ohne Ziel.** Gibt es noch keinen Abnehmer für das Produkt, hat ein Produktzug keinen Zielbahnhof. Er sollte dann
   weggelassen werden. Der Beweis-String enthält ihn trotzdem, um die Lieferstation zu testen.
3. **Veraltete Vorlagen.** Ältere Blueprints im Buch nennen noch `raw-coal` als Treibstoff, heute ist es `raw-fiber`.
   Treibstoff und Interrupts sollten aus den vorhandenen Zuggruppen gelesen werden.
4. **Gelände.** Bäume reißt der Modus „erzwungen“ mit ab. Wasser braucht Landfill, einige Zellen im Norden sind im
   Innenbereich komplett Wasser. Der Blueprint kennt das Gelände nicht.
5. **Stationszahl.** Bis 10 Stationen sind im Save belegt, rechnerisch passen 11. Von 154 Rezepten der
   chemical-science-pack-Kette haben 150 höchstens 10 Zutaten und Produkte. Zu groß sind `advanced-circuit`,
   `small-parts-02`, `mosfet` und `chemical-science-pack` selbst.
6. **Gleisring wird vorausgesetzt.** Halbblöcke bräuchten eigene Vorlagen, das Verfahren wäre dasselbe.

### 3.3 Benötigte Daten

| Quelle | Daten | Vorhanden? |
|---|---|---|
| Planner | Rezept mit Zutaten (Name, Typ) | Ja, `BuildVariant.Ingredients` |
| Planner | **Alle** Produkte des Rezepts, auch Nebenprodukte | In `prototypes.json`, muss durchgereicht werden |
| Planner | Benötigte Rate, für doppelte Stationen und Zuglimit 2 | Rate ja, Regel fehlt |
| Mod | Stationsnamen und Anzahl | Ja, Job `stations` |
| Mod | **Zuggruppen**: Name, Fahrplan, Interrupts, Waggontyp, Anzahl | **Nein.** Job `trains` meldet nur Problemzüge und Zähler. |
| Mod | Freie Zellen mit Wasser und Bebauung | Nein, optional |
| Vorlage | Stationsmodule und Anbindung als JSON | Prototyp vorhanden, siehe 6 |

### 3.4 Arbeitspakete

| Nr. | Paket | Größe |
|---|---|---|
| 1 | Vorlagen: 4 Module + Anbindung als JSON-Ressource, bereinigt und versioniert | mittel |
| 2 | Encoder und Decoder in C#, mit Test, der einen echten Export hin und zurück wandelt | klein |
| 3 | Mod: Job für Zuggruppen (selten, z. B. alle paar Minuten) | klein |
| 4 | Block-Builder: Stapelregel, Namenswahl aus Fahrplänen, Züge, Stromverbindung | mittel |
| 5 | API und Knopf in der Bauliste: String kopieren, Optionen für Züge | klein |
| 6 | Prüfskript: Import und Bau auf einer Save-Kopie, zum Wiederholen nach Spielupdates | klein |

Pakete 1 und 2 sind unabhängig vom Rest. Paket 4 braucht 1 bis 3.

---

## 4. Stufe 2: gerechneter Block

### 4.1 Einschätzung

Allgemein ist das nicht realistisch. In den 30 Vollblöcken (einer davon ohne Produktionsmaschinen) reicht die Spanne
von 2 bis 68 Maschinen, mit bis zu 5 verschiedenen Rezepten, Nebenprodukt-Entsorgung (Sinkhole, Burner, Gas Vent), Vorstufen im Block und Gebäuden von
5×5 bis 22×22 Tiles. Immerhin: 19 der 30 Blöcke fahren genau ein Rezept, 23 haben höchstens 16 Maschinen.

### 4.2 Realistischer Teilumfang

Ein **festes Reihenlayout** rechts der Stationsschleife, nur für Rezepte mit:

- genau einem Produkt,
- höchstens 4 festen Zutaten (2 Bänder, je Spur eine Zutat),
- höchstens 1 Fluid-Zutat,
- einem Gebäude bis 9 × 9 Tiles.

| Rezepte der chemical-science-pack-Kette (154) | Anzahl |
|---|---|
| Erfüllen alle vier Bedingungen | 56 (36 %) |
| Mit bis zu 8 festen Zutaten (3 bis 4 Bänder) | 67 (44 %) |
| Mit 2 Fluiden, bis 4 festen Zutaten und Gebäuden bis 13 × 13 | 89 (58 %) |
| Mehrere Produkte, brauchen Entsorgung oder Überlauf | 36 (23 %) |

Gerechnet mit einer eigenen Zerlegung und jeweils dem kleinsten passenden Gebäude. Mit den Rezepten, die im Planner
gewählt sind, verschieben sich die Zahlen.

Beispiele aus der ersten Gruppe: `gearbox-mk01`, `resistor1`, `capacitor1`, `bolts`, `belt`, `iron-stick`, `silicon`,
`niobium-plate`, `melamine-resin`, `optical-fiber`.

### 4.3 Zusätzlich nötige Daten

Der Export in `prototypes.json` nennt je Gebäude Kategorien, Tempo und Modulplätze. Es fehlen:

- Grundfläche in Tiles,
- Fluidanschlüsse mit Position und Richtung,
- Stromverbrauch,
- Inserter-Tempo, Bandtempo und Reichweite der unterirdischen Bänder und Rohre.

Alles davon ist über die Runtime-API lesbar (Grundfläche und Fluidanschlüsse wurden so ausgelesen).

### 4.4 Größte Risiken

1. **Fluidanschlüsse** liegen bei jedem Gebäude anders und oft dort, wo die Bänder laufen sollen.
2. **Durchsatz:** Ein gelbes Band schafft 15 Items/s, schnellere Bänder sind nicht erforscht. Darüber braucht es mehr
   Stationen und Bänder, das feste Layout passt dann nicht mehr.
3. **Module:** Manche Gebäude erreichen ihr Tempo erst mit Modulen. Die Maschinenzahl ist sonst viel zu hoch.
4. **Still falsche Ergebnisse:** Ein Block kann richtig aussehen und trotzdem verhungern oder verstopfen. Jede Vorlage
   muss im Headless-Spiel laufen und die Rate gemessen werden.

### 4.5 Vorschlag

Nach Stufe 1 ein Versuch mit einem Item, z. B. `stone-wool`: Block erzeugen, auf der Kopie bauen, Ausstoß messen und mit
dem echten Block vergleichen. Erst danach über den Ausbau entscheiden. Ein nützlicher Zwischenschritt ist ein Block mit
Stationen und **einer** korrekt gesetzten Maschine samt Rezept, den Rest baut der Benutzer.

---

## 5. Stufe 3 (umgesetzt, siehe Abschnitt 10): mehrere Zellen

- Kicalk belegt mit 72 Plantagen 92 × 155 Tiles, also mehr als eine Zelle. Die obere Zelle hat keine Station.
- Das Quergleis zwischen den beiden Zellen fehlt. Im geprüften Kernfeld ist das an 8 von 50 Zellgrenzen so.
- Voraussetzung wäre eine Stufe 2, die Flächen über Zellgrenzen plant und Gleisringe zusammenlegt.

---

## 6. Dateien und Prüfumfang

Der Prototyp liegt außerhalb des Repos unter `C:\Data\fdash-blueprint-prototyp`. Von dort erzeugt `lua\gen.py`
den Beweis-String identisch neu (Aufruf aus diesem Ordner).

| Datei | Inhalt |
|---|---|
| `gearbox-mk01.blueprint.txt` | Beweis-String, im Spiel importierbar |
| `lua\gen.py` | Generator-Prototyp |
| `lua\mktpl.py` | Gewinnt die Vorlagen aus den echten Blöcken |
| `out\templates.json` | Vorlagen: 4 Module + Anbindung |
| `out\retrovirus.png` u. a. | Gezeichnete Blöcke |

**Geprüft:** alles in 1, 2 und 3.1, auf der Save-Kopie.

**Annahme, nicht geprüft:**

- Entladen von Item-Zügen im neuen Block (nur das Fluid wurde bis zum Ende beobachtet).
- Verhalten der Signale bei dichtem Verkehr über längere Zeit.
- 11 Stationen in einem Block.
- Gesamte Stufe 2, dafür gibt es keinen Prototyp.
- Encoder in C#, bisher nur in Python.

---

## 7. Offene Fragen an den Benutzer

1. **Züge:** Soll jeder Block einen Zug je Zutat mitbringen, oder nur Stationen, und du nimmst Züge aus dem
   `New[…]`-Vorrat?
2. **Produktzug:** Weglassen, solange niemand das Produkt abnimmt? (Empfehlung: ja)
3. **Doppelte Stationen:** Ab welchem Bedarf baust du zwei Stationen für dieselbe Zutat, wie bei Stone Wool? Und wann
   Zuglimit 2? (Limit umgesetzt: je Ware 1 oder 2 Züge wählbar, das Zuglimit ist gleich hoch. Der zweite wartet hinter dem
   ersten vor dessen Signal, Lage an wartenden Zügen im Save gemessen. 46 von 300 Abnahmestationen haben Limit 2.)
4. **Halbblöcke:** Reicht für den Anfang der Vollblock, oder sollen die Halbblöcke gleich mit?
5. **Gleisring:** Liegt der Ring immer schon, oder soll er wahlweise mit in den Blueprint?
6. **Stufe 2:** Wäre ein Generator für etwa ein Drittel der Items nützlich genug, oder reichen Stationen plus eine
   gesetzte Maschine?
7. **Projekt „pY“:** Im Save liegt ein Buch „AI“ mit dem Hinweis auf ein eigenes Projekt samt `AGENTS.md`. Gibt es dort
   schon einen Blueprint-Generator, den wir mitbenutzen sollten? Ich habe dort nicht nachgesehen.

---

## 8. Umsetzung von Stufe 1

**Entschieden:**

- Züge kommen nur an Abnahmestationen (`signal-output`), nie an Lieferstationen (`signal-input`). Der Haken
  „Züge mitnehmen“ lässt sie ganz weg.
- Ohne Lieferstation im Netz bekommt auch eine Abnahmestation keinen Zug.
- Der Stationsname kommt aus den Fahrplänen der vorhandenen Züge. Gibt es mehrere, gewinnt der Standardname mit
  Zügen, sonst der meistbefahrene. Im Fenster lässt er sich umstellen.
- Nur Vollblöcke, der Gleisring muss liegen, höchstens 10 Stationen.

**Weg ins Spiel:** String kopieren, in die Hand eines Spielers oder in die Blueprint-Bibliothek („Game blueprints“).
Ein Mod kann dort keine Einträge anlegen, vorhandene aber überschreiben. Deshalb muss einmal ein beliebiger Blueprint
namens „Dashboard“ dort liegen. Andere Einträge bleiben unberührt.

**Auf der Save-Kopie geprüft:**

| Prüfung | Ergebnis |
|---|---|
| 48 verschiedene Blockformen mit 1 bis 10 Stationen aus der Bauliste | Import fehlerfrei, vollständig gebaut, ein Stromnetz mit Anschluss an den Ring, jede Station für Züge erreichbar |
| Abladen in einem neuen Block | 1 Fluid-Zug und 4 Item-Züge kommen voll an und fahren leer ab |
| Beladen in einem neuen Block | Zuglimit 0 bei leerem Puffer, 1 mit Ware; Fluid-Zug fährt mit 25.000 ab, Item-Zug wird beladen |
| Bibliothek | Eintrag „Dashboard“ wird ersetzt, alle anderen Einträge unverändert |

**Nicht geprüft:** dichter Verkehr über längere Zeit und die Übergabe in die Hand an einen verbundenen Spieler
(nur mit nachgestelltem Spieler).

---

## 9. Umsetzung von Stufe 2

Haken „Maschinen einplanen“ im Blueprint-Fenster. Eingabe: Rezept, Zahl der Maschinen, Gebäude (vorgeschlagen wird das
kleinste baubare), je Nebenprodukt die Behandlung. Ergebnis: ein vollständiger Block oder ein Grund, warum es nicht
geht, samt der größten Zahl an Maschinen, die noch passt.

**Aufbau eines Blocks**

- Stationen wie in Stufe 1. Mengen über 14,4 Items/s (12 Inserter) bekommen eine zweite Station.
- Rechts davon Maschinenreihen, die am rechten Rand beginnen und nach links wachsen. Links bleibt Platz: erst wenige
  Maschinen bauen, später verlängern.
- Je Reihe bis zu vier Belts, also zwei je Seite. Den äußeren bedienen lange Inserter. Ein Belt trägt eine Ware oder je
  Spur eine.
- Fluide laufen in unterirdischen Rohren. Benachbarte Maschinen bekommen einen Abstand, wenn sich sonst Anschlüsse
  verschiedener Fluide berühren würden.
- Verbrenner bekommen eine Brennstoff-Station. Gewählt wird, was das Netz liefert, sonst Holz.
- Reicht der Platz für Inserter nicht, probiert der Planer andere baubare Gebäude, danach eine geringere Auslastung.
  Das Fenster zeigt sie an.

**Nebenprodukte**

| Art | Verhalten |
|---|---|
| Zug (Standard) | Eigene Lieferstation. Ist sie voll, stehen die Maschinen. |
| Überlauf | Lieferstation, nur der Überschuss geht in Burner, Gas Vent oder Sinkhole. |
| Abfluss | Keine Station, alles wird vernichtet. Standard für die Asche der Verbrenner. |

Burner stehen immer paarweise und räumen sich gegenseitig die Asche aus, wie im Save. Ihr Holz entsteht vor Ort aus
`log` aus einer Requester-Kiste. 553 Items lassen sich nicht verbrennen (Brennstoffe, volle Fässer), dort gibt es nur
den Zug.

**Grenzen**

- Eine Zelle (mehr mit Stufe 3), ein Rezept, höchstens 10 Stationen, gelbe Belts.
- Höchstens vier Belts je Reihe. Zu viele feste Waren sind der häufigste Grund für „geht nicht“
  (Science-Packs, `advanced-circuit`, `mechanical-parts-01`).
- Eine feste Zutat, die im Block selbst entsteht, geht erst mit Stufe 3. Für ein Fluid endet sonst ein offenes Rohr
  am Blockrand.
- Keine Gebäude mit Wärmeanschluss oder besonderen Rohren.
- Mehr Fluid, als die Pumpe einer Station schafft (12.000/s), lehnt der Planer ab.

**Geprüft**

Alle Blöcke wurden in Testinstanzen (Factorio 2.1.28, dieselben Mods, Forschungsstand des Saves) aus dem String gebaut.
Die Waggons an den echten Stationsmodulen füllt und leert ein Skript. Gemessen wurden Laufzeit jeder Maschine,
Ausstoß an der Lieferstation, Strom und falsche Waren auf Belts und in Rohren.

| Prüfung | Ergebnis |
|---|---|
| 417 Aufträge aus Rezepten des Saves mit 4 bis 14 Maschinen | 364 gehen auf, 53 mit Grund abgelehnt |
| 420 zufällige Rezepte | 213 gehen auf. Häufigster Grund für „geht nicht“: zu viele feste Waren (138) |
| Alle 751 erzeugten Blöcke ohne Spiel | keine Überlappung, kein falsch gepaarter Tunnel |
| Im Spiel: 234 Blöcke mit 4 und 8 Maschinen | auf Soll, einer knapp darunter |
| Im Spiel: 116 Blöcke mit Überlauf oder Abfluss | auf Soll, einer knapp darunter (`sb-pulp-02`, 149 statt 160/min); Überschuss wird erst bei voller Station vernichtet |
| Im Spiel: rund 250 zufällige Rezepte | nach Korrekturen auf Soll, bis auf die Fälle unten |
| Save-Kopie mit echten Zügen: `stone-wool`, `sand-washing`, `fungal-substrate-02` | Zutaten kommen an, alle Maschinen arbeiten |

Die Spieltests haben mehrere Fehler gezeigt, die jetzt behoben sind: eingebauter Tempoabzug der Tier- und
Pflanzengebäude, Module, die ein bestimmtes Rezept nicht annimmt, und zu wenige Inserter an vollen Ausgabe-Belts.

**Nicht abschließend geprüft**

- Produkte, die seltener als einmal je Testlauf fallen (`plutonium-shuffle-1`, `cottongut-mk02`): Die Maschinen laufen,
  der Inserter für das seltene Produkt hatte im Test aber nichts zu tun.
- Dichter Zugverkehr über längere Zeit. Mit echten Zügen liefen nur die drei Blöcke oben.

---

## 10. Umsetzung von Stufe 3

Im Blueprint-Fenster gibt es zusätzlich „so viele wie möglich“ und die Blockgröße (1×1, 1×2, 2×1, 2×2 Zellen). Bei
mehreren Zellen müssen die Gleise zwischen ihnen vorher weg. Die Stationen liegen in der Zelle links unten.

**Dichte Anordnung**

- Reihen Rücken an Rücken, jede zweite gespiegelt. Zwei Reihen teilen sich den Gang dazwischen samt Belts und Rohren.
- Gleiche Gänge werden nur einmal gerechnet, deshalb dauert auch ein Block mit einigen Hundert Maschinen nur Sekunden.
- Eine senkrechte Sammelstraße verbindet die Gänge mit den Stationen. Rechts und links davon stehen Reihen.
- Die Suche läuft für mehrere Maschinenzahlen zugleich. Kleine Ziele bringen schnell ein Ergebnis, von dort tastet sie
  sich nach oben. Obergrenze: 10 s für eine Zelle, 25 s für mehrere, 40 s mit eigenen Anlagen.
- Reicht die einfache Anordnung aus Stufe 2 für die gewünschte Zahl, bleibt es bei ihr: Sie lässt sich leichter
  verlängern.

**Zutaten aus dem Block**

Je Zutat: Zug, im Block herstellen oder (Fluid) offenes Rohr. „Im Block“ gibt es, wenn höchstens vier Schritte ohne
weitere Zutaten von außen auskommen und alles erforscht ist:

- Wasser, Druckwasser, Druckluft und Vakuum aus Pumpen,
- Ketten wie Schlamm aus Erde und Wasser,
- Zutaten aus dem Produkt selbst, etwa Setzlinge aus Schwamm.

Eine Anlage für ein Item hat nur einen Belt. Braucht der Block mehr, stellt er mehrere auf, und jede versorgt ihre eigenen
Reihen. Bei Sand aus Erde und Wasser passen so 8 statt 2 Washer in eine Zelle. Ein Erd-Extraktor macht 2/s, das schafft
kein einfacher Inserter: Dort steht ein schneller, oder es sind zwei einfache. Eine Rückkopplung bleibt bei einer Anlage.

Bei so einer Rückkopplung fährt der Belt mit der knappen Zutat als eine Schlange durch alle Gänge. Mit Splittern bekam
im Test ein Teil der Maschinen nie etwas ab. Zum Anfahren liegt in den Maschinen der Rückkopplung eine Bestellung
über ein paar Stück vom Produkt, die Bauroboter bringen sie wie Module.

**Mehr als sechs feste Zutaten**

An eine Reihe passen vier Belts. Einer gehört dem Produkt, auf den anderen haben mit einer Ware je Spur sechs Zutaten
Platz. Hat ein Rezept mehr, fahren sie gemischt im Kreis:

- Neben den Stationen führt der Ring als gerades Stück nach unten. Jede Zutat fährt dort von der Seite auf, die Hälfte
  von links, die andere von rechts; so tragen beide Spuren gleich viel.
- Das letzte Tile jeder Auffahrt sperrt per Schaltung. Es zählt nur, was auf den acht Belts direkt dahinter liegt. Die
  erste Fassung zählte den ganzen Ring: Dann lag jede Ware als ein Klumpen da und kam nur einmal je Runde vorbei.
- Mengenstarke Zutaten bekommen eigene Inserter mit Filter. Sonst steht einer mit einer Ware da, die gerade nicht
  hineinpasst, während die andere fehlt.
- Ein Ring trägt rund 8 Items/s. Brauchen die Maschinen mehr, gibt es mehrere nebeneinander. Die ein oder zwei
  mengenstärksten Zutaten fahren wenn möglich auf einem eigenen Belt.
- Grenzen: höchstens zwei feste Produkte, elf Stationen in einer Zelle und 16 in einem hohen Block. Sehr schnelle
  Rezepte wie `small-parts-02` (48 Items/s je Maschine) gehen nicht.

**Dazu**

- Lampen neben den Masten, ganz am Ende des Blueprints, und nur wo Platz ist.
- Treibstoff und Menge je Lok sind einmal für alle Blueprints einstellbar. Ohne Angabe gilt, womit die Züge schon fahren.
- An jeder Lieferstation (`signal-input`) steht links neben der Haltestelle über dem Signal eine grüne Lampe. Sie leuchtet
  bei `T > 0`, also sobald eine volle Ladung bereitliegt und ein Zug kommen darf. Übernommen aus dem Save, dort haben sie
  59 Stationen genauso. Auf der Save-Kopie geprüft, je eine Item- und eine Fluid-Station: leer aus, voll an.
- Die letzte Auswahl gilt je Ware und Oberfläche beim nächsten Blueprint wieder: Herkunft, Nebenprodukt, Stationsname und
  (ohne Maschinen) das Häkchen. Der Server speichert sie. Geht sie in einem Block nicht, etwa weil die Temperatur nicht
  passt, gilt dort die übliche Vorauswahl. Wer eine Ware als on-site markiert oder die Markierung entfernt, löscht damit
  ihre gemerkte Herkunft.

**Ergebnis**, je so viele Maschinen wie möglich:

| Rezept | 1×1 | 1×2 | 2×1 | 2×2 |
|---|---|---|---|---|
| `seaweed-1`, Module `seaweed-mk02`, Wasser aus eigenen Pumpen | 41 | 100 | 96 | 216 |
| `sea-sponge-1`, Setzlinge aus dem Block | 38 | 105 | 109 | 281 |
| `chemical-science-pack`, neun feste Zutaten | 7 | 97 | 102 | 237 |
| `trits`, sieben feste Zutaten | 6 | 78 | 67 | 229 |
| `electronic-circuit`, sieben feste Zutaten | 8 | 10 | 9 | 12 |

Zum Vergleich: Der Schwamm-Block im Save hat 72 Kulturen auf 1×2 Zellen. Bei großen Blöcken entscheidet oft die
Zeitgrenze, auf einem langsameren Rechner kommen ein paar Maschinen weniger heraus.

Nicht berücksichtigt sind die TURD-Entscheidungen von Pyanodons. Das Spiel wendet sie über ein verstecktes Beacon an, der
Mod exportiert sie nicht. Im Save laufen die `creature-chamber` deshalb 10 % langsamer als im Dialog angegeben.

## 11. Teilausbau, nur Stationen, Meldungen

- **Teilausbau:** Die Suche läuft unter einem Zeitlimit und findet nicht jedes Mal dieselbe Anordnung. Deshalb entstehen
  erster Ausbau und Vollausbau aus derselben Lösung, und der Vollausbau wird gespeichert, sobald der erste kopiert oder
  gesendet ist (Tabelle `saved_blueprints`, Art `expansion`). Weggelassen werden Maschinen samt ihren Insertern, sonst
  legten die Inserter Ware auf den Boden. Gesetzt wird immer ab dem Hauptstrang, weil manche Fluide durch die Maschinen
  hindurch zur nächsten fließen. Eigene Anlagen für Zutaten schrumpfen mit, außer verschiedene Anlagen speisen
  verschiedene Reihen. Der Vollausbau bringt keine Züge mit, sonst kämen sie doppelt.
- **Nur Stationen:** Die Zahl der Haltestellen richtet sich nach der Zahl der Maschinen, samt Brennstoff und Asche. Alles
  kommt und geht mit dem Zug.
- **Meldungen:** Art `report` in derselben Tabelle, mit Anfrage, den wirklich benutzten Einstellungen (auch der gemerkten
  Auswahl) und dem Ergebnis. Lesen mit dem MCP-Tool `get_blueprint_reports`, nachrechnen mit
  `POST /api/supply-chain/blueprint/saved/{id}/replan`.

## 12. Ganze Ketten in einem Block

Seit 28.12.2026 baut der Generator auch mehrere Rezepte hintereinander, vom Rohstoff bis zum Ziel. Im Blueprint-Fenster
steht dafür neben dem Rezept die Auswahl „ganze Kette ab …“, dazu die Menge je Minute oder „so viel wie möglich“.
Code: `ChainPlan.cs` (Rezepte und Mengen), `Layout/ChainLayouter.cs` (Anordnung), `StationBlockPlanner.Chain.cs`.

**Rezepte**

- Je Zwischenware ein Rezept, das ergiebigste unter den erforschten. Neue Forschung ändert den Block von allein.
- Rückläufe wie `ti-rejects` rechnet er mit ein: Der Ausschuss geht zurück in die Kette und zählt zum Ziel.
- Zur Auswahl stehen nur Rohstoffe, von denen aus mindestens zwei Schritte zum Ziel führen.

**Aufbau: ein Ringband je Linie**

- Der Belt fährt zwischen zwei Maschinenreihen hin und unter der unteren zurück. Jede Maschine nimmt ihre Zutat herunter
  und legt ihre Produkte wieder auf. Splitter mit Filter holen am rechten Ende heraus, was fertig ist.
- Eine Linie nimmt höchstens 6,75 Rohstoff/s auf (45 % eines gelben Belts). Eine Station schafft rund 13,4/s, das sind
  zwei Linien.
- Nebenprodukte, die im Netz schon fahren, bekommen eine Station, der Überschuss wird verbrannt. Alles andere und alles
  unter 5 % der Menge wird verbrannt. Reicht der Platz für die Stationen nicht, wird jedes Nebenprodukt verbrannt.
  Im Fenster lässt sich das je Ware ändern.

**Gegen Verstopfung**

Vor der Auffahrt des Rohstoffs liegen drei Belts mit je einer Bedingung:

1. höchstens 75 % des Rings belegt, alles zusammengezählt,
2. höchstens 35 % davon Rohstoff,
3. ein Takt von 120 Ticks, der nur so viel durchlässt, wie die Maschinen brauchen.

Der Takt ist entscheidend. Ohne ihn fuhr das Erz als dichter Pulk auf: Daneben konnte keine Maschine ablegen, danach
fehlte es bis zur nächsten Runde. Der Antimon-Block kam so auf 36 %, mit Takt auf 99 %. Weitere Zutaten von außen, etwa
Kalkstein, haben ihren eigenen Takt und ihre eigene Grenze.

**Gemessen** in einer eigenen Factorio-Instanz, 10 Minuten nach einer Stunde Dauerbetrieb:

| Kette | Maschinen | geplant/min | gemessen |
|---|---|---|---|
| `antimonium-ore` → `sb-grade-04` | 38 | 589 | 99 % |
| `copper-ore` → `grade-4-copper` | 42 | 173 | 104 % |
| `iron-ore` → `unslimed-iron`, Wasser aus eigenen Pumpen | 34 | 42,9 | 102 % |
| `ore-titanium` → `titanium-plate`, Rezepte vom 28.12.2026 | 30 | 154 | 103 % |
| `ore-titanium` → `titanium-plate`, mit `titanium-mk02` | 19 | 293 | 99 % |
| `ore-titanium` → `molten-titanium`, mit `titanium-mk02` | 23 | 2128 | 93 % (ohne Dauerbetrieb) |

Störungen:

- **Ziel 20 Minuten voll** (alle sechs): Der Block bleibt stehen und läuft nach dem Freigeben in ein bis zwei Minuten
  wieder an.
- **Nebenprodukt 20 Minuten nicht abgeholt** (die ersten vier, `tailings` aus dem Eisen-Block auch als Station): Kein
  Einfluss auf das Ziel, der Überschuss wird vernichtet.
- **15 Minuten kein Erz** (alle sechs): Danach fünf bis acht Minuten bis zur vollen Menge. Der Titan-Block mit
  `titanium-mk02` kam dabei nicht zum Stillstand, er zehrte von seinen Vorräten.

**Grenzen**

- Züge fuhren im Test nicht, Waggons wurden per Skript gefüllt und geleert.
- `antimonium-ore` und `ore-titanium` haben am 28.12.2026 noch keine Lieferstation, für Titan mit `titanium-mk02` fehlen
  auch `mibc` und `limestone`.
- Eine fremde Ware auf dem Ring kommt nie wieder herunter.
- Der Knopf „Testen“ und der Teilausbau gelten nicht für Ketten.
- Ketten mit mehreren festen Zutaten von außen bleiben zurück: `coal` → `coal-gas` (dazu `copper-plate` und `raw-coal`)
  schafft in 1×1 nur 31 %, in 1×2 75 % und in 2×1 35 bis 59 % der geplanten Menge. Die Zutaten stauen sich auf dem Ring.

**Mehrere Zellen**

Auch Ketten gehen in 1×2, 2×1 und 2×2 Zellen. Der Generator verteilt die Menge dann auf bis zu sechs Linien. Die liegen
über den Stationen, in einem breiten Block bis zum rechten Rand oder ganz in der rechten Zelle über deren volle Höhe.
Bei „so viel wie möglich“ sucht er die größte Menge durch Halbieren in Schritten von 5 %.

Die Grenze bleibt eine einzige Rohstoff-Station (rund 13,4/s). Von 88 Ketten wurden 63 gerechnet, 47 davon lasten sie schon
in einer Zelle aus und haben von mehr Platz nichts. Gewinn gibt es bei Ketten mit vielen Maschinen:

| Kette | 1×1 | 1×2 | 2×1 | 2×2 |
|---|---|---|---|---|
| `ore-tin` → `phytoplankton` | 13 % | 85 % | 95–100 % | 100 % |
| `rare-earth-ore` → `bhoddos-spore` | 28 % | 70 % | 70 % | 65 % |
| `antimonium-ore` → `sb-grade-03` | 50 % | 80 % | 80 % | 80 % |
| `raw-coal` → `ash` | passt nicht | 30 % | 25 % | 30 % |

(Anteil an dem, was die Rohstoff-Station hergibt. Die Suche hat ein Zeitlimit, die Werte schwanken etwas.)

Gemessen im Spiel, Anteil an der geplanten Menge: `phytoplankton` 2×1 103–105 %, nach einer Stunde 107 %, 2×2 103 %;
`bhoddos-spore` 1×2 104 %, 2×1 102 %, nach einer Stunde 102 %; `sb-grade-03` 1×2 89–109 %; `creosote` aus `raw-coal` 1×2 und
2×1 122 %. Bei `phytoplankton`, `bhoddos-spore` (beide 2×1) und `sb-grade-03` war das Ziel 10 Minuten voll und das Erz
10 Minuten weg: Danach kamen wieder mindestens 96 %. Bei `phytoplankton` überbrückten die Vorräte die Erzlücke.

Dabei fiel ein Fehler auf, der auch in 1×1 möglich war: Ein Fluid, das im Block entsteht und zusätzlich mit dem Zug kommt
(`tar`), erreichte nur die erste Linie. Jetzt teilen sich alle Linien ein Rohrnetz.
