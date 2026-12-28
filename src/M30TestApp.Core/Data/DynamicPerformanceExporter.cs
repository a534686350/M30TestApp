using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using M30TestApp.Core.Config;
using M30TestApp.Core.TaskScript;

namespace M30TestApp.Core.Data;

/// <summary>
/// 多温度点（温度点数 &gt; 3，例如现场 32 段长期循环）的自动测试报表。
///
/// 背景：「全性能」/「带UT」模板只有 3 个温度块（25℃ / 85℃ / 25℃ 写死在模板里），
/// 以前导出只写前 3 个温度点（TempPoints.Take(3)），T4 之后的温度点全部丢失，
/// 而且每块固定 5 个 Usig 列（Usig50 / Usig100 空着）、指标公式分母为 0 全变 #DIV/0!。
///
/// 这里按方案实际温度点动态排块，每个温度点：
///   R(Ω) | UT | Usig{p}(mV) ... [| Usig{p}↓(mV) 回差] | Temp(℃)
/// R 直接写算好的电阻（优先 {T}_DMM_R → {T}_R → USC/ISC），不再输出 USC / ISC 两列。
/// </summary>
public static class DynamicPerformanceExporter
{
    private sealed class Column
    {
        public required string TempName { get; init; }
        public required string TempLabel { get; init; }
        public required string Header { get; init; }
        public required Func<string, string> Cell { get; init; }
    }

