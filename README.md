# Comstruct ↔ MetaSonic DMS On-Premise Sync (.NET / C#)

Bidirektionaler On-Premise-Synchronisations-Worker für Windows (`DocumentUploadPoC/`) sowie gebündelte C#-Referenzbeispiele (`examples/`) zur Anbindung von **Comstruct** an das **MetaSonic Scanview DMS** (für **BRZ 7**, **BRZ 8** und **BRZ 365**).

Eine vollständige fachliche Übersicht finden Sie im Comstruct Knowledge-Base-Artikel:
**[BRZ und Metasonic DMS an comstruct anbinden: Rechnungen, Lieferscheine und Stammdaten synchronisieren](https://knowledge.comstruct.com/articles/1464016790-brz-metasonic-x-comstruct-anbindung)**

---

## Funktionsweise des Bidirektionalen Sync-Workers (`DocumentUploadPoC\run.bat`)

1. **Phase 1 — MetaSonic → Comstruct (Rechnungs-Import & Auto-Anlage von Kreditor/Projekt):**
   - Prüft in MetaSonic die neuesten Rechnungen in `METASONIC_DOC_CLASS_ID`, die seit dem letzten gespeicherten Zeitstempel (`lastMetasonicCheckAt` in `.dms-worker-state.json`) erstellt oder aktualisiert wurden.
   - Prüft für jedes MetaSonic-Dokument, ob die Rechnung bereits in Comstruct existiert (`external_id = <MetaSonic-DocumentID>`).
   - Prüft, ob **Lieferant (`creditor_number`)** und **Projekt (`project_number`)** bereits in Comstruct existieren; falls nicht, werden sie automatisch in Comstruct angelegt (`POST /v1/suppliers` bzw. `POST /v1/projects`, mit `documentId` als Fallback).
   - Lädt das Original-Rechnungs-PDF/-TIFF aus MetaSonic herunter und überträgt die Rechnung mit der MetaSonic-`documentId` als `external_id` nach Comstruct (`POST /v1/invoices/custom` bzw. `POST /v1/workflows/trigger`).

2. **Phase 2 — Comstruct → MetaSonic (Rückübertragung geprüfter Rechnungen mit Prüfstempel):**
   - Prüft in Comstruct alle Rechnungen mit gesetzter `external_id` im Status `CHECKED` (`COMSTRUCT_DMS_QUEUE_STATUS`), die seit `lastComstructCheckAt` aktualisiert wurden und noch nicht als verarbeitet (`external_status = SYNCED`) markiert sind.
   - Lädt das geprüfte PDF **inklusive Comstruct-Prüfstempel (`overlay=true`) und Annotationen (`annotations=true`)** herunter.
   - Hängt das gestempelte PDF per `AddItem` als zusätzliches Dokument (`<Originalname>_geprueft_von_comstruct.pdf`) an den MetaSonic-Beleg an.
   - Markiert die Rechnung in Comstruct über `PATCH /v1/invoices/{id}/external-status` (`{"external_status": "SYNCED"}`) als verarbeitet und speichert den Zeitstempel persistent in `.dms-worker-state.json`.

---

## Schnellstart in 3 Schritten

### Schritt 1: `config.env` anlegen

```cmd
cd DocumentUploadPoC
copy config.env.example config.env
notepad config.env
```

Tragen Sie Ihre Zugangsdaten in `DocumentUploadPoC\config.env` ein:

```ini
COMSTRUCT_API_KEY=<ihr_comstruct_api_key>
COMSTRUCT_NEST_URL=https://api.comstruct.com

METASONIC_ENDPOINT=http://<ihr_metasonic_host>:8089/ScanviewWebservice.svc
METASONIC_USER=<ihr_metasonic_user>
METASONIC_PASSWORD=<ihr_passwort>
METASONIC_DB=<ihre_metasonic_db>

METASONIC_DOC_CLASS_ID=<rechnungs_doc_class_id>
```

### Schritt 2: Dokumentenklasse ermitteln & Dry-Run testen (`run.bat`)

Standardmäßig ist der **Dry-Run-Modus (`DMS_WORKER_DRY_RUN=true`)** aktiv, sodass beim ersten Start keine Daten verändert werden:

```cmd
cd DocumentUploadPoC

REM 1. Rechnungs-Dokumentenklasse & verfügbare Qualifizierer-Felder in MetaSonic ermitteln:
find-invoices.bat

REM 2. Bidirektionalen Sync im Dry-Run testen (nur Vorschau):
run.bat --dry-run

REM 3. Produktiven Sync ausführen (oder DMS_WORKER_DRY_RUN=false in config.env setzen):
run.bat worker --live
```

`run.bat` kompiliert das Projekt beim ersten Start automatisch (nutzt MSBuild oder den auf jedem Windows Server vorinstallierten `.NET Framework 4.0 csc.exe`-Compiler).

### Schritt 3: Automatische Ausführung alle 5 Minuten (Windows Aufgabenplanung)

Für den produktiven Betrieb setzen Sie `DMS_WORKER_DRY_RUN=false` in `config.env` und richten eine Aufgabe in der **Windows Aufgabenplanung (`taskschd.msc`)** ein:
- **Trigger:** Täglich → **Wiederholen jede: 5 Minuten** (Dauer: Unbegrenzt)
- **Aktion:** Programm starten → `C:\Pfad\zu\metasonic-on-prem\DocumentUploadPoC\run.bat` (Starten in: `C:\Pfad\zu\metasonic-on-prem\DocumentUploadPoC`)

---

## Projektstruktur

```
metasonic-on-prem/
├── DocumentUploadPoC/                  # Produktiver Bidirektionaler Sync-Worker & DMS-Inspector
│   ├── run.bat                         # Haupt-Startskript (kompiliert bei Bedarf & startet den Worker)
│   ├── find-invoices.bat               # Ermittelt die Rechnungs-DocClass-ID & alle Qualifizierer-Felder
│   ├── build.bat                       # Build-Skript (MSBuild oder Windows .NET 4.0 csc.exe)
│   ├── config.env.example              # Vorlage für config.env
│   ├── Program.cs                      # CLI-Einstiegspunkt (worker, inbound, outbound, find-invoices, ...)
│   ├── DmsUploadWorker.cs              # Bidirektionale Synchronisationslogik + State-Persistenz
│   ├── ComstructApiClient.cs           # HTTP-Client für die Comstruct REST-API
│   ├── DmsEnvironment.cs               # Auslesen von config.env und Umgebungsvariablen
│   ├── MetasonicInspectHelper.cs       # Diagnose- und Inspektionsfunktionen für MetaSonic
│   ├── MetasonicSearchHelper.cs        # WCF-Suchfunktionen
│   ├── MetasonicUploadHelper.cs        # WCF-Upload-, TIFF->PDF- und Qualifizierer-Helfer
│   └── ScanviewWebservice/Reference.cs # Generierter MetaSonic Scanview WCF-Client
├── examples/                           # Gebündelte Code-Beispiele & optionale BRZ-Helfer
│   ├── 01-metasonic-wcf/               # C#-Beispiele für direkte MetaSonic WCF-Aufrufe
│   ├── 02-comstruct-workflow/          # C#-Beispiel für Rechnungs-Upload inkl. Auto-Upsert
│   └── 03-brz-masterdata/              # Optionale BRZ SQL/ODBC- und OData-Stammdaten-Skripte
└── MetasonicFormular.sln               # Visual Studio Solution
```

## Lizenz

Veröffentlicht unter der [MIT-Lizenz](LICENSE).
