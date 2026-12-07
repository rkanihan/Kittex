using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Kittex.Core;

// ==================== Independent Reader Report Records ====================

public sealed record IndependentTrackedRun(
    string Id,
    string Author,
    string? Date,
    string Text,
    bool HasBold,
    bool HasItalic,
    string? ColorHex);

public sealed record IndependentDocxParagraph(
    int Index,
    string StyleId,
    string PlainText,
    bool HasBold,
    bool HasItalic,
    bool HasUnderline,
    string? ColorHex,
    IReadOnlyList<IndependentTrackedRun> InsertedRuns,
    IReadOnlyList<IndependentTrackedRun> DeletedRuns,
    string RawParagraphXmlSha256);

public sealed record IndependentDocxReport(
    IReadOnlyList<IndependentDocxParagraph> Paragraphs,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<string>>> Tables,
    IReadOnlyList<string> DefinedStyleIds,
    int InsertedSpansCount,
    int DeletedSpansCount)
{
    public int TrackedChangesCount => InsertedSpansCount + DeletedSpansCount;
}

public sealed record IndependentXlsxCell(
    string CellRef,
    string DataType,
    string? Formula,
    string? CachedValue,
    string? IndependentlyRecalculatedValue,
    bool FormulaMatchesCache);

public sealed record IndependentXlsxChart(
    string Title,
    string ChartKind,
    string CategoryFormula,
    IReadOnlyList<string> SeriesFormulas,
    IReadOnlyList<IReadOnlyList<double>> SeriesCachedValues,
    bool AllReferencesIntact);

public sealed record IndependentXlsxSheet(
    string Name,
    IReadOnlyList<IndependentXlsxCell> Cells,
    IReadOnlyList<IndependentXlsxChart> Charts);

public sealed record IndependentXlsxReport(
    IReadOnlyList<IndependentXlsxSheet> Sheets,
    int FormulaCount,
    int ChartCount,
    bool AllFormulasMatchCache,
    bool AllChartsIntact);

public sealed record IndependentPptxShape(
    int ShapeId,
    string Name,
    bool IsPicture,
    string? MediaTarget,
    long MediaByteLength,
    long OffsetX,
    long OffsetY,
    long ExtCx,
    long ExtCy,
    string Text);

public sealed record IndependentPptxSlide(
    int SlideNumber,
    string SlideEntryPath,
    IReadOnlyList<IndependentPptxShape> Shapes,
    string NotesText,
    string RawSlideXmlSha256);

public sealed record IndependentPptxReport(
    long SlideWidthEmu,
    long SlideHeightEmu,
    IReadOnlyList<IndependentPptxSlide> Slides);

public sealed record IndependentPdfAnnotation(
    string Subtype,
    IReadOnlyList<double> Rect,
    string Contents,
    string Author);

public sealed record IndependentPdfPage(
    int PageNumber,
    double WidthPt,
    double HeightPt,
    string ExtractedText,
    string ContentStreamSha256,
    IReadOnlyList<IndependentPdfAnnotation> Annotations,
    int FilledRectCount = 0,
    int StrokedPathCount = 0);

public sealed record IndependentPdfReport(
    string Version,
    int PageCount,
    bool IsEncrypted,
    IReadOnlyList<IndependentPdfPage> Pages);

public sealed record IndependentVerificationSummary(
    ArtifactFormat Format,
    bool IsValid,
    bool? FormulasMatch,
    bool? ChartsIntact,
    int TrackedChangesCount,
    bool? UntouchedContentIdentical,
    int PdfPagesCount,
    int AnnotationsCount,
    IReadOnlyList<string> Issues,
    IndependentDocxReport? Docx = null,
    IndependentXlsxReport? Xlsx = null,
    IndependentPptxReport? Pptx = null,
    IndependentPdfReport? Pdf = null);

public sealed record CorpusFormatEvaluationEntry(
    string FileName,
    ArtifactFormat Format,
    string SelectedEngine,
    string License,
    bool OfflineCapable,
    bool IngestPassed,
    bool EditRoundTripPassed,
    bool IndependentReaderPassed,
    int CitationsExtracted,
    long IngestLatencyMs,
    long RoundTripLatencyMs,
    long WorkerMemoryBytes,
    string Notes);

public sealed record CorpusEvaluationReport(
    bool AllPassed,
    int TotalFixtures,
    long PeakWorkerMemoryBytes,
    IReadOnlyList<CorpusFormatEvaluationEntry> Entries);

// ==================== Standalone Independent DOCX Reader (ZipArchive + XDocument) ====================

public static class IndependentDocxReader
{
    private static readonly XNamespace WNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public static IndependentDocxReport Inspect(ReadOnlySpan<byte> docxBytes)
    {
        using var ms = new MemoryStream(docxBytes.ToArray(), writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var docEntry = IndependentXlsxReader.FindZipEntry(zip, "word/document.xml")
            ?? throw new InvalidDataException("DOCX archive is missing word/document.xml.");

        var definedStyles = new List<string>();
        if (IndependentXlsxReader.FindZipEntry(zip, "word/styles.xml") is { } stylesEntry)
        {
            using var sStream = stylesEntry.Open();
            var stylesDoc = XDocument.Load(sStream);
            foreach (var st in stylesDoc.Descendants(WNs + "style"))
            {
                string? sid = st.Attribute(WNs + "styleId")?.Value;
                if (!string.IsNullOrWhiteSpace(sid))
                    definedStyles.Add(sid);
            }
        }

        using var docStream = docEntry.Open();
        var xdoc = XDocument.Load(docStream);
        var body = xdoc.Root?.Element(WNs + "body")
            ?? throw new InvalidDataException("word/document.xml is missing w:body.");

        var paragraphs = new List<IndependentDocxParagraph>();
        int totalIns = 0;
        int totalDel = 0;
        int pIdx = 0;

        foreach (var pEl in body.Elements(WNs + "p"))
        {
            string rawXml = pEl.ToString(SaveOptions.DisableFormatting);
            string rawSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawXml)));

            var pPr = pEl.Element(WNs + "pPr");
            string styleId = pPr?.Element(WNs + "pStyle")?.Attribute(WNs + "val")?.Value ?? "Normal";

            bool hasBold = false;
            bool hasItalic = false;
            bool hasUnderline = false;
            string? firstColor = null;
            var textSb = new StringBuilder();
            var insRuns = new List<IndependentTrackedRun>();
            var delRuns = new List<IndependentTrackedRun>();

            foreach (var child in pEl.Elements())
            {
                if (child.Name == WNs + "r")
                {
                    ReadRunFlags(child, ref hasBold, ref hasItalic, ref hasUnderline, ref firstColor);
                    textSb.Append(ReadRunTextElements(child, deleted: false));
                }
                else if (child.Name == WNs + "ins")
                {
                    string id = child.Attribute(WNs + "id")?.Value ?? "";
                    string author = child.Attribute(WNs + "author")?.Value ?? "";
                    string? date = child.Attribute(WNs + "date")?.Value;
                    var insSb = new StringBuilder();
                    bool rBold = false, rItalic = false, rUnder = false;
                    string? rColor = null;
                    foreach (var r in child.Elements(WNs + "r"))
                    {
                        ReadRunFlags(r, ref rBold, ref rItalic, ref rUnder, ref rColor);
                        ReadRunFlags(r, ref hasBold, ref hasItalic, ref hasUnderline, ref firstColor);
                        insSb.Append(ReadRunTextElements(r, deleted: false));
                    }

                    string insText = insSb.ToString();
                    textSb.Append(insText);
                    insRuns.Add(new IndependentTrackedRun(id, author, date, insText, rBold, rItalic, rColor));
                    totalIns++;
                }
                else if (child.Name == WNs + "del")
                {
                    string id = child.Attribute(WNs + "id")?.Value ?? "";
                    string author = child.Attribute(WNs + "author")?.Value ?? "";
                    string? date = child.Attribute(WNs + "date")?.Value;
                    var delSb = new StringBuilder();
                    bool rBold = false, rItalic = false, rUnder = false;
                    string? rColor = null;
                    foreach (var r in child.Elements(WNs + "r"))
                    {
                        ReadRunFlags(r, ref rBold, ref rItalic, ref rUnder, ref rColor);
                        delSb.Append(ReadRunTextElements(r, deleted: true));
                    }

                    delRuns.Add(new IndependentTrackedRun(id, author, date, delSb.ToString(), rBold, rItalic, rColor));
                    totalDel++;
                }
            }

            if (textSb.Length == 0 && insRuns.Count == 0 && delRuns.Count == 0)
                continue;

