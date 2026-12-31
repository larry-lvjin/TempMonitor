using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ClosedXML.Excel;
using TempMonitor.Core.Export;
using TempMonitor.Core.Models;
using TempMonitor.Core.Parsing;
using TempMonitor.Core.Scpi;
using Xunit;

namespace TempMonitor.Tests;

public sealed class FlukeCoreTests
{
    [Fact]
    public void ScreenHudOcrTextParser_ParsesChineseTiS55Screen()
    {
        string ocr = """
            FLUKE
            27.6 °C
            最大 29.4
            最小 23.4
            12/30/26 05:12:17 下午
            E: 0.95  BG: 22°C  T: 100%
            手动 36.5
            19.5
            """;

        var parsed = ScreenHudOcrTextParser.Parse(ocr);

        Assert.True(parsed.HasAnyTemperature);
        Assert.Equal(27.6, parsed.CenterTempC);
        Assert.Equal(29.4, parsed.MaxTempC);
        Assert.Equal(23.4, parsed.MinTempC);
        Assert.Equal(0.95, parsed.Emissivity);
        Assert.Equal(22.0, parsed.BackgroundTempC);
        Assert.Equal(100.0, parsed.TransmissionPercent);
    }

    [Fact]
    public void ScreenHudOcrTextParser_ParsesEnglishScreen()
    {
        string ocr = "FLUKE 31.2℃\nMAX: 35.8\nMIN: 21.5\nE:0.92 BG:20°C T:98%";
        var parsed = ScreenHudOcrTextParser.Parse(ocr);

        Assert.Equal(31.2, parsed.CenterTempC);
        Assert.Equal(35.8, parsed.MaxTempC);
        Assert.Equal(21.5, parsed.MinTempC);
        Assert.Equal(0.92, parsed.Emissivity);
        Assert.Equal(20.0, parsed.BackgroundTempC);
        Assert.Equal(98.0, parsed.TransmissionPercent);
    }

    [Theory]
    [InlineData("TCPIP0::172.29.0.3::INSTR", "172.29.0.3", 5025)]
    [InlineData("TCPIP0::169.254.117.127::INSTR", "169.254.117.127", 5025)]
    [InlineData("TCPIP0::192.168.1.50::5026::INSTR", "192.168.1.50", 5026)]
    [InlineData("172.29.0.3", "172.29.0.3", 5025)]
    public void Cmw500ScpiClient_ParsesVisaOrHost(string input, string expectedHost, int expectedPort)
    {
        var (host, port) = Cmw500ScpiClient.ParseVisaOrHost(input);
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    [Theory]
    [InlineData("IDLE", false, "断开")]
    [InlineData("idle\r\n", false, "断开")]
    [InlineData("CONN", true, "连接")]
    [InlineData("CONNected", true, "连接")]
    [InlineData("CEST", true, "连接")]
    [InlineData("OFF", false, "断开")]
    public void Cmw500ScpiClient_EvaluatesRrcState(string raw, bool expectedConnected, string expectedLabel)
    {
        var res = Cmw500ScpiClient.EvaluateRrcResponse(raw);
        Assert.Equal(expectedConnected, res.IsConnected);
        Assert.Equal(expectedLabel, res.StatusLabel);
    }

    [Fact]
    public void FlukeIs2Parser_DecodesSyntheticTiS55RexArchive()
    {
        using var zipStream = new MemoryStream();
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, "CameraInfo.gpbenc", BuildMessage(
                (10, 0, EncodeVarint(EncodeZigZag(4))),
                (11, 0, EncodeVarint(EncodeZigZag(4))),
                (22, 2, Encoding.UTF8.GetBytes("Fluke")),
                (23, 2, Encoding.UTF8.GetBytes("TiS55+-26120001")),
                (26, 2, Encoding.UTF8.GetBytes("TiS55+"))
            ));

            var clockBytes = BuildMessage(
                (1, 0, EncodeVarint(EncodeZigZag((17 * 3600 + 12 * 60 + 17) * 1000))),
                (2, 0, EncodeVarint(EncodeZigZag(30))),
                (3, 0, EncodeVarint(EncodeZigZag(12))),
                (4, 0, EncodeVarint(EncodeZigZag(2026)))
            );
            WriteZipEntry(zip, "Images/Main/IRImageInfo.gpbenc", BuildMessage(
                (3, 2, clockBytes),
                (10, 5, BitConverter.GetBytes(95.0f)),
                (11, 5, BitConverter.GetBytes(22.0f)),
                (12, 5, BitConverter.GetBytes(100.0f))
            ));

            using var frameMs = new MemoryStream();
            for (int i = 0; i < 400; i++)
            {
                WriteField(frameMs, 4, 0, EncodeVarint((ulong)i));
            }
            long[] pixels =
            [
                -42, 0, 0, 0,
                0, 0, 0, 0,
                0, 0, 0, 0,
                0, 0, 0, 18
            ];
            foreach (long p in pixels)
            {
                WriteField(frameMs, 11, 0, EncodeVarint(unchecked((ulong)p)));
            }

            var refMsg = BuildMessage((27, 0, EncodeVarint(2760)));
            WriteZipEntry(zip, "CalTempDataRex.gpbenc", BuildMessage(
                (4, 2, frameMs.ToArray()),
                (7, 2, refMsg)
            ));

            WriteZipEntry(zip, "Thumbnails/screen.jpg", [0xFF, 0xD8, 0xFF, 0xD9]);
        }

