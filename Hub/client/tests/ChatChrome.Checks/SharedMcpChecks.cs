using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;

internal static class SharedMcpChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var f = new Fixture();
        f.Main.AllSettings.Category = SettingsCategory.Extensions;
        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        window.Show(); Until(() => f.Model.Sources.Count == 2 && !f.Model.IsLoading);
        Assert(f.Model.SharedMcps.Count == 0, "shared directory invented entries");
        f.Model.NewMcpCommand.Execute(null);
        var editorWindow = window.OwnedWindows.OfType<SharedMcpEditWindow>().Single();
        var editor = (SharedMcpEditorViewModel)editorWindow.DataContext;
        editor.Name = "共享资料检索"; editor.Description = "配置一次，在各个 Harness 会话按需导入。";
        editor.Url = "https://synthetic.example.test/mcp"; editor.BearerTokenEnv = "SYNTHETIC_MCP_TOKEN";
        editor.AddHeaderCommand.Execute(null);
        editor.HeaderRows[^1].Key = "X-Workspace"; editor.HeaderRows[^1].Value = "SYNTHETIC_WORKSPACE";
        Save(editorWindow, screenshots, "shared-mcp-create-http.png");
        Invoke((Button)editorWindow.FindName("SaveMcpButton"));
        Until(() => f.Rows.Count == 1 && !editorWindow.IsVisible);
        Assert(f.Created is { Mcp.Transport: "http", Mcp.BearerTokenEnv: "SYNTHETIC_MCP_TOKEN" }
            && f.Created.Mcp.HeadersEnv["X-Workspace"] == "SYNTHETIC_WORKSPACE", "HTTP config lost environment references");
        Wait(f.Model.RefreshAsync());
        Until(() => f.Model.SharedMcps.Single().AvailableReceivers == 2 && f.Model.Sources.All(source => source.Entries.Count == 1));
        Assert(f.Model.Error is null, "successful shared directory refresh retained an error");
        Assert(f.Model.SharedMcps.Single().AvailableReceivers == 2 && f.Model.Sources.All(source => source.Entries.Count == 1), "one shared ID was duplicated into local entries or did not reach both receivers");
        Save(window, screenshots, "shared-mcp-settings.png");
        var row = f.Model.SharedMcps.Single(); row.EditCommand.Execute(null);
        editorWindow = window.OwnedWindows.OfType<SharedMcpEditWindow>().Single(); editor = (SharedMcpEditorViewModel)editorWindow.DataContext;
        editor.IsStdio = true; editor.Name = "共享资料程序"; editor.ArgsText = "--workspace\nsynthetic workspace";
        editor.AddEnvCommand.Execute(null);
        editor.EnvRows[^1].Key = "MCP_KEY"; editor.EnvRows[^1].Value = "SYNTHETIC_MCP_TOKEN";
        f.FailUpdate = true; Wait(editor.SaveAsync());
        Assert(editor.Error is not null && editor.Name == "共享资料程序" && editor.CanSave && editorWindow.IsVisible, "failed save closed or discarded shared MCP draft");
        Save(editorWindow, screenshots, "shared-mcp-edit-stdio.png");
        Wait(editor.SaveAsync());
        Assert(!editorWindow.IsVisible, "successful shared MCP edit did not close its native window");
        Assert(f.Updates.Count == 2 && f.Updates[0].Key == f.Updates[1].Key && f.Updates[1].Command.ExpectedVersion == 1
            && f.Updates[1].Command.Mcp is { Transport: "stdio", Command: null, Url: null, BearerTokenEnv: null }
            && f.Updates[1].Command.Mcp.Args.SequenceEqual(["--workspace", "synthetic workspace"])
            && f.Updates[1].Command.Mcp.Env["MCP_KEY"] == "SYNTHETIC_MCP_TOKEN", "stdio draft retry/expectedversion/references changed");
        Wait(f.Model.RefreshAsync()); row = f.Model.SharedMcps.Single();
        row.DeleteCommand.Execute(null);
        Assert(f.Deletes == 0 && row.IsConfirmingDelete, "delete happened before explicit confirmation");
        Save(window, screenshots, "shared-mcp-delete-confirm.png");
        row.CancelDeleteCommand.Execute(null); Assert(f.Deletes == 0, "cancel delete still wrote");
        row.DeleteCommand.Execute(null); row.DeleteCommand.Execute(null); Until(() => f.Deletes == 1 && f.Model.SharedMcps.Count == 0);
        Assert(f.DeletedVersion == 2 && f.Model.SharedMcps.Count == 0, "delete did not bind the latest shared definition");
        window.Close();
        CheckConflict();
        CheckUnifiedCatalog(screenshots);
        CheckEditorRoundTrips();
        CheckMappingRowsUi(screenshots);
        CheckSkillArchiveImport();
        CheckSkillDropImport(screenshots);
        CheckSkillPreviewWheel(screenshots);
        Console.WriteLine("PASS: shared MCP native CRUD/UIA, HTTP/env references, stdio draft retry/CAS, cross-receiver identity, explicit delete, conflict draft retention, empty/form/JSON round-trips, row editing/removal, unified Skill import/edit/enable, archive imports with traversal rejection, dropped folder/archive bundles, file-only SKILL.md drafts without sibling resources or overwriting open drafts, and preview wheel containment");
    }
    private static void CheckUnifiedCatalog(string? screenshots)
    {
        using var f = new Fixture();
        var mcp = f.Value(new CreateSharedMcpCommand
        { DisplayName = "合成统一 MCP", Mcp = new() { Transport = "http", Url = "https://synthetic.example.test/mcp" } }, 1);
        f.Rows.Add(mcp);
        f.Main.AllSettings.Category = SettingsCategory.Extensions;
        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-shared-skill-fixture-" + Guid.NewGuid().ToString("N"));
        try
        {
            window.Show();
            Until(() => !f.Model.IsLoading && f.Model.SharedMcps.Count == 1);
            var mcpList = (ItemsControl)window.FindName("SharedMcpList");
            window.UpdateLayout();
            var mcpSwitch = Descendants<CheckBox>(mcpList).Single();
            Assert(mcpSwitch.IsEnabled && mcpSwitch.IsChecked == true, "unified MCP switch is still a disabled placeholder");
            Toggle(mcpSwitch);
            Until(() => f.McpToggles == 1 && !f.Model.SharedMcps[0].IsEnabled && !f.Model.SharedMcps[0].IsBusy);
            Assert(f.Model.EnabledReferences().All(reference => reference.Id != mcp.McpId), "disabled MCP remained in unified @ references");
            Toggle(mcpSwitch);
            Until(() => f.McpToggles == 2 && f.Model.SharedMcps[0].IsEnabled && !f.Model.SharedMcps[0].IsBusy);
            Assert(f.Model.EnabledReferences().Single().Version == 3, "MCP activation used a stale row version");
            Save(window, screenshots, "unified-mcp-settings.png");

            f.Main.AllSettings.Category = SettingsCategory.Skills;
            Drain();
            Click((Button)window.FindName("AddSkillButton"));
            var editorWindow = window.OwnedWindows.OfType<SharedSkillEditWindow>().Single();
            var editor = (SharedSkillEditorViewModel)editorWindow.DataContext;
            var importArchiveButton = (Button)editorWindow.FindName("ImportArchiveButton");
            Assert(importArchiveButton.IsEnabled && new ButtonAutomationPeer(importArchiveButton).GetName() == "导入压缩包…",
                "archive import entry is missing or lacks an accessible name");
            Directory.CreateDirectory(Path.Combine(directory, "references"));
            File.WriteAllText(Path.Combine(directory, "SKILL.md"), "---\nname: fixture\ndescription: Synthetic\n---\n# Shared skill");
            File.WriteAllText(Path.Combine(directory, "references", "说明.md"), "Synthetic relative resource");
            editor.ImportDirectory(directory);
            Assert(editor.Error is null && editor.SkillMarkdown.Contains("# Shared skill", StringComparison.Ordinal)
                && editor.ExtraFiles.Count == 1, "explicit local folder import did not read the actual Skill bundle");
            editor.DisplayName = "合成统一 Skill";
            editor.Description = "合成测试资源";
            Save(editorWindow, screenshots, "unified-skill-editor.png");
            Click((Button)editorWindow.FindName("SaveSkillButton"));
            Until(() => f.SkillRows.Count == 1 && !editorWindow.IsVisible && f.Model.SharedSkills.Count == 1);
            var saved = f.SkillRows.Single();
            Assert(saved.Files.Select(file => file.Path).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { "SKILL.md", "references/说明.md" }), "saved shared Skill lost its relative resource");
            Assert(f.Model.EnabledReferences().Any(reference => reference.Kind == "skill" && reference.Id == saved.Skill.SkillId),
                "saved enabled Skill did not enter the unified reference catalog");
            var skillList = (ItemsControl)window.FindName("SharedSkillList");
            window.UpdateLayout();
            var skillSwitch = Descendants<CheckBox>(skillList).Single();
            Assert(skillSwitch.IsEnabled && skillSwitch.IsChecked == true, "shared Skill switch is not wired");
            Toggle(skillSwitch);
            Until(() => f.SkillToggles == 1 && !f.Model.SharedSkills[0].IsEnabled && !f.Model.SharedSkills[0].IsBusy);
            Assert(f.Model.EnabledReferences().All(reference => reference.Id != saved.Skill.SkillId), "disabled Skill remained discoverable");
            Toggle(skillSwitch);
            Until(() => f.SkillToggles == 2 && f.Model.SharedSkills[0].IsEnabled && !f.Model.SharedSkills[0].IsBusy);
            Save(window, screenshots, "unified-skill-settings.png");

            f.Model.SharedSkills[0].EditCommand.Execute(null);
            editorWindow = window.OwnedWindows.OfType<SharedSkillEditWindow>().Single();
            editor = (SharedSkillEditorViewModel)editorWindow.DataContext;
            Until(() => !editor.IsLoading && editor.SkillMarkdown.Contains("# Shared skill", StringComparison.Ordinal));
            Assert(editor.ExtraFiles.Count == 1 && editor.SkillId == saved.Skill.SkillId, "editing shared Skill did not load its actual central body/resources");
            editor.SkillMarkdown += "\nUpdated synthetic guidance.";
            Click((Button)editorWindow.FindName("SaveSkillButton"));
            Until(() => !editorWindow.IsVisible && f.SkillRows.Single().Skill.Version == 4);
            Assert(f.SkillRows.Single().Skill.DefinitionVersion != saved.Skill.DefinitionVersion, "editing content did not update definition identity in the fixture");
            var row = f.Model.SharedSkills.Single();
            row.DeleteCommand.Execute(null);
            Assert(row.IsConfirmingDelete && f.SkillDeletes == 0, "Skill delete skipped explicit confirmation");
            row.CancelDeleteCommand.Execute(null);
            Assert(!row.IsConfirmingDelete && f.SkillDeletes == 0, "cancelled Skill delete still wrote");
            row.DeleteCommand.Execute(null);
            row.DeleteCommand.Execute(null);
            Until(() => f.SkillDeletes == 1 && f.Model.SharedSkills.Count == 0);
        }
        finally
        {
            foreach (var owned in window.OwnedWindows.Cast<Window>().ToArray()) owned.Close();
            window.Close();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void CheckEditorRoundTrips()
    {
        using var f = new Fixture();
        var editor = new SharedMcpEditorViewModel(f.Gateway, f.Team, null, _ => { });
        Assert(editor.IsFormMode && editor.HeaderRows.Count == 1 && editor.EnvRows.Count == 1
            && editor.HeaderRows[0] is { Key: "", Value: "" } && editor.EnvRows[0] is { Key: "", Value: "" },
            "new shared MCP form does not start with one editable mapping row per section");
        editor.SwitchToJsonCommand.Execute(null);
        Assert(editor.IsJsonMode && !editor.HasJsonError, "blank shared MCP form did not switch to JSON");
        var blankJson = editor.JsonText;
        editor.SwitchToFormCommand.Execute(null);
        Assert(editor.IsFormMode && editor.Error is null && editor.Name.Length == 0
            && editor.HeaderRows.Count == 1 && editor.HeaderRows[0] is { Key: "", Value: "" },
            "blank shared MCP JSON did not return to one placeholder row");
        editor.SwitchToJsonCommand.Execute(null);
        Assert(editor.JsonText == blankJson, "blank shared MCP form changed after a JSON round-trip");
        editor.SwitchToFormCommand.Execute(null);

        editor.Name = "合成 MCP"; editor.Description = "合成说明"; editor.Url = "https://synthetic.example.test/mcp";
        editor.BearerTokenEnv = "SYNTHETIC_MCP_TOKEN";
        editor.AddHeaderCommand.Execute(null);
        editor.HeaderRows[^1].Key = "X-Workspace"; editor.HeaderRows[^1].Value = "SYNTHETIC_WORKSPACE";
        editor.AddHeaderCommand.Execute(null);
        editor.SwitchToJsonCommand.Execute(null);
        Assert(editor.IsJsonMode && editor.JsonText.Contains("\"headers_env\"", StringComparison.Ordinal), "header rows were not serialized");
        using (var document = JsonDocument.Parse(editor.JsonText))
        {
            var headers = document.RootElement.GetProperty("mcp").GetProperty("headers_env");
            Assert(headers.EnumerateObject().Count() == 1
                && headers.GetProperty("X-Workspace").GetString() == "SYNTHETIC_WORKSPACE", "header row serialization changed");
        }
        editor.SwitchToFormCommand.Execute(null);
        Assert(editor.IsFormMode && editor.HeaderRows.Count == 1 && editor.HeaderRows[0].Key == "X-Workspace",
            "a populated header row was lost on the way back");
        editor.RemoveHeaderCommand.Execute(editor.HeaderRows[0]);
        Assert(editor.HeaderRows.Count == 1 && editor.HeaderRows[0] is { Key: "", Value: "" },
            "deleting the last header row did not leave a placeholder row");
        editor.SwitchToJsonCommand.Execute(null);
        Assert(!editor.JsonText.Contains("headers_env", StringComparison.Ordinal), "deleted header row remained in JSON");
        editor.SwitchToFormCommand.Execute(null);

        editor.SwitchToJsonCommand.Execute(null);
        editor.JsonText = "{\n  \"display_name\": \"x\",\n  \"mcp\": {\n    \"transport\": \"http\"\n";
        editor.SwitchToFormCommand.Execute(null);
        Assert(editor.IsJsonMode && editor.HasJsonError && editor.JsonErrorLine is not null,
            "invalid JSON left the JSON pane or lost its clear feedback");

        editor.JsonText = "{\"mcpServers\":{\"synthetic\":{\"type\":\"streamable-http\",\"url\":\"https://synthetic.example.test/mcp\",\"headers\":{\"X-One\":\"SYNTHETIC_ONE\"}}}}";
        editor.SwitchToFormCommand.Execute(null);
        Assert(editor.IsFormMode && editor.Name == "synthetic" && editor.HeaderRows.Count == 1
            && editor.HeaderRows[0].Value == "SYNTHETIC_ONE", "mcpServers/headers wrapper compatibility changed");

        editor.SwitchToJsonCommand.Execute(null);
        editor.JsonText = "{\"display_name\":\"x\",\"mcp\":{\"transport\":\"http\",\"url\":\"https://synthetic.example.test/mcp\",\"headers_env\":{\"X-One\":\"\"}}}";
        editor.SwitchToFormCommand.Execute(null);
        Assert(editor.IsJsonMode && editor.HasJsonError, "empty receiver variable name was accepted from JSON");
        editor.JsonText = "{\"display_name\":\"x\",\"mcp\":{\"transport\":\"http\",\"url\":\"https://synthetic.example.test/mcp\",\"headers_env\":{\"X-One\":\"ONE\",\"X-One\":\"TWO\"}}}";
        editor.SwitchToFormCommand.Execute(null);
        Assert(editor.IsJsonMode && editor.HasJsonError, "duplicate header name was accepted from JSON");

        editor.JsonText = "{\"display_name\":\"x\",\"mcp\":{\"transport\":\"http\",\"url\":\"https://synthetic.example.test/mcp\"}}";
        editor.SwitchToFormCommand.Execute(null);
        editor.AddHeaderCommand.Execute(null);
        editor.HeaderRows[^1].Key = "X-Only";
        editor.SwitchToJsonCommand.Execute(null);
        Assert(editor.IsFormMode && editor.Error is not null && editor.HeaderRows.Count == 2,
            "partly filled header row was silently accepted");

        var blankStdio = new SharedMcpEditorViewModel(f.Gateway, f.Team, null, _ => { }) { IsStdio = true };
        blankStdio.SwitchToJsonCommand.Execute(null);
        blankStdio.SwitchToFormCommand.Execute(null);
        Assert(blankStdio.IsFormMode && blankStdio.Error is null && blankStdio.EnvRows.Count == 1
            && blankStdio.EnvRows[0] is { Key: "", Value: "" }, "blank stdio form did not round-trip through JSON");

        var stdio = new SharedMcpEditorViewModel(f.Gateway, f.Team, null, _ => { }) { Name = "合成 stdio", IsStdio = true };
        stdio.AddEnvCommand.Execute(null);
        stdio.EnvRows[^1].Key = "MCP_KEY"; stdio.EnvRows[^1].Value = "SYNTHETIC_MCP_TOKEN";
        stdio.SwitchToJsonCommand.Execute(null);
        using (var document = JsonDocument.Parse(stdio.JsonText))
        {
            var environment = document.RootElement.GetProperty("mcp").GetProperty("env");
            Assert(environment.GetProperty("MCP_KEY").GetString() == "SYNTHETIC_MCP_TOKEN", "environment row was not serialized");
        }
        stdio.SwitchToFormCommand.Execute(null);
        Assert(stdio.IsFormMode && stdio.EnvRows.Count == 1 && stdio.EnvRows[0].Key == "MCP_KEY",
            "environment row was lost on the way back");
    }

    private static void CheckMappingRowsUi(string? screenshots)
    {
        using var f = new Fixture();
        var editor = new SharedMcpEditorViewModel(f.Gateway, f.Team, null, _ => { })
        { Name = "合成 UI MCP", Url = "https://synthetic.example.test/mcp" };
        var window = new SharedMcpEditWindow(editor) { ShowActivated = false, ShowInTaskbar = false };
        window.Show(); Drain(); window.UpdateLayout();
        var list = (ItemsControl)window.FindName("HeaderRowsList");
        Assert(list.IsVisible && editor.HeaderRows.Count == 1, "header mapping row is not directly visible");
        var boxes = Descendants<TextBox>(list).ToArray();
        Assert(boxes.Length == 2, "default header row did not expose key and value fields");
        Assert(Descendants<TextBlock>(list).Any(text => text.Text == "请求头名" && text.IsVisible)
            && Descendants<TextBlock>(list).Any(text => text.Text == "接收端变量名" && text.IsVisible),
            "header placeholders are not shown inside the empty fields");
        var addHeader = (Button)window.FindName("AddHeaderButton");
        Assert(new ButtonAutomationPeer(addHeader).GetName() == "添加请求头" && addHeader.ToolTip is string,
            "add-header icon lost its tooltip or accessible name");
        Click(addHeader);
        Assert(editor.HeaderRows.Count == 2, "add-header icon did not add a row");
        window.UpdateLayout();
        boxes = Descendants<TextBox>(list).ToArray();
        Assert(boxes.Length == 4, "header rows did not expose two key/value pairs");
        boxes[2].Text = "X-First"; boxes[3].Text = "SYNTHETIC_FIRST"; Drain();
        Assert(editor.HeaderRows[1] is { Key: "X-First", Value: "SYNTHETIC_FIRST" },
            "row text boxes are not bound to the draft");
        var removeButton = Descendants<Button>(list).Last();
        Assert(new ButtonAutomationPeer(removeButton).GetName() == "删除这一项" && removeButton.ToolTip is string,
            "delete-row icon lost its tooltip or accessible name");
        var form = (ScrollViewer)window.FindName("McpFormScroll");
        form.ScrollToVerticalOffset(form.ScrollableHeight);
        Drain(); window.UpdateLayout();
        Save(window, screenshots, "shared-mcp-rows.png");

        editor.SwitchToJsonCommand.Execute(null); Drain(); window.UpdateLayout();
        Assert(((TextBox)window.FindName("JsonBox")).IsVisible && !form.IsVisible, "JSON mode did not replace the form");
        using (var document = JsonDocument.Parse(editor.JsonText))
            Assert(document.RootElement.GetProperty("mcp").GetProperty("headers_env").EnumerateObject().Count() == 1,
                "placeholder row was written into JSON");
        editor.JsonText = "{";
        editor.SwitchToFormCommand.Execute(null); Drain(); window.UpdateLayout();
        var errorBlock = (TextBlock)window.FindName("JsonErrorBlock");
        Assert(editor.IsJsonMode && errorBlock.IsVisible && errorBlock.Text.Length > 0,
            "invalid JSON feedback is not visible in the JSON pane");
        editor.JsonText = "{\"display_name\":\"x\",\"mcp\":{\"transport\":\"http\",\"url\":\"https://synthetic.example.test/mcp\",\"headers_env\":{\"X-First\":\"SYNTHETIC_FIRST\",\"X-Second\":\"SYNTHETIC_SECOND\"}}}";
        editor.SwitchToFormCommand.Execute(null); Drain(); window.UpdateLayout();
        Assert(form.IsVisible && editor.HeaderRows.Count == 2, "form mode did not return with both rows");
        removeButton = Descendants<Button>((ItemsControl)window.FindName("HeaderRowsList")).First();
        Click(removeButton);
        Assert(editor.HeaderRows.Count == 1 && editor.HeaderRows[0].Key == "X-Second",
            "row delete button removed the wrong row");
        window.UpdateLayout();
        Click(Descendants<Button>((ItemsControl)window.FindName("HeaderRowsList")).First());
        Assert(editor.HeaderRows.Count == 1 && editor.HeaderRows[0] is { Key: "", Value: "" },
            "deleting the last row did not restore the default editable row");

        editor.IsStdio = true;
        Drain(); window.UpdateLayout();
        var envList = (ItemsControl)window.FindName("EnvRowsList");
        Assert(envList.IsVisible && editor.EnvRows.Count == 1, "environment mapping row is not directly visible");
        var envBoxes = Descendants<TextBox>(envList).ToArray();
        Assert(envBoxes.Length == 2, "default environment row did not expose key and value fields");
        Click((Button)window.FindName("AddEnvButton"));
        window.UpdateLayout();
        envBoxes = Descendants<TextBox>(envList).ToArray();
        Assert(envBoxes.Length == 4, "add-environment icon did not add a row");
        envBoxes[2].Text = "MCP_UI"; envBoxes[3].Text = "SYNTHETIC_MCP"; Drain();
        Assert(editor.EnvRows[1] is { Key: "MCP_UI", Value: "SYNTHETIC_MCP" },
            "environment row text boxes are not bound to the draft");
        form.ScrollToVerticalOffset(form.ScrollableHeight);
        Drain(); window.UpdateLayout();
        Save(window, screenshots, "shared-mcp-env-rows.png");

        window.Width = 420; window.UpdateLayout();
        var saveButton = (Button)window.FindName("SaveMcpButton");
        var savePoint = saveButton.TransformToAncestor(window).Transform(new Point(0, 0));
        Assert(savePoint.X + saveButton.ActualWidth <= window.ActualWidth + 0.5 && form.ScrollableWidth <= 0.5,
            "narrow MCP window clips the footer or row editor");
        window.Close();
    }

    private static void CheckSkillArchiveImport()
    {
        using var f = new Fixture();
        var editor = new SharedSkillEditorViewModel(f.Gateway, f.Team, null, _ => { });
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-skill-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var zipPath = Path.Combine(directory, "synthetic-skill.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                AddZipEntry(archive, "synthetic-skill/SKILL.md", "# Synthetic archive\n");
                AddZipEntry(archive, "synthetic-skill/references/说明.md", "resource");
                AddZipEntry(archive, "synthetic-skill/scripts/run.ps1", "Write-Output 'synthetic'");
                AddZipEntry(archive, "__MACOSX/._SKILL.md", "junk");
                archive.CreateEntry("synthetic-skill/empty/");
            }
            editor.ImportArchive(zipPath);
            Assert(editor.Error is null, "ZIP Skill import failed: " + editor.Error);
            Assert(editor.DisplayName == "synthetic-skill", "ZIP name suggestion changed");
            Assert(editor.SkillMarkdown.Contains("# Synthetic archive", StringComparison.Ordinal), "ZIP SKILL.md was not decoded");
            Assert(editor.ExtraFiles.Select(file => file.Path).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { "references/说明.md", "scripts/run.ps1" }), "ZIP wrapper path or resources were not normalized");
            var script = editor.ExtraFiles.Single(file => file.Path == "scripts/run.ps1");
            Assert(Encoding.UTF8.GetString(Convert.FromBase64String(script.ContentBase64)) == "Write-Output 'synthetic'",
                "archive resource bytes changed during import");
            Assert(editor.Notice is not null, "ZIP import did not report a notice");

            var tgzPath = Path.Combine(directory, "tarball.tgz");
            using (var file = File.Create(tgzPath))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
            {
                AddTarEntry(tar, "bundle/SKILL.md", "# Tar skill\n");
                AddTarEntry(tar, "bundle/resources/data.txt", "tar resource");
            }
            editor.DisplayName = "";
            editor.ImportArchive(tgzPath);
            Assert(editor.Error is null, "tar.gz Skill import failed: " + editor.Error);
            Assert(editor.DisplayName == "bundle" && editor.SkillMarkdown.Contains("# Tar skill", StringComparison.Ordinal),
                "tar.gz wrapper/name handling failed");
            Assert(editor.ExtraFiles.Single().Path == "resources/data.txt", "tar.gz resource path was not normalized");

            var previousMarkdown = editor.SkillMarkdown;
            foreach (var badName in new[] { "../escape.md", "/outside.md", "bundle/../../escape.md" })
            {
                var path = Path.Combine(directory, "bad-" + Guid.NewGuid().ToString("N") + ".zip");
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    AddZipEntry(archive, "SKILL.md", "# untouched\n");
                    AddZipEntry(archive, badName, "escape");
                }
                editor.ImportArchive(path);
                Assert(editor.Error is not null && editor.SkillMarkdown == previousMarkdown,
                    "path traversal was not rejected: " + badName);
            }
            Assert(!File.Exists(Path.Combine(directory, "escape.md"))
                && !File.Exists(Path.Combine(Path.GetDirectoryName(directory)!, "escape.md")), "archive entry escaped to disk");

            var unsupported = Path.Combine(directory, "not-an-archive.txt");
            File.WriteAllText(unsupported, "synthetic");
            editor.ImportArchive(unsupported);
            Assert(editor.Error is not null, "unsupported archive format was accepted");

            var linkPath = Path.Combine(directory, "link.tgz");
            using (var file = File.Create(linkPath))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
            {
                AddTarEntry(tar, "bundle/SKILL.md", "# Link\n");
                tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "bundle/link") { LinkName = "/etc/passwd" });
            }
            editor.ImportArchive(linkPath);
            Assert(editor.Error is not null, "tar symlink was accepted");

            var multiPath = Path.Combine(directory, "multi.zip");
            using (var archive = ZipFile.Open(multiPath, ZipArchiveMode.Create))
            {
                AddZipEntry(archive, "a/SKILL.md", "a");
                AddZipEntry(archive, "b/SKILL.md", "b");
            }
            editor.ImportArchive(multiPath);
            Assert(editor.Error is not null, "ambiguous SKILL.md was accepted");

            var largePath = Path.Combine(directory, "large.zip");
            using (var archive = ZipFile.Open(largePath, ZipArchiveMode.Create))
                AddZipEntry(archive, "SKILL.md", new byte[SharedSkillEditorViewModel.MaxTotalBytes + 1]);
            editor.ImportArchive(largePath);
            Assert(editor.Error is not null && editor.Error.Contains('4'), "oversized archive was accepted");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void CheckSkillDropImport(string? screenshots)
    {
        using var f = new Fixture();
        f.Main.AllSettings.Category = SettingsCategory.Skills;
        var window = new AllSettingsWindow(f.Main, _ => { }) { ShowActivated = false, ShowInTaskbar = false };
        var root = Path.Combine(Path.GetTempPath(), "HarnessHub-skill-drop-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "dropped-skill");
        var markdownFolder = Path.Combine(root, "markdown-skill");
        var zipPath = Path.Combine(root, "synthetic-drop.zip");
        Directory.CreateDirectory(Path.Combine(folder, "references"));
        Directory.CreateDirectory(Path.Combine(markdownFolder, "references"));
        try
        {
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), "# Dropped skill\n");
            File.WriteAllText(Path.Combine(folder, "references", "note.md"), "resource");
            File.WriteAllText(Path.Combine(markdownFolder, "SKILL.md"), "# Markdown drop 合成\n");
            File.WriteAllText(Path.Combine(markdownFolder, "sibling.md"), "unselected sibling");
            File.WriteAllText(Path.Combine(markdownFolder, "references", "unused.md"), "unselected resource");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                AddZipEntry(archive, "archived-skill/SKILL.md", "# Archived drop\n");
                AddZipEntry(archive, "archived-skill/data.txt", "archive resource");
            }
            var unsupported = Path.Combine(root, "notes.txt");
            File.WriteAllText(unsupported, "not a skill");

            window.Show();
            Until(() => f.Model.TeamId == f.Team && !f.Model.IsLoading);
            Save(window, screenshots, "skill-drop-empty.png");
            var dropHint = (Border)window.FindName("SkillDropHint");
            dropHint.Visibility = Visibility.Visible;
            window.UpdateLayout();
            Save(window, screenshots, "skill-drop-overlay.png");
            dropHint.Visibility = Visibility.Collapsed;

            // An open "new skill" draft must survive a drop; the drop opens its own prefilled draft.
            f.Model.NewSkillCommand.Execute(null);
            var draftWindow = window.OwnedWindows.OfType<SharedSkillEditWindow>().Single();
            var draft = (SharedSkillEditorViewModel)draftWindow.DataContext;
            draft.DisplayName = "正在编辑的草稿";
            draft.SkillMarkdown = "draft body";

            Assert(window.ImportSkillDrop([folder]), "folder drop did not open the import editor");
            var folderWindow = window.OwnedWindows.OfType<SharedSkillEditWindow>().Single(candidate => candidate != draftWindow);
            var folderEditor = (SharedSkillEditorViewModel)folderWindow.DataContext;
            Assert(folderEditor.DisplayName == "dropped-skill" && folderEditor.SkillMarkdown.Contains("# Dropped skill", StringComparison.Ordinal)
                && folderEditor.ExtraFiles.Single().Path == "references/note.md", "folder drop did not prefill content/resources");
            Assert(folderEditor.Error is null && f.SkillRows.Count == 0, "folder drop saved or reported a false error");
            Assert(draft.DisplayName == "正在编辑的草稿" && draft.SkillMarkdown == "draft body",
                "folder drop overwrote the open draft");
            Save(folderWindow, screenshots, "skill-drop-folder.png");
            Click((Button)folderWindow.FindName("SaveSkillButton"));
            Until(() => f.SkillRows.Count == 1 && !folderWindow.IsVisible && f.Model.SharedSkills.Count == 1);

            // The list is no longer empty: the whole content region must still accept a drop.
            var savedSkills = f.SkillRows.Count;
            Assert(window.ImportSkillDrop([zipPath]), "archive drop did not open the import editor");
            var zipWindow = window.OwnedWindows.OfType<SharedSkillEditWindow>().Single(candidate => candidate != draftWindow);
            var zipEditor = (SharedSkillEditorViewModel)zipWindow.DataContext;
            Assert(zipEditor.DisplayName == "archived-skill" && zipEditor.SkillMarkdown.Contains("# Archived drop", StringComparison.Ordinal)
                && zipEditor.ExtraFiles.Single().Path == "data.txt", "archive drop did not prefill content/resources");
            Assert(zipEditor.Error is null && f.SkillRows.Count == savedSkills, "archive drop saved or reported a false error");
            zipWindow.Close();

            Assert(window.ImportSkillDrop([Path.Combine(markdownFolder, "SKILL.md")]), "SKILL.md drop did not open the import editor");
            var markdownWindow = window.OwnedWindows.OfType<SharedSkillEditWindow>().Single(candidate => candidate != draftWindow);
            var markdownEditor = (SharedSkillEditorViewModel)markdownWindow.DataContext;
            Assert(markdownEditor.DisplayName == "markdown-skill" && markdownEditor.SkillMarkdown == "# Markdown drop 合成\n",
                "SKILL.md drop did not prefill the selected file content");
            Assert(markdownEditor.ExtraFiles.Count == 0 && markdownEditor.Error is null,
                "SKILL.md drop included unselected sibling files");
            markdownWindow.Close();

            var largeFolder = Path.Combine(root, "large-skill");
            Directory.CreateDirectory(largeFolder);
            var largeFile = Path.Combine(largeFolder, "SKILL.md");
            using (var stream = File.Create(largeFile)) stream.SetLength(SharedSkillEditorViewModel.MaxTotalBytes + 1);
            var beforeLarge = window.OwnedWindows.OfType<SharedSkillEditWindow>().Count();
            Assert(!window.ImportSkillDrop([largeFile]) && f.Model.SkillImportError?.Contains('4') == true,
                "oversized SKILL.md was accepted");
            Assert(window.OwnedWindows.OfType<SharedSkillEditWindow>().Count() == beforeLarge, "oversized SKILL.md opened an editor");
            f.Model.DismissSkillImportErrorCommand.Execute(null);

            var owned = window.OwnedWindows.OfType<SharedSkillEditWindow>().Count();
            Assert(!window.ImportSkillDrop([unsupported]) && f.Model.HasSkillImportError, "unsupported drop was accepted");
            Assert(window.OwnedWindows.OfType<SharedSkillEditWindow>().Count() == owned, "failed drop opened an editor");
            window.UpdateLayout();
            Assert(Descendants<TextBlock>(window).Any(text => text.Text == f.Model.SkillImportError && text.IsVisible),
                "drop error is not visible in the Skill page");
            f.Model.DismissSkillImportErrorCommand.Execute(null);
            Assert(!f.Model.HasSkillImportError, "dismiss import error did not clear it");

            Assert(!window.ImportSkillDrop([folder, zipPath]) && f.Model.SkillImportError?.Contains("一次") == true,
                "multiple dropped items were accepted without a clear error");
            Assert(draft.DisplayName == "正在编辑的草稿" && draft.SkillMarkdown == "draft body",
                "a failed drop changed the open draft");
            f.Model.DismissSkillImportErrorCommand.Execute(null);
            draftWindow.Close();
        }
        finally
        {
            foreach (var owned in window.OwnedWindows.Cast<Window>().ToArray()) owned.Close();
            window.Close();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void CheckSkillPreviewWheel(string? screenshots)
    {
        using var f = new Fixture();
        var editor = new SharedSkillEditorViewModel(f.Gateway, f.Team, null, _ => { });
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-skill-scroll-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "references"));
            File.WriteAllText(Path.Combine(directory, "SKILL.md"),
                string.Join("\n", Enumerable.Range(1, 220).Select(index => $"第 {index} 行合成内容")));
            for (var index = 0; index < 12; index++)
                File.WriteAllText(Path.Combine(directory, "references", $"synthetic-{index}.md"), "resource");
            editor.ImportDirectory(directory);
            Assert(editor.Error is null && editor.ExtraFiles.Count == 12, "skill scroll fixture import failed: " + editor.Error);

            var window = new SharedSkillEditWindow(editor) { ShowActivated = false, ShowInTaskbar = false, Width = 460, Height = 500 };
            window.Show(); Drain(); window.UpdateLayout();
            var archiveButton = (Button)window.FindName("ImportArchiveButton");
            var saveButton = (Button)window.FindName("SaveSkillButton");
            var archivePoint = archiveButton.TransformToAncestor(window).Transform(new Point(0, 0));
            var savePoint = saveButton.TransformToAncestor(window).Transform(new Point(0, 0));
            Assert(archivePoint.X >= 0 && archivePoint.X + archiveButton.ActualWidth <= window.ActualWidth
                && savePoint.X + saveButton.ActualWidth <= window.ActualWidth + 0.5
                && archivePoint.X + archiveButton.ActualWidth <= savePoint.X,
                "narrow Skill footer clips or overlaps the import and save buttons");
            var page = (ScrollViewer)window.FindName("SkillPageScroll");
            var content = (TextBox)window.FindName("SkillContentBox");
            var inner = Descendants<ScrollViewer>(content).First();
            Assert(page.ScrollableHeight > 0 && inner.ScrollableHeight > 0, "skill preview fixture is not scrollable");
            var pageOffset = page.VerticalOffset;
            for (var index = 0; index < 8; index++) RaisePreviewWheel(content, -120);
            Drain(); window.UpdateLayout();
            Assert(inner.VerticalOffset > 0, "skill preview ignored wheel scrolling");
            Assert(Math.Abs(page.VerticalOffset - pageOffset) < 0.5, "skill preview wheel propagated before the boundary");
            var travel = (int)Math.Ceiling(inner.ScrollableHeight * 10 + 120);
            RaisePreviewWheel(content, -travel);
            Drain(); window.UpdateLayout();
            Assert(inner.VerticalOffset >= inner.ScrollableHeight - 0.5, "skill preview did not reach its bottom boundary");
            Assert(Math.Abs(page.VerticalOffset - pageOffset) < 0.5, "skill preview wheel propagated at the bottom boundary");
            RaisePreviewWheel(content, travel);
            Drain(); window.UpdateLayout();
            Assert(inner.VerticalOffset <= 0.5, "skill preview did not return to its top boundary");
            Assert(Math.Abs(page.VerticalOffset - pageOffset) < 0.5, "skill preview wheel propagated at the top boundary");
            Save(window, screenshots, "shared-skill-preview-scroll.png");

            editor.SkillMarkdown = "short";
            Drain(); window.UpdateLayout();
            inner = Descendants<ScrollViewer>(content).First();
            Assert(inner.ScrollableHeight <= 0.5, "short skill preview still scrolls");
            var outside = page.VerticalOffset;
            var preview = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            content.RaiseEvent(preview);
            Assert(!preview.Handled, "short skill preview swallowed the page wheel");
            content.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = UIElement.MouseWheelEvent });
            Drain(); window.UpdateLayout();
            Assert(page.VerticalOffset > outside + 0.5, "short skill preview blocked the page wheel");
            window.Close();
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void AddZipEntry(ZipArchive archive, string name, string content) =>
        AddZipEntry(archive, name, Encoding.UTF8.GetBytes(content));

    private static void AddZipEntry(ZipArchive archive, string name, byte[] content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        using var stream = entry.Open();
        stream.Write(content, 0, content.Length);
    }

    private static void AddTarEntry(TarWriter writer, string name, string content)
    {
        using var data = new MemoryStream(Encoding.UTF8.GetBytes(content));
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
    }

    private static void RaisePreviewWheel(UIElement target, int delta) =>
        target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent });

    private static IEnumerable<T> Descendants<T>(DependencyObject obj) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(obj); index++)
        {
            var child = VisualTreeHelper.GetChild(obj, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Toggle(CheckBox checkBox)
    {
        Until(() => checkBox.IsEnabled && checkBox.IsVisible);
        ((IToggleProvider)new CheckBoxAutomationPeer(checkBox).GetPattern(PatternInterface.Toggle)!).Toggle();
        Drain();
    }

    private static void Click(Button button)
    {
        Until(() => button.IsEnabled && button.IsVisible);
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void CheckConflict()
    {
        using var f = new Fixture();
        var basis = f.Value(new CreateSharedMcpCommand { DisplayName = "原始名字", Mcp = new() { Transport = "http", Url = "https://synthetic.example.test/mcp" } }, 1);
        f.Rows.Add(basis with { Version = 2 }); f.Conflict = true;
        var editor = new SharedMcpEditorViewModel(f.Gateway, f.Team, basis, _ => { }) { Name = "保留的草稿" };
        Assert(!editor.TryClose() && editor.ConfirmDiscard, "unsaved shared MCP draft closed without an explicit choice");
        editor.KeepEditingCommand.Execute(null); Assert(!editor.ConfirmDiscard && editor.Name == "保留的草稿", "keep editing discarded the MCP draft");
        Wait(editor.SaveAsync()); Assert(editor.Name == "保留的草稿" && editor.Error?.Contains("再次保存") == true, "version conflict erased the draft or implied a save");
        Wait(editor.SaveAsync()); Assert(f.Updates.Last().Command.ExpectedVersion == 2 && f.Rows.Single().DisplayName == "保留的草稿", "explicit conflict retry did not use refreshed expected version");
    }
    // CanExecute is re-queried by WPF at idle; wait for it instead of relying on the screenshot pass to have drained.
    private static void Invoke(Button button) { Until(() => button.IsEnabled); Assert(button.IsEnabled && new ButtonAutomationPeer(button).GetName() == "保存共享MCP", "shared save UIA unavailable"); ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke(); }
    private static void Save(Window window, string? folder, string file)
    {
        if (folder is null) return; var animation = Stopwatch.StartNew(); while (animation.ElapsedMilliseconds < 300) { Drain(); Thread.Sleep(1); }
        window.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var output = File.Create(Path.Combine(folder, file)); encoder.Save(output);
    }
    private static void Wait(Task task) { Until(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static void Until(Func<bool> condition) { var time = Stopwatch.StartNew(); while (!condition()) { if (time.Elapsed.TotalSeconds > 10) throw new TimeoutException("Shared MCP check timed out."); Drain(); Thread.Sleep(1); } }
    private static void Drain() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false); Dispatcher.PushFrame(frame); }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }
    private sealed class Fixture : IDisposable
    {
        public Guid Team { get; } = Guid.NewGuid();
        private readonly Guid id = Guid.NewGuid();
        private readonly Guid[] connectors = [Guid.NewGuid(), Guid.NewGuid()];
        public List<SharedMcpView> Rows { get; } = [];
        public List<SharedSkillDetailView> SkillRows { get; } = [];
        public int McpToggles, SkillToggles, SkillDeletes;
        public MainWindowViewModel Main { get; }
        public ExtensionCatalogViewModel Model => Main.AllSettings.Extensions;
        public ServiceGateway Gateway { get; }
        public CreateSharedMcpCommand? Created;
        public List<(UpdateSharedMcpCommand Command, string Key)> Updates { get; } = [];
        public bool FailUpdate, Conflict;
        public int Deletes, DeletedVersion;
        public Fixture()
        {
            var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                lock (Rows)
                {
                if (method.Name == nameof(IAdminService.GetTeamsAsync)) return Task.FromResult(new TeamsResult { Teams = [new() { TeamId = Team, Name = "合成共享团队", CreatedAt = DateTimeOffset.UtcNow }] });
                if (method.Name == nameof(IAdminService.GetSharedMcpsAsync)) return Task.FromResult(new SharedMcpCatalogView { TeamId = Team, Entries = Rows.ToArray() });
                if (method.Name == nameof(IAdminService.GetSharedSkillsAsync)) return Task.FromResult(new SharedSkillCatalogView { TeamId = Team, Entries = SkillRows.Select(row => row.Skill).ToArray() });
                if (method.Name == nameof(IAdminService.GetSharedSkillAsync)) return Task.FromResult(SkillRows.Single(row => row.Skill.SkillId == (Guid)args![0]!));
                if (method.Name == nameof(IAdminService.SetSharedMcpEnabledAsync))
                {
                    var command = (SetSharedMcpEnabledCommand)args![1]!;
                    var before = Rows.Single(row => row.McpId == (Guid)args[0]!);
                    Assert(before.Version == command.ExpectedVersion, "MCP toggle ignored the current CAS version");
                    var after = before with { Enabled = command.Enabled, Version = before.Version + 1, ExtensionId = $"shared-mcp-{before.McpId:N}-v{before.Version + 1}" };
                    Rows[Rows.IndexOf(before)] = after; McpToggles++;
                    return Task.FromResult(Result(after));
                }
                if (method.Name == nameof(IAdminService.CreateSharedSkillAsync))
                {
                    var command = (CreateSharedSkillCommand)args![1]!;
                    var row = SkillValue(Guid.NewGuid(), 1, command.Enabled, command.DisplayName, command.Description, command.Files);
                    SkillRows.Add(row);
                    return Task.FromResult(SkillResult(row.Skill));
                }
                if (method.Name == nameof(IAdminService.UpdateSharedSkillAsync))
                {
                    var command = (UpdateSharedSkillCommand)args![1]!;
                    var before = SkillRows.Single(row => row.Skill.SkillId == (Guid)args[0]!);
                    Assert(before.Skill.Version == command.ExpectedVersion, "Skill edit ignored the current CAS version");
                    var after = SkillValue(before.Skill.SkillId, before.Skill.Version + 1, before.Skill.Enabled, command.DisplayName, command.Description, command.Files);
                    SkillRows[SkillRows.IndexOf(before)] = after;
                    return Task.FromResult(SkillResult(after.Skill));
                }
                if (method.Name == nameof(IAdminService.SetSharedSkillEnabledAsync))
                {
                    var command = (SetSharedSkillEnabledCommand)args![1]!;
                    var before = SkillRows.Single(row => row.Skill.SkillId == (Guid)args[0]!);
                    Assert(before.Skill.Version == command.ExpectedVersion, "Skill toggle ignored the current CAS version");
                    var version = before.Skill.Version + 1;
                    var after = before with { Skill = before.Skill with { Version = version, Enabled = command.Enabled, ExtensionId = $"shared-skill-{before.Skill.SkillId:N}-v{version}" } };
                    SkillRows[SkillRows.IndexOf(before)] = after; SkillToggles++;
                    return Task.FromResult(SkillResult(after.Skill));
                }
                if (method.Name == nameof(IAdminService.DeleteSharedSkillAsync))
                {
                    var command = (DeleteSharedSkillCommand)args![1]!;
                    var before = SkillRows.Single(row => row.Skill.SkillId == (Guid)args[0]!);
                    Assert(before.Skill.Version == command.ExpectedVersion, "Skill delete ignored the current CAS version");
                    SkillRows.Remove(before); SkillDeletes++;
                    return Task.FromResult(new CommandResult<OkResult> { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = new() { Ok = true } });
                }
                if (method.Name == nameof(IAdminService.GetTeamAgentsAsync)) return Task.FromResult(new AgentsResult { Agents = connectors.Select((connector, index) => new AgentAdminView { AgentId = connector, TeamId = Team, Name = index == 0 ? "合成好友 A" : "合成好友 B", Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 1 }).ToArray() });
                if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync)) return Task.FromResult(new ConnectorsResult { Connectors = connectors.Select((connector, index) => new ConnectorView { ConnectorId = connector, AgentId = connector, AgentName = index == 0 ? "合成好友 A" : "合成好友 B", HarnessName = index == 0 ? "合成 Codex" : "合成 ACP", EntryType = "receiver", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 }).ToArray() });
                if (method.Name == nameof(IAdminService.GetReceiverExtensionsAsync)) return Task.FromResult(new ReceiverExtensionsView { ConnectorId = (Guid)args![0]!, Online = true, ReceiverInstanceId = Guid.NewGuid(), Catalog = new ReceiverExtensionCatalog { Version = "synthetic", ExclusiveSelection = true,
                    Entries = Rows.Select(row => new ReceiverExtensionOption { ExtensionId = row.ExtensionId, DefinitionVersion = new string('a', 64), Kind = "mcp", DisplayName = row.DisplayName }).Append(new() { ExtensionId = "synthetic-local-skill", DefinitionVersion = new string('b', 64), Kind = "skill", DisplayName = "本地检查 Skill" }).ToArray() } });
                if (method.Name == nameof(IAdminService.GetReceiverSkillRequestsAsync)) return Task.FromResult(new ReceiverSkillRequestsView { ConnectorId = (Guid)args![0]!, Requests = [] });
                if (method.Name == nameof(IAdminService.CreateSharedMcpAsync)) { Created = (CreateSharedMcpCommand)args![1]!; var row = Value(Created, 1); Rows.Add(row); return Task.FromResult(Result(row)); }
                if (method.Name == nameof(IAdminService.UpdateSharedMcpAsync))
                {
                    var value = (UpdateSharedMcpCommand)args![1]!; Updates.Add((value, ((CommandOptions)args[2]!).IdempotencyKey));
                    if (FailUpdate) { FailUpdate = false; return Task.FromException<CommandResult<SharedMcpView>>(new IOException("synthetic failure")); }
                    if (Conflict) { Conflict = false; return Task.FromException<CommandResult<SharedMcpView>>(new HarnessHubBusinessException(BusinessErrorCodes.VersionConflict, "synthetic conflict")); }
                    var row = Value(new() { DisplayName = value.DisplayName, Description = value.Description, Mcp = value.Mcp }, value.ExpectedVersion + 1); Rows.Clear(); Rows.Add(row); return Task.FromResult(Result(row));
                }
                if (method.Name == nameof(IAdminService.DeleteSharedMcpAsync)) { DeletedVersion = ((DeleteSharedMcpCommand)args![1]!).ExpectedVersion; Rows.Clear(); Deletes++; return Task.FromResult(new CommandResult<OkResult> { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = new() { Ok = true } }); }
                throw new NotSupportedException(method.Name);
                }
            });
            var queries = SearchChecksProxy.Make<IQueryService>((_, _) => throw new NotSupportedException()); var commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException()); var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());
            Gateway = new(queries, commands, admin, events);
            Main = new(new Info(), queries, commands, admin, events, new AvatarStore(Path.Combine(Path.GetTempPath(), "HarnessHub-shared-mcp-ui-" + Guid.NewGuid().ToString("N"))));
        }
        public SharedMcpView Value(CreateSharedMcpCommand value, int version) => new() { McpId = id, TeamId = Team, Version = version, ExtensionId = $"shared-mcp-{id:N}-v{version}", DisplayName = value.DisplayName, Description = value.Description, Enabled = true, DefinitionVersion = new string('a', 64), Mcp = value.Mcp };
        private SharedSkillDetailView SkillValue(Guid skillId, int version, bool enabled, string name, string? description, IReadOnlyList<SharedSkillFileInput> files)
        {
            var items = files.Select(file =>
            {
                var bytes = Convert.FromBase64String(file.ContentBase64);
                return new SharedSkillFileView { Path = file.Path, ContentBase64 = file.ContentBase64, ByteSize = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
            }).ToArray();
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", items.Select(file => file.Path + ":" + file.Sha256)))));
            return new SharedSkillDetailView
            {
                Skill = new SharedSkillView { SkillId = skillId, TeamId = Team, Version = version, Enabled = enabled, DisplayName = name, Description = description,
                    ExtensionId = $"shared-skill-{skillId:N}-v{version}", DefinitionVersion = digest, FileCount = items.Length, TotalBytes = items.Sum(file => file.ByteSize),
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow },
                Files = items
            };
        }
        private static CommandResult<SharedSkillView> SkillResult(SharedSkillView row) => new() { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = row };
        private static CommandResult<SharedMcpView> Result(SharedMcpView row) => new() { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = row };
        public void Dispose() => Model.Close();
    }
}
