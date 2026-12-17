using System.IO.Compression;
using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class ArchiveToolTests
{
    private static readonly ArchiveTool Bandi = new(ArchiveToolIds.Bandizip, @"C:\apps\Bandizip.exe");
    private static readonly ArchiveTool Seven = new(ArchiveToolIds.SevenZip, @"C:\apps\7zG.exe");

    [Fact]
    public void Preference_AutoSelectsFirst_ExplicitMissingOrBuiltInKeepsDeskBox()
    {
        Assert.Equal(Bandi, ArchiveToolCatalog.Resolve(ArchiveToolIds.Auto, [Bandi, Seven]));
        Assert.Equal(Seven, ArchiveToolCatalog.Resolve(Seven.Id, [Bandi, Seven]));
        Assert.Null(ArchiveToolCatalog.Resolve(ArchiveToolIds.WinRar, [Seven]));
        Assert.Null(ArchiveToolCatalog.Resolve(ArchiveToolIds.Auto, []));
        Assert.Null(ArchiveToolCatalog.Resolve(ArchiveToolIds.BuiltIn, [Bandi]));
        Assert.Equal(ArchiveToolIds.Auto, FileMenuPreferences.Normalize(null, null, @"D:\fake.exe").ArchiveTool);
    }

    [Fact]
    public async Task Preferences_RoundTripAndResetWithoutSavingAnExecutablePath()
    {
        var dir = Directory.CreateTempSubdirectory("archive-prefs-");
        try
        {
            var settings = new SettingsService(dir.FullName);
            var coordinator = new InteractionSettingsCoordinator(settings);
            var prefs = coordinator.ReadFileMenu();
            coordinator.SetFileMenu(prefs with { ArchiveTool = ArchiveToolIds.SevenZip });
            coordinator.SetFileMenu(coordinator.ReadFileMenu() with { Layout = FileMenuPreferences.Icons });
            await settings.SaveAsync();
            var reloaded = new SettingsService(dir.FullName);
            await reloaded.LoadAsync();
            Assert.Equal(ArchiveToolIds.SevenZip, FileMenuPreferences.Read(reloaded.Settings.FileWidget).ArchiveTool);
            coordinator.SetFileMenu(FileMenuPreferences.Normalize(null, null));
            Assert.Equal(ArchiveToolIds.Auto, coordinator.ReadFileMenu().ArchiveTool);
            await settings.FlushPendingSaveAsync();
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(@"C:\Docs\report.txt", false, false, "report")]
    [InlineData(@"C:\Docs\项目 1.2", true, false, "项目 1.2")]
    [InlineData(@"C:\Docs\photos.Zip", false, true, "photos")]
    [InlineData(@"C:\Docs\backup.7z", false, true, "backup")]
    [InlineData(@"C:\Docs\backup.rar", false, true, "backup")]
    [InlineData(@"C:\Docs\files.zip", true, false, "files.zip")]
    [InlineData(@"C:\Docs\...zip", false, true, "archive")]
    public void Menu_UsesTheSelectionAndOperation(string path, bool folder, bool extract, string expected)
    {
        var item = new WidgetItem { Path = path, IsFolder = folder };
        var plan = ArchiveMenuPlan.Create(Bandi, [item])!;
        Assert.Equal(extract, plan.Extract);
        Assert.Equal(expected, plan.Name);
        Assert.True(plan.StillMatches([item]));
        item.Path += ".new";
        Assert.False(plan.StillMatches([item]));
    }

    [Fact]
    public void Menu_SnapshotHandlesMixedSelectionAndIneligibleInput()
    {
        var a = new WidgetItem { Path = @"D:\demo\a.zip" };
        var b = new WidgetItem { Path = @"D:\demo\b.txt" };
        Assert.Null(ArchiveMenuPlan.Create(null, [a]));
        Assert.Null(ArchiveMenuPlan.Create(Seven, []));
        var mixed = ArchiveMenuPlan.Create(Seven, [a, b])!;
        Assert.False(mixed.Extract);
        Assert.Equal("demo", mixed.Name);
        Assert.Equal(["a", "b"], mixed.Names);
        b.Path = @"D:\demo\b.7z";
        Assert.True(ArchiveMenuPlan.Create(Seven, [a, b])!.Extract);
        b.Path = @"D:\other\b.txt";
        Assert.Null(ArchiveMenuPlan.Create(Seven, [a, b]));
    }

    [Theory]
    [InlineData(ArchiveToolIds.Bandizip, "-o:D:\\输出 文件", "-aou")]
    [InlineData(ArchiveToolIds.SevenZip, "-oD:\\输出 文件", "-aou")]
    [InlineData(ArchiveToolIds.NanaZip, "-oD:\\输出 文件", "-aou")]
    [InlineData(ArchiveToolIds.WinRar, "D:\\输出 文件\\", "-or")]
    public void Extract_UsesToolSpecificDestinationAndNeverForcesOverwrite(
        string id, string destination, string collisionSwitch)
    {
        var tool = new ArchiveTool(id, @"C:\tools\archiver.exe");
        var cmd = ArchiveToolRunner.BuildCommand(tool, true, false, @"D:\输出 文件", [@"C:\@a & b.zip"]);
        Assert.False(cmd.UseShellExecute);
        Assert.Equal("x", cmd.ArgumentList[0]);
        Assert.Contains(destination, cmd.ArgumentList);
        Assert.Contains(collisionSwitch, cmd.ArgumentList);
        Assert.Contains(@"C:\@a & b.zip", cmd.ArgumentList);
        Assert.DoesNotContain("-y", cmd.ArgumentList);
        Assert.DoesNotContain("-aoa", cmd.ArgumentList);
    }

    [Theory]
    [InlineData(ArchiveToolIds.Bandizip, "-y", "7z")]
    [InlineData(ArchiveToolIds.SevenZip, "-t7z", "7z")]
    [InlineData(ArchiveToolIds.NanaZip, "-t7z", "7z")]
    [InlineData(ArchiveToolIds.WinRar, "-afrar", "rar")]
    public void Compress_PreservesLiteralPathsAndUsesSupportedFormat(string id, string formatSwitch, string extension)
    {
        var tool = new ArchiveTool(id, @"C:\Tools\archiver.exe");
        Assert.Equal(extension, tool.AlternateFormat);
        string[] sources = [@"C:\a\@demo.txt", @"C:\a\-开 始 & 1.txt"];
        string target = @"C:\a\new." + extension;
        var cmd = ArchiveToolRunner.BuildCommand(tool, false, false, target, sources);
        Assert.False(cmd.UseShellExecute);
        Assert.Contains(formatSwitch, cmd.ArgumentList);
        Assert.Contains(target, cmd.ArgumentList);
        Assert.Equal(sources, cmd.ArgumentList.TakeLast(2));
        Assert.Throws<ArgumentException>(() => ArchiveToolRunner.BuildCommand(
            tool, false, false, target, ["-r"]));
    }

    [Fact]
    public void NewArchiveDialog_IsNotAQuickCompressionCommand()
    {
        string[] paths = [@"C:\Files\A.txt"];
        var bandi = ArchiveToolRunner.BuildCommand(Bandi, false, true, @"C:\Files\A.zip", paths);
        Assert.Equal(["cd", @"C:\Files\A.zip", paths[0]], bandi.ArgumentList);
        var seven = ArchiveToolRunner.BuildCommand(Seven, false, true, @"C:\Files\A.zip", paths);
        Assert.Contains("-ad", seven.ArgumentList);
        Assert.DoesNotContain("-y", seven.ArgumentList);
    }

    [Fact]
    public void Deduplication_KeepsDistinctProviderFeatures()
    {
        var compress = ArchiveMenuPlan.Create(Bandi, [new WidgetItem { Path = @"C:\Docs\a.txt" }])!;
        var extract = ArchiveMenuPlan.Create(Bandi, [new WidgetItem { Path = @"C:\Docs\a.zip" }])!;
        Assert.True(FileArchiveMenuBuilder.IsCovered(compress, "压缩为“a.zip”"));
        Assert.True(FileArchiveMenuBuilder.IsCovered(compress, "新建压缩包 (Bandizip)..."));
        Assert.False(FileArchiveMenuBuilder.IsCovered(compress, "用 Bandizip 打开..."));
        Assert.True(FileArchiveMenuBuilder.IsCovered(extract, "解压到此处"));
        Assert.True(FileArchiveMenuBuilder.IsCovered(extract, "Extract Here"));
        Assert.False(FileArchiveMenuBuilder.IsCovered(extract, "智能解压到此处"));
        Assert.False(FileArchiveMenuBuilder.IsCovered(extract, "Test archive"));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("nested/../../outside.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("a.txt:stream")]
    public void ExternalZip_IsCheckedBeforeLaunchingAnyTool(string name)
    {
        var dir = Directory.CreateTempSubdirectory("archive-zip-");
        try
        {
            string zip = Path.Combine(dir.FullName, "unsafe.zip");
            using (var file = ZipFile.Open(zip, ZipArchiveMode.Create))
                file.CreateEntry(name);
            Assert.Throws<InvalidDataException>(() =>
                ArchiveZipService.ValidateExternalExtraction(zip, dir.FullName, default));
        }
        finally { dir.Delete(recursive: true); }
    }
}
