# Qualitätsbewertung des CityGML Healers

Diese Tabelle enthält die Ergebnisse des Werkzeugvergleichs zur geometrischen
Heilung von CityGML-LoD2-Gebäudemodellen des Dresdner 3D-Stadtmodells
(Masterarbeit, HTW Dresden, Stand September 2026).

## Verglichene Werkzeuge
- CityGML Healer 0.2.7 (HTW Dresden)
- CityDoctorHealer 3.17.3 (HFT Stuttgart)
- FME-Heilungs-Workspace (FME 2026.1) --> GeometryValidator

## Testebenen
- 14 Referenzgebäude (je ein Tabellenblatt)
- Testkachel 412-5656 (2.416 Gebäude)
- Gesamtes Stadtgebiet Dresden (141.680 Gebäude)

## Validierung
- CityDoctor2 und val3dity mit möglichst identischen Parametern:
  Punkttoleranz 0,00173 m, Planarität (Abstand zur Ebene) 0,00141 m
- val3dity mit `--ignore204`, damit Planarität in beiden Werkzeugen
  nur distanzbasiert geprüft wird

## Tabellenblätter
Ausgangsparameter, Toolvergleich, Stadt Dresden, Kachel, Fazit (für Referenzgebäude & Testkachel)
sowie Haus 1–14.

## Zusätzliche Tabellen 
Validierung CityDoctor (für alle Heilungsverfahren jeweils)
Validierung val3dity (für alle Heilungsverfahren jeweils)
