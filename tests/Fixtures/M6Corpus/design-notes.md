# Milestone 6 Artifact Architecture Notes

Kittex unifies conversational **Chat** and agentic **Work** around versioned document artifacts.

## Supported Format Families

| Format | Engine | Revision Mode |
| :--- | :--- | :--- |
| DOCX | OpenXML SDK 3.5.1 | Tracked changes (`w:ins` / `w:del`) |
| XLSX | OpenXML + DAG Evaluator | Cached `<v>` & chart refresh |
| PPTX | OpenXML PresentationML | Targeted slide edit |
| PDF | ISO 32000-1 PDF 1.7 | Page previews, `/Annot`, WinAnsi edit |

```csharp
var response = await workerClient.IngestAsync("quarterly-brief.docx", bytes, ct);
```