            paragraphs.Add(new IndependentDocxParagraph(
                Index: pIdx++,
                StyleId: styleId,
                PlainText: textSb.ToString(),
                HasBold: hasBold,
                HasItalic: hasItalic,
                HasUnderline: hasUnderline,
                ColorHex: firstColor,
                InsertedRuns: insRuns,
                DeletedRuns: delRuns,
                RawParagraphXmlSha256: rawSha));
        }

        var tables = new List<IReadOnlyList<IReadOnlyList<string>>>();
        foreach (var tbl in body.Elements(WNs + "tbl"))
        {
            var rows = new List<IReadOnlyList<string>>();
            foreach (var tr in tbl.Elements(WNs + "tr"))
            {
                var cells = new List<string>();
                foreach (var tc in tr.Elements(WNs + "tc"))
                {
                    string cellText = string.Join(" ", tc.Elements(WNs + "p")
                        .Select(p => string.Concat(p.Descendants(WNs + "t").Select(static t => t.Value)).Trim())
                        .Where(static s => s.Length > 0));
                    cells.Add(cellText);
                }
                rows.Add(cells);
            }
            tables.Add(rows);
        }

        return new IndependentDocxReport(paragraphs, tables, definedStyles, totalIns, totalDel);
    }

    public static bool VerifyUntouchedParagraphsIdentical(
        ReadOnlySpan<byte> baselineBytes,
        ReadOnlySpan<byte> revisedBytes,
        IReadOnlyCollection<int> editedParagraphIndices)
    {
        var baseReport = Inspect(baselineBytes);
        var revReport = Inspect(revisedBytes);
        var editedSet = new HashSet<int>(editedParagraphIndices);

        int commonCount = Math.Min(baseReport.Paragraphs.Count, revReport.Paragraphs.Count);
        for (int i = 0; i < commonCount; i++)
        {
            if (editedSet.Contains(i))
                continue;

            var bp = baseReport.Paragraphs[i];
            var rp = revReport.Paragraphs[i];
            if (!string.Equals(bp.StyleId, rp.StyleId, StringComparison.Ordinal) ||
                !string.Equals(bp.PlainText, rp.PlainText, StringComparison.Ordinal) ||
                bp.HasBold != rp.HasBold ||
                bp.HasItalic != rp.HasItalic ||
                !string.Equals(bp.ColorHex, rp.ColorHex, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void ReadRunFlags(XElement runEl, ref bool bold, ref bool italic, ref bool underline, ref string? color)
    {
        var rPr = runEl.Element(WNs + "rPr");
        if (rPr is null) return;

        var bEl = rPr.Element(WNs + "b");
        if (bEl is not null && !string.Equals(bEl.Attribute(WNs + "val")?.Value, "0", StringComparison.Ordinal) &&
            !string.Equals(bEl.Attribute(WNs + "val")?.Value, "false", StringComparison.OrdinalIgnoreCase))
        {
            bold = true;
        }

        var iEl = rPr.Element(WNs + "i");
        if (iEl is not null && !string.Equals(iEl.Attribute(WNs + "val")?.Value, "0", StringComparison.Ordinal) &&
            !string.Equals(iEl.Attribute(WNs + "val")?.Value, "false", StringComparison.OrdinalIgnoreCase))
        {
            italic = true;
        }

        var uEl = rPr.Element(WNs + "u");
        if (uEl is not null && !string.Equals(uEl.Attribute(WNs + "val")?.Value, "none", StringComparison.OrdinalIgnoreCase))
        {
            underline = true;
        }

        string? cVal = rPr.Element(WNs + "color")?.Attribute(WNs + "val")?.Value;
        if (color is null && !string.IsNullOrWhiteSpace(cVal) && !string.Equals(cVal, "auto", StringComparison.OrdinalIgnoreCase))
        {
            color = cVal.StartsWith('#') ? cVal : "#" + cVal;
        }
    }

    private static string ReadRunTextElements(XElement runEl, bool deleted)
    {
        var sb = new StringBuilder();
        foreach (var el in runEl.Elements())
        {
            if (!deleted && el.Name == WNs + "t")
                sb.Append(el.Value);
            else if (deleted && el.Name == WNs + "delText")
                sb.Append(el.Value);
            else if (el.Name == WNs + "br")
                sb.Append('\n');
            else if (el.Name == WNs + "tab")
                sb.Append('\t');
        }

        return sb.ToString();
    }
}

// ==================== Standalone Independent XLSX Reader (ZipArchive + XDocument) ====================

public static class IndependentXlsxReader
{
    private static readonly XNamespace SNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace CNs = "http://schemas.openxmlformats.org/drawingml/2006/chart";

    public static IndependentXlsxReport Inspect(ReadOnlySpan<byte> xlsxBytes)
    {
        using var ms = new MemoryStream(xlsxBytes.ToArray(), writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var wbEntry = FindZipEntry(zip, "xl/workbook.xml")
            ?? throw new InvalidDataException("XLSX archive is missing xl/workbook.xml.");
        var wbRels = ReadRelationships(zip, "xl/_rels/workbook.xml.rels");
        var sharedStrings = ReadSharedStrings(zip);

        XDocument wbDoc;
        using (var s = wbEntry.Open())
            wbDoc = XDocument.Load(s);

        var rawSheets = new Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>>(StringComparer.OrdinalIgnoreCase);
        var sheetEntries = new List<(string Name, string EntryPath)>();

        foreach (var shEl in wbDoc.Descendants(SNs + "sheet"))
        {
            string name = shEl.Attribute("name")?.Value ?? "Sheet";
            string? rid = shEl.Attribute(RNs + "id")?.Value;
            if (string.IsNullOrEmpty(rid) || !wbRels.TryGetValue(rid, out string? target))
                continue;

            string entryPath = NormalizeZipTarget("xl", target);
            sheetEntries.Add((name, entryPath));
            rawSheets[name] = ReadSheetRawCells(zip, entryPath, sharedStrings);
        }

        var sheetReports = new List<IndependentXlsxSheet>();
        int formulaCount = 0;
        int chartCount = 0;
        bool allFormulasMatch = true;
        bool allChartsIntact = true;

        var memo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (sName, entryPath) in sheetEntries)
        {
            var rawMap = rawSheets[sName];
            var cells = new List<IndependentXlsxCell>();

            foreach (var kv in rawMap.OrderBy(static x => ParseRowCol(x.Key).Row).ThenBy(static x => ParseRowCol(x.Key).Col))
            {
                string cRef = kv.Key;
                var (cType, formula, cached) = kv.Value;
                string? recalc = null;
                bool matches = true;

                if (!string.IsNullOrWhiteSpace(formula))
                {
                    formulaCount++;
                    recalc = EvaluateStandaloneCell(sName, cRef, rawSheets, memo, visiting);
                    matches = CompareNumericOrString(cached ?? "", recalc);
                    if (!matches)
                        allFormulasMatch = false;
                }

                cells.Add(new IndependentXlsxCell(cRef, cType, formula, cached, recalc, matches));
            }

            var charts = ReadWorksheetCharts(zip, entryPath, sName, rawSheets, memo, visiting);
            foreach (var ch in charts)
            {
                chartCount++;
                if (!ch.AllReferencesIntact)
                    allChartsIntact = false;
            }

            sheetReports.Add(new IndependentXlsxSheet(sName, cells, charts));
        }

        return new IndependentXlsxReport(sheetReports, formulaCount, chartCount, allFormulasMatch, allChartsIntact);
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var list = new List<string>();
        if (FindZipEntry(zip, "xl/sharedStrings.xml") is not { } entry)
            return list;

        using var s = entry.Open();
        var doc = XDocument.Load(s);
        foreach (var si in doc.Descendants(SNs + "si"))
        {
            list.Add(string.Concat(si.Descendants(SNs + "t").Select(static t => t.Value)));
        }

        return list;
    }

    private static Dictionary<string, (string Type, string? Formula, string? Cached)> ReadSheetRawCells(
        ZipArchive zip,
        string entryPath,
        List<string> sharedStrings)
    {
        var dict = new Dictionary<string, (string, string?, string?)>(StringComparer.OrdinalIgnoreCase);
        if (FindZipEntry(zip, entryPath) is not { } wsEntry)
            return dict;

        using var s = wsEntry.Open();
        var doc = XDocument.Load(s);
        foreach (var cEl in doc.Descendants(SNs + "c"))
        {
            string? rAttr = cEl.Attribute("r")?.Value;
            if (string.IsNullOrWhiteSpace(rAttr)) continue;
            string normRef = rAttr.Replace("$", "", StringComparison.Ordinal).ToUpperInvariant();
            string tAttr = cEl.Attribute("t")?.Value ?? "n";
            string? formula = cEl.Element(SNs + "f")?.Value;
            string? cached = null;

            if (tAttr == "inlineStr")
            {
                cached = string.Concat(cEl.Descendants(SNs + "t").Select(static t => t.Value));
            }
            else if (cEl.Element(SNs + "v") is { } vEl)
            {
                string rawV = vEl.Value;
                if (tAttr == "s" && int.TryParse(rawV, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sstIdx) &&
                    sstIdx >= 0 && sstIdx < sharedStrings.Count)
                {
                    cached = sharedStrings[sstIdx];
                }
                else if (tAttr == "b")
                {
                    cached = rawV == "1" ? "TRUE" : "FALSE";
                }
                else
                {
                    cached = rawV;
                }
            }

            dict[normRef] = (tAttr, formula, cached);
        }

        return dict;
    }

    private static List<IndependentXlsxChart> ReadWorksheetCharts(
        ZipArchive zip,
        string sheetEntryPath,
        string defaultSheetName,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        var charts = new List<IndependentXlsxChart>();
        if (FindZipEntry(zip, sheetEntryPath) is not { } wsEntry)
            return charts;

        XDocument wsDoc;
        using (var s = wsEntry.Open())
            wsDoc = XDocument.Load(s);

        string sheetDir = GetParentZipDirectory(sheetEntryPath);
        string sheetFile = Path.GetFileName(sheetEntryPath);
        var wsRels = ReadRelationships(zip, $"{sheetDir}/_rels/{sheetFile}.rels");

        foreach (var drawingEl in wsDoc.Descendants(SNs + "drawing"))
        {
            string? dRid = drawingEl.Attribute(RNs + "id")?.Value;
            if (string.IsNullOrEmpty(dRid) || !wsRels.TryGetValue(dRid, out string? drawingTarget))
                continue;

            string drawingPath = NormalizeZipTarget(sheetDir, drawingTarget);
            if (FindZipEntry(zip, drawingPath) is not { } drawingEntry)
                continue;

            XDocument drawingDoc;
            using (var ds = drawingEntry.Open())
                drawingDoc = XDocument.Load(ds);

            string drawingDir = GetParentZipDirectory(drawingPath);
            string drawingFile = Path.GetFileName(drawingPath);
            var drawingRels = ReadRelationships(zip, $"{drawingDir}/_rels/{drawingFile}.rels");

            foreach (var chartRefEl in drawingDoc.Descendants(CNs + "chart"))
            {
                string? cRid = chartRefEl.Attribute(RNs + "id")?.Value;
                if (string.IsNullOrEmpty(cRid) || !drawingRels.TryGetValue(cRid, out string? chartTarget))
                    continue;

                string chartPath = NormalizeZipTarget(drawingDir, chartTarget);
                if (FindZipEntry(zip, chartPath) is not { } chartEntry)
                    continue;

                using var cs = chartEntry.Open();
                var chartDoc = XDocument.Load(cs);

                string title = string.Concat(chartDoc.Descendants(CNs + "title").Descendants().Where(static e => e.Name.LocalName == "t").Select(static e => e.Value)).Trim();
                bool isLine = chartDoc.Descendants(CNs + "lineChart").Any();
                string kind = isLine ? "line" : "bar";

                string catFormula = "";
                var seriesFormulas = new List<string>();
                var seriesCached = new List<IReadOnlyList<double>>();
                bool intact = true;

                foreach (var serEl in chartDoc.Descendants(CNs + "ser"))
                {
                    string? cf = serEl.Element(CNs + "cat")?.Descendants(CNs + "f").FirstOrDefault()?.Value;
                    if (!string.IsNullOrWhiteSpace(cf))
                    {
                        if (catFormula.Length == 0) catFormula = cf;
                        if (!VerifyRangeExistsAndPopulated(cf, defaultSheetName, rawSheets))
                            intact = false;
                    }

                    var valEl = serEl.Element(CNs + "val");
                    string vf = valEl?.Descendants(CNs + "f").FirstOrDefault()?.Value ?? "";
                    seriesFormulas.Add(vf);

                    if (string.IsNullOrWhiteSpace(vf) || !VerifyRangeExistsAndPopulated(vf, defaultSheetName, rawSheets))
                    {
                        intact = false;
                    }

                    var pts = new List<double>();
                    foreach (var pt in valEl?.Descendants(CNs + "numCache").Descendants(CNs + "pt") ?? [])
                    {
                        string? vText = pt.Element(CNs + "v")?.Value;
                        if (double.TryParse(vText, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                            pts.Add(dv);
                    }

                    // Also verify chart cached points match independently recalculated worksheet cells!
                    if (!string.IsNullOrWhiteSpace(vf) && pts.Count > 0)
                    {
                        var expectedVals = ResolveStandaloneRangeNumbers(vf, defaultSheetName, rawSheets, memo, visiting);
                        if (expectedVals.Count == pts.Count)
                        {
                            for (int idx = 0; idx < pts.Count; idx++)
                            {
                                if (Math.Abs(pts[idx] - expectedVals[idx]) > 1e-5 * Math.Max(1.0, Math.Abs(expectedVals[idx])))
                                    intact = false;
                            }
                        }
                    }

                    seriesCached.Add(pts);
                }

                charts.Add(new IndependentXlsxChart(title, kind, catFormula, seriesFormulas, seriesCached, intact && seriesFormulas.Count > 0));
            }
        }

        return charts;
    }

    private static bool VerifyRangeExistsAndPopulated(
        string rangeFormula,
        string defaultSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets)
    {
        var (sheet, startRef, endRef) = ParseRangeSpec(rangeFormula, defaultSheet);
        if (!rawSheets.TryGetValue(sheet, out var cellMap))
            return false;

        var (r1, c1) = ParseRowCol(startRef);
        var (r2, c2) = ParseRowCol(endRef);
        if (r1 <= 0 || c1 <= 0 || r2 < r1 || c2 < c1)
            return false;

        for (int r = r1; r <= r2; r++)
        {
            for (int c = c1; c <= c2; c++)
            {
                if (cellMap.ContainsKey($"{ColToLetters(c)}{r}"))
                    return true;
            }
        }

        return false;
    }

    private static List<double> ResolveStandaloneRangeNumbers(
        string rangeFormula,
        string defaultSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        var nums = new List<double>();
        var (sheet, startRef, endRef) = ParseRangeSpec(rangeFormula, defaultSheet);
        if (!rawSheets.ContainsKey(sheet))
            return nums;

        var (r1, c1) = ParseRowCol(startRef);
        var (r2, c2) = ParseRowCol(endRef);
        for (int r = r1; r <= r2; r++)
        {
            for (int c = c1; c <= c2; c++)
            {
                string val = EvaluateStandaloneCell(sheet, $"{ColToLetters(c)}{r}", rawSheets, memo, visiting);
                nums.Add(double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0);
            }
        }

        return nums;
    }

    private static string EvaluateStandaloneCell(
        string sheet,
        string cellRef,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        string norm = cellRef.Replace("$", "", StringComparison.Ordinal).ToUpperInvariant();
        string key = $"{sheet}!{norm}";
        if (memo.TryGetValue(key, out string? hit))
            return hit;
        if (!rawSheets.TryGetValue(sheet, out var map))
            return "#REF!";
        if (!map.TryGetValue(norm, out var cell))
            return "0";
        if (!visiting.Add(key))
            return "#CYCLE!";

        string result = string.IsNullOrWhiteSpace(cell.Formula)
            ? (cell.Cached ?? "")
            : EvaluateMiniFormula(cell.Formula.TrimStart('='), sheet, rawSheets, memo, visiting);

        visiting.Remove(key);
        memo[key] = result;
        return result;
    }

    private static string EvaluateMiniFormula(
        string expr,
        string currentSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        int pos = 0;
        var res = ParseMiniComparison(expr, ref pos, currentSheet, rawSheets, memo, visiting);
        return res;
    }

    private static bool IsFormulaError(string s) =>
        !string.IsNullOrEmpty(s) && s[0] == '#' && (s[^1] == '!' || s[^1] == '?');

    private static string FormatFormulaNumber(double n) =>
        double.IsNaN(n) || double.IsInfinity(n)
            ? "#NUM!"
            : n.ToString("G15", CultureInfo.InvariantCulture);

    private static bool IsTruthyFormulaValue(string v) =>
        string.Equals(v, "TRUE", StringComparison.OrdinalIgnoreCase) ||
        (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && Math.Abs(d) > double.Epsilon);

    private static string ParseMiniComparison(
        string s,
        ref int pos,
        string currentSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        string left = ParseMiniConcat(s, ref pos, currentSheet, rawSheets, memo, visiting);
        SkipSpaces(s, ref pos);
        while (pos < s.Length)
        {
            string? op = null;
            if (pos + 1 < s.Length && s.Substring(pos, 2) is "<>" or "<=" or ">=")
            {
                op = s.Substring(pos, 2);
                pos += 2;
            }
            else if (s[pos] is '=' or '<' or '>')
            {
                op = s[pos++].ToString();
            }

            if (op is null) break;
            string right = ParseMiniConcat(s, ref pos, currentSheet, rawSheets, memo, visiting);
            if (IsFormulaError(left)) return left;
            if (IsFormulaError(right)) return right;

            int cmp = double.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out double dl) &&
                      double.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out double dr)
                ? dl.CompareTo(dr)
                : string.Compare(left, right, StringComparison.OrdinalIgnoreCase);

            bool flag = op switch
            {
                "=" => cmp == 0,
                "<>" => cmp != 0,
                "<" => cmp < 0,
                "<=" => cmp <= 0,
                ">" => cmp > 0,
                ">=" => cmp >= 0,
                _ => false
            };
            left = flag ? "TRUE" : "FALSE";
            SkipSpaces(s, ref pos);
        }

        return left;
    }

    private static string ParseMiniConcat(
        string s,
        ref int pos,
        string currentSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        string left = ParseMiniAddSub(s, ref pos, currentSheet, rawSheets, memo, visiting);
        SkipSpaces(s, ref pos);
        while (pos < s.Length && s[pos] == '&')
        {
            pos++;
            string right = ParseMiniAddSub(s, ref pos, currentSheet, rawSheets, memo, visiting);
            if (IsFormulaError(left)) return left;
            if (IsFormulaError(right)) return right;
            left += right;
            SkipSpaces(s, ref pos);
        }

        return left;
    }

    private static string ParseMiniAddSub(
        string s,
        ref int pos,
        string currentSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        string left = ParseMiniMulDiv(s, ref pos, currentSheet, rawSheets, memo, visiting);
        SkipSpaces(s, ref pos);
        while (pos < s.Length && s[pos] is '+' or '-')
        {
            char op = s[pos++];
            string right = ParseMiniMulDiv(s, ref pos, currentSheet, rawSheets, memo, visiting);
            if (IsFormulaError(left)) return left;
            if (IsFormulaError(right)) return right;

            double a = ToDouble(left);
            double b = ToDouble(right);
            left = FormatFormulaNumber(op == '+' ? a + b : a - b);
            SkipSpaces(s, ref pos);
        }

        return left;
    }

    private static string ParseMiniMulDiv(
        string s,
        ref int pos,
        string currentSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        string left = ParseMiniPower(s, ref pos, currentSheet, rawSheets, memo, visiting);
        SkipSpaces(s, ref pos);
        while (pos < s.Length && s[pos] is '*' or '/')
        {
            char op = s[pos++];
            string right = ParseMiniPower(s, ref pos, currentSheet, rawSheets, memo, visiting);
            if (IsFormulaError(left)) return left;
            if (IsFormulaError(right)) return right;

            double a = ToDouble(left);
            double b = ToDouble(right);
            if (op == '/' && Math.Abs(b) < 1e-15)
                return "#DIV/0!";
            left = FormatFormulaNumber(op == '*' ? a * b : a / b);
            SkipSpaces(s, ref pos);
        }

        return left;
    }

    private static string ParseMiniPower(
        string s,
        ref int pos,
        string currentSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        string left = ParseMiniUnary(s, ref pos, currentSheet, rawSheets, memo, visiting);
        SkipSpaces(s, ref pos);
        if (pos < s.Length && s[pos] == '^')
        {
            pos++;
            string right = ParseMiniPower(s, ref pos, currentSheet, rawSheets, memo, visiting);
            if (IsFormulaError(left)) return left;
            if (IsFormulaError(right)) return right;
            return FormatFormulaNumber(Math.Pow(ToDouble(left), ToDouble(right)));
        }

        return left;
    }

    private static string ParseMiniUnary(
        string s,
        ref int pos,
        string currentSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        SkipSpaces(s, ref pos);
        if (pos < s.Length && s[pos] == '-')
        {
            pos++;
            string inner = ParseMiniUnary(s, ref pos, currentSheet, rawSheets, memo, visiting);
            return IsFormulaError(inner) ? inner : FormatFormulaNumber(-ToDouble(inner));
        }

        if (pos < s.Length && s[pos] == '+')
        {
            pos++;
            return ParseMiniUnary(s, ref pos, currentSheet, rawSheets, memo, visiting);
        }

        return ParseMiniAtom(s, ref pos, currentSheet, rawSheets, memo, visiting);
    }

    private static string ParseMiniAtom(
        string s,
        ref int pos,
        string currentSheet,
        Dictionary<string, Dictionary<string, (string Type, string? Formula, string? Cached)>> rawSheets,
        Dictionary<string, string> memo,
        HashSet<string> visiting)
    {
        SkipSpaces(s, ref pos);
        if (pos >= s.Length) return "0";

        if (s[pos] == '(')
        {
            pos++;
            string val = ParseMiniComparison(s, ref pos, currentSheet, rawSheets, memo, visiting);
            SkipSpaces(s, ref pos);
            if (pos < s.Length && s[pos] == ')') pos++;
            return val;
        }

        if (s[pos] == '"')
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < s.Length)
            {
                if (s[pos] == '"')
                {
                    if (pos + 1 < s.Length && s[pos + 1] == '"') { sb.Append('"'); pos += 2; }
                    else { pos++; break; }
                }
                else sb.Append(s[pos++]);
            }
            return sb.ToString();
        }

        if (char.IsAsciiDigit(s[pos]) || (s[pos] == '.' && pos + 1 < s.Length && char.IsAsciiDigit(s[pos + 1])))
        {
            int start = pos;
            while (pos < s.Length && (char.IsAsciiDigit(s[pos]) || s[pos] is '.' or 'e' or 'E'))
            {
                if (s[pos] is 'e' or 'E' && pos + 1 < s.Length && s[pos + 1] is '+' or '-')
                    pos++;
                pos++;
            }
            string numSlice = s[start..pos];
            return double.TryParse(numSlice, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                ? numSlice
                : "#VALUE!";
        }

        string targetSheet = currentSheet;
        if (s[pos] == '\'')
        {
            pos++;
            var shSb = new StringBuilder();
            while (pos < s.Length)
            {
                if (s[pos] == '\'')
                {
                    if (pos + 1 < s.Length && s[pos + 1] == '\'') { shSb.Append('\''); pos += 2; }
                    else { pos++; break; }
                }
                else shSb.Append(s[pos++]);
            }
            targetSheet = shSb.ToString();
            if (pos >= s.Length || s[pos] != '!')
                return "#REF!";
            pos++;
            string qRef = ReadAtomIdent(s, ref pos);
            return EvaluateStandaloneCell(targetSheet, qRef, rawSheets, memo, visiting);
        }

        string ident = ReadAtomIdent(s, ref pos);
        if (ident.Length == 0)
            return "#VALUE!";

        SkipSpaces(s, ref pos);
        if (pos < s.Length && s[pos] == '!')
        {
            pos++;
            string refPart = ReadAtomIdent(s, ref pos);
            return EvaluateStandaloneCell(ident, refPart, rawSheets, memo, visiting);
        }

        if (pos < s.Length && s[pos] == '(')
        {
            pos++; // '('
            string fn = ident.ToUpperInvariant();
            if (fn == "IF")
            {
                string cond = ParseMiniComparison(s, ref pos, currentSheet, rawSheets, memo, visiting);
                SkipComma(s, ref pos);
                string tBranch = ParseMiniComparison(s, ref pos, currentSheet, rawSheets, memo, visiting);
                string fBranch = "FALSE";
                SkipSpaces(s, ref pos);
                if (pos < s.Length && s[pos] == ',')
                {
                    pos++;
                    fBranch = ParseMiniComparison(s, ref pos, currentSheet, rawSheets, memo, visiting);
                }
                SkipSpaces(s, ref pos);
                if (pos < s.Length && s[pos] == ')') pos++;
                if (IsFormulaError(cond))
                    return cond;
                return IsTruthyFormulaValue(cond) ? tBranch : fBranch;
            }

            var args = new List<string>();
            SkipSpaces(s, ref pos);
            while (pos < s.Length && s[pos] != ')')
            {
                string rawSlice = ReadTopLevelArgumentSlice(s, ref pos);
                if (!rawSlice.Contains('"') && rawSlice.Contains(':'))
                {
                    var (rSheet, rStart, rEnd) = ParseRangeSpec(rawSlice, currentSheet);
                    if (!rawSheets.ContainsKey(rSheet))
                    {
                        args.Add("#REF!");
                    }
                    else
                    {
                        var (row1, col1) = ParseRowCol(rStart);
                        var (row2, col2) = ParseRowCol(rEnd);
                        for (int r = Math.Min(row1, row2); r <= Math.Max(row1, row2); r++)
                        {
                            for (int c = Math.Min(col1, col2); c <= Math.Max(col1, col2); c++)
                                args.Add(EvaluateStandaloneCell(rSheet, $"{ColToLetters(c)}{r}", rawSheets, memo, visiting));
                        }
                    }
                }
                else
                {
                    int subPos = 0;
                    args.Add(ParseMiniComparison(rawSlice, ref subPos, currentSheet, rawSheets, memo, visiting));
                }

                SkipSpaces(s, ref pos);
                if (pos < s.Length && s[pos] == ',')
                {
                    pos++;
                    SkipSpaces(s, ref pos);
                }
            }

            if (pos < s.Length && s[pos] == ')') pos++;

            foreach (string arg in args)
            {
                if (IsFormulaError(arg))
                    return arg;
            }

            var numericArgs = args
                .Where(static a =>
                    double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    string.Equals(a, "TRUE", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "FALSE", StringComparison.OrdinalIgnoreCase))
                .Select(ToDouble)
                .ToList();

            return fn switch
            {
                "SUM" => FormatFormulaNumber(args.Sum(ToDouble)),
                "AVERAGE" => args.Count == 0
                    ? "#DIV/0!"
                    : FormatFormulaNumber(numericArgs.Count == 0 ? 0.0 : numericArgs.Average()),
                "MIN" => FormatFormulaNumber(args.Count == 0 ? 0.0 : args.Min(ToDouble)),
                "MAX" => FormatFormulaNumber(args.Count == 0 ? 0.0 : args.Max(ToDouble)),
                "COUNT" => args.Count(static a => double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out _)).ToString(CultureInfo.InvariantCulture),
                "COUNTA" => args.Count(static a => !string.IsNullOrEmpty(a)).ToString(CultureInfo.InvariantCulture),
                "ABS" => FormatFormulaNumber(args.Count == 0 ? 0.0 : Math.Abs(ToDouble(args[0]))),
                "ROUND" => FormatFormulaNumber(args.Count == 0
                    ? 0.0
                    : Math.Round(ToDouble(args[0]), args.Count > 1 ? Math.Clamp((int)ToDouble(args[1]), 0, 12) : 0, MidpointRounding.AwayFromZero)),
                "AND" => args.All(IsTruthyFormulaValue) ? "TRUE" : "FALSE",
                "OR" => args.Any(IsTruthyFormulaValue) ? "TRUE" : "FALSE",
                "NOT" => (args.Count == 0 || !IsTruthyFormulaValue(args[0])) ? "TRUE" : "FALSE",
                "CONCAT" => string.Concat(args),
                _ => "#NAME?"
            };
        }

        if (string.Equals(ident, "TRUE", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ident, "FALSE", StringComparison.OrdinalIgnoreCase))
        {
            return ident.ToUpperInvariant();
        }

        return EvaluateStandaloneCell(currentSheet, ident, rawSheets, memo, visiting);
    }

    private static string ReadTopLevelArgumentSlice(string s, ref int pos)
    {
        int start = pos;
        int depth = 0;
        bool inStr = false;
        while (pos < s.Length)
        {
            char c = s[pos];
            if (c == '"') inStr = !inStr;
            else if (!inStr)
            {
                if (c == '(') depth++;
                else if (c == ')')
                {
                    if (depth == 0) break;
                    depth--;
                }
                else if (c == ',' && depth == 0)
                    break;
            }
            pos++;
        }

        return s[start..pos].Trim();
    }

    private static string ReadAtomIdent(string s, ref int pos)
    {
        int start = pos;
        while (pos < s.Length && (char.IsAsciiLetterOrDigit(s[pos]) || s[pos] is '$' or '_'))
            pos++;
        return s[start..pos];
    }

    private static void SkipSpaces(string s, ref int pos)
    {
        while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
    }

    private static void SkipComma(string s, ref int pos)
    {
        SkipSpaces(s, ref pos);
        if (pos < s.Length && s[pos] == ',') pos++;
    }

    private static double ToDouble(string s)
    {
        if (string.Equals(s, "TRUE", StringComparison.OrdinalIgnoreCase))
            return 1.0;
        if (string.Equals(s, "FALSE", StringComparison.OrdinalIgnoreCase))
            return 0.0;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0;
    }

    private static bool CompareNumericOrString(string a, string b)
    {
        if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double da) &&
            double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double db))
        {
            return Math.Abs(da - db) <= 1e-6 * Math.Max(1.0, Math.Abs(db));
        }

        return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static (string Sheet, string Start, string End) ParseRangeSpec(string raw, string defaultSheet)
    {
        string clean = raw.Trim().TrimStart('=');
        string sheet = defaultSheet;
        int bang = clean.LastIndexOf('!');
        if (bang > 0)
        {
            sheet = clean[..bang].Trim().Trim('\'').Replace("''", "'", StringComparison.Ordinal);
            clean = clean[(bang + 1)..].Trim();
        }

        string[] parts = clean.Split(':', StringSplitOptions.RemoveEmptyEntries);
        string start = (parts.Length > 0 ? parts[0] : "A1").Replace("$", "", StringComparison.Ordinal).ToUpperInvariant();
        string end = (parts.Length > 1 ? parts[1] : start).Replace("$", "", StringComparison.Ordinal).ToUpperInvariant();
        return (sheet, start, end);
    }

    private static (int Row, int Col) ParseRowCol(string cellRef)
    {
        int col = 0, row = 0;
        foreach (char ch in cellRef)
        {
            if (ch == '$') continue;
            if (char.IsAsciiLetter(ch)) col = (col * 26) + (char.ToUpperInvariant(ch) - 'A' + 1);
            else if (char.IsAsciiDigit(ch)) row = (row * 10) + (ch - '0');
        }

        return (row, col);
    }

    private static string ColToLetters(int col)
    {
        var stack = new Stack<char>();
        int n = Math.Max(1, col);
        while (n > 0)
        {
            stack.Push((char)('A' + ((n - 1) % 26)));
            n = (n - 1) / 26;
        }

        return new string(stack.ToArray());
    }

    internal static ZipArchiveEntry? FindZipEntry(ZipArchive zip, string entryPath)
    {
        string clean = entryPath.Replace('\\', '/').TrimStart('/');
        return zip.GetEntry(clean)
            ?? zip.GetEntry("/" + clean)
            ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), clean, StringComparison.OrdinalIgnoreCase));
    }

    internal static Dictionary<string, string> ReadRelationships(ZipArchive zip, string relsEntryPath)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (FindZipEntry(zip, relsEntryPath) is not { } entry)
            return dict;

        using var s = entry.Open();
        var doc = XDocument.Load(s);
        foreach (var rel in doc.Descendants(PkgRelNs + "Relationship"))
        {
            string? id = rel.Attribute("Id")?.Value;
            string? target = rel.Attribute("Target")?.Value;
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target))
                dict[id] = target;
        }

        return dict;
    }

    internal static string NormalizeZipTarget(string baseDir, string target)
    {
        if (target.StartsWith('/'))
            return target.TrimStart('/');

        var segments = new List<string>();
        foreach (string part in baseDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
            segments.Add(part);

        foreach (string part in target.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
            }
            else
            {
                segments.Add(part);
            }
        }

        return string.Join("/", segments);
    }

    internal static string GetParentZipDirectory(string entryPath)
    {
        int slash = entryPath.LastIndexOf('/');
        return slash <= 0 ? "" : entryPath[..slash];
    }
}

