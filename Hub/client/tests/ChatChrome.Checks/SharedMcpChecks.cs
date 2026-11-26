using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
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
        editor.HeadersText = "X-Workspace=SYNTHETIC_WORKSPACE";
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
        editor.IsStdio = true; editor.Name = "共享资料程序"; editor.ArgsText = "--workspace\nsynthetic workspace"; editor.EnvText = "MCP_KEY=SYNTHETIC_MCP_TOKEN";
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
        Console.WriteLine("PASS: shared MCP native CRUD/UIA, HTTP/env references, stdio draft retry/CAS, cross-receiver identity, explicit delete, conflict draft retention");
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
                if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync)) return Task.FromResult(new ConnectorsResult { Connectors = connectors.Select((connector, index) => new ConnectorView { ConnectorId = connector, AgentId = Guid.NewGuid(), AgentName = index == 0 ? "合成好友 A" : "合成好友 B", HarnessName = index == 0 ? "合成 Codex" : "合成 ACP", EntryType = "receiver", ProjectAllowlist = [], Capabilities = [], ActiveTokenCount = 1 }).ToArray() });
                if (method.Name == nameof(IAdminService.GetReceiverExtensionsAsync)) return Task.FromResult(new ReceiverExtensionsView { ConnectorId = (Guid)args![0]!, Online = true, ReceiverInstanceId = Guid.NewGuid(), Catalog = new ReceiverExtensionCatalog { Version = "synthetic", ExclusiveSelection = true,
                    Entries = Rows.Select(row => new ReceiverExtensionOption { ExtensionId = row.ExtensionId, DefinitionVersion = new string('a', 64), Kind = "mcp", DisplayName = row.DisplayName }).Append(new() { ExtensionId = "synthetic-local-skill", DefinitionVersion = new string('b', 64), Kind = "skill", DisplayName = "本地检查 Skill" }).ToArray() } });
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
        public SharedMcpView Value(CreateSharedMcpCommand value, int version) => new() { McpId = id, TeamId = Team, Version = version, ExtensionId = $"mcp-{id:N}-v{version}", DisplayName = value.DisplayName, Description = value.Description, Mcp = value.Mcp };
        private static CommandResult<SharedMcpView> Result(SharedMcpView row) => new() { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = row };
        public void Dispose() => Model.Close();
    }
}