        zipStream.Position = 0;
        var parsed = FlukeIs2Parser.ParseStream(zipStream, new Is2ParseOptions { RexZeroOffsetCounts = 0 });

        Assert.True(parsed.HasRadiometricData);
        Assert.Equal("TiS55+", parsed.CameraModel);
        Assert.Equal("TiS55+-26120001", parsed.CameraSerial);
        Assert.Equal(new DateTime(2026, 12, 30, 17, 12, 17), parsed.CaptureDateTime);
        Assert.Equal(27.6, parsed.CenterTempC);
        Assert.Equal(29.4, parsed.MaxTempC);
        Assert.Equal(23.4, parsed.MinTempC);
        Assert.NotNull(parsed.ThumbnailJpegBytes);
    }

    [Fact]
    public void FlukeIs2Parser_DecodesSyntheticIrDataArchive()
    {
        using var zipStream = new MemoryStream();
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, "CameraInfo.gpbenc", BuildMessage(
                (10, 0, EncodeVarint(EncodeZigZag(4))),
                (11, 0, EncodeVarint(EncodeZigZag(4))),
                (23, 2, Encoding.UTF8.GetBytes("Ti300-99887766"))
            ));

            WriteZipEntry(zip, "Images/Main/IRImageInfo.gpbenc", BuildMessage(
                (10, 5, BitConverter.GetBytes(1.0f)),
                (11, 5, BitConverter.GetBytes(20.0f)),
                (12, 5, BitConverter.GetBytes(1.0f))
            ));

            var seg = BuildMessage(
                (1, 5, BitConverter.GetBytes(-20.0f)),
                (2, 5, BitConverter.GetBytes(100.0f)),
                (3, 5, BitConverter.GetBytes(1000.0f)),
                (4, 5, BitConverter.GetBytes(10.0f)),
                (5, 5, BitConverter.GetBytes(0.0f))
            );
            var range = BuildMessage(
                (1, 0, EncodeVarint(0)),
                (5, 5, BitConverter.GetBytes(-20.0f)),
                (6, 5, BitConverter.GetBytes(100.0f)),
                (9, 2, seg)
            );
            WriteZipEntry(zip, "CalibrationData.gpbenc", BuildMessage((3, 2, range)));

            byte[] irBytes = new byte[4 * 5 * 2];
            ushort[] px = new ushort[16];
            Array.Fill(px, (ushort)1250);
            px[0] = 1200;
            px[5] = 1276;
            px[15] = 1350;
            for (int i = 0; i < 16; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(irBytes.AsSpan((4 + i) * 2, 2), px[i]);
            }
            WriteZipEntry(zip, "Images/Main/IR.data", irBytes);
        }

        zipStream.Position = 0;
        var parsed = FlukeIs2Parser.ParseStream(zipStream);

        Assert.True(parsed.HasRadiometricData);
        Assert.Equal("IR.data", parsed.PayloadType);
        Assert.Equal(27.6, parsed.CenterTempC);
        Assert.Equal(35.0, parsed.MaxTempC);
        Assert.Equal(20.0, parsed.MinTempC);
    }

    [Fact]
    public void ExcelTemperatureExporter_WritesStrictlyFourColumns_WithFormulaAndRedGreenStatus()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"FlukeExcelTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string xlsxPath = Path.Combine(tempDir, "TempReport_Test.xlsx");
            var t0 = new DateTime(2026, 12, 30, 17, 0, 0);

            var readings = new List<TemperatureReading>
            {
                new()
                {
                    Index = 1,
                    SampledAt = t0,
                    MaxTempC = 29.4,
                    MinTempC = 23.4,
                    Cmw500Connected = true,
                    Cmw500RrcRaw = "CONN"
                },
                new()
                {
                    Index = 2,
                    SampledAt = t0.AddSeconds(30),
                    MaxTempC = 30.1,
                    MinTempC = 23.8,
                    Cmw500Connected = false,
                    Cmw500RrcRaw = "IDLE"
                }
            };

            var exporter = new ExcelTemperatureExporter();
            var res = exporter.SaveWorkbook(xlsxPath, readings);

            Assert.True(res.Success);
            Assert.True(File.Exists(xlsxPath));
            Assert.True(File.Exists(res.CsvBackupPath));

            using var wb = new XLWorkbook(xlsxPath);
            Assert.Single(wb.Worksheets);

            var ws = wb.Worksheet("温度记录");
            Assert.Equal("Temp_MAX", ws.Cell(1, 1).GetString());
            Assert.Equal("Temp_MIN", ws.Cell(1, 2).GetString());
            Assert.Equal("ΔT", ws.Cell(1, 3).GetString());
            Assert.Equal("CMW500连接状态", ws.Cell(1, 4).GetString());
            Assert.True(ws.Cell(1, 5).IsEmpty());

            // Row 2: Connected -> Green "连接"
            Assert.Equal(29.4, ws.Cell(2, 1).GetDouble(), 3);
            Assert.Equal(23.4, ws.Cell(2, 2).GetDouble(), 3);
            Assert.Contains("A2-B2", ws.Cell(2, 3).FormulaA1);
            Assert.Equal("连接", ws.Cell(2, 4).GetString());
            Assert.Equal(XLColor.FromHtml("#16A34A"), ws.Cell(2, 4).Style.Font.FontColor);

            // Row 3: IDLE -> Red "断开"
            Assert.Equal(30.1, ws.Cell(3, 1).GetDouble(), 3);
            Assert.Equal(23.8, ws.Cell(3, 2).GetDouble(), 3);
            Assert.Contains("A3-B3", ws.Cell(3, 3).FormulaA1);
            Assert.Equal("断开", ws.Cell(3, 4).GetString());
            Assert.Equal(XLColor.FromHtml("#DC2626"), ws.Cell(3, 4).Style.Font.FontColor);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PeakDeltaTImageManager_RetainsOnlySingleMaxDeltaTImage_DeletesAllOthers()
    {
        string outDir = Path.Combine(Path.GetTempPath(), $"FlukePeakDir_{Guid.NewGuid():N}");
        string stageDir = Path.Combine(Path.GetTempPath(), $"FlukeStageDir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(stageDir);

        try
        {
            var mgr = new PeakDeltaTImageManager();
            byte[] fakeJpg1 = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0xFF, 0xD9];
            byte[] fakeJpg2 = [0xFF, 0xD8, 0xFF, 0xE0, 0x02, 0xFF, 0xD9];
            byte[] fakeJpg3 = [0xFF, 0xD8, 0xFF, 0xE0, 0x03, 0xFF, 0xD9];

            string s1 = Path.Combine(stageDir, "IR_0001.is2");
            string s2 = Path.Combine(stageDir, "IR_0002.is2");
            string s3 = Path.Combine(stageDir, "IR_0003.is2");
            File.WriteAllBytes(s1, [1, 2, 3]);
            File.WriteAllBytes(s2, [4, 5, 6]);
            File.WriteAllBytes(s3, [7, 8, 9]);

            var t0 = new DateTime(2026, 12, 30, 18, 0, 0);

            // Sample 1: ΔT = 6.0 -> becomes peak, staging deleted
            Assert.True(mgr.ProcessCandidate(outDir, 6.0, fakeJpg1, s1, t0, out var kept1));
            Assert.False(File.Exists(s1));
            Assert.Single(Directory.GetFiles(outDir));
            Assert.Contains("MaxDeltaT_6.0C", Path.GetFileName(kept1));

            // Sample 2: ΔT = 4.5 (smaller) -> NOT kept, staging deleted, folder still has only Sample 1
            Assert.False(mgr.ProcessCandidate(outDir, 4.5, fakeJpg2, s2, t0.AddSeconds(30), out var kept2));
            Assert.False(File.Exists(s2));
            Assert.Equal(kept1, kept2);
            Assert.Single(Directory.GetFiles(outDir));

            // Sample 3: ΔT = 9.2 (new max!) -> replaces Sample 1, staging deleted, folder STILL has only 1 file
            Assert.True(mgr.ProcessCandidate(outDir, 9.2, fakeJpg3, s3, t0.AddSeconds(60), out var kept3));
            Assert.False(File.Exists(s3));
            Assert.False(File.Exists(kept1));
            Assert.True(File.Exists(kept3));
            Assert.Single(Directory.GetFiles(outDir));
            Assert.Contains("MaxDeltaT_9.2C", Path.GetFileName(kept3));
            Assert.Equal(9.2, mgr.BestDeltaT);
        }
        finally
        {
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
            if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);
        }
    }

    private static byte[] CreateTinyBmp(int width, int height)
    {
        int stride = ((width * 3 + 3) / 4) * 4;
        int dataSize = stride * height;
        byte[] bmp = new byte[54 + dataSize];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), dataSize);
        return bmp;
    }

    private static void WriteZipEntry(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    private static byte[] BuildMessage(params (int Field, int WireType, byte[] Data)[] fields)
    {
        using var ms = new MemoryStream();
        foreach (var (field, wireType, data) in fields)
            WriteField(ms, field, wireType, data);
        return ms.ToArray();
    }

    private static void WriteField(MemoryStream ms, int field, int wireType, byte[] data)
    {
        byte[] tag = EncodeVarint((ulong)((field << 3) | wireType));
        ms.Write(tag, 0, tag.Length);
        if (wireType == 2)
        {
            byte[] len = EncodeVarint((ulong)data.Length);
            ms.Write(len, 0, len.Length);
        }
        ms.Write(data, 0, data.Length);
    }

    private static byte[] EncodeVarint(ulong v)
    {
        var list = new List<byte>();
        while (v >= 0x80)
        {
            list.Add((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        list.Add((byte)v);
        return list.ToArray();
    }

    private static ulong EncodeZigZag(long value) => (ulong)((value << 1) ^ (value >> 63));
}
