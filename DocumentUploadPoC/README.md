# Comstruct ↔ MetaSonic DMS Bidirectional Sync Worker

Produktiver Hintergrund-Worker (`run.bat`) und Inspektions-Tool (`find-invoices.bat`) für die bidirektionale Synchronisation zwischen **MetaSonic Scanview DMS** und **Comstruct**.

## Befehle (`run.bat`)

```cmd
REM Bidirektionalen Sync im Dry-Run (Standard) ausführen:
run.bat --dry-run

REM Bidirektionalen Sync produktiv (mit Schreibzugriffen) ausführen:
run.bat worker --live

REM Nur Phase 1 (MetaSonic -> Comstruct) oder Phase 2 (Comstruct -> MetaSonic):
run.bat inbound --live
run.bat outbound --live

REM Rechnungs-Dokumentenklasse & alle verfügbaren Qualifizierer-Felder in MetaSonic finden:
find-invoices.bat

REM Weitere Diagnose-Befehle:
run.bat dms-login
run.bat dms-classes
run.bat dms-inspect <DocID>
run.bat dms-list <DocClassID> export.csv
run.bat dms-sync-projects <DocClassID>
```

## Ablauf des Workers (`DmsUploadWorker.cs`)

### Phase 1: MetaSonic → Comstruct (`RunPhase1MetasonicToComstruct`)
1. Sucht in MetaSonic (`METASONIC_DOC_CLASS_ID`) nach den neuesten Dokumenten (`METASONIC_SCAN_MAX_RESULTS`, Standard `50`), die seit `lastMetasonicCheckAt` (aus `.dms-worker-state.json`) erstellt oder geändert wurden.
2. Prüft in Comstruct (`GET /v1/invoices` & `GET /v1/workflows/status/{external_id}`), ob die Rechnung mit `external_id = <MetaSonic-DocID>` bereits existiert.
3. Stellt sicher, dass **Kreditor** (`creditor_number`, Fallback `DocID`) und **Projekt** (`project_number`, Fallback `DocID`) in Comstruct existieren (`POST /v1/suppliers` & `POST /v1/projects`).
4. Lädt das Original-PDF/-TIFF (`GetItemData`) aus MetaSonic und überträgt die Rechnung mit `external_id = <DocID>` nach Comstruct (`POST /v1/invoices/custom` bzw. `POST /v1/workflows/trigger`).
5. Speichert `lastMetasonicCheckAt` und die importierte `DocID` in `.dms-worker-state.json`.

### Phase 2: Comstruct → MetaSonic (`RunPhase2ComstructToMetasonic`)
1. Ruft alle Rechnungen mit gesetzter `external_id` in Comstruct ab, die den Status `CHECKED` (`COMSTRUCT_DMS_QUEUE_STATUS`) haben, seit `lastComstructCheckAt` aktualisiert wurden und deren `external_status` noch nicht `SYNCED` ist.
2. Lädt das geprüfte PDF inklusive **Comstruct-Prüfstempel (`overlay=true`) und Annotationen (`annotations=true`)** herunter (`GET /v1/invoices/{id}/pdf?annotations=true&overlay=true`).
3. Hängt das gestempelte PDF per `AddItem` als zusätzliches Dokument (`<Originaldateiname>_geprueft_von_comstruct.pdf`) an das MetaSonic-Dokument (`external_id`) an.
4. Setzt `external_status = SYNCED` in Comstruct (`PATCH /v1/invoices/{id}/external-status`) und aktualisiert `lastComstructCheckAt` in `.dms-worker-state.json`.

### Optional: Erstbuchung für BRZ über MetaSonic (`run.bat brz-booking`)
Zusätzlich zum reinen PDF-Sync legt `BrzBookingWorker.cs` für jede geprüfte Comstruct-Rechnung (`CHECKED`) ein **neues Dokument in der MetaSonic-Dokumentenklasse „Buchungen sonstige“** an (`METASONIC_BOOKING_DOC_CLASS_ID` bzw. Namenssuche über `METASONIC_BOOKING_DOC_CLASS_NAME`). Es schreibt **nur nach MetaSonic**; BRZ übernimmt die Buchung von dort.

- Indexfelder werden per Feldbezeichnung zugeordnet (z. B. Betriebsnummer, Rechnungsnummer, Rechnungsdatum, Geschäftsjahr, Monat/Periode, Adressnummer, Kontonummer, Gegenkontonummer, Soll/Haben, Betrag, Netto Rechnungssumme, Steuersatz, Steuerkennzeichen, Kostenstellennummer, Projektnummer, Buchungstext, Währung, Zahlungsbedingungen, Netto fällig am, IBAN). Bei Bedarf überschreiben Sie das mit `BRZ_BOOKING_FIELD_<SCHLÜSSEL>=<QualifierID>`.
- Die Kontierung kommt aus `invoice_accounts` der Comstruct-Rechnung: Zeile 1 geht in die Kopffelder, alle Zeilen gehen in die MetaSonic-Kontierungstabelle (`SaveAccountingTable`), sofern die Klasse eine hat. Die Kostenstelle stammt aus der Dimension „Kostenstelle“/„Cost Center“, sonst aus der Projektnummer.
- Das gestempelte Comstruct-PDF wird angehängt. Der `external_status` in Comstruct bleibt unverändert, der PDF-Sync läuft also unabhängig weiter.
- Jede Rechnung wird höchstens einmal angelegt (`.brz-booking-state.json`). Im Batch-Modus ist `BRZ_BOOKING_UPDATED_AFTER` Pflicht, damit beim ersten Lauf kein Altbestand verbucht wird.

```cmd
REM Vorschau (Dry-Run, Standard): zeigt alle Indexfelder, die geschrieben würden
run.bat brz-booking <ComstructInvoiceId> --dry-run
REM Alle geprüften Rechnungen seit BRZ_BOOKING_UPDATED_AFTER
run.bat brz-booking --dry-run
```
