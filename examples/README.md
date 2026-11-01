# Examples — MetaSonic WCF, Comstruct Workflow & BRZ Master Data

This folder groups standalone reference examples and optional helper scripts separated from the main production sync worker (`DocumentUploadPoC/`):

| Folder | Description |
|---|---|
| **[`01-metasonic-wcf/`](01-metasonic-wcf/)** | Direct MetaSonic Scanview SOAP/WCF examples:<br>• `ReadAndUpdateQualifiersExample.cs` — Read (`GetDocument`) and update (`UpdateDocumentFields`) document qualifiers<br>• `AppendStampedPdfExample.cs` — Append a Comstruct-stamped PDF via `AddItem`<br>• `CreateNewDocumentExample.cs` — Create a new DMS document with qualifiers and PDF via `SaveDocument` |
| **[`02-comstruct-workflow/`](02-comstruct-workflow/)** | Comstruct REST API workflow example:<br>• `TriggerWorkflowExample.cs` — Upsert supplier by `creditor_number` (`POST /v1/suppliers`), ensure project exists (`POST /v1/projects`), and submit an invoice via `POST /v1/invoices/custom` / `POST /v1/workflows/trigger` |
| **[`03-brz-masterdata/`](03-brz-masterdata/)** | Optional BRZ ERP master-data readers (for installations that read directly from the BRZ database or OData instead of MetaSonic):<br>• `BrzMasterDataWorker.cs` — Read-only SQL/ODBC/OLE DB master data sync to Comstruct<br>• `BrzOdataClient.cs` — Local BRZ OData/REST master data client<br>• `brz-sync.ps1` — Standalone PowerShell script for testing BRZ SQL/ODBC/OData connections |