// ==================== Standalone Independent PPTX Reader (ZipArchive + XDocument) ====================

public static class IndependentPptxReader
{
    private static readonly XNamespace PNs = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace ANs = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace RNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static IndependentPptxReport Inspect(ReadOnlySpan<byte> pptxBytes)
    {
        using var ms = new MemoryStream(pptxBytes.ToArray(), writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var presEntry = IndependentXlsxReader.FindZipEntry(zip, "ppt/presentation.xml")
            ?? throw new InvalidDataException("PPTX archive is missing ppt/presentation.xml.");
        var presRels = IndependentXlsxReader.ReadRelationships(zip, "ppt/_rels/presentation.xml.rels");

        XDocument presDoc;
        using (var s = presEntry.Open())
            presDoc = XDocument.Load(s);

        var sldSz = presDoc.Descendants(PNs + "sldSz").FirstOrDefault();
        long slideW = long.TryParse(sldSz?.Attribute("cx")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long cxVal) ? cxVal : 12_192_000L;
        long slideH = long.TryParse(sldSz?.Attribute("cy")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long cyVal) ? cyVal : 6_858_000L;

        var slides = new List<IndependentPptxSlide>();
        int slideNum = 0;

        foreach (var sldId in presDoc.Descendants(PNs + "sldId"))
        {
            string? rid = sldId.Attribute(RNs + "id")?.Value;
            if (string.IsNullOrEmpty(rid) || !presRels.TryGetValue(rid, out string? target))
                continue;

            string slidePath = IndependentXlsxReader.NormalizeZipTarget("ppt", target);
            if (IndependentXlsxReader.FindZipEntry(zip, slidePath) is not { } slideEntry)
                continue;

            slideNum++;
            byte[] rawSlideBytes;
            using (var ss = slideEntry.Open())
            using (var buf = new MemoryStream())
            {
                ss.CopyTo(buf);
                rawSlideBytes = buf.ToArray();
            }

            string rawSha = Convert.ToHexStringLower(SHA256.HashData(rawSlideBytes));
            using var xmlStream = new MemoryStream(rawSlideBytes, writable: false);
            var slideDoc = XDocument.Load(xmlStream);

            string slideDir = IndependentXlsxReader.GetParentZipDirectory(slidePath);
            string slideFile = Path.GetFileName(slidePath);
            var slideRels = IndependentXlsxReader.ReadRelationships(zip, $"{slideDir}/_rels/{slideFile}.rels");

            var shapes = new List<IndependentPptxShape>();
            var spTree = slideDoc.Descendants(PNs + "spTree").FirstOrDefault();
            if (spTree is not null)
            {
                foreach (var el in spTree.Elements())
                {
                    if (el.Name == PNs + "sp")
                    {
                        var cNvPr = el.Element(PNs + "nvSpPr")?.Element(PNs + "cNvPr");
                        int id = int.TryParse(cNvPr?.Attribute("id")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) ? pid : 0;
                        string name = cNvPr?.Attribute("name")?.Value ?? "";
                        var (ox, oy, scx, scy) = ReadXfrm(el.Element(PNs + "spPr"));
                        string text = string.Join("\n", el.Descendants(ANs + "p")
                            .Select(p => string.Concat(p.Descendants(ANs + "t").Select(static t => t.Value)))
                            .Where(static s => s.Length > 0));
                        shapes.Add(new IndependentPptxShape(id, name, false, null, 0, ox, oy, scx, scy, text));
                    }
                    else if (el.Name == PNs + "pic")
                    {
                        var cNvPr = el.Element(PNs + "nvPicPr")?.Element(PNs + "cNvPr");
                        int id = int.TryParse(cNvPr?.Attribute("id")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) ? pid : 0;
                        string name = cNvPr?.Attribute("name")?.Value ?? "";
                        string descr = cNvPr?.Attribute("descr")?.Value ?? "";
                        var (ox, oy, scx, scy) = ReadXfrm(el.Element(PNs + "spPr"));

                        string? embedRid = el.Element(PNs + "blipFill")?.Element(ANs + "blip")?.Attribute(RNs + "embed")?.Value;
                        string? mediaPath = null;
                        long mediaLen = 0;
                        if (!string.IsNullOrEmpty(embedRid) && slideRels.TryGetValue(embedRid, out string? mediaRel))
                        {
                            mediaPath = IndependentXlsxReader.NormalizeZipTarget(slideDir, mediaRel);
                            if (IndependentXlsxReader.FindZipEntry(zip, mediaPath) is { } mediaEntry)
                            {
                                using var mStream = mediaEntry.Open();
                                using var mBuf = new MemoryStream();
                                mStream.CopyTo(mBuf);
                                mediaLen = mBuf.Length;
                            }
                        }

                        shapes.Add(new IndependentPptxShape(id, name, true, mediaPath, mediaLen, ox, oy, scx, scy, descr));
                    }
                    else if (el.Name == PNs + "graphicFrame")
                    {
                        var cNvPr = el.Element(PNs + "nvGraphicFramePr")?.Element(PNs + "cNvPr");
                        int id = int.TryParse(cNvPr?.Attribute("id")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) ? pid : 0;
                        string name = cNvPr?.Attribute("name")?.Value ?? "Table";
                        var gfXfrm = el.Element(PNs + "xfrm") ?? el.Element(ANs + "xfrm");
                        var gfOff = gfXfrm?.Element(ANs + "off");
                        var gfExt = gfXfrm?.Element(ANs + "ext");
                        long ox = long.TryParse(gfOff?.Attribute("x")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long gx) ? gx : 0L;
                        long oy = long.TryParse(gfOff?.Attribute("y")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long gy) ? gy : 0L;
                        long scx = long.TryParse(gfExt?.Attribute("cx")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long gw) ? gw : 0L;
                        long scy = long.TryParse(gfExt?.Attribute("cy")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long gh) ? gh : 0L;

                        var aTbl = el.Descendants(ANs + "tbl").FirstOrDefault();
                        string frameText;
                        if (aTbl is not null)
                        {
                            var rowLines = new List<string>();
                            foreach (var tr in aTbl.Elements(ANs + "tr"))
                            {
                                var cellTexts = tr.Elements(ANs + "tc")
                                    .Select(tc => string.Join(" ", tc.Descendants(ANs + "p")
                                        .Select(p => string.Concat(p.Descendants(ANs + "t").Select(static t => t.Value)).Trim())
                                        .Where(static s => s.Length > 0)));
                                rowLines.Add(string.Join("\t", cellTexts));
                            }
                            frameText = string.Join("\n", rowLines);
                        }
                        else
                        {
                            frameText = string.Join("\n", el.Descendants(ANs + "t").Select(static t => t.Value).Where(static s => s.Length > 0));
                        }

                        shapes.Add(new IndependentPptxShape(id, name, false, null, 0, ox, oy, scx, scy, frameText));
                    }
                }
            }

            string notesText = "";
            foreach (var (_, relTarget) in slideRels)
            {
                if (relTarget.Contains("notesSlide", StringComparison.OrdinalIgnoreCase))
                {
                    string notesPath = IndependentXlsxReader.NormalizeZipTarget(slideDir, relTarget);
                    if (IndependentXlsxReader.FindZipEntry(zip, notesPath) is { } notesEntry)
                    {
                        using var ns = notesEntry.Open();
                        var notesDoc = XDocument.Load(ns);
                        notesText = string.Join("\n", notesDoc.Descendants(ANs + "p")
                            .Select(p => string.Concat(p.Descendants(ANs + "t").Select(static t => t.Value)).Trim())
                            .Where(static s => s.Length > 0 && !int.TryParse(s, out _)));
                    }
                    break;
                }
            }

            slides.Add(new IndependentPptxSlide(slideNum, slidePath, shapes, notesText, rawSha));
        }

        return new IndependentPptxReport(slideW, slideH, slides);
    }

    public static bool VerifyUntouchedSlidesIdentical(
        ReadOnlySpan<byte> baselineBytes,
        ReadOnlySpan<byte> revisedBytes,
        IReadOnlyCollection<int> editedSlideNumbers)
    {
        var baseRep = Inspect(baselineBytes);
        var revRep = Inspect(revisedBytes);
        var editedSet = new HashSet<int>(editedSlideNumbers);

        int common = Math.Min(baseRep.Slides.Count, revRep.Slides.Count);
        for (int i = 0; i < common; i++)
        {
            int slideNum = i + 1;
            if (editedSet.Contains(slideNum))
                continue;

            var bs = baseRep.Slides[i];
            var rs = revRep.Slides[i];
            if (!string.Equals(bs.RawSlideXmlSha256, rs.RawSlideXmlSha256, StringComparison.OrdinalIgnoreCase))
                return false;

            if (bs.Shapes.Count != rs.Shapes.Count)
                return false;

            for (int k = 0; k < bs.Shapes.Count; k++)
            {
                var bsh = bs.Shapes[k];
                var rsh = rs.Shapes[k];
                if (bsh.OffsetX != rsh.OffsetX || bsh.OffsetY != rsh.OffsetY ||
                    bsh.ExtCx != rsh.ExtCx || bsh.ExtCy != rsh.ExtCy ||
                    !string.Equals(bsh.Text, rsh.Text, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static (long Ox, long Oy, long Cx, long Cy) ReadXfrm(XElement? spPr)
    {
        var xfrm = spPr?.Element(ANs + "xfrm");
        if (xfrm is null) return (0, 0, 0, 0);

        var off = xfrm.Element(ANs + "off");
        var ext = xfrm.Element(ANs + "ext");
        long ox = long.TryParse(off?.Attribute("x")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long x) ? x : 0L;
        long oy = long.TryParse(off?.Attribute("y")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long y) ? y : 0L;
        long cx = long.TryParse(ext?.Attribute("cx")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long w) ? w : 0L;
        long cy = long.TryParse(ext?.Attribute("cy")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long h) ? h : 0L;
        return (ox, oy, cx, cy);
    }
}

// ==================== Standalone Byte-Level PDF Verification Reader ====================

public static class IndependentPdfReader
{
    public static IndependentPdfReport Inspect(ReadOnlySpan<byte> pdfBytes)
    {
        if (pdfBytes.Length < 8 || !pdfBytes[..5].SequenceEqual("%PDF-"u8))
            throw new InvalidDataException("Invalid PDF header.");

        string ascii = Encoding.Latin1.GetString(pdfBytes);
        string version = ascii.Substring(5, 3).Trim();
        bool isEncrypted = ascii.Contains("/Encrypt", StringComparison.Ordinal);

        // Parse xref table offsets if present, plus fallback indirect object scan
        var objects = ScanPdfObjectsByXrefAndHeaders(pdfBytes, ascii);
        int rootId = FindRootObjectId(ascii);

        var orderedPages = new List<(int ObjId, string Dict, double W, double H)>();
        if (rootId > 0 && objects.TryGetValue(rootId, out var rootObj))
        {
            int pagesId = ReadIndirectRefId(rootObj.Dict, "/Pages");
            if (pagesId > 0)
            {
                var visited = new HashSet<int>();
                WalkPagesNode(pagesId, 612.0, 792.0, objects, visited, orderedPages);
            }
        }

        if (orderedPages.Count == 0)
        {
            foreach (var kv in objects.OrderBy(static k => k.Key))
            {
                if (HasPdfType(kv.Value.Dict, "Page"))
                    orderedPages.Add((kv.Key, kv.Value.Dict, 612.0, 792.0));
            }
        }

        var pages = new List<IndependentPdfPage>(orderedPages.Count);
        for (int i = 0; i < orderedPages.Count; i++)
        {
            var (_, dict, w, h) = orderedPages[i];
            var (mw, mh) = ParseMediaBoxDims(dict, w, h);
            var symbolFontKeys = ResolveSymbolFontKeys(dict, objects);

            var contentRefs = ParseRefArrayOrSingle(dict, "/Contents");
            using var decompressedConcat = new MemoryStream();
            foreach (int cid in contentRefs)
            {
                if (!objects.TryGetValue(cid, out var cObj) || cObj.Stream is null)
                    continue;
                byte[] decoded = cObj.Dict.Contains("/FlateDecode", StringComparison.Ordinal)
                    ? InflateZlib(cObj.Stream)
                    : cObj.Stream;
                if (decompressedConcat.Length > 0)
                    decompressedConcat.WriteByte((byte)'\n');
                decompressedConcat.Write(decoded, 0, decoded.Length);
            }

            byte[] contentBytes = decompressedConcat.ToArray();
            string contentSha = Convert.ToHexStringLower(SHA256.HashData(contentBytes));
            var (extractedText, filledRectCount, strokedPathCount) = ExtractStreamMetricsAndText(
                Encoding.Latin1.GetString(contentBytes),
                symbolFontKeys);
            var annots = ReadPageAnnotations(dict, objects);

            pages.Add(new IndependentPdfPage(
                PageNumber: i + 1,
                WidthPt: mw,
                HeightPt: mh,
                ExtractedText: extractedText,
                ContentStreamSha256: contentSha,
                Annotations: annots,
                FilledRectCount: filledRectCount,
                StrokedPathCount: strokedPathCount));
        }

        return new IndependentPdfReport(version, pages.Count, isEncrypted, pages);
    }

    public static bool VerifyUntouchedPagesIdentical(
        ReadOnlySpan<byte> baselineBytes,
        ReadOnlySpan<byte> revisedBytes,
        IReadOnlyCollection<int> editedPageNumbers)
    {
        var baseRep = Inspect(baselineBytes);
        var revRep = Inspect(revisedBytes);
        var editedSet = new HashSet<int>(editedPageNumbers);

        int common = Math.Min(baseRep.Pages.Count, revRep.Pages.Count);
        for (int i = 0; i < common; i++)
        {
            int pageNum = i + 1;
            if (editedSet.Contains(pageNum))
                continue;

            var bp = baseRep.Pages[i];
            var rp = revRep.Pages[i];
            if (!string.Equals(bp.ContentStreamSha256, rp.ContentStreamSha256, StringComparison.OrdinalIgnoreCase) ||
                Math.Abs(bp.WidthPt - rp.WidthPt) > 0.01 ||
                Math.Abs(bp.HeightPt - rp.HeightPt) > 0.01)
            {
                return false;
            }
        }

        return true;
    }

    private sealed record PdfObjEntry(string Dict, byte[]? Stream);

    private static Dictionary<int, PdfObjEntry> ScanPdfObjectsByXrefAndHeaders(ReadOnlySpan<byte> bytes, string ascii)
    {
        var map = new Dictionary<int, PdfObjEntry>();

        // Verify startxref -> xref table if present
        int startXrefIdx = ascii.LastIndexOf("startxref", StringComparison.Ordinal);
        if (startXrefIdx >= 0)
        {
            int p = startXrefIdx + "startxref".Length;
            while (p < ascii.Length && char.IsWhiteSpace(ascii[p])) p++;
            int s = p;
            while (p < ascii.Length && char.IsAsciiDigit(ascii[p])) p++;
            if (int.TryParse(ascii.AsSpan(s, p - s), NumberStyles.Integer, CultureInfo.InvariantCulture, out int xrefOffset) &&
                xrefOffset >= 0 && xrefOffset + 4 < ascii.Length &&
                ascii.AsSpan(xrefOffset, 4).SequenceEqual("xref"))
            {
                ParseXrefSection(bytes, ascii, xrefOffset, map);
            }
        }

        // Fill any remaining objects via direct scan
        int cursor = 0;
        while (cursor < ascii.Length)
        {
            int tag = ascii.IndexOf(" 0 obj", cursor, StringComparison.Ordinal);
            if (tag < 0) break;
            int idStart = tag - 1;
            while (idStart >= 0 && char.IsAsciiDigit(ascii[idStart])) idStart--;
            idStart++;
            if (idStart < tag &&
                (idStart == 0 || !char.IsAsciiLetterOrDigit(ascii[idStart - 1])) &&
                int.TryParse(ascii.AsSpan(idStart, tag - idStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            {
                if (!map.ContainsKey(id) && TryReadObjectAt(bytes, ascii, idStart, out var entry, out int nextPos))
                {
                    map[id] = entry;
                    cursor = nextPos;
                    continue;
                }
            }

            cursor = tag + 6;
        }

        return map;
    }

    private static void ParseXrefSection(ReadOnlySpan<byte> bytes, string ascii, int xrefOffset, Dictionary<int, PdfObjEntry> map)
    {
        int linePos = ascii.IndexOf('\n', xrefOffset);
        if (linePos < 0) return;
        linePos++;

        while (linePos < ascii.Length)
        {
            while (linePos < ascii.Length && (ascii[linePos] == '\r' || ascii[linePos] == '\n')) linePos++;
            if (linePos + 7 <= ascii.Length && ascii.AsSpan(linePos, 7).SequenceEqual("trailer"))
                break;

            int lineEnd = ascii.IndexOf('\n', linePos);
            if (lineEnd < 0) lineEnd = ascii.Length;
            string headerLine = ascii[linePos..lineEnd].Trim();
            linePos = lineEnd + 1;

            string[] parts = headerLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int firstId) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count))
            {
                break;
            }

            for (int k = 0; k < count && linePos < ascii.Length; k++)
            {
                int entryEnd = ascii.IndexOf('\n', linePos);
                if (entryEnd < 0) entryEnd = ascii.Length;
                string row = ascii[linePos..entryEnd].Trim();
                linePos = entryEnd + 1;

                string[] cols = row.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length >= 3 && cols[2] == "n" &&
                    int.TryParse(cols[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int byteOff) &&
                    byteOff > 0 && byteOff < bytes.Length)
                {
                    if (TryReadObjectAt(bytes, ascii, byteOff, out var entry, out _))
                        map[firstId + k] = entry;
                }
            }
        }
    }

    private static bool TryReadObjectAt(
        ReadOnlySpan<byte> bytes,
        string ascii,
        int offset,
        out PdfObjEntry entry,
        out int afterEndObj)
    {
        entry = default!;
        afterEndObj = offset;
        int objMarker = ascii.IndexOf("obj", offset, StringComparison.Ordinal);
        if (objMarker < 0 || objMarker - offset > 32)
            return false;

        int bodyStart = objMarker + 3;
        int endObj = ascii.IndexOf("endobj", bodyStart, StringComparison.Ordinal);
        if (endObj < 0)
            return false;

        afterEndObj = endObj + 6;
        int dictClose = ascii.IndexOf(">>", bodyStart, StringComparison.Ordinal);
        if (dictClose >= 0 && dictClose < endObj)
        {
            int p = dictClose + 2;
            while (p < endObj && char.IsWhiteSpace(ascii[p])) p++;
            if (p + 6 <= endObj && ascii.AsSpan(p, 6).SequenceEqual("stream"))
            {
                string dict = ascii[bodyStart..p];
                int streamStart = p + 6;
                if (streamStart < bytes.Length && bytes[streamStart] == '\r') streamStart++;
                if (streamStart < bytes.Length && bytes[streamStart] == '\n') streamStart++;

                int endStream = ascii.IndexOf("endstream", streamStart, StringComparison.Ordinal);
                int declaredLen = ReadDirectInt(dict, "/Length");
                int streamEnd = declaredLen >= 0 && streamStart + declaredLen <= endObj
                    ? streamStart + declaredLen
                    : endStream > streamStart ? TrimCrLfBeforeEndstream(bytes, streamStart, endStream) : streamStart;

                byte[] payload = streamEnd > streamStart ? bytes.Slice(streamStart, streamEnd - streamStart).ToArray() : [];
                entry = new PdfObjEntry(dict, payload);
                return true;
            }
        }

        entry = new PdfObjEntry(ascii[bodyStart..endObj], null);
        return true;
    }

    private static int TrimCrLfBeforeEndstream(ReadOnlySpan<byte> bytes, int start, int end)
    {
        if (end > start && bytes[end - 1] == '\n') end--;
        if (end > start && bytes[end - 1] == '\r') end--;
        return end;
    }

    private static void WalkPagesNode(
        int objId,
        double inhW,
        double inhH,
        Dictionary<int, PdfObjEntry> objects,
        HashSet<int> visited,
        List<(int ObjId, string Dict, double W, double H)> sink)
    {
        if (!visited.Add(objId) || !objects.TryGetValue(objId, out var obj))
            return;

        var (w, h) = ParseMediaBoxDims(obj.Dict, inhW, inhH);
        if (HasPdfType(obj.Dict, "Pages"))
        {
            foreach (int kid in ParseRefArrayOrSingle(obj.Dict, "/Kids"))
                WalkPagesNode(kid, w, h, objects, visited, sink);
        }
        else if (HasPdfType(obj.Dict, "Page"))
        {
            sink.Add((objId, obj.Dict, w, h));
        }
    }

    private static List<IndependentPdfAnnotation> ReadPageAnnotations(string pageDict, Dictionary<int, PdfObjEntry> objects)
    {
        var list = new List<IndependentPdfAnnotation>();
        if (!pageDict.Contains("/Annots", StringComparison.Ordinal))
            return list;

        foreach (int id in ParseRefArrayOrSingle(pageDict, "/Annots"))
        {
            if (objects.TryGetValue(id, out var annObj))
            {
                string subtype = ReadSlashName(annObj.Dict, "/Subtype") ?? "Text";
                var rect = ReadPdfNumberArray(annObj.Dict, "/Rect");
                string contents = ReadParenOrHexString(annObj.Dict, "/Contents");
                string author = ReadParenOrHexString(annObj.Dict, "/T");
                list.Add(new IndependentPdfAnnotation(subtype, rect, contents, author));
            }
        }

        return list;
    }

    private static HashSet<string> ResolveSymbolFontKeys(string pageDict, Dictionary<int, PdfObjEntry> objects)
    {
        var symbolKeys = new HashSet<string>(StringComparer.Ordinal);
        string resourcesDict = "";
        int resRef = ReadIndirectRefId(pageDict, "/Resources");
        if (resRef > 0 && objects.TryGetValue(resRef, out var resObj))
        {
            resourcesDict = resObj.Dict;
        }
        else
        {
            resourcesDict = ExtractInlineDictValue(pageDict, "/Resources");
        }

        if (string.IsNullOrWhiteSpace(resourcesDict))
        {
            int parentRef = ReadIndirectRefId(pageDict, "/Parent");
            if (parentRef > 0 && objects.TryGetValue(parentRef, out var parentObj))
            {
                int parentResRef = ReadIndirectRefId(parentObj.Dict, "/Resources");
                resourcesDict = parentResRef > 0 && objects.TryGetValue(parentResRef, out var pResObj)
                    ? pResObj.Dict
                    : ExtractInlineDictValue(parentObj.Dict, "/Resources");
            }
        }

        if (string.IsNullOrWhiteSpace(resourcesDict))
            return symbolKeys;

        string fontDict = "";
        int fontDictRef = ReadIndirectRefId(resourcesDict, "/Font");
        if (fontDictRef > 0 && objects.TryGetValue(fontDictRef, out var fontDictObj))
        {
            fontDict = fontDictObj.Dict;
        }
        else
        {
            fontDict = ExtractInlineDictValue(resourcesDict, "/Font");
        }

        if (string.IsNullOrWhiteSpace(fontDict))
            return symbolKeys;

        int i = 0;
        while (i < fontDict.Length)
        {
            if (fontDict[i] != '/')
            {
                i++;
                continue;
            }

            int start = i++;
            while (i < fontDict.Length && !IsPdfDelimOrWs(fontDict[i]))
                i++;
            string key = fontDict[start..i];
            if (key is "/Type" or "/Subtype" or "/BaseFont" or "/Encoding")
                continue;

            while (i < fontDict.Length && char.IsWhiteSpace(fontDict[i]))
                i++;

            if (i < fontDict.Length && char.IsAsciiDigit(fontDict[i]))
            {
                int numStart = i;
                while (i < fontDict.Length && char.IsAsciiDigit(fontDict[i]))
                    i++;
                if (int.TryParse(fontDict.AsSpan(numStart, i - numStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fId) &&
                    objects.TryGetValue(fId, out var fObj))
                {
                    string? baseFont = ReadSlashName(fObj.Dict, "/BaseFont");
                    if (!string.IsNullOrEmpty(baseFont) && baseFont.Contains("Symbol", StringComparison.OrdinalIgnoreCase))
                        symbolKeys.Add(key);
                }
            }
            else if (i + 1 < fontDict.Length && fontDict[i] == '<' && fontDict[i + 1] == '<')
            {
                string inlineFont = ReadBalancedPdfDict(fontDict, ref i);
                string? baseFont = ReadSlashName(inlineFont, "/BaseFont");
                if (!string.IsNullOrEmpty(baseFont) && baseFont.Contains("Symbol", StringComparison.OrdinalIgnoreCase))
                    symbolKeys.Add(key);
            }
        }

        return symbolKeys;
    }

    private static string ExtractInlineDictValue(string dict, string key)
    {
        int p = FindDictValuePos(dict, key);
        if (p < 0 || p + 1 >= dict.Length || dict[p] != '<' || dict[p + 1] != '<')
            return "";
        return ReadBalancedPdfDict(dict, ref p);
    }

    private static string ReadBalancedPdfDict(string s, ref int pos)
    {
        int start = pos;
        int depth = 0;
        while (pos < s.Length)
        {
            if (s[pos] == '(')
            {
                _ = ReadLiteralStr(s, ref pos);
                continue;
            }

            if (pos + 1 < s.Length && s[pos] == '<' && s[pos + 1] == '<')
            {
                depth++;
                pos += 2;
                continue;
            }

            if (pos + 1 < s.Length && s[pos] == '>' && s[pos + 1] == '>')
            {
                depth--;
                pos += 2;
                if (depth <= 0)
                    break;
                continue;
            }

            pos++;
        }

        return s[start..pos];
    }

    private static (string ExtractedText, int FilledRectCount, int StrokedPathCount) ExtractStreamMetricsAndText(
        string stream,
        HashSet<string> symbolFontKeys)
    {
        if (string.IsNullOrWhiteSpace(stream))
            return ("", 0, 0);

        var sb = new StringBuilder();
        var operands = new List<string>();
        string activeFont = "/F1";
        double fontSize = 11.0;
        double scaleY = 1.0;
        double lineX = 54.0, lineY = 720.0;
        double curX = 54.0, curY = 720.0;
        double leading = 14.0;

        double prevY = double.NaN;
        double prevEndX = double.NaN;
        double prevFs = 11.0;
        bool hasAnyText = false;

        int pendingRects = 0;
        int pendingSegs = 0;
        int filledRectCount = 0;
        int strokedPathCount = 0;

        void AppendRunText(string decoded)
        {
            if (string.IsNullOrEmpty(decoded))
                return;

            double effFs = Math.Max(4.0, fontSize * scaleY);
            double runW = EstimateStandaloneWidth(decoded, effFs);

            if (!hasAnyText)
            {
                sb.Append(decoded);
                hasAnyText = true;
            }
            else
            {
                double dy = Math.Abs(curY - prevY);
                double sameLineTol = Math.Max(2.8, Math.Min(effFs, prevFs) * 0.35);
                if (dy > sameLineTol)
                {
                    while (sb.Length > 0 && sb[^1] == ' ')
                        sb.Length--;
                    sb.Append('\n');
                    sb.Append(decoded);
                }
                else
                {
                    double dxGap = curX - prevEndX;
                    double gapTol = Math.Max(2.8, effFs * 0.35);
                    if (dxGap > gapTol && sb.Length > 0 && sb[^1] != ' ' && decoded[0] != ' ')
                        sb.Append(' ');
                    sb.Append(decoded);
                }
            }

            prevY = curY;
            prevFs = effFs;
            curX += runW;
            prevEndX = curX;
        }

        int i = 0;
        while (i < stream.Length)
        {
            char c = stream[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '%')
            {
                while (i < stream.Length && stream[i] != '\n' && stream[i] != '\r')
                    i++;
                continue;
            }

            if (c == '(')
            {
                string rawLit = ReadLiteralStr(stream, ref i);
                operands.Add("(" + rawLit);
                continue;
            }

            if (c == '<')
            {
                if (i + 1 < stream.Length && stream[i + 1] == '<')
                {
                    i += 2;
                    continue;
                }

                int hexStart = ++i;
                while (i < stream.Length && stream[i] != '>')
                    i++;
                string rawHex = DecodePdfHexStr(stream[hexStart..i]);
                if (i < stream.Length)
                    i++;
                operands.Add("(" + rawHex);
                continue;
            }

            if (c == '>')
            {
                i += (i + 1 < stream.Length && stream[i + 1] == '>') ? 2 : 1;
                continue;
            }

            if (c is ')' or ']')
            {
                i++;
                continue;
            }

            if (c == '[')
            {
                int arrStart = i;
                int depth = 0;
                while (i < stream.Length)
                {
                    if (stream[i] == '(')
                    {
                        _ = ReadLiteralStr(stream, ref i);
                        continue;
                    }

                    if (stream[i] == '[') depth++;
                    else if (stream[i] == ']')
                    {
                        depth--;
                        if (depth <= 0)
                        {
                            i++;
                            break;
                        }
                    }

                    i++;
                }

                operands.Add(stream[arrStart..i]);
                continue;
            }

            int start = i;
            if (stream[i] == '/')
                i++;
            while (i < stream.Length &&
                   !char.IsWhiteSpace(stream[i]) &&
                   stream[i] is not ('(' or ')' or '[' or ']' or '<' or '>' or '/' or '%'))
            {
                i++;
            }

            string op = stream[start..i];
            switch (op)
            {
                case "BT":
                    lineX = curX;
                    lineY = curY;
                    scaleY = 1.0;
                    operands.Clear();
                    break;
                case "ET":
                    operands.Clear();
                    break;
                case "Tf":
                    if (operands.Count >= 2)
                    {
                        activeFont = operands[^2];
                        if (double.TryParse(operands[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double fs))
                            fontSize = Math.Abs(fs);
                    }
                    operands.Clear();
                    break;
                case "TL":
                    if (operands.Count >= 1 &&
                        double.TryParse(operands[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double tl))
                    {
                        leading = tl;
                    }
                    operands.Clear();
                    break;
                case "Tm":
                    if (operands.Count >= 6 &&
                        double.TryParse(operands[^3], NumberStyles.Float, CultureInfo.InvariantCulture, out double dVal) &&
                        double.TryParse(operands[^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double txVal) &&
                        double.TryParse(operands[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double tyVal))
                    {
                        scaleY = Math.Abs(dVal) > 0.01 ? Math.Abs(dVal) : 1.0;
                        lineX = curX = txVal;
                        lineY = curY = tyVal;
                    }
                    operands.Clear();
                    break;
                case "Td":
                case "TD":
                    if (operands.Count >= 2 &&
                        double.TryParse(operands[^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double dx) &&
                        double.TryParse(operands[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double dy))
                    {
                        lineX += dx;
                        lineY += dy;
                        curX = lineX;
                        curY = lineY;
                        if (op == "TD")
                            leading = -dy;
                    }
                    operands.Clear();
                    break;
                case "T*":
                    lineY -= leading;
                    curX = lineX;
                    curY = lineY;
                    operands.Clear();
                    break;
                case "re":
                    pendingRects++;
                    operands.Clear();
                    break;
                case "m":
                    operands.Clear();
                    break;
                case "l":
                    pendingSegs++;
                    operands.Clear();
                    break;
                case "h":
                    operands.Clear();
                    break;
                case "f":
                case "F":
                case "f*":
                    filledRectCount += Math.Max(pendingRects, pendingSegs >= 3 ? 1 : 0);
                    pendingRects = 0;
                    pendingSegs = 0;
                    operands.Clear();
                    break;
                case "S":
                case "s":
                    strokedPathCount += pendingRects + (pendingSegs > 0 ? 1 : 0);
                    pendingRects = 0;
                    pendingSegs = 0;
                    operands.Clear();
                    break;
                case "B":
                case "B*":
                case "b":
                case "b*":
                    filledRectCount += Math.Max(pendingRects, pendingSegs >= 3 ? 1 : 0);
                    strokedPathCount += pendingRects + (pendingSegs > 0 ? 1 : 0);
                    pendingRects = 0;
                    pendingSegs = 0;
                    operands.Clear();
                    break;
                case "n":
                    pendingRects = 0;
                    pendingSegs = 0;
                    operands.Clear();
                    break;
                case "Tj":
                case "'":
                case "\"":
                {
                    if (op is "'" or "\"")
                    {
                        lineY -= leading;
                        curX = lineX;
                        curY = lineY;
                    }

                    if (operands.Count >= 1)
                    {
                        bool isSym = symbolFontKeys.Contains(activeFont);
                        string raw = operands[^1].StartsWith('(') ? operands[^1][1..] : operands[^1];
                        AppendRunText(DecodeStandaloneBytes(raw, isSym));
                    }
                    operands.Clear();
                    break;
                }
                case "TJ":
                {
                    if (operands.Count >= 1)
                    {
                        bool isSym = symbolFontKeys.Contains(activeFont);
                        AppendRunText(DecodeStandaloneTjArray(operands[^1], isSym));
                    }
                    operands.Clear();
                    break;
                }
                default:
                    if (op.Length > 0 && (op[0] == '/' || char.IsAsciiDigit(op[0]) || op[0] is '-' or '+' or '.'))
                        operands.Add(op);
                    else
                        operands.Clear();
                    break;
            }
        }

        return (sb.ToString().Trim(), filledRectCount, strokedPathCount);
    }

    private static string DecodeStandaloneTjArray(string rawArr, bool isSymbolFont)
    {
        var sb = new StringBuilder();
        int i = 0;
        while (i < rawArr.Length)
        {
            if (rawArr[i] == '(')
            {
                string raw = ReadLiteralStr(rawArr, ref i);
                sb.Append(DecodeStandaloneBytes(raw, isSymbolFont));
            }
            else if (rawArr[i] == '<')
            {
                int hs = ++i;
                while (i < rawArr.Length && rawArr[i] != '>')
                    i++;
                string rawHex = DecodePdfHexStr(rawArr[hs..i]);
                sb.Append(DecodeStandaloneBytes(rawHex, isSymbolFont));
                if (i < rawArr.Length)
                    i++;
            }
            else if (rawArr[i] == '-' && i + 1 < rawArr.Length && char.IsAsciiDigit(rawArr[i + 1]))
            {
                int ks = i++;
                while (i < rawArr.Length && (char.IsAsciiDigit(rawArr[i]) || rawArr[i] == '.'))
                    i++;
                if (double.TryParse(rawArr.AsSpan(ks, i - ks), NumberStyles.Float, CultureInfo.InvariantCulture, out double kern) && kern < -180)
                    sb.Append(' ');
            }
            else
            {
                i++;
            }
        }

        return sb.ToString();
    }

    private static double EstimateStandaloneWidth(string text, double fontSize)
    {
        double units = 0.0;
        foreach (char c in text)
        {
            units += c switch
            {
                'i' or 'l' or 'I' or '.' or ',' or ':' or ';' or '!' or '|' or '\'' => 0.28,
                ' ' => 0.28,
                'm' or 'w' or 'M' or 'W' or '—' or '↔' or '→' or '←' => 0.90,
                _ when char.IsUpper(c) => 0.67,
                _ => 0.56
            };
        }

        return units * fontSize;
    }

    private static string DecodeStandaloneBytes(string latin1Packed, bool isSymbolFont)
    {
        var sb = new StringBuilder(latin1Packed.Length);
        foreach (char ch in latin1Packed)
        {
            byte b = (byte)(ch & 0xFF);
            sb.Append(isSymbolFont ? MapSymbolByteToChar(b) : MapWinAnsiByteToChar(b));
        }

        return sb.ToString();
    }

    private static char MapWinAnsiByteToChar(byte b) => b switch
    {
        0x80 => '\u20AC',
        0x82 => '\u201A',
        0x83 => '\u0192',
        0x84 => '\u201E',
        0x85 => '\u2026',
        0x86 => '\u2020',
        0x87 => '\u2021',
        0x88 => '\u02C6',
        0x89 => '\u2030',
        0x8A => '\u0160',
        0x8B => '\u2039',
        0x8C => '\u0152',
        0x8E => '\u017D',
        0x91 => '\u2018',
        0x92 => '\u2019',
        0x93 => '\u201C',
        0x94 => '\u201D',
        0x95 => '\u2022',
        0x96 => '\u2013',
        0x97 => '\u2014',
        0x98 => '\u02DC',
        0x99 => '\u2122',
        0x9A => '\u0161',
        0x9B => '\u203A',
        0x9C => '\u0153',
        0x9E => '\u017E',
        0x9F => '\u0178',
        0xA0 => ' ',
        _ => (char)b
    };

    private static char MapSymbolByteToChar(byte b) => b switch
    {
        0x22 => '\u2200',
        0x24 => '\u2203',
        0x27 => '\u220B',
        0x2A => '\u2217',
        0x2D => '\u2212',
        0x40 => '\u2245',
        0x41 => '\u0391',
        0x42 => '\u0392',
        0x43 => '\u03A7',
        0x44 => '\u0394',
        0x45 => '\u0395',
        0x46 => '\u03A6',
        0x47 => '\u0393',
        0x48 => '\u0397',
        0x49 => '\u0399',
        0x4B => '\u039A',
        0x4C => '\u039B',
        0x4D => '\u039C',
        0x4E => '\u039D',
        0x4F => '\u039F',
        0x50 => '\u03A0',
        0x51 => '\u0398',
        0x52 => '\u03A1',
        0x53 => '\u03A3',
        0x54 => '\u03A4',
        0x55 => '\u03A5',
        0x56 => '\u03C2',
        0x57 => '\u03A9',
        0x58 => '\u039E',
        0x59 => '\u03A8',
        0x5A => '\u0396',
        0x5C => '\u2234',
        0x5E => '\u22A5',
        0x61 => '\u03B1',
        0x62 => '\u03B2',
        0x63 => '\u03C7',
        0x64 => '\u03B4',
        0x65 => '\u03B5',
        0x66 => '\u03C6',
        0x67 => '\u03B3',
        0x68 => '\u03B7',
        0x69 => '\u03B9',
        0x6B => '\u03BA',
        0x6C => '\u03BB',
        0x6D => '\u03BC',
        0x6E => '\u03BD',
        0x6F => '\u03BF',
        0x70 => '\u03C0',
        0x71 => '\u03B8',
        0x72 => '\u03C1',
        0x73 => '\u03C3',
        0x74 => '\u03C4',
        0x75 => '\u03C5',
        0x77 => '\u03C9',
        0x78 => '\u03BE',
        0x79 => '\u03C8',
        0x7A => '\u03B6',
        0xA0 => '\u20AC',
        0xA2 => '\u2032',
        0xA3 => '\u2264',
        0xA4 => '\u2044',
        0xA5 => '\u221E',
        0xA6 => '\u0192',
        0xA7 => '\u2663',
        0xA8 => '\u2666',
        0xA9 => '\u2665',
        0xAA => '\u2660',
        0xAB => '\u2194',
        0xAC => '\u2190',
        0xAD => '\u2191',
        0xAE => '\u2192',
        0xAF => '\u2193',
        0xB0 => '\u00B0',
        0xB1 => '\u00B1',
        0xB2 => '\u2033',
        0xB3 => '\u2265',
        0xB4 => '\u00D7',
        0xB5 => '\u221D',
        0xB6 => '\u2202',
        0xB7 => '\u2022',
        0xB8 => '\u00F7',
        0xB9 => '\u2260',
        0xBA => '\u2261',
        0xBB => '\u2248',
        0xBC => '\u2026',
        0xC4 => '\u2297',
        0xC5 => '\u2295',
        0xC6 => '\u2205',
        0xC7 => '\u2229',
        0xC8 => '\u222A',
        0xC9 => '\u2283',
        0xCA => '\u2287',
        0xCB => '\u2284',
        0xCC => '\u2282',
        0xCD => '\u2286',
        0xCE => '\u2208',
        0xCF => '\u2209',
        0xD0 => '\u2220',
        0xD1 => '\u2207',
        0xD5 => '\u220F',
        0xD6 => '\u221A',
        0xD7 => '\u22C5',
        0xD8 => '\u00AC',
        0xD9 => '\u2227',
        0xDA => '\u2228',
        0xDB => '\u21D4',
        0xDC => '\u21D0',
        0xDD => '\u21D1',
        0xDE => '\u21D2',
        0xDF => '\u21D3',
        0xE0 => '\u25CA',
        0xE5 => '\u2211',
        0xF2 => '\u222B',
        _ => (char)b
    };

    private static string ReadLiteralStr(string s, ref int i)
    {
        i++; // '('
        var sb = new StringBuilder();
        int depth = 1;
        while (i < s.Length && depth > 0)
        {
            char c = s[i++];
            if (c == '\\' && i < s.Length)
            {
                char esc = s[i++];
                switch (esc)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case '(': sb.Append('('); break;
                    case ')': sb.Append(')'); break;
                    case '\\': sb.Append('\\'); break;
                    case '\r':
                        if (i < s.Length && s[i] == '\n') i++;
                        break;
                    case '\n':
                        break;
                    default:
                        if (esc is >= '0' and <= '7')
                        {
                            int oct = esc - '0';
                            for (int k = 0; k < 2 && i < s.Length && s[i] is >= '0' and <= '7'; k++)
                                oct = (oct * 8) + (s[i++] - '0');
                            sb.Append((char)(oct & 0xFF));
                        }
                        else
                        {
                            sb.Append(esc);
                        }
                        break;
                }
            }
            else if (c == '(') { depth++; sb.Append('('); }
            else if (c == ')')
            {
                depth--;
                if (depth > 0) sb.Append(')');
            }
            else sb.Append(c);
        }

        return sb.ToString();
    }

    private static byte[] InflateZlib(byte[] data)
    {
        using var input = new MemoryStream(data, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        zlib.CopyTo(outMs);
        return outMs.ToArray();
    }

    private static int FindRootObjectId(string ascii)
    {
        int tr = ascii.LastIndexOf("trailer", StringComparison.Ordinal);
        return tr >= 0 ? ReadIndirectRefId(ascii[tr..], "/Root") : -1;
    }

    private static bool IsPdfDelimOrWs(char c) =>
        char.IsWhiteSpace(c) || c is '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';

    private static int FindDictValuePos(string dict, string key)
    {
        int i = 0;
        int dictDepth = 0;
        while (i < dict.Length)
        {
            char c = dict[i];
            if (c == '%')
            {
                while (i < dict.Length && dict[i] != '\n' && dict[i] != '\r')
                    i++;
                continue;
            }

            if (c == '(')
            {
                _ = ReadLiteralStr(dict, ref i);
                continue;
            }

            if (c == '<')
            {
                if (i + 1 < dict.Length && dict[i + 1] == '<')
                {
                    dictDepth++;
                    i += 2;
                    continue;
                }

                i++;
                while (i < dict.Length && dict[i] != '>')
                    i++;
                if (i < dict.Length)
                    i++;
                continue;
            }

            if (c == '>' && i + 1 < dict.Length && dict[i + 1] == '>')
            {
                if (dictDepth > 0)
                    dictDepth--;
                i += 2;
                continue;
            }

            if (c == '/')
            {
                int nameStart = i++;
                while (i < dict.Length && !IsPdfDelimOrWs(dict[i]))
                    i++;

                if (dictDepth <= 1 &&
                    i - nameStart == key.Length &&
                    dict.AsSpan(nameStart, key.Length).Equals(key.AsSpan(), StringComparison.Ordinal))
                {
                    int p = i;
                    while (p < dict.Length && char.IsWhiteSpace(dict[p]))
                        p++;
                    return p;
                }

                continue;
            }

            i++;
        }

        return -1;
    }

    private static string DecodePdfHexStr(string hex)
    {
        var clean = new StringBuilder(hex.Length);
        foreach (char c in hex)
        {
            if (Uri.IsHexDigit(c))
                clean.Append(c);
        }

        if ((clean.Length & 1) == 1)
            clean.Append('0');

        byte[] raw = Convert.FromHexString(clean.ToString());
        return Encoding.Latin1.GetString(raw);
    }

    private static int ReadIndirectRefId(string dict, string key)
    {
        int p = FindDictValuePos(dict, key);
        if (p < 0) return -1;
        int s = p;
        while (p < dict.Length && char.IsAsciiDigit(dict[p])) p++;
        return s < p && int.TryParse(dict.AsSpan(s, p - s), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ? id : -1;
    }

    private static int ReadDirectInt(string dict, string key)
    {
        int p = FindDictValuePos(dict, key);
        if (p < 0) return -1;
        int s = p;
        while (p < dict.Length && char.IsAsciiDigit(dict[p])) p++;
        if (s == p) return -1;
        int next = p;
        while (next < dict.Length && char.IsWhiteSpace(dict[next])) next++;
        if (next + 3 <= dict.Length && dict[next] == '0' && char.IsWhiteSpace(dict[next + 1]) && dict[next + 2] == 'R')
            return -1;
        return int.TryParse(dict.AsSpan(s, p - s), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1;
    }

    private static List<int> ParseRefArrayOrSingle(string dict, string key)
    {
        var res = new List<int>();
        int p = FindDictValuePos(dict, key);
        if (p < 0) return res;
        if (p < dict.Length && dict[p] == '[')
        {
            int end = dict.IndexOf(']', p + 1);
            if (end < 0) end = dict.Length;
            string[] toks = dict[(p + 1)..end].Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
            for (int t = 0; t + 2 < toks.Length; t++)
            {
                if (toks[t + 2] == "R" && int.TryParse(toks[t], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                {
                    res.Add(id);
                    t += 2;
                }
            }
        }
        else
        {
            int s = p;
            while (p < dict.Length && char.IsAsciiDigit(dict[p])) p++;
            if (s < p && int.TryParse(dict.AsSpan(s, p - s), NumberStyles.Integer, CultureInfo.InvariantCulture, out int single) && single > 0)
            {
                res.Add(single);
            }
        }

        return res;
    }

    private static bool HasPdfType(string dict, string typeName) =>
        string.Equals(ReadSlashName(dict, "/Type"), typeName, StringComparison.Ordinal);

    private static (double W, double H) ParseMediaBoxDims(string dict, double defW, double defH)
    {
        var arr = ReadPdfNumberArray(dict, "/MediaBox");
        return arr.Count >= 4 ? (Math.Abs(arr[2] - arr[0]), Math.Abs(arr[3] - arr[1])) : (defW, defH);
    }

    private static List<double> ReadPdfNumberArray(string dict, string key)
    {
        var list = new List<double>();
        int p = FindDictValuePos(dict, key);
        if (p < 0 || p >= dict.Length || dict[p] != '[') return list;
        int close = dict.IndexOf(']', p + 1);
        if (close < 0) return list;
        foreach (string tok in dict[(p + 1)..close].Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                list.Add(d);
        }

        return list;
    }

    private static string? ReadSlashName(string dict, string key)
    {
        int p = FindDictValuePos(dict, key);
        if (p < 0 || p >= dict.Length || dict[p] != '/') return null;
        p++;
        int s = p;
        while (p < dict.Length && !IsPdfDelimOrWs(dict[p]))
            p++;
        return dict[s..p];
    }

    private static string ReadParenOrHexString(string dict, string key)
    {
        int p = FindDictValuePos(dict, key);
        if (p < 0) return "";
        if (p < dict.Length && dict[p] == '(')
            return DecodeStandaloneBytes(ReadLiteralStr(dict, ref p), isSymbolFont: false);
        if (p < dict.Length && dict[p] == '<' && (p + 1 >= dict.Length || dict[p + 1] != '<'))
        {
            int end = dict.IndexOf('>', p + 1);
            if (end > p)
                return DecodeStandaloneBytes(DecodePdfHexStr(dict[(p + 1)..end]), isSymbolFont: false);
        }

        return "";
    }
}

// ==================== Unified Independent Verifier ====================

public static class IndependentArtifactVerifier
{
    public static IndependentVerificationSummary Verify(
        string fileName,
        ReadOnlySpan<byte> artifactBytes,
        ReadOnlySpan<byte> baselineBytes = default,
        IReadOnlyCollection<int>? editedIndicesOrPages = null)
    {
        if (!ArtifactFormatters.TryDetectArtifactFormat(fileName, null, artifactBytes, out var format))
        {
            return new IndependentVerificationSummary(
                ArtifactFormat.PlainText,
                IsValid: false,
                FormulasMatch: null,
                ChartsIntact: null,
                TrackedChangesCount: 0,
                UntouchedContentIdentical: null,
                PdfPagesCount: 0,
                AnnotationsCount: 0,
                Issues: [$"Could not detect artifact format for '{fileName}'."]);
        }

        var issues = new List<string>();
        bool hasBaseline = !baselineBytes.IsEmpty;
        var edited = editedIndicesOrPages ?? [];

        switch (format)
        {
            case ArtifactFormat.Docx:
            {
                var doc = IndependentDocxReader.Inspect(artifactBytes);
                bool? untouchedOk = hasBaseline && edited.Count > 0
                    ? IndependentDocxReader.VerifyUntouchedParagraphsIdentical(baselineBytes, artifactBytes, edited)
                    : hasBaseline ? true : null;
                if (untouchedOk == false)
                    issues.Add("One or more untouched DOCX paragraphs changed style or text.");
                if (doc.Paragraphs.Count == 0 && doc.Tables.Count == 0)
                    issues.Add("DOCX contains zero paragraphs and zero tables.");

                return new IndependentVerificationSummary(
                    Format: ArtifactFormat.Docx,
                    IsValid: issues.Count == 0,
                    FormulasMatch: null,
                    ChartsIntact: null,
                    TrackedChangesCount: doc.TrackedChangesCount,
                    UntouchedContentIdentical: untouchedOk,
                    PdfPagesCount: 0,
                    AnnotationsCount: 0,
                    Issues: issues,
                    Docx: doc);
            }

            case ArtifactFormat.Xlsx:
            {
                var xl = IndependentXlsxReader.Inspect(artifactBytes);
                if (!xl.AllFormulasMatchCache)
                    issues.Add("One or more XLSX formula cells have cached <v> values that do not match independent recalculation.");
                if (!xl.AllChartsIntact)
                    issues.Add("One or more XLSX DrawingML charts have broken sheet/range references or stale series caches.");

                return new IndependentVerificationSummary(
                    Format: ArtifactFormat.Xlsx,
                    IsValid: issues.Count == 0,
                    FormulasMatch: xl.AllFormulasMatchCache,
                    ChartsIntact: xl.AllChartsIntact,
                    TrackedChangesCount: 0,
                    UntouchedContentIdentical: null,
                    PdfPagesCount: 0,
                    AnnotationsCount: 0,
                    Issues: issues,
                    Xlsx: xl);
            }

            case ArtifactFormat.Pptx:
            {
                var ppt = IndependentPptxReader.Inspect(artifactBytes);
                bool? untouchedOk = hasBaseline
                    ? IndependentPptxReader.VerifyUntouchedSlidesIdentical(baselineBytes, artifactBytes, edited)
                    : null;
                if (untouchedOk == false)
                    issues.Add("One or more untouched PPTX slides had layout coordinates or XML modified.");
                if (ppt.Slides.Count == 0)
                    issues.Add("PPTX presentation contains zero slides.");

                return new IndependentVerificationSummary(
                    Format: ArtifactFormat.Pptx,
                    IsValid: issues.Count == 0,
                    FormulasMatch: null,
                    ChartsIntact: null,
                    TrackedChangesCount: 0,
                    UntouchedContentIdentical: untouchedOk,
                    PdfPagesCount: 0,
                    AnnotationsCount: 0,
                    Issues: issues,
                    Pptx: ppt);
            }

            case ArtifactFormat.Pdf:
            {
                var pdf = IndependentPdfReader.Inspect(artifactBytes);
                bool? untouchedOk = hasBaseline
                    ? IndependentPdfReader.VerifyUntouchedPagesIdentical(baselineBytes, artifactBytes, edited)
                    : null;
                if (untouchedOk == false)
                    issues.Add("One or more untouched PDF pages changed content stream or dimensions.");
                if (pdf.PageCount == 0)
                    issues.Add("PDF document contains zero pages.");

                int annotsCount = pdf.Pages.Sum(static p => p.Annotations.Count);
                return new IndependentVerificationSummary(
                    Format: ArtifactFormat.Pdf,
                    IsValid: issues.Count == 0,
                    FormulasMatch: null,
                    ChartsIntact: null,
                    TrackedChangesCount: 0,
                    UntouchedContentIdentical: untouchedOk,
                    PdfPagesCount: pdf.PageCount,
                    AnnotationsCount: annotsCount,
                    Issues: issues,
                    Pdf: pdf);
            }

            default:
            {
                string decoded = Encoding.UTF8.GetString(artifactBytes);
                bool nonEmpty = decoded.Length > 0;
                if (!nonEmpty)
                    issues.Add("Text artifact is empty.");
                return new IndependentVerificationSummary(
                    Format: format,
                    IsValid: nonEmpty,
                    FormulasMatch: null,
                    ChartsIntact: null,
                    TrackedChangesCount: 0,
                    UntouchedContentIdentical: null,
                    PdfPagesCount: 0,
                    AnnotationsCount: 0,
                    Issues: issues);
            }
        }
    }
}

// ==================== Sample Fixture Corpus & Empirical Engine Evaluator ====================

public static class SampleArtifactCorpus
{
    public static readonly IReadOnlyList<string> FixtureFileNames =
    [
        "quarterly-brief.docx",
        "revenue-forecast.xlsx",
        "product-roadmap.pptx",
        "architecture-overview.pdf",
        "metrics.csv",
        "design-notes.md",
        "service-config.json",
        "OrderProcessor.cs"
    ];

    public static IReadOnlyList<string> EnsureCorpusFiles(string corpusDirectory, bool overwrite = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(corpusDirectory);
        Directory.CreateDirectory(corpusDirectory);

        var writtenPaths = new List<string>(FixtureFileNames.Count);

        WriteIfNeeded(Path.Combine(corpusDirectory, "quarterly-brief.docx"), overwrite, BuildCorpusDocxBytes, writtenPaths);
        WriteIfNeeded(Path.Combine(corpusDirectory, "revenue-forecast.xlsx"), overwrite, BuildCorpusXlsxBytes, writtenPaths);
        WriteIfNeeded(Path.Combine(corpusDirectory, "product-roadmap.pptx"), overwrite, BuildCorpusPptxBytes, writtenPaths);
        WriteIfNeeded(Path.Combine(corpusDirectory, "architecture-overview.pdf"), overwrite, BuildCorpusPdfBytes, writtenPaths);
        WriteIfNeeded(Path.Combine(corpusDirectory, "metrics.csv"), overwrite, BuildCorpusCsvBytes, writtenPaths);
        WriteIfNeeded(Path.Combine(corpusDirectory, "design-notes.md"), overwrite, BuildCorpusMarkdownBytes, writtenPaths);
        WriteIfNeeded(Path.Combine(corpusDirectory, "service-config.json"), overwrite, BuildCorpusJsonBytes, writtenPaths);
        WriteIfNeeded(Path.Combine(corpusDirectory, "OrderProcessor.cs"), overwrite, BuildCorpusCSharpBytes, writtenPaths);

        return writtenPaths;
    }

    private static void WriteIfNeeded(string path, bool overwrite, Func<byte[]> builder, List<string> sink)
    {
        if (overwrite || !File.Exists(path) || new FileInfo(path).Length == 0)
        {
            byte[] bytes = builder();
            string temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }

        sink.Add(path);
    }

    // Independently authored ECMA-376 DOCX fixture (zero shared writer code)
    private static byte[] BuildCorpusDocxBytes()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteUtf8Entry(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                  <Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/>
                </Types>
                """);

            WriteUtf8Entry(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "word/_rels/document.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rIdStyles" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "word/styles.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/></w:style>
                  <w:style w:type="paragraph" w:styleId="Title"><w:name w:val="Title"/><w:rPr><w:b/><w:sz w:val="48"/></w:rPr></w:style>
                  <w:style w:type="paragraph" w:styleId="Heading1"><w:name w:val="heading 1"/><w:rPr><w:b/><w:color w:val="83475A"/><w:sz w:val="34"/></w:rPr></w:style>
                  <w:style w:type="paragraph" w:styleId="Heading2"><w:name w:val="heading 2"/><w:rPr><w:b/><w:sz w:val="28"/></w:rPr></w:style>
                  <w:style w:type="paragraph" w:styleId="ListParagraph"><w:name w:val="List Paragraph"/></w:style>
                </w:styles>
                """);

            WriteUtf8Entry(zip, "word/document.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body>
                    <w:p><w:pPr><w:pStyle w:val="Title"/></w:pPr><w:r><w:rPr><w:b/><w:color w:val="2C1D24"/></w:rPr><w:t>Q4 Engineering &amp; Revenue Operations Brief</w:t></w:r></w:p>
                    <w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:rPr><w:b/><w:color w:val="83475A"/></w:rPr><w:t>1. Executive Summary</w:t></w:r></w:p>
                    <w:p><w:pPr><w:pStyle w:val="Normal"/></w:pPr><w:r><w:rPr><w:b/><w:color w:val="83475A"/></w:rPr><w:t xml:space="preserve">Quarterly ARR grew 24% year-over-year </w:t></w:r><w:r><w:rPr><w:i/></w:rPr><w:t>with 99.95% worker isolation availability across enterprise deployments.</w:t></w:r></w:p>
                    <w:p><w:pPr><w:pStyle w:val="Heading2"/></w:pPr><w:r><w:rPr><w:b/></w:rPr><w:t>2. Key Operational Highlights</w:t></w:r></w:p>
                    <w:p><w:pPr><w:pStyle w:val="ListParagraph"/></w:pPr><w:r><w:t>Zero host crashes across 120,000 isolated document worker jobs.</w:t></w:r></w:p>
                    <w:p><w:pPr><w:pStyle w:val="ListParagraph"/></w:pPr><w:r><w:t>Full round-trip tracked changes and deterministic spreadsheet recalculation.</w:t></w:r></w:p>
                    <w:tbl>
                      <w:tr>
                        <w:tc><w:p><w:r><w:rPr><w:b/></w:rPr><w:t>Region</w:t></w:r></w:p></w:tc>
                        <w:tc><w:p><w:r><w:rPr><w:b/></w:rPr><w:t>Q4 Revenue ($K)</w:t></w:r></w:p></w:tc>
                        <w:tc><w:p><w:r><w:rPr><w:b/></w:rPr><w:t>Status</w:t></w:r></w:p></w:tc>
                      </w:tr>
                      <w:tr>
                        <w:tc><w:p><w:r><w:t>North America</w:t></w:r></w:p></w:tc>
                        <w:tc><w:p><w:r><w:t>1850</w:t></w:r></w:p></w:tc>
                        <w:tc><w:p><w:r><w:t>On Track</w:t></w:r></w:p></w:tc>
                      </w:tr>
                      <w:tr>
                        <w:tc><w:p><w:r><w:t>EMEA</w:t></w:r></w:p></w:tc>
                        <w:tc><w:p><w:r><w:t>1120</w:t></w:r></w:p></w:tc>
                        <w:tc><w:p><w:r><w:t>Expanding</w:t></w:r></w:p></w:tc>
                      </w:tr>
                    </w:tbl>
                    <w:sectPr><w:pgSz w:w="12240" w:h="15840"/></w:sectPr>
                  </w:body>
                </w:document>
                """);
        }

        return ms.ToArray();
    }

    // Independently authored ECMA-376 XLSX fixture with 2 worksheets, formulas, and DrawingML barChart
    private static byte[] BuildCorpusXlsxBytes()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteUtf8Entry(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/drawings/drawing1.xml" ContentType="application/vnd.openxmlformats-officedocument.drawing+xml"/>
                  <Override PartName="/xl/charts/chart1.xml" ContentType="application/vnd.openxmlformats-officedocument.drawingml.chart+xml"/>
                </Types>
                """);

            WriteUtf8Entry(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "xl/workbook.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets>
                    <sheet name="Summary" sheetId="1" r:id="rId1"/>
                    <sheet name="Regional" sheetId="2" r:id="rId2"/>
                  </sheets>
                </workbook>
                """);

            WriteUtf8Entry(zip, "xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "xl/worksheets/sheet1.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheetData>
                    <row r="1">
                      <c r="A1" t="inlineStr"><is><t>Quarter</t></is></c>
                      <c r="B1" t="inlineStr"><is><t>Revenue</t></is></c>
                      <c r="C1" t="inlineStr"><is><t>Status</t></is></c>
                    </row>
                    <row r="2">
                      <c r="A2" t="inlineStr"><is><t>Q1</t></is></c>
                      <c r="B2"><v>1200</v></c>
                      <c r="C2" t="str"><f>IF(B2&gt;=1000,"Strong","Watch")</f><v>Strong</v></c>
                    </row>
                    <row r="3">
                      <c r="A3" t="inlineStr"><is><t>Q2</t></is></c>
                      <c r="B3"><v>1450</v></c>
                      <c r="C3" t="str"><f>IF(B3&gt;=1000,"Strong","Watch")</f><v>Strong</v></c>
                    </row>
                    <row r="4">
                      <c r="A4" t="inlineStr"><is><t>Q3</t></is></c>
                      <c r="B4"><v>1680</v></c>
                      <c r="C4" t="str"><f>IF(B4&gt;=1000,"Strong","Watch")</f><v>Strong</v></c>
                    </row>
                    <row r="5">
                      <c r="A5" t="inlineStr"><is><t>Q4</t></is></c>
                      <c r="B5"><f>Regional!B4</f><v>2970</v></c>
                      <c r="C5" t="str"><f>IF(B5&gt;=1000,"Strong","Watch")</f><v>Strong</v></c>
                    </row>
                    <row r="6">
                      <c r="A6" t="inlineStr"><is><t>Annual Total</t></is></c>
                      <c r="B6"><f>SUM(B2:B5)</f><v>7300</v></c>
                      <c r="C6"><f>AVERAGE(B2:B5)</f><v>1825</v></c>
                    </row>
                  </sheetData>
                  <drawing r:id="rId1"/>
                </worksheet>
                """);

            WriteUtf8Entry(zip, "xl/worksheets/_rels/sheet1.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing" Target="../drawings/drawing1.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "xl/worksheets/sheet2.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <sheetData>
                    <row r="1">
                      <c r="A1" t="inlineStr"><is><t>Region</t></is></c>
                      <c r="B1" t="inlineStr"><is><t>Q4 Revenue</t></is></c>
                    </row>
                    <row r="2">
                      <c r="A2" t="inlineStr"><is><t>North America</t></is></c>
                      <c r="B2"><v>1850</v></c>
                    </row>
                    <row r="3">
                      <c r="A3" t="inlineStr"><is><t>EMEA</t></is></c>
                      <c r="B3"><v>1120</v></c>
                    </row>
                    <row r="4">
                      <c r="A4" t="inlineStr"><is><t>Combined Q4</t></is></c>
                      <c r="B4"><f>SUM(B2:B3)</f><v>2970</v></c>
                    </row>
                  </sheetData>
                </worksheet>
                """);

            WriteUtf8Entry(zip, "xl/drawings/drawing1.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <xdr:wsDr xmlns:xdr="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <xdr:twoCellAnchor>
                    <xdr:from><xdr:col>4</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>1</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from>
                    <xdr:to><xdr:col>11</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>14</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:to>
                    <xdr:graphicFrame>
                      <xdr:nvGraphicFramePr><xdr:cNvPr id="2" name="Revenue Forecast Chart"/><xdr:cNvGraphicFramePr/></xdr:nvGraphicFramePr>
                      <xdr:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/></xdr:xfrm>
                      <a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/chart"><c:chart r:id="rId1"/></a:graphicData></a:graphic>
                    </xdr:graphicFrame>
                    <xdr:clientData/>
                  </xdr:twoCellAnchor>
                </xdr:wsDr>
                """);

            WriteUtf8Entry(zip, "xl/drawings/_rels/drawing1.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/chart" Target="../charts/chart1.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "xl/charts/chart1.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <c:chartSpace xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
                  <c:chart>
                    <c:title><c:tx><c:rich><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>Quarterly Revenue Forecast</a:t></a:r></a:p></c:rich></c:tx></c:title>
                    <c:plotArea>
                      <c:barChart>
                        <c:barDir val="col"/>
                        <c:grouping val="clustered"/>
                        <c:ser>
                          <c:idx val="0"/><c:order val="0"/>
                          <c:tx><c:v>Revenue</c:v></c:tx>
                          <c:cat>
                            <c:strRef>
                              <c:f>Summary!$A$2:$A$5</c:f>
                              <c:strCache>
                                <c:ptCount val="4"/>
                                <c:pt idx="0"><c:v>Q1</c:v></c:pt>
                                <c:pt idx="1"><c:v>Q2</c:v></c:pt>
                                <c:pt idx="2"><c:v>Q3</c:v></c:pt>
                                <c:pt idx="3"><c:v>Q4</c:v></c:pt>
                              </c:strCache>
                            </c:strRef>
                          </c:cat>
                          <c:val>
                            <c:numRef>
                              <c:f>Summary!$B$2:$B$5</c:f>
                              <c:numCache>
                                <c:formatCode>General</c:formatCode>
                                <c:ptCount val="4"/>
                                <c:pt idx="0"><c:v>1200</c:v></c:pt>
                                <c:pt idx="1"><c:v>1450</c:v></c:pt>
                                <c:pt idx="2"><c:v>1680</c:v></c:pt>
                                <c:pt idx="3"><c:v>2970</c:v></c:pt>
                              </c:numCache>
                            </c:numRef>
                          </c:val>
                        </c:ser>
                        <c:axId val="1"/><c:axId val="2"/>
                      </c:barChart>
                      <c:catAx><c:axId val="1"/><c:scaling><c:orientation val="minMax"/></c:scaling><c:axPos val="b"/><c:crossAx val="2"/></c:catAx>
                      <c:valAx><c:axId val="2"/><c:scaling><c:orientation val="minMax"/></c:scaling><c:axPos val="l"/><c:crossAx val="1"/></c:valAx>
                    </c:plotArea>
                  </c:chart>
                </c:chartSpace>
                """);
        }

        return ms.ToArray();
    }

    // Independently authored ECMA-376 PPTX fixture with 3 slides, speaker notes, and embedded PNG asset on Slide 2
    private static byte[] BuildCorpusPptxBytes()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteUtf8Entry(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Default Extension="png" ContentType="image/png"/>
                  <Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>
                  <Override PartName="/ppt/slideMasters/slideMaster1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml"/>
                  <Override PartName="/ppt/slideLayouts/slideLayout1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml"/>
                  <Override PartName="/ppt/slides/slide1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>
                  <Override PartName="/ppt/slides/slide2.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>
                  <Override PartName="/ppt/slides/slide3.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>
                  <Override PartName="/ppt/notesSlides/notesSlide1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.notesSlide+xml"/>
                  <Override PartName="/ppt/notesSlides/notesSlide2.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.notesSlide+xml"/>
                </Types>
                """);

            WriteUtf8Entry(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="ppt/presentation.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "ppt/presentation.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <p:presentation xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rIdMaster"/></p:sldMasterIdLst>
                  <p:sldIdLst>
                    <p:sldId id="256" r:id="rIdSlide1"/>
                    <p:sldId id="257" r:id="rIdSlide2"/>
                    <p:sldId id="258" r:id="rIdSlide3"/>
                  </p:sldIdLst>
                  <p:sldSz cx="12192000" cy="6858000" type="screen16x9"/>
                  <p:notesSz cx="6858000" cy="9144000"/>
                </p:presentation>
                """);

            WriteUtf8Entry(zip, "ppt/_rels/presentation.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rIdMaster" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="slideMasters/slideMaster1.xml"/>
                  <Relationship Id="rIdSlide1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide1.xml"/>
                  <Relationship Id="rIdSlide2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide2.xml"/>
                  <Relationship Id="rIdSlide3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide3.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "ppt/slideMasters/slideMaster1.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <p:sldMaster xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm/></p:grpSpPr></p:spTree></p:cSld>
                  <p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>
                  <p:sldLayoutIdLst><p:sldLayoutId id="2147483649" r:id="rIdLayout1"/></p:sldLayoutIdLst>
                </p:sldMaster>
                """);

            WriteUtf8Entry(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rIdLayout1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "ppt/slideLayouts/slideLayout1.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <p:sldLayout xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" type="blank">
                  <p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm/></p:grpSpPr></p:spTree></p:cSld>
                </p:sldLayout>
                """);

            WriteUtf8Entry(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rIdMaster" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="../slideMasters/slideMaster1.xml"/>
                </Relationships>
                """);

            // Slide 1
            WriteUtf8Entry(zip, "ppt/slides/slide1.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <p:cSld>
                    <p:spTree>
                      <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                      <p:grpSpPr><a:xfrm/></p:grpSpPr>
                      <p:sp>
                        <p:nvSpPr><p:cNvPr id="2" name="Title 1"/><p:cNvSpPr/><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr>
                        <p:spPr><a:xfrm><a:off x="685800" y="457200"/><a:ext cx="10820400" cy="914400"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                        <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>Kittex Product Roadmap 2026</a:t></a:r></a:p></p:txBody>
                      </p:sp>
                      <p:sp>
                        <p:nvSpPr><p:cNvPr id="3" name="Content 2"/><p:cNvSpPr/><p:nvPr><p:ph idx="1"/></p:nvPr></p:nvSpPr>
                        <p:spPr><a:xfrm><a:off x="685800" y="1600000"/><a:ext cx="10400000" cy="4500000"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                        <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>Unified Chat and Work workspace with versioned artifacts</a:t></a:r></a:p><a:p><a:r><a:t>Interactive Document Preview dock menu</a:t></a:r></a:p></p:txBody>
                      </p:sp>
                    </p:spTree>
                  </p:cSld>
                </p:sld>
                """);

            WriteUtf8Entry(zip, "ppt/slides/_rels/slide1.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rIdLayout" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/>
                  <Relationship Id="rIdNotes1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesSlide" Target="../notesSlides/notesSlide1.xml"/>
                </Relationships>
                """);

            // Slide 2 (with placed PNG diagram asset)
            WriteUtf8Entry(zip, "ppt/slides/slide2.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <p:cSld>
                    <p:spTree>
                      <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                      <p:grpSpPr><a:xfrm/></p:grpSpPr>
                      <p:sp>
                        <p:nvSpPr><p:cNvPr id="2" name="Title 1"/><p:cNvSpPr/><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr>
                        <p:spPr><a:xfrm><a:off x="685800" y="457200"/><a:ext cx="10820400" cy="914400"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                        <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>Isolated Document Worker Architecture</a:t></a:r></a:p></p:txBody>
                      </p:sp>
                      <p:sp>
                        <p:nvSpPr><p:cNvPr id="3" name="Content 2"/><p:cNvSpPr/><p:nvPr><p:ph idx="1"/></p:nvPr></p:nvSpPr>
                        <p:spPr><a:xfrm><a:off x="685800" y="1600000"/><a:ext cx="5300000" cy="4500000"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                        <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>On-demand process boundary with time and memory limits</a:t></a:r></a:p></p:txBody>
                      </p:sp>
                      <p:pic>
                        <p:nvPicPr><p:cNvPr id="4" name="Worker Pipeline Diagram" descr="Worker Pipeline"/><p:cNvPicPr/><p:nvPr/></p:nvPicPr>
                        <p:blipFill><a:blip r:embed="rIdImg1"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>
                        <p:spPr><a:xfrm><a:off x="6400000" y="1600000"/><a:ext cx="4900000" cy="3600000"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                      </p:pic>
                    </p:spTree>
                  </p:cSld>
                </p:sld>
                """);

            WriteUtf8Entry(zip, "ppt/slides/_rels/slide2.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rIdLayout" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/>
                  <Relationship Id="rIdImg1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="../media/diagram1.png"/>
                  <Relationship Id="rIdNotes2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesSlide" Target="../notesSlides/notesSlide2.xml"/>
                </Relationships>
                """);

            // Slide 3
            WriteUtf8Entry(zip, "ppt/slides/slide3.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <p:cSld>
                    <p:spTree>
                      <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                      <p:grpSpPr><a:xfrm/></p:grpSpPr>
                      <p:sp>
                        <p:nvSpPr><p:cNvPr id="2" name="Title 1"/><p:cNvSpPr/><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr>
                        <p:spPr><a:xfrm><a:off x="685800" y="457200"/><a:ext cx="10820400" cy="914400"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                        <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>Release Milestones &amp; Delivery</a:t></a:r></a:p></p:txBody>
                      </p:sp>
                      <p:sp>
                        <p:nvSpPr><p:cNvPr id="3" name="Content 2"/><p:cNvSpPr/><p:nvPr><p:ph idx="1"/></p:nvPr></p:nvSpPr>
                        <p:spPr><a:xfrm><a:off x="685800" y="1600000"/><a:ext cx="10400000" cy="4500000"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                        <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>Independent reader round-trip verification before export</a:t></a:r></a:p></p:txBody>
                      </p:sp>
                    </p:spTree>
                  </p:cSld>
                </p:sld>
                """);

            WriteUtf8Entry(zip, "ppt/slides/_rels/slide3.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rIdLayout" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/>
                </Relationships>
                """);

            WriteUtf8Entry(zip, "ppt/notesSlides/notesSlide1.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <p:notes xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
                  <p:cSld><p:spTree><p:sp><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>Presenter note: emphasize seamless Chat to Work continuity.</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld>
                </p:notes>
                """);

            WriteUtf8Entry(zip, "ppt/notesSlides/notesSlide2.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <p:notes xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
                  <p:cSld><p:spTree><p:sp><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>Presenter note: highlight Win32 Job Object memory cap and crash isolation.</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld>
                </p:notes>
                """);

            var pngEntry = zip.CreateEntry("ppt/media/diagram1.png", CompressionLevel.Optimal);
            using (var ps = pngEntry.Open())
            {
                byte[] diagramBytes = BuildMinimalCorpusDiagramPng(96, 64);
                ps.Write(diagramBytes, 0, diagramBytes.Length);
            }
        }

        return ms.ToArray();
    }

    // Independently authored 3-page ISO 32000-1 PDF 1.7 fixture with initial /Annot on Page 1
    private static byte[] BuildCorpusPdfBytes()
    {
        string[] pageStreams =
        [
            "0.51 0.28 0.35 RG 1.4 w 54 742 m 558 742 l S\n" +
            "BT /F2 16 Tf 0.17 0.11 0.14 rg 1 0 0 1 54 714 Tm (Kittex Architecture Overview) Tj ET\n" +
            "BT /F1 11 Tf 0.12 0.14 0.16 rg 1 0 0 1 54 688 Tm (Section 1: Local-first SQLite storage and isolated document worker.) Tj ET\n" +
            "BT /F1 11 Tf 0.12 0.14 0.16 rg 1 0 0 1 54 670 Tm (Status: Baseline Draft Pending Review) Tj ET\n" +
            "BT /F1 9 Tf 0.40 0.42 0.45 rg 1 0 0 1 54 33 Tm (Page 1 of 3) Tj ET\n",

            "0.51 0.28 0.35 RG 1.4 w 54 742 m 558 742 l S\n" +
            "BT /F2 16 Tf 0.17 0.11 0.14 rg 1 0 0 1 54 714 Tm (Worker Protocol & Limits) Tj ET\n" +
            "BT /F1 11 Tf 0.12 0.14 0.16 rg 1 0 0 1 54 688 Tm (Contract kittex.docworker.v1 enforces 15s timeout and 256 MiB cap.) Tj ET\n" +
            "BT /F1 9 Tf 0.40 0.42 0.45 rg 1 0 0 1 54 33 Tm (Page 2 of 3) Tj ET\n",

            "0.51 0.28 0.35 RG 1.4 w 54 742 m 558 742 l S\n" +
            "BT /F2 16 Tf 0.17 0.11 0.14 rg 1 0 0 1 54 714 Tm (Verification & Export Guarantees) Tj ET\n" +
            "BT /F1 11 Tf 0.12 0.14 0.16 rg 1 0 0 1 54 688 Tm (Original source files and shared library blobs remain immutable.) Tj ET\n" +
            "BT /F1 9 Tf 0.40 0.42 0.45 rg 1 0 0 1 54 33 Tm (Page 3 of 3) Tj ET\n"
        ];

        byte[][] compressedStreams = pageStreams.Select(static s =>
        {
            using var zOut = new MemoryStream();
            using (var zlib = new ZLibStream(zOut, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                byte[] b = Encoding.Latin1.GetBytes(s);
                zlib.Write(b, 0, b.Length);
            }
            return zOut.ToArray();
        }).ToArray();

        // Objects:
        // 1: Catalog, 2: Pages, 3: F1, 4: F2
        // 5: Stream1, 6: Annot1, 7: Page1
        // 8: Stream2, 9: Page2
        // 10: Stream3, 11: Page3
        var offsets = new long[12];
        using var ms = new MemoryStream();
        void W(string s) => ms.Write(Encoding.Latin1.GetBytes(s));

        W("%PDF-1.7\n");
        ms.Write([0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A]);

        offsets[1] = ms.Position; W("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        offsets[2] = ms.Position; W("2 0 obj\n<< /Type /Pages /Kids [ 7 0 R 9 0 R 11 0 R ] /Count 3 >>\nendobj\n");
        offsets[3] = ms.Position; W("3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n");
        offsets[4] = ms.Position; W("4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>\nendobj\n");

        offsets[5] = ms.Position;
        W($"5 0 obj\n<< /Length {compressedStreams[0].Length} /Filter /FlateDecode >>\nstream\n");
        ms.Write(compressedStreams[0]);
        W("\nendstream\nendobj\n");

        offsets[6] = ms.Position;
        W("6 0 obj\n<< /Type /Annot /Subtype /Text /Rect [72 640 310 668] /Contents (Initial architecture sign-off note) /T (Architecture Lead) >>\nendobj\n");

        offsets[7] = ms.Position;
        W("7 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents 5 0 R /Annots [ 6 0 R ] >>\nendobj\n");

        offsets[8] = ms.Position;
        W($"8 0 obj\n<< /Length {compressedStreams[1].Length} /Filter /FlateDecode >>\nstream\n");
        ms.Write(compressedStreams[1]);
        W("\nendstream\nendobj\n");

        offsets[9] = ms.Position;
        W("9 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents 8 0 R >>\nendobj\n");

        offsets[10] = ms.Position;
        W($"10 0 obj\n<< /Length {compressedStreams[2].Length} /Filter /FlateDecode >>\nstream\n");
        ms.Write(compressedStreams[2]);
        W("\nendstream\nendobj\n");

        offsets[11] = ms.Position;
        W("11 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents 10 0 R >>\nendobj\n");

        long xrefPos = ms.Position;
        W("xref\n0 12\n0000000000 65535 f \n");
        for (int id = 1; id <= 11; id++)
            W(string.Create(CultureInfo.InvariantCulture, $"{offsets[id]:0000000000} 00000 n \n"));
        W($"trailer\n<< /Size 12 /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return ms.ToArray();
    }

    private static byte[] BuildCorpusCsvBytes() => new UTF8Encoding(false).GetBytes(
        "Service,Region,LatencyP95Ms,AvailabilityPct,Notes\n" +
        "DocumentWorker,\"us-east, primary\",14.2,99.98,\"Isolated NDJSON worker, Job Object enabled\"\n" +
        "IngestionPipeline,\"eu-west, secondary\",18.6,99.95,\"Supports DOCX, XLSX, PPTX, PDF\"\n" +
        "PreviewRenderer,ap-northeast,11.4,99.99,\"Deterministic RGBA PNG rasterizer\"\n");

    private static byte[] BuildCorpusMarkdownBytes() => new UTF8Encoding(false).GetBytes("""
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
        """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");

    private static byte[] BuildCorpusJsonBytes() => new UTF8Encoding(false).GetBytes("""
        {
          "service": "kittex-document-worker",
          "protocol": {
            "contract": "kittex.docworker.v1",
            "version": "1.0"
          },
          "limits": {
            "timeoutMs": 15000,
            "maxMemoryBytes": 268435456,
            "idleShutdownSeconds": 30
          },
          "features": [
            "docx_tracked_changes",
            "xlsx_formula_dag",
            "pptx_slide_isolation",
            "pdf_png_raster_preview"
          ]
        }
        """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");

    private static byte[] BuildCorpusCSharpBytes() => new UTF8Encoding(false).GetBytes("""
        namespace SampleCorpus;

        public sealed record OrderLine(string Sku, int Quantity, decimal UnitPrice);

        public static class OrderProcessor
        {
            public static decimal ComputeSubtotal(IReadOnlyList<OrderLine> lines)
            {
                decimal total = 0m;
                foreach (var line in lines)
                {
                    if (line.Quantity > 0 && line.UnitPrice >= 0m)
                        total += line.Quantity * line.UnitPrice;
                }

                return total;
            }
        }
        """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");

    private static void WriteUtf8Entry(ZipArchive zip, string entryName, string xml)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        byte[] utf8 = new UTF8Encoding(false).GetBytes(xml.Trim());
        stream.Write(utf8, 0, utf8.Length);
    }

    private static byte[] BuildMinimalCorpusDiagramPng(int w, int h)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = ((y * w) + x) * 4;
                bool border = x < 2 || x >= w - 2 || y < 2 || y >= h - 2 || y < 14;
                rgba[idx] = border ? (byte)131 : (byte)250;
                rgba[idx + 1] = border ? (byte)71 : (byte)246;
                rgba[idx + 2] = border ? (byte)90 : (byte)248;
                rgba[idx + 3] = 255;
            }
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), h);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(ms, "IHDR"u8, ihdr);

        byte[] scanlines = new byte[h * (1 + (w * 4))];
        for (int y = 0; y < h; y++)
        {
            rgba.AsSpan(y * w * 4, w * 4).CopyTo(scanlines.AsSpan((y * (1 + (w * 4))) + 1, w * 4));
        }

        using var zBuf = new MemoryStream();
        using (var zlib = new ZLibStream(zBuf, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(scanlines, 0, scanlines.Length);

        WriteChunk(ms, "IDAT"u8, zBuf.ToArray());
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> b4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b4, (uint)data.Length);
        s.Write(b4);
        s.Write(type);
        if (!data.IsEmpty) s.Write(data);

        uint crc = 0xFFFFFFFFU;
        foreach (byte b in type) crc = StepCrc(crc, b);
        foreach (byte b in data) crc = StepCrc(crc, b);
        BinaryPrimitives.WriteUInt32BigEndian(b4, crc ^ 0xFFFFFFFFU);
        s.Write(b4);
    }

    private static uint StepCrc(uint crc, byte b)
    {
        uint c = crc ^ b;
        for (int k = 0; k < 8; k++)
            c = (c & 1) != 0 ? 0xEDB88320U ^ (c >> 1) : c >> 1;
        return c;
    }
}

public static class ArtifactCorpusEvaluator
{
    public static async Task<CorpusEvaluationReport> EvaluateCorpusAsync(
        string corpusDirectory,
        DocumentWorkerClient worker,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(corpusDirectory);
        ArgumentNullException.ThrowIfNull(worker);

        SampleArtifactCorpus.EnsureCorpusFiles(corpusDirectory, overwrite: false);
        var entries = new List<CorpusFormatEvaluationEntry>(SampleArtifactCorpus.FixtureFileNames.Count);
        long peakMem = 0;

        foreach (string fileName in SampleArtifactCorpus.FixtureFileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = Path.Combine(corpusDirectory, fileName);
            byte[] sourceBytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            ArtifactFormatters.TryDetectArtifactFormat(fileName, null, sourceBytes, out var format);

            var swIngest = Stopwatch.StartNew();
            var (ingested, ingestMem) = await worker.IngestWithMetricsAsync(
                fileName,
                ArtifactFormatters.GetCanonicalMediaType(format, fileName),
                sourceBytes,
                cancellationToken).ConfigureAwait(false);
            swIngest.Stop();
            if (ingestMem > peakMem) peakMem = ingestMem;

            bool ingestOk = ingested.Citations.Count > 0 && !string.IsNullOrWhiteSpace(ingested.StructuredText);

            var swRoundTrip = Stopwatch.StartNew();
            var (revised, rtMem) = await ExecuteSampleRoundTripEditAsync(worker, fileName, format, sourceBytes, cancellationToken).ConfigureAwait(false);
            swRoundTrip.Stop();
            if (rtMem > peakMem) peakMem = rtMem;

            bool editOk = revised.UnsupportedEdit is null && revised.ArtifactBytes.Length > 0;
            bool independentOk = VerifyRoundTripIndependently(fileName, format, sourceBytes, revised);

            var (engineLabel, license) = format switch
            {
                ArtifactFormat.Docx => ("OpenXML SDK 3.5.1 (ECMA-376)", "MIT"),
                ArtifactFormat.Xlsx => ("OpenXML SDK 3.5.1 + Formula DAG Evaluator", "MIT"),
                ArtifactFormat.Pptx => ("OpenXML SDK 3.5.1 (PresentationML)", "MIT"),
                ArtifactFormat.Pdf => ("First-Party ISO 32000-1 PDF 1.7 Engine + PNG Rasterizer", "First-party permissive"),
                ArtifactFormat.Markdown => ("Markdig 1.6.0", "BSD-2-Clause"),
                ArtifactFormat.Csv => ("RFC 4180 CSV Engine", "First-party permissive"),
                _ => ("Structured & Line-Cited Text Engine (.NET 10 BCL)", "MIT")
            };

            entries.Add(new CorpusFormatEvaluationEntry(
                FileName: fileName,
                Format: format,
                SelectedEngine: engineLabel,
                License: license,
                OfflineCapable: true,
                IngestPassed: ingestOk,
                EditRoundTripPassed: editOk,
                IndependentReaderPassed: independentOk,
                CitationsExtracted: ingested.Citations.Count,
                IngestLatencyMs: Math.Max(1L, swIngest.ElapsedMilliseconds),
                RoundTripLatencyMs: Math.Max(1L, swRoundTrip.ElapsedMilliseconds),
                WorkerMemoryBytes: Math.Max(ingestMem, rtMem),
                Notes: $"Verified {ingested.Citations.Count} citations + independent round-trip check."));
        }

        bool allPassed = entries.All(static e => e.IngestPassed && e.EditRoundTripPassed && e.IndependentReaderPassed);
        return new CorpusEvaluationReport(allPassed, entries.Count, peakMem, entries);
    }

    private static Task<(DocumentWorkerExecutionResult Result, long PeakMem)> ExecuteSampleRoundTripEditAsync(
        DocumentWorkerClient worker,
        string fileName,
        ArtifactFormat format,
        byte[] sourceBytes,
        CancellationToken ct)
    {
        JsonElement ops = format switch
        {
            ArtifactFormat.Docx => JsonSerializer.SerializeToElement(new
            {
                paragraphEdits = new[]
                {
                    new
                    {
                        matchText = "Quarterly ARR grew 24%",
                        newText = "Quarterly ARR grew 29% year-over-year with 99.98% worker isolation availability across enterprise deployments.",
                        trackChanges = true,
                        author = "Corpus Evaluator"
                    }
                }
            }),
            ArtifactFormat.Xlsx => JsonSerializer.SerializeToElement(new
            {
                cellUpdates = new[]
                {
                    new { sheetName = "Regional", cellRef = "B2", value = "2100" }
                }
            }),
            ArtifactFormat.Pptx => JsonSerializer.SerializeToElement(new
            {
                slideEdits = new[]
                {
                    new { slideNumber = 2, newTitle = "Isolated Document Worker Architecture (v2)" }
                }
            }),
            ArtifactFormat.Pdf => JsonSerializer.SerializeToElement(new
            {
                editText = new { pageNumber = 1, findText = "Pending Review", replaceText = "Approved" },
                addAnnotation = new { pageNumber = 2, contents = "Verified memory limit", author = "Evaluator", x = 72, y = 620, width = 200, height = 28 }
            }),
            ArtifactFormat.Csv => JsonSerializer.SerializeToElement(new
            {
                cellUpdates = new[] { new { row = 1, column = "LatencyP95Ms", value = "12.8" } }
            }),
            ArtifactFormat.StructuredText => JsonSerializer.SerializeToElement(new
            {
                setKeys = new Dictionary<string, object> { ["limits.timeoutMs"] = 20000 }
            }),
            _ => JsonSerializer.SerializeToElement(new
            {
                appendText = "// Round-trip verified by ArtifactCorpusEvaluator\n"
            })
        };

        return worker.ReviseWithMetricsAsync(
            format,
            Path.GetFileNameWithoutExtension(fileName),
            fileName,
            sourceBytes,
            content: null,
            operations: ops,
            cancellationToken: ct);
    }

    private static bool VerifyRoundTripIndependently(
        string fileName,
        ArtifactFormat format,
        byte[] baselineBytes,
        DocumentWorkerExecutionResult revised)
    {
        return format switch
        {
            ArtifactFormat.Docx => IndependentDocxReader.Inspect(revised.ArtifactBytes) is { InsertedSpansCount: > 0, DeletedSpansCount: > 0 }
                && IndependentDocxReader.VerifyUntouchedParagraphsIdentical(baselineBytes, revised.ArtifactBytes, [2]),
            ArtifactFormat.Xlsx => IndependentXlsxReader.Inspect(revised.ArtifactBytes) is { AllFormulasMatchCache: true, AllChartsIntact: true },
            ArtifactFormat.Pptx => IndependentPptxReader.VerifyUntouchedSlidesIdentical(baselineBytes, revised.ArtifactBytes, [2]),
            ArtifactFormat.Pdf => IndependentPdfReader.Inspect(revised.ArtifactBytes) is { PageCount: 3 } pdfRep
                && pdfRep.Pages[0].ExtractedText.Contains("Approved", StringComparison.Ordinal)
                && pdfRep.Pages[1].Annotations.Count >= 1
                && IndependentPdfReader.VerifyUntouchedPagesIdentical(baselineBytes, revised.ArtifactBytes, [1, 2])
                && revised.PagePreviewPngs is { Count: 3 },
            _ => IndependentArtifactVerifier.Verify(fileName, revised.ArtifactBytes, baselineBytes).IsValid
        };
    }
}