    public static void Export(TaskContext ctx, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var columns = BuildColumns(ctx);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        WriteZipEntry(zip, "[Content_Types].xml",
            """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
            </Types>
            """);
        WriteZipEntry(zip, "_rels/.rels",
            """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
            </Relationships>
            """);
        WriteZipEntry(zip, "xl/workbook.xml",
            """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets>
                <sheet name="测试数据" sheetId="1" r:id="rId1"/>
              </sheets>
            </workbook>
            """);
        WriteZipEntry(zip, "xl/_rels/workbook.xml.rels",
            """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
            </Relationships>
            """);

        var sheet = new StringBuilder();
        sheet.AppendLine("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sheet.AppendLine("""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");

        // 列宽：工位 / 序列号 / 数据列统一 13
        sheet.Append("<cols>");
        sheet.Append("<col min=\"1\" max=\"1\" width=\"8\" customWidth=\"1\"/>");
        sheet.Append("<col min=\"2\" max=\"2\" width=\"24\" customWidth=\"1\"/>");
        if (columns.Count > 0)
            sheet.Append(CultureInfo.InvariantCulture, $"<col min=\"3\" max=\"{columns.Count + 2}\" width=\"13\" customWidth=\"1\"/>");
        sheet.AppendLine("</cols>");

        sheet.AppendLine("<sheetData>");

        // 第 1 行：温度点分组横幅；第 2 行：列名（R(Ω) | UT | Usig{p}(mV) | Temp(℃)）
        var row1 = new List<string> { "", "" };
        var row2 = new List<string> { "工位", "序列号" };
        string? currentTemp = null;
        foreach (var col in columns)
        {
            row1.Add(col.TempName != currentTemp ? col.TempLabel : "");
            currentTemp = col.TempName;
            row2.Add(col.Header);
        }
        WriteTextRow(sheet, 1, row1);
        WriteTextRow(sheet, 2, row2);

        var rowIndex = 3;
        var serialMap = ctx.Slots.Entries.ToDictionary(s => s.Slot, s => s.SerialNo);
        foreach (var slot in ctx.Slots.Entries.OrderBy(s => SlotDacAddress.ParseSlotIndex(s.Slot)))
        {
            sheet.Append(CultureInfo.InvariantCulture, $"<row r=\"{rowIndex}\">");
            WriteTextCell(sheet, $"A{rowIndex}", SlotNumber(slot.Slot));
            WriteTextCell(sheet, $"B{rowIndex}", serialMap.TryGetValue(slot.Slot, out var sn) ? sn : "");
            var colIndex = 3;
            foreach (var col in columns)
            {
                var cellRef = $"{ColumnName(colIndex++)}{rowIndex}";
                var text = col.Cell(slot.Slot);
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
                    sheet.Append(CultureInfo.InvariantCulture, $"<c r=\"{cellRef}\"><v>{number.ToString("G17", CultureInfo.InvariantCulture)}</v></c>");
                else
                    WriteTextCell(sheet, cellRef, text);
            }
            sheet.AppendLine("</row>");
            rowIndex++;
        }

        sheet.AppendLine("</sheetData>");

        var merges = new List<string> { "A1:A2", "B1:B2" };
        merges.AddRange(BuildMergeCells(columns));
        sheet.AppendLine("<mergeCells count=\"" + merges.Count + "\">");
        foreach (var m in merges)
            sheet.AppendLine($"<mergeCell ref=\"{m}\"/>");
        sheet.AppendLine("</mergeCells>");

        sheet.AppendLine("</worksheet>");
        WriteZipEntry(zip, "xl/worksheets/sheet1.xml", sheet.ToString());
    }

    private static List<Column> BuildColumns(TaskContext ctx)
    {
        var columns = new List<Column>();
        foreach (var tp in ctx.Plan.TempPoints)
        {
            var tempLabel = FormatTempHeader(tp);
            var tempName = tp.Name;

            // R(Ω)：直接写算好的电阻，不再单独摆 USC / ISC 两列
            columns.Add(new Column
            {
                TempName = tempName,
                TempLabel = tempLabel,
                Header = "R(Ω)",
                Cell = slot => FormatNumber(ResolveResistance(ctx, slot, tempName)),
            });

            if (!ctx.SkipUt || HasColumn(ctx, $"{tempName}_UT"))
            {
                columns.Add(new Column
                {
                    TempName = tempName,
                    TempLabel = tempLabel,
                    Header = "UT",
                    Cell = slot => FormatNumber(ReadNumber(ctx, slot, $"{tempName}_UT")),
                });
            }

            foreach (var pp in ctx.Plan.PressurePoints)
            {
                var forwardKey = $"{tempName}{pp.Name}_USG";
                columns.Add(new Column
                {
                    TempName = tempName,
                    TempLabel = tempLabel,
                    Header = $"Usig{pp.Value.ToString("0.##", CultureInfo.InvariantCulture)}(mV)",
                    Cell = slot => FormatNumber(ReadNumber(ctx, slot, forwardKey)),
                });

                var reverseKey = $"{tempName}{pp.Name}_USG_R";
                if (HasColumn(ctx, reverseKey))
                {
                    columns.Add(new Column
                    {
                        TempName = tempName,
                        TempLabel = tempLabel,
                        Header = $"Usig{pp.Value.ToString("0.##", CultureInfo.InvariantCulture)}↓(mV)",
                        Cell = slot => FormatNumber(ReadNumber(ctx, slot, reverseKey)),
                    });
                }
            }

            columns.Add(new Column
            {
                TempName = tempName,
                TempLabel = tempLabel,
                Header = "Temp(℃)",
                Cell = slot =>
                {
                    var measured = ReadNumber(ctx, slot, $"{tempName}_OvenTemp");
                    return FormatNumber(double.IsFinite(measured) ? measured : tp.Celsius);
                },
            });
        }
        return columns;
    }

    private static string FormatTempHeader(TempPoint tp)
    {
        var celsius = tp.Celsius.ToString("0.##", CultureInfo.InvariantCulture) + "℃";
        return string.IsNullOrWhiteSpace(tp.Name) ? celsius : $"{tp.Name} {celsius}";
    }

    /// <summary>R(Ω)：万用表直测 {T}_DMM_R → 电路板算好的 {T}_R → 现场回退 USC / ISC。</summary>
    private static double ResolveResistance(TaskContext ctx, string slot, string tempName)
    {
        var direct = ReadNumber(ctx, slot, $"{tempName}_DMM_R");
        if (double.IsFinite(direct)) return direct;

        var computed = ReadNumber(ctx, slot, $"{tempName}_R");
        if (double.IsFinite(computed)) return computed;

        var usource = ReadNumber(ctx, slot, $"{tempName}_USC");
        var isource = ReadNumber(ctx, slot, $"{tempName}_ISC");
        if (!double.IsFinite(usource) || !double.IsFinite(isource) || isource == 0) return double.NaN;
        return usource / isource;
    }

    private static double ReadNumber(TaskContext ctx, string slot, string key)
    {
        var cell = ctx.Matrix.Get(slot, key);
        if (cell is null) return double.NaN;
        if (double.IsFinite(cell.RawValue)) return cell.RawValue;
        return double.TryParse(cell.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
            ? v
            : double.NaN;
    }

    private static bool HasColumn(TaskContext ctx, string key)
    {
        if (ctx.Columns.Contains(key, StringComparer.OrdinalIgnoreCase)) return true;
        foreach (var slot in ctx.Slots.Entries)
        {
            if (ctx.Matrix.Get(slot.Slot, key) is not null) return true;
        }
        return false;
    }

    private static string FormatNumber(double value) =>
        double.IsFinite(value) ? value.ToString("G17", CultureInfo.InvariantCulture) : "";

    private static string SlotNumber(string slot)
    {
        var index = SlotDacAddress.ParseSlotIndex(slot);
        return index > 0 ? index.ToString(CultureInfo.InvariantCulture) : slot;
    }

    private static IEnumerable<string> BuildMergeCells(IReadOnlyList<Column> columns)
    {
        var colIndex = 3;
        var i = 0;
        while (i < columns.Count)
        {
            var temp = columns[i].TempName;
            var start = colIndex;
            while (i < columns.Count && columns[i].TempName == temp)
            {
                i++;
                colIndex++;
            }
            var end = colIndex - 1;
            if (end > start)
                yield return $"{ColumnName(start)}1:{ColumnName(end)}1";
        }
    }

    private static void WriteZipEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(content);
    }

    private static void WriteTextRow(StringBuilder sheet, int rowIndex, IEnumerable<string> values)
    {
        sheet.Append(CultureInfo.InvariantCulture, $"<row r=\"{rowIndex}\">");
        var colIndex = 1;
        foreach (var value in values)
        {
            WriteTextCell(sheet, $"{ColumnName(colIndex++)}{rowIndex}", value);
        }
        sheet.AppendLine("</row>");
    }

    private static void WriteTextCell(StringBuilder sheet, string cellRef, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            sheet.Append(CultureInfo.InvariantCulture, $"<c r=\"{cellRef}\"/>");
            return;
        }
        sheet.Append(CultureInfo.InvariantCulture,
            $"<c r=\"{cellRef}\" t=\"inlineStr\"><is><t>{XmlEscape(value)}</t></is></c>");
    }

    private static string ColumnName(int index)
    {
        var name = "";
        while (index > 0)
        {
            index--;
            name = (char)('A' + index % 26) + name;
            index /= 26;
        }
        return name;
    }

    private static string XmlEscape(string? value) => (value ?? "")
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;")
        .Replace("'", "&apos;");
}
