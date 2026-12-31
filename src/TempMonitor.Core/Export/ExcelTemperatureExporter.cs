using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using TempMonitor.Core.Models;

namespace TempMonitor.Core.Export;

public sealed class ExcelExportResult
{
    public bool Success { get; init; }
    public string OutputPath { get; init; } = string.Empty;
    public string CsvBackupPath { get; init; } = string.Empty;
    public string? Warning { get; init; }
}

/// <summary>
/// Real-time Excel (.xlsx) and companion CSV logger.
/// Strictly outputs the 4 requested columns:
///   A: Temp_MAX | B: Temp_MIN | C: ΔT (=A-B) | D: CMW500连接状态 (绿"连接" / 红"断开")
/// </summary>
public sealed class ExcelTemperatureExporter
{
    private readonly object _sync = new();

    public ExcelExportResult SaveWorkbook(
        string xlsxPath,
        IReadOnlyList<TemperatureReading> readings)
    {
        lock (_sync)
        {
            string fullXlsxPath = Path.GetFullPath(xlsxPath);
            string? dir = Path.GetDirectoryName(fullXlsxPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string csvPath = Path.ChangeExtension(fullXlsxPath, ".csv");
            WriteCsvBackup(csvPath, readings);

            string tempPath = Path.Combine(
                dir ?? ".",
                $".{Path.GetFileNameWithoutExtension(fullXlsxPath)}.writing.xlsx");

            using (var wb = BuildWorkbook(readings))
            {
                wb.SaveAs(tempPath);
            }

            try
            {
                File.Move(tempPath, fullXlsxPath, overwrite: true);
                return new ExcelExportResult
                {
                    Success = true,
                    OutputPath = fullXlsxPath,
                    CsvBackupPath = csvPath
                };
            }
            catch (IOException ex)
            {
                string fallbackPath = Path.Combine(
                    dir ?? ".",
                    $"{Path.GetFileNameWithoutExtension(fullXlsxPath)}_最新快照_{DateTime.Now:HHmmss}.xlsx");
                try
                {
                    File.Move(tempPath, fallbackPath, overwrite: true);
                }
                catch
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                    fallbackPath = fullXlsxPath;
                }

                return new ExcelExportResult
                {
                    Success = false,
                    OutputPath = fallbackPath,
                    CsvBackupPath = csvPath,
                    Warning = $"Excel 正被其他程序占用（{ex.Message}），已写入 CSV 备份与快照。"
                };
            }
        }
    }

    private static XLWorkbook BuildWorkbook(IReadOnlyList<TemperatureReading> readings)
    {
        var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("温度记录");

        string[] headers = ["Temp_MAX", "Temp_MIN", "ΔT", "CMW500连接状态"];
        for (int c = 0; c < headers.Length; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.FontName = "Microsoft YaHei UI";
            cell.Style.Font.FontSize = 11;
            cell.Style.Font.Bold = true;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#F1F5F9");
        }
        ws.Row(1).Height = 24;

        ws.Column(1).Width = 18; // Temp_MAX
        ws.Column(2).Width = 18; // Temp_MIN
        ws.Column(3).Width = 14; // ΔT
        ws.Column(4).Width = 22; // CMW500连接状态

        for (int i = 0; i < readings.Count; i++)
        {
            var r = readings[i];
            int row = i + 2;

            var maxCell = ws.Cell(row, 1);
            SetOptionalNumber(maxCell, r.MaxTempC, "0.0");
            maxCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            maxCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            var minCell = ws.Cell(row, 2);
            SetOptionalNumber(minCell, r.MinTempC, "0.0");
            minCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            minCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            var deltaCell = ws.Cell(row, 3);
            deltaCell.FormulaA1 = $"=IF(AND(ISNUMBER(A{row}),ISNUMBER(B{row})),A{row}-B{row},\"--\")";
            deltaCell.Style.NumberFormat.Format = "0.0";
            deltaCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            deltaCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            var cmwCell = ws.Cell(row, 4);
            cmwCell.Value = r.Cmw500StatusText; // "连接" or "断开"
            cmwCell.Style.Font.Bold = true;
            cmwCell.Style.Font.FontColor = r.Cmw500Connected
                ? XLColor.FromHtml("#16A34A") // 绿色字体：连接
                : XLColor.FromHtml("#DC2626"); // 红色字体：断开
            cmwCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cmwCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            ws.Range(row, 1, row, 4).Style.Font.FontName = "Microsoft YaHei UI";
            ws.Range(row, 1, row, 4).Style.Font.FontSize = 11;
            ws.Row(row).Height = 22;
        }

        ws.SheetView.FreezeRows(1);
        int lastRow = Math.Max(2, readings.Count + 1);
        ws.Range(1, 1, lastRow, 4).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(1, 1, lastRow, 4).Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        ws.Range(1, 1, lastRow, 4).Style.Border.InsideBorderColor = XLColor.FromHtml("#CBD5E1");

        return wb;
    }

    private static void SetOptionalNumber(IXLCell cell, double? val, string format)
    {
        if (val.HasValue)
        {
            cell.Value = val.Value;
            cell.Style.NumberFormat.Format = format;
        }
        else
        {
            cell.Value = "--";
        }
    }

    private static void WriteCsvBackup(string csvPath, IReadOnlyList<TemperatureReading> readings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Temp_MAX,Temp_MIN,ΔT,CMW500连接状态");

        foreach (var r in readings)
        {
            sb.Append(r.MaxTempC?.ToString("F1", CultureInfo.InvariantCulture) ?? "").Append(',')
              .Append(r.MinTempC?.ToString("F1", CultureInfo.InvariantCulture) ?? "").Append(',')
              .Append(r.DeltaTempC?.ToString("F1", CultureInfo.InvariantCulture) ?? "").Append(',')
              .AppendLine(r.Cmw500StatusText);
        }

        File.WriteAllText(csvPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }
}
