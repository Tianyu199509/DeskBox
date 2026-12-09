using System.IO.Compression;
using System.Xml.Linq;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for the Excel per-cell character limit in the Todo xlsx
/// export: an oversized note used to be written verbatim, which makes Excel
/// report the workbook as damaged and strip the cell during its repair pass.
/// </summary>
public sealed class TodoExportCellLimitRegressionTests : IDisposable
{
    private const int ExcelCellCharacterLimit = 32_767;
    private static readonly XNamespace s_ssNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private readonly string _tempRoot;

    public TodoExportCellLimitRegressionTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.TodoExportCellLimitTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void WriteXlsx_ClampsOversizedCellTextToExcelLimit_WithoutSplittingSurrogatePairs()
    {
        // Row 2: the cut would land in the middle of a surrogate pair. Row 3: plain oversized text.
        const string astral = "\uD83D\uDE00";
        string surrogateBoundaryNotes = new string('a', ExcelCellCharacterLimit - 1) + astral + new string('b', 50);
        string plainOversizedNotes = new string('c', ExcelCellCharacterLimit + 5_000);
        DateTimeOffset now = new(2026, 11, 30, 9, 0, 0, TimeSpan.FromHours(8));
        TodoItem[] items =
        [
            new TodoItem { Id = "surrogate-boundary", Text = "first", Notes = surrogateBoundaryNotes },
            new TodoItem { Id = "plain-oversized", Text = "second", Notes = plainOversizedNotes }
        ];

        using var buffer = new MemoryStream();
        TodoExportService.WriteXlsx(buffer, items, new TodoExportOptions(), CreateLocalizationService(), now);
        buffer.Position = 0;
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        XDocument sheet = LoadXmlEntry(archive, "xl/worksheets/sheet1.xml");

        string secondRowNotes = ReadCellText(sheet, "H2");
        Assert.Equal(ExcelCellCharacterLimit - 1, secondRowNotes.Length);
        Assert.All(secondRowNotes, ch => Assert.Equal('a', ch));

        string thirdRowNotes = ReadCellText(sheet, "H3");
        Assert.Equal(ExcelCellCharacterLimit, thirdRowNotes.Length);
        Assert.All(thirdRowNotes, ch => Assert.Equal('c', ch));
    }

    private LocalizationService CreateLocalizationService()
    {
        string settingsPath = Path.Combine(_tempRoot, $"settings-{Guid.NewGuid():N}.json");
        var settingsService = new SettingsService(settingsPath);
        settingsService.Settings.Language = "zh-CN";
        return new LocalizationService(settingsService);
    }

    private static XDocument LoadXmlEntry(ZipArchive archive, string entryPath)
    {
        ZipArchiveEntry? entry = archive.GetEntry(entryPath);
        Assert.NotNull(entry);
        using Stream stream = entry!.Open();
        return XDocument.Load(stream);
    }

    private static string ReadCellText(XDocument worksheetDoc, string cellRef)
    {
        XElement? cell = worksheetDoc
            .Descendants(s_ssNs + "c")
            .FirstOrDefault(c => string.Equals(c.Attribute("r")?.Value, cellRef, StringComparison.Ordinal));
        Assert.NotNull(cell);
        return cell!.Descendants(s_ssNs + "t").FirstOrDefault()?.Value ?? string.Empty;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }
}
