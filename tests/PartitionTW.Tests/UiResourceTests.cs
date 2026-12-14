using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PartitionTW.Tests;

public class UiResourceTests
{
    private static string Source(string path)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PartitionTW.slnx"))) directory = directory.Parent;
        return File.ReadAllText(Path.Combine(directory!.FullName, path));
    }
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PartitionTW.slnx"))) directory = directory.Parent;
        return directory!.FullName;
    }
    [Fact] public void AllLiteralUiKeysHaveEnglishTranslations()
    {
        var resources = Source("src/PartitionTW.App/L.cs");
        var keys = Regex.Matches(resources, "\\[\"((?:[^\"\\\\]|\\\\.)*)\"\\]\\s*=")
            .Select(x => x.Groups[1].Value).ToHashSet();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src", "PartitionTW.App"), "*.cs", SearchOption.AllDirectories)
                     .Where(x => Path.GetFileName(x) != "L.cs" && !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(file), "L\\.(?:T|F)\\(\"((?:[^\"\\\\]|\\\\.)*)\""))
                Assert.Contains(match.Groups[1].Value, keys);
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src", "PartitionTW.App"), "*.xaml"))
        {
            var xaml = XDocument.Load(file);
            foreach (var value in xaml.Root!.DescendantsAndSelf().Attributes()
                         .Where(x => new[] { "Text", "Content", "Title" }.Contains(x.Name.LocalName))
                         .Select(x => x.Value).Where(x => Regex.IsMatch(x, @"[\u4e00-\u9fff]") && x != "繁體中文"))
                Assert.Contains(value, keys);
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src", "PartitionTW.Core"), "*.cs"))
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(file), "(?<!\\$)\"([^\"\\n]*[\\u4e00-\\u9fff][^\"\\n]*)\""))
                if (match.Groups[1].Value is not ("另一個" or " 請重新整理並確認目前磁碟狀態；若有新槽已建立，請勿重複執行。") &&
                    !(Path.GetFileName(file) == "RecoveryRebuild.cs" && (match.Groups[1].Value.StartsWith("(?", StringComparison.Ordinal) ||
                        new[] { "已啟用", "已启用", "啟用", "启用" }.Contains(match.Groups[1].Value))))
                    Assert.Contains(match.Groups[1].Value, keys);
        }
        Assert.Contains("選擇來源分割區或未配置空間", keys);
        Assert.Contains("讀取磁碟配置失敗。請匯出紀錄並確認 Windows Storage 服務。", keys);
    }
    [Fact] public void PowerShellScriptsUseWindowsPowerShell51Syntax()
    {
        var scripts = Directory.EnumerateFiles(Root(), "*.ps1", SearchOption.AllDirectories)
            .Where(x => !new[] { "bin", "obj", "publish", ".git", "docs" }
                .Any(folder => x.Contains($"{Path.DirectorySeparatorChar}{folder}{Path.DirectorySeparatorChar}")));
        var unsupported = new Regex(@"(?i)\[ulong\]|\?\?|\?\s*[^\r\n:]+\s*:|&&|\|\||-Parallel\b|\$PSStyle\b|\bJoin-String\b|ConvertFrom-Json[^\r\n]*(?:-AsHashtable\b|-Depth\b)");
        foreach (var script in scripts)
            // Add-Type C# here-strings use C# operators; validate the PowerShell around them.
            Assert.DoesNotMatch(unsupported, Regex.Replace(File.ReadAllText(script), @"(?ms)^using System;.*?^'@", ""));
        var provider = Source("src/PartitionTW.App/Storage/WindowsStorageProvider.cs");
        Assert.Contains("\"WindowsPowerShell\", \"v1.0\", \"powershell.exe\"", Source("src/PartitionTW.Core/SafeProcess.cs"));
        Assert.Contains("var psi = AppState.PowerShell();", provider);
        Assert.Contains("\"-NoProfile\"", provider);
        Assert.Contains("\"-ExecutionPolicy\", \"Bypass\"", provider);
    }
    [Fact] public void PowerShellScriptsHaveUtf8BomForWindowsPowerShell51()
    {
        var scripts = Directory.EnumerateFiles(Root(), "*.ps1", SearchOption.AllDirectories)
            .Where(x => !new[] { "bin", "obj", "publish", ".git", "docs" }
                .Any(folder => x.Contains($"{Path.DirectorySeparatorChar}{folder}{Path.DirectorySeparatorChar}"))).ToArray();
        Assert.NotEmpty(scripts);
        foreach (var script in scripts)
            Assert.True(File.ReadAllBytes(script).AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }),
                $"Missing UTF-8 BOM: {Path.GetRelativePath(Root(), script)}");
    }
    [Fact] public void RecoveryBridgeUsesReusableMountPathAndStrictDeleteGate()
    {
        var bridge = Source("src/PartitionTW.App/Storage/StorageBridge.ps1");
        var deletion = Source("src/PartitionTW.App/Storage/DeleteService.ps1");
        Assert.Contains(@"'harddisk([0-9]+)\\partition([0-9]+)'", bridge);
        Assert.Contains("RecoveryMount-", bridge);
        Assert.Contains("Remove-PartitionAccessPath", bridge);
        Assert.Contains("-RecoveryRebuild", bridge);
        Assert.Contains("$info -notmatch", deletion);
        Assert.Single(Regex.Matches(deletion, "Remove-Partition -DiskNumber").Cast<Match>());
    }
    [Fact] public void EssentialControlsStayOutsideScrollableContent()
    {
        var main = XDocument.Parse(Source("src/PartitionTW.App/MainWindow.xaml"));
        foreach (var name in new[] { "BackupBox", "ExecuteButton", "StatusText", "ExportButton" })
        {
            var control = main.Descendants().Single(x => (string?)x.Attribute("Name") == name);
            Assert.DoesNotContain(control.Ancestors(), x => x.Name.LocalName == "ScrollViewer" && name != "StatusText");
            if (name == "StatusText") Assert.DoesNotContain(control.Ancestors().Where(x => x.Name.LocalName == "ScrollViewer").Skip(1), _ => true);
        }
        var dialog = XDocument.Parse(Source("src/PartitionTW.App/ActionDialog.xaml"));
        foreach (var name in new[] { "CancelButton", "ActionButton" })
            Assert.DoesNotContain(dialog.Descendants().Single(x => (string?)x.Attribute("Name") == name).Ancestors(), x => x.Name.LocalName == "ScrollViewer");
        Assert.Contains("SystemParameters.WorkArea", Source("src/PartitionTW.App/MainWindow.xaml.cs"));
        Assert.Contains("SystemParameters.WorkArea", Source("src/PartitionTW.App/ActionDialog.xaml.cs"));
    }
    [Fact] public void DiskCheckLinksAndBothLanguagesExist()
    {
        var dialog = Source("src/PartitionTW.App/ActionDialog.xaml.cs");
        var resources = Source("src/PartitionTW.App/L.cs");
        Assert.Contains("https://apps.microsoft.com/detail/9mwcnh334443", dialog);
        Assert.Contains("https://keelungit.com/diskcheck-tw/", dialog);
        Assert.Contains("調整前建議先確認硬碟健康", resources);
        Assert.Contains("Check the drive's health before changing partitions", resources);
        foreach (var text in new[] { "重要：刪除", "重要：格式化", "注意：{0} 裝有另一個 Windows", "注意：調整分割區大小時", "要把空間併入" })
            Assert.Contains(text, resources);
        foreach (var text in new[] { "Deleting {0} permanently", "Formatting {0} erases", "contains another Windows", "Do not shut down", "To merge space" })
            Assert.Contains(text, resources);
    }
    [Fact] public void ConfirmationTypographyAndFocusAreExplicit()
    {
        var xaml = Source("src/PartitionTW.App/ActionDialog.xaml");
        var sizes = Regex.Matches(xaml, "FontSize=\"(\\d+)\"").Select(x => int.Parse(x.Groups[1].Value)).ToArray();
        Assert.NotEmpty(sizes);
        Assert.All(sizes, size => Assert.True(size >= 16));
        Assert.Contains("Name=\"Headline\" Grid.Row=\"0\" FontSize=\"18\" FontWeight=\"Bold\"", xaml);
        Assert.Contains("IsCancel=\"True\" IsDefault=\"True\"", xaml);
        Assert.Contains("Loaded += (_, _) => CancelButton.Focus()", Source("src/PartitionTW.App/ActionDialog.xaml.cs"));
        Assert.DoesNotContain("TextBox", xaml);
        Assert.DoesNotContain("SystemConfirmBox", Source("src/PartitionTW.App/MainWindow.xaml"));
        Assert.Contains("BackedUp.IsChecked == true", Source("src/PartitionTW.App/ActionDialog.xaml.cs"));
        Assert.Contains("BackupBox.IsChecked == true", Source("src/PartitionTW.App/MainWindow.xaml.cs"));
    }
    [Fact] public void AutomaticVolumeCheckUsesScanOnly()
    {
        var bridge = Source("src/PartitionTW.App/Storage/StorageBridge.ps1");
        var scan = bridge.Split("'scan' {")[1].Split("'schedule' {")[0];
        Assert.Contains("Repair-Volume -Scan", scan);
        Assert.DoesNotContain("OfflineScanAndFix", scan);
        Assert.DoesNotContain("/f", scan, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/r", scan, StringComparison.OrdinalIgnoreCase);
    }
    [Fact] public void ScanStatusesStayRawInLogsAndAreTranslatedForDisplay()
    {
        var bridge = Source("src/PartitionTW.App/Storage/StorageBridge.ps1");
        var resources = Source("src/PartitionTW.App/L.cs");
        var main = Source("src/PartitionTW.App/MainWindow.xaml.cs");
        foreach (var value in new[] { "NoErrorsFound", "ErrorsFound", "ScanNeeded", "SpotFixNeeded", "FullRepairNeeded" })
        {
            Assert.Contains($"'{value}'", bridge);
            Assert.Contains($"\"{value}\"", resources);
        }
        Assert.Contains("Message = $result.Trim()", bridge);
        Assert.Contains("checks.Select(L.ScanMessage)", main);
        Assert.Contains("{scan.Message}", main);
        Assert.Equal(3, Regex.Matches(main, "ShowRepairOption\\(checks\\);").Count);
        Assert.Contains("沒有發現錯誤", resources);
        Assert.Contains("Read-only check", resources);
    }

    [Fact] public void PersistentWorkerAndUnreadableDiskUiAreConfigured()
    {
        var bridge = Source("src/PartitionTW.App/Storage/StorageBridge.ps1");
        Assert.Contains("'worker'", bridge);
        Assert.Contains("@@READY@@", bridge);
        Assert.Contains("Import-Module Storage", bridge);

        var provider = Source("src/PartitionTW.App/Storage/WindowsStorageProvider.cs");
        Assert.Contains("PARTITIONTW_READ_ITEM_SECONDS\", 45", provider);
        Assert.Contains("PARTITIONTW_WARMUP_SECONDS\", 90", provider);
        Assert.Contains("PARTITIONTW_POSTWRITE_SECONDS\", 60", provider);
        Assert.Contains("\"-Action\", \"worker\"", provider);

        var main = Source("src/PartitionTW.App/MainWindow.xaml.cs");
        Assert.Contains("UnreadableStripeBrush", main);
        Assert.Contains("GradientSpreadMethod.Repeat", main);
        Assert.Contains("PartitionRules.CanRetryDisk(d, _running)", main);
    }
    [Fact] public void WritesRereadAffectedDiskAndRestoreRetryButtonsAfterRunning()
    {
        var main = Source("src/PartitionTW.App/MainWindow.xaml.cs");
        var perform = main.Split("private async Task Perform(")[1].Split("private void OnClosing(")[0];
        var recover = main.Split("private async Task RecoverPending(")[1].Split("private async Task Perform(")[0];
        var repair = main.Split("private async void RepairClicked(")[1].Split("private void ExportClicked(")[0];
        Assert.Contains("result.Succeeded ? await RefreshAfterWrite(request.DiskNumber)", perform);
        Assert.Contains("result.Succeeded ? await RefreshAfterWrite(pending.Request.DiskNumber)", recover);
        foreach (var action in new[] { perform, recover, repair })
        {
            var finallyBlock = action.Split("finally")[^1];
            Assert.True(finallyBlock.IndexOf("_running = false", StringComparison.Ordinal) <
                finallyBlock.IndexOf("RenderAllDisks()", StringComparison.Ordinal));
        }
        Assert.Contains("ProbeError = ex.Message", main);
    }
    [Fact] public void TargetListRightPromptWrappingAndModeSwitchFollowRules()
    {
        var resources = Source("src/PartitionTW.App/L.cs");
        var mainXaml = Source("src/PartitionTW.App/MainWindow.xaml");
        var mainCs = Source("src/PartitionTW.App/MainWindow.xaml.cs");
        var rulesCs = Source("src/PartitionTW.Core/PartitionRules.cs");

        // 1. Bilingual target list reasons and partition type names
        Assert.Contains("[\"目前系統槽，不能刪除或格式化（可切出新槽或合併）\"]=\"Current Windows drive; cannot be deleted or formatted (can be split or expanded)\"", resources);
        Assert.Contains("[\"EFI 系統分割區\"]=\"EFI system partition\"", resources);
        Assert.Contains("[\"MSR 保留分割區\"]=\"MSR reserved partition\"", resources);
        Assert.Contains("[\"復原分割區\"]=\"Recovery partition\"", resources);
        Assert.Contains("[\"系統保留分割區\"]=\"System Reserved partition\"", resources);
        Assert.Contains("[\"開機必要，不能操作\"]=\"Required for boot; cannot be modified\"", resources);

        // 2. MainWindow ScrollViewer disables horizontal scrollbar so LimitText and all TextBlocks wrap properly
        var xamlDoc = XDocument.Parse(mainXaml);
        var mainScroll = xamlDoc.Descendants().First(x => x.Name.LocalName == "ScrollViewer");
        Assert.Equal("Disabled", (string?)mainScroll.Attribute("HorizontalScrollBarVisibility"));
        var limitText = xamlDoc.Descendants().Single(x => (string?)x.Attribute("Name") == "LimitText");
        Assert.Equal("Wrap", (string?)limitText.Attribute("TextWrapping"));
        Assert.All(xamlDoc.Descendants().Where(x => x.Name.LocalName == "TextBlock"),
            tb => Assert.Equal("Wrap", (string?)tb.Attribute("TextWrapping")));

        // 3 & 5. InvalidatePreview resets ExecuteButton text to current mode, clears Before/After bars & AdviceText; RebuildTargets hides new-volume fields outside Create
        var invalidate = mainCs.Split("private void InvalidatePreview()")[1].Split("private void ModeChanged(")[0];
        Assert.Contains("ExecuteButton.Content = PartitionRules.ActionButtonText(ActionMode(), translate: L.T);", invalidate);
        Assert.Contains("BeforeBar?.Children.Clear();", invalidate);
        Assert.Contains("AfterBar?.Children.Clear();", invalidate);
        Assert.Contains("AdviceText.Text = \"\";", invalidate);
        Assert.Contains("LetterPanel.Visibility = FsPanel.Visibility = VolumePanel.Visibility = showNewVolumeFields ? Visibility.Visible : Visibility.Collapsed;", mainCs);

        // 4. Outdated Disk Management prompt is removed from both Chinese and English
        foreach (var file in new[] { resources, mainXaml, mainCs, rulesCs })
        {
            Assert.DoesNotContain("磁碟管理", file);
            Assert.DoesNotContain("Disk Management", file, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("delete it using “Delete partition” in this app, then return here to expand.", resources);

        // 6. Forbidden words "警告" and "危險" never appear in product source
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.*", SearchOption.AllDirectories)
                     .Where(x => x.EndsWith(".cs", StringComparison.Ordinal) || x.EndsWith(".xaml", StringComparison.Ordinal) || x.EndsWith(".ps1", StringComparison.Ordinal))
                     .Where(x => !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !x.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("警告", text);
            Assert.DoesNotContain("危險", text);
        }
    }
}
