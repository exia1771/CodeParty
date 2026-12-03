using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

public enum McpEditorMode
{
    Form,
    Json
}

/// <summary>
/// A local shared-MCP draft. Environment fields contain receiver variable names, never credential
/// values. The form and JSON panes edit one draft; both go through the same validation.
/// </summary>
public sealed class SharedMcpEditorViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly string[] DirectRootFields = ["display_name", "description", "mcp"];
    private static readonly string[] DirectMcpFields = ["transport", "url", "bearer_token_env", "headers_env", "command", "args", "env"];
    private static readonly string[] WrapperRootFields = ["mcpServers", "display_name", "description"];
    private static readonly string[] WrapperServerFields = ["type", "url", "bearer_token_env", "command", "args", "env", "headers", "headers_env", "description"];

    private readonly ServiceGateway gateway;
    private readonly Guid teamId;
    private readonly Action<SharedMcpView> saved;
    private SharedMcpView? basis;
    private string name = "", description = "", transport = "http", url = "", command = "", argsText = "", bearer = "";
    private string? error, attempt;
    private string key = Guid.NewGuid().ToString("N"), initial;
    private bool busy, discard, allowClose;
    private McpEditorMode mode = McpEditorMode.Form;
    private string jsonText = "";
    private string? jsonError, jsonNotice;
    private int? jsonErrorLine;

    public SharedMcpEditorViewModel(ServiceGateway gateway, Guid teamId, SharedMcpView? basis, Action<SharedMcpView> saved)
    {
        this.gateway = gateway; this.teamId = teamId; this.basis = basis; this.saved = saved;
        if (basis is not null)
        {
            name = basis.DisplayName; description = basis.Description ?? ""; transport = basis.Mcp.Transport; url = basis.Mcp.Url ?? "";
            command = basis.Mcp.Command ?? ""; argsText = JoinArgs(basis.Mcp.Args); bearer = basis.Mcp.BearerTokenEnv ?? "";
            LoadRows(HeaderRows, basis.Mcp.HeadersEnv); LoadRows(EnvRows, basis.Mcp.Env);
        }
        // Both mapping panels start with one editable row, so adding a mapping never needs a
        // separate "add" click first; blank rows stay out of the draft/JSON.
        EnsureRow(HeaderRows);
        EnsureRow(EnvRows);
        initial = Draft();
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanSave);
        DiscardCommand = new RelayCommand(() => { allowClose = true; CloseRequested?.Invoke(); }, () => !busy);
        KeepEditingCommand = new RelayCommand(() => ConfirmDiscard = false);
        SwitchToFormCommand = new RelayCommand(SwitchToForm, () => !busy);
        SwitchToJsonCommand = new RelayCommand(SwitchToJson, () => !busy);
        AddHeaderCommand = new RelayCommand(() => AddRow(HeaderRows), () => !busy);
        RemoveHeaderCommand = new RelayCommand(parameter => RemoveRow(HeaderRows, parameter), _ => !busy);
        AddEnvCommand = new RelayCommand(() => AddRow(EnvRows), () => !busy);
        RemoveEnvCommand = new RelayCommand(parameter => RemoveRow(EnvRows, parameter), _ => !busy);
    }
    public Guid? McpId => basis?.McpId;
    public Guid TeamId => teamId;
    public string Title => basis is null ? Loc.T("Settings.0127") : Loc.T("Settings.0128");
    public string Name { get => name; set { if (SetProperty(ref name, value)) Changed(); } }
    public string Description { get => description; set { if (SetProperty(ref description, value)) Changed(); } }
    public string Url { get => url; set { if (SetProperty(ref url, value)) Changed(); } }
    public string Command { get => command; set { if (SetProperty(ref command, value)) Changed(); } }
    public string ArgsText { get => argsText; set { if (SetProperty(ref argsText, value)) Changed(); } }
    public string BearerTokenEnv { get => bearer; set { if (SetProperty(ref bearer, value)) Changed(); } }
    /// <summary>HTTP header name to receiver variable name; rows never hold credential values.</summary>
    public ObservableCollection<MappingRow> HeaderRows { get; } = [];
    /// <summary>Child environment variable name to receiver source variable name.</summary>
    public ObservableCollection<MappingRow> EnvRows { get; } = [];
    public bool IsHttp { get => transport == "http"; set { if (value && !IsHttp) { transport = "http"; TransportChanged(); } } }
    public bool IsStdio { get => transport == "stdio"; set { if (value && !IsStdio) { transport = "stdio"; TransportChanged(); } } }
    public McpEditorMode EditorMode => mode;
    public bool IsFormMode => mode == McpEditorMode.Form;
    public bool IsJsonMode => mode == McpEditorMode.Json;
    public bool CanEdit => !busy;
    public bool CanSave => !busy && (IsJsonMode ? JsonText.Trim().Length > 0 : !string.IsNullOrWhiteSpace(Name) && (IsStdio || !string.IsNullOrWhiteSpace(Url)));
    public string SaveText => busy ? Loc.T("Settings.0119") : Loc.T("Common.Save");
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public bool ConfirmDiscard { get => discard; private set => SetProperty(ref discard, value); }
    public string JsonText
    {
        get => jsonText;
        set
        {
            if (!SetProperty(ref jsonText, value)) return;
            ClearJsonMessages();
            if (IsJsonMode) Error = null;
            Changed();
        }
    }
    public string? JsonError
    {
        get => jsonError;
        private set
        {
            if (SetProperty(ref jsonError, value))
            {
                OnPropertyChanged(nameof(HasJsonError));
                OnPropertyChanged(nameof(JsonErrorText));
            }
        }
    }
    public int? JsonErrorLine
    {
        get => jsonErrorLine;
        private set
        {
            if (SetProperty(ref jsonErrorLine, value)) OnPropertyChanged(nameof(JsonErrorText));
        }
    }
    public bool HasJsonError => !string.IsNullOrWhiteSpace(JsonError);
    public string JsonErrorText => string.IsNullOrWhiteSpace(JsonError) ? ""
        : JsonErrorLine is { } line ? Loc.F("Settings.0129", line, JsonError) : JsonError;
    public string? JsonNotice
    {
        get => jsonNotice;
        private set
        {
            if (SetProperty(ref jsonNotice, value)) OnPropertyChanged(nameof(HasJsonNotice));
        }
    }
    public bool HasJsonNotice => !string.IsNullOrWhiteSpace(JsonNotice);
    public string JsonHint => Loc.T("Settings.McpJsonHint");
    public ICommand SaveCommand { get; }
    public ICommand DiscardCommand { get; }
    public ICommand KeepEditingCommand { get; }
    public ICommand SwitchToFormCommand { get; }
    public ICommand SwitchToJsonCommand { get; }
    public ICommand AddHeaderCommand { get; }
    public ICommand RemoveHeaderCommand { get; }
    public ICommand AddEnvCommand { get; }
    public ICommand RemoveEnvCommand { get; }
    public event Action? CloseRequested;
    public event Action? WindowClosed;
    /// <summary>Raised as a save leaves the UI; the page uses it to detect a concurrent refresh.</summary>
    public event Action? SaveStarted;
    public bool TryClose()
    {
        if (busy) return false;
        if (allowClose || !IsDirty()) return true;
        ConfirmDiscard = true; return false;
    }
    public void Closed() => WindowClosed?.Invoke();
    private bool IsDirty()
    {
        if (initial != Draft()) return true;
        if (mode == McpEditorMode.Form) return false;
        try { return JsonText != BuildJson(CaptureDraft()); }
        catch (FormatException) { return true; }
    }
    private void SwitchToJson()
    {
        if (mode == McpEditorMode.Json || busy) return;
        string text;
        try { text = BuildJson(CaptureDraft()); }
        catch (FormatException exception)
        {
            Error = exception.Message;
            ReassertMode();
            return;
        }
        jsonText = text;
        OnPropertyChanged(nameof(JsonText));
        ClearJsonMessages();
        mode = McpEditorMode.Json;
        Error = null;
        ModeChanged();
        JsonNotice = Loc.T("Settings.0130");
    }
    private void SwitchToForm()
    {
        if (mode == McpEditorMode.Form || busy) return;
        DraftState draft;
        try
        {
            // Switching is a draft operation: required fields are checked on save so an empty form
            // can round-trip through JSON without being rejected as an unfinished definition.
            draft = ParseJson(JsonText);
        }
        catch (JsonDraftException exception)
        {
            JsonNotice = null;
            JsonError = exception.Message;
            JsonErrorLine = exception.Line;
            ReassertMode();
            return;
        }
        catch (FormatException exception)
        {
            JsonNotice = null;
            JsonError = exception.Message;
            JsonErrorLine = GuessLine(exception);
            ReassertMode();
            return;
        }
        ApplyDraft(draft);
        ClearJsonMessages();
        mode = McpEditorMode.Form;
        Error = null;
        ModeChanged();
    }
    private void ReassertMode()
    {
        OnPropertyChanged(nameof(IsFormMode));
        OnPropertyChanged(nameof(IsJsonMode));
    }
    private void ModeChanged()
    {
        OnPropertyChanged(nameof(EditorMode));
        OnPropertyChanged(nameof(IsFormMode));
        OnPropertyChanged(nameof(IsJsonMode));
        Changed();
    }
    public async Task SaveAsync()
    {
        if (!CanSave || busy) return;
        DraftState draft;
        McpConfiguration configuration;
        try
        {
            draft = IsJsonMode ? ParseJson(JsonText) : CaptureDraft();
            configuration = Validate(draft);
        }
        catch (JsonDraftException exception)
        {
            JsonError = exception.Message;
            JsonErrorLine = exception.Line;
            if (IsJsonMode) Error = Loc.T("Settings.0131");
            return;
        }
        catch (FormatException exception)
        {
            if (IsJsonMode)
            {
                JsonError = exception.Message;
                JsonErrorLine = GuessLine(exception);
                Error = Loc.T("Settings.0131");
            }
            else Error = exception.Message;
            return;
        }
        var create = new CreateSharedMcpCommand
        {
            DisplayName = draft.Name.Trim(),
            Description = string.IsNullOrWhiteSpace(draft.Description) ? null : draft.Description,
            Mcp = configuration
        };
        var current = basis;
        var signature = JsonSerializer.Serialize(new { create, version = current?.Version });
        if (attempt != signature) { attempt = signature; key = Guid.NewGuid().ToString("N"); }
        SaveStarted?.Invoke();
        busy = true; Error = null; Changed();
        try
        {
            var result = current is null
                ? await gateway.AdminAsync(admin => admin.CreateSharedMcpAsync(teamId, create, new CommandOptions { IdempotencyKey = $"shared-mcp-{key}" }))
                : await gateway.AdminAsync(admin => admin.UpdateSharedMcpAsync(current.McpId, new UpdateSharedMcpCommand { ExpectedVersion = current.Version,
                    DisplayName = create.DisplayName, Description = create.Description, Mcp = create.Mcp }, new CommandOptions { IdempotencyKey = $"shared-mcp-{key}" }));
            basis = result.Data; saved(result.Data); initial = Draft(); allowClose = true; busy = false; Changed(); CloseRequested?.Invoke();
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.VersionConflict)
        {
            try
            {
                var catalog = await gateway.AdminAsync(admin => admin.GetSharedMcpsAsync(teamId));
                var latest = catalog.Entries.FirstOrDefault(item => item.McpId == basis?.McpId);
                if (latest is not null) { basis = latest; Error = Loc.T("Settings.0132"); }
                else Error = Loc.T("Settings.0133");
            }
            catch { Error = Loc.T("Settings.0134"); }
        }
        catch (Exception exception) { Error = UiError.From(exception).Message; }
        finally { busy = false; Changed(); }
    }
    private McpConfiguration Validate(DraftState draft)
    {
        if (draft.Name.Trim().Length is < 1 or > 200) throw new FieldFormatException(Loc.T("Settings.0135"), "display_name");
        if (draft.Description.Length > 1000) throw new FieldFormatException(Loc.T("Settings.0041"), "description");
        return Configuration(draft);
    }
    private static McpConfiguration Configuration(DraftState draft)
    {
        if (draft.Transport == "http")
        {
            if (!Uri.TryCreate(draft.Url.Trim(), UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0)
                throw new FieldFormatException(Loc.T("Settings.0136"), "url");
            var token = string.IsNullOrWhiteSpace(draft.BearerTokenEnv) ? null : draft.BearerTokenEnv.Trim();
            if (token is not null && !Variable(token)) throw new FieldFormatException(Loc.T("Settings.0137"), "bearer_token_env");
            return new() { Transport = "http", Url = draft.Url.Trim(), BearerTokenEnv = token, HeadersEnv = Mappings(draft.Headers, "headers_env") };
        }
        var program = string.IsNullOrWhiteSpace(draft.Command) ? null : draft.Command.Trim();
        if (program is not null && !(program.StartsWith('/') || program.StartsWith("\\\\", StringComparison.Ordinal) || program.Length >= 3 && char.IsLetter(program[0]) && program[1] == ':' && program[2] is '/' or '\\'))
            throw new FieldFormatException(Loc.F("Settings.0138", program), "command");
        return new() { Transport = "stdio", Command = program, Args = SplitArgs(draft.ArgsText), Env = Mappings(draft.Environment, "env") };
    }
    private DraftState CaptureDraft() => new(name, description, transport, url, command, argsText, bearer, Rows(HeaderRows), Rows(EnvRows));
    private void ApplyDraft(DraftState draft)
    {
        name = draft.Name; description = draft.Description; transport = draft.Transport; url = draft.Url; command = draft.Command;
        argsText = draft.ArgsText; bearer = draft.BearerTokenEnv;
        ReplaceRows(HeaderRows, draft.Headers); ReplaceRows(EnvRows, draft.Environment);
        foreach (var property in new[]
        {
            nameof(Name), nameof(Description), nameof(Url), nameof(Command), nameof(ArgsText), nameof(BearerTokenEnv),
            nameof(IsHttp), nameof(IsStdio)
        }) OnPropertyChanged(property);
        Changed();
    }
    private string Draft() => JsonSerializer.Serialize(new
    {
        name, description, transport, url, command, argsText, bearer,
        headers = Rows(HeaderRows),
        env = Rows(EnvRows)
    });
    private DraftState ParseJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new JsonDraftException(Loc.T("Settings.0139"), null);
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        RejectDuplicateProperties(bytes);
        using var document = ParseDocument(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonDraftException(Loc.T("Settings.0140"), 1);
        return root.TryGetProperty("mcpServers", out var servers)
            ? ParseWrapper(root, servers, text)
            : ParseDirect(root, text);
    }
    private DraftState ParseDirect(JsonElement root, string text)
    {
        RejectUnknown(root, DirectRootFields, Loc.T("Settings.0141"), text);
        if (!root.TryGetProperty("mcp", out var mcp) || mcp.ValueKind != JsonValueKind.Object)
            throw new JsonDraftException(Loc.T("Settings.0142"), FindPropertyLine(text, "mcp"));
        RejectUnknown(mcp, DirectMcpFields, "mcp", text);
        var transport = RequiredString(mcp, "transport", "mcp.transport", text).Trim().ToLowerInvariant();
        if (transport is not ("http" or "stdio")) throw new JsonDraftException(Loc.T("Settings.0143"), FindPropertyLine(text, "transport"));
        var url = OptionalString(mcp, "url", "mcp.url", text);
        var command = OptionalString(mcp, "command", "mcp.command", text);
        var bearer = OptionalString(mcp, "bearer_token_env", "mcp.bearer_token_env", text);
        var arguments = ReadArgs(mcp, "args", text);
        var headers = ReadMap(mcp, "headers_env", "mcp.headers_env", text);
        var environment = ReadMap(mcp, "env", "mcp.env", text);
        RejectCrossTransport(transport, url, command, arguments, bearer, headers, environment, text);
        return new DraftState(
            OptionalString(root, "display_name", "display_name", text),
            OptionalString(root, "description", "description", text),
            transport,
            url,
            command,
            JoinArgs(arguments),
            bearer,
            headers,
            environment);
    }
    private DraftState ParseWrapper(JsonElement root, JsonElement servers, string text)
    {
        RejectUnknown(root, WrapperRootFields, Loc.T("Settings.0141"), text);
        if (servers.ValueKind != JsonValueKind.Object)
            throw new JsonDraftException(Loc.T("Settings.0144"), FindPropertyLine(text, "mcpServers"));
        var entries = servers.EnumerateObject().ToArray();
        if (entries.Length == 0) throw new JsonDraftException(Loc.T("Settings.0145"), FindPropertyLine(text, "mcpServers"));
        if (entries.Length > 1) throw new JsonDraftException(Loc.T("Settings.0146"), FindPropertyLine(text, "mcpServers"));
        var entry = entries[0];
        var scope = $"mcpServers.{entry.Name}";
        if (entry.Value.ValueKind != JsonValueKind.Object)
            throw new JsonDraftException(Loc.F("Settings.0147", scope), FindPropertyLine(text, entry.Name));
        var server = entry.Value;
        RejectUnknown(server, WrapperServerFields, scope, text);
        var url = OptionalString(server, "url", $"{scope}.url", text).Trim();
        var command = OptionalString(server, "command", $"{scope}.command", text).Trim();
        var type = OptionalString(server, "type", $"{scope}.type", text).Trim().ToLowerInvariant();
        if (url.Length > 0 && command.Length > 0)
            throw new JsonDraftException(Loc.T("Settings.0148"), FindPropertyLine(text, "url"));
        if (url.Length == 0 && command.Length == 0)
            throw new JsonDraftException(Loc.T("Settings.0149"), FindPropertyLine(text, entry.Name));
        string transport;
        if (url.Length > 0)
        {
            if (type.Length > 0 && type is not ("http" or "streamable-http"))
                throw new JsonDraftException(Loc.F("Settings.0150", type), FindPropertyLine(text, "type"));
            transport = "http";
        }
        else
        {
            if (type.Length > 0 && type != "stdio")
                throw new JsonDraftException(Loc.F("Settings.0151", type), FindPropertyLine(text, "type"));
            transport = "stdio";
        }
        var rootName = OptionalString(root, "display_name", "display_name", text);
        var rootDescription = OptionalString(root, "description", "description", text);
        var serverDescription = OptionalString(server, "description", $"{scope}.description", text);
        var headers = ReadMap(server, "headers", $"{scope}.headers", text);
        var headersEnv = ReadMap(server, "headers_env", $"{scope}.headers_env", text);
        if (headers.Count > 0 && headersEnv.Count > 0)
            throw new JsonDraftException(Loc.T("Settings.0152"), FindPropertyLine(text, "headers"));
        var mergedHeaders = headersEnv.Count > 0 ? headersEnv : headers;
        var arguments = ReadArgs(server, "args", text);
        var bearer = OptionalString(server, "bearer_token_env", $"{scope}.bearer_token_env", text);
        var environment = ReadMap(server, "env", $"{scope}.env", text);
        RejectCrossTransport(transport, url, command, arguments, bearer, mergedHeaders, environment, text);
        return new DraftState(
            string.IsNullOrWhiteSpace(rootName) ? entry.Name : rootName,
            string.IsNullOrWhiteSpace(rootDescription) ? serverDescription : rootDescription,
            transport,
            url,
            command,
            JoinArgs(arguments),
            bearer,
            mergedHeaders,
            environment);
    }
    private static void RejectCrossTransport(string transport, string url, string command, IReadOnlyList<string> arguments,
        string bearer, IReadOnlyList<KeyValuePair<string, string>> headers, IReadOnlyList<KeyValuePair<string, string>> environment, string text)
    {
        if (transport == "http")
        {
            if (command.Length > 0 || arguments.Count > 0 || environment.Count > 0)
                throw new JsonDraftException(Loc.T("Settings.0153"),
                    FindPropertyLine(text, command.Length > 0 ? "command" : arguments.Count > 0 ? "args" : "env"));
            return;
        }
        if (url.Length > 0 || bearer.Length > 0 || headers.Count > 0)
            throw new JsonDraftException(Loc.T("Settings.0154"),
                FindPropertyLine(text, url.Length > 0 ? "url" : bearer.Length > 0 ? "bearer_token_env" : "headers"));
    }
    private static void RejectUnknown(JsonElement element, string[] allowed, string scope, string text)
    {
        var unknown = element.EnumerateObject().Select(property => property.Name)
            .Where(name => !allowed.Contains(name, StringComparer.Ordinal)).ToArray();
        if (unknown.Length == 0) return;
        throw new JsonDraftException(Loc.F("Settings.0155", scope, string.Join("、", unknown)),
            FindPropertyLine(text, unknown[0]));
    }
    private static IReadOnlyList<string> ReadArgs(JsonElement element, string property, string text)
    {
        if (!element.TryGetProperty(property, out var value)) return [];
        if (value.ValueKind != JsonValueKind.Array)
            throw new JsonDraftException(Loc.F("Settings.0156", property), FindPropertyLine(text, property));
        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new JsonDraftException(Loc.F("Settings.0157", property), FindPropertyLine(text, property));
            var argument = item.GetString()!;
            if (argument.Length > 4096 || argument.Any(char.IsControl))
                throw new JsonDraftException(Loc.F("Settings.0158", property), FindPropertyLine(text, property));
            result.Add(argument);
        }
        return result;
    }
    private static IReadOnlyList<KeyValuePair<string, string>> ReadMap(JsonElement element, string property, string field, string text)
    {
        if (!element.TryGetProperty(property, out var value)) return [];
        if (value.ValueKind != JsonValueKind.Object)
            throw new JsonDraftException(Loc.F("Settings.0159", field), FindPropertyLine(text, property));
        var result = new List<KeyValuePair<string, string>>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateObject())
        {
            if (item.Name.Length is < 1 or > 128 || item.Name.Contains('=') || item.Name.Any(char.IsControl) || !names.Add(item.Name))
                throw new JsonDraftException(Loc.F("Settings.0160", field), FindPropertyLine(text, property));
            if (item.Value.ValueKind != JsonValueKind.String)
                throw new JsonDraftException(Loc.F("Settings.0161", field), FindPropertyLine(text, property));
            var reference = item.Value.GetString()!;
            if (!Variable(reference))
                throw new JsonDraftException(property == "env"
                    ? Loc.T("Settings.0162")
                    : Loc.F("Settings.0163", field),
                    FindPropertyLine(text, property));
            result.Add(new(item.Name, reference));
        }
        return result;
    }
    private static string RequiredString(JsonElement element, string property, string field, string text)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            throw new JsonDraftException(Loc.F("Settings.0164", field), FindPropertyLine(text, property));
        var result = value.GetString();
        if (string.IsNullOrWhiteSpace(result)) throw new JsonDraftException(Loc.F("Settings.0165", field), FindPropertyLine(text, property));
        return result!;
    }
    private static string OptionalString(JsonElement element, string property, string field, string text)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null) return "";
        if (value.ValueKind != JsonValueKind.String)
            throw new JsonDraftException(Loc.F("Settings.0164", field), FindPropertyLine(text, property));
        return value.GetString() ?? "";
    }
    private static JsonDocument ParseDocument(byte[] bytes)
    {
        try
        {
            return JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });
        }
        catch (JsonException exception)
        {
            throw new JsonDraftException(Loc.F("Settings.0166", exception.Message),
                exception.LineNumber is { } line ? (int)line : null);
        }
    }
    private static void RejectDuplicateProperties(byte[] bytes)
    {
        var objects = new Stack<HashSet<string>>();
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        objects.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        if (objects.Count > 0) objects.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        if (objects.Count == 0) break;
                        var name = reader.GetString() ?? "";
                        if (!objects.Peek().Add(name))
                            throw new JsonDraftException(Loc.F("Settings.0167", name), LineOf(bytes, reader.TokenStartIndex));
                        break;
                }
            }
        }
        catch (JsonException exception)
        {
            throw new JsonDraftException(Loc.F("Settings.0166", exception.Message),
                exception.LineNumber is { } line ? (int)line : null);
        }
    }
    private static int LineOf(byte[] bytes, long offset)
    {
        var line = 1;
        for (var index = 0L; index < offset && index < bytes.Length; index++)
            if (bytes[index] == (byte)'\n') line++;
        return line;
    }
    private static int? FindPropertyLine(string text, string property)
    {
        if (string.IsNullOrEmpty(property)) return null;
        var token = "\"" + property + "\"";
        var index = text.IndexOf(token, StringComparison.Ordinal);
        if (index < 0) return null;
        var line = 1;
        for (var position = 0; position < index; position++)
            if (text[position] == '\n') line++;
        return line;
    }
    private int? GuessLine(FormatException exception) => exception is FieldFormatException field
        ? FindPropertyLine(jsonText, field.PropertyName)
        : null;
    private static string BuildJson(DraftState draft)
    {
        var root = new JsonObject { ["display_name"] = draft.Name };
        if (!string.IsNullOrWhiteSpace(draft.Description)) root["description"] = draft.Description;
        var mcp = new JsonObject { ["transport"] = draft.Transport };
        if (draft.Transport == "http")
        {
            mcp["url"] = draft.Url;
            if (!string.IsNullOrWhiteSpace(draft.BearerTokenEnv)) mcp["bearer_token_env"] = draft.BearerTokenEnv.Trim();
            var headers = Mappings(draft.Headers, "headers_env");
            if (headers.Count > 0) mcp["headers_env"] = ToJsonObject(headers);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(draft.Command)) mcp["command"] = draft.Command.Trim();
            var arguments = new JsonArray();
            foreach (var argument in SplitArgs(draft.ArgsText)) arguments.Add(argument);
            mcp["args"] = arguments;
            var environment = Mappings(draft.Environment, "env");
            if (environment.Count > 0) mcp["env"] = ToJsonObject(environment);
        }
        root["mcp"] = mcp;
        return root.ToJsonString(PrettyJson);
    }
    private static JsonObject ToJsonObject(IReadOnlyDictionary<string, string> values)
    {
        var result = new JsonObject();
        foreach (var (key, value) in values) result[key] = value;
        return result;
    }
    /// <summary>
    /// A row with both fields blank is a draft placeholder and is ignored. Any partly filled or
    /// invalid row keeps the previous rule: a unique name plus a receiver variable name, never a
    /// literal credential value.
    /// </summary>
    private static IReadOnlyDictionary<string, string> Mappings(IReadOnlyList<KeyValuePair<string, string>> rows, string field)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var key = row.Key.Trim();
            var value = row.Value.Trim();
            if (key.Length == 0 && value.Length == 0) continue;
            if (key.Length is < 1 or > 128 || key.Contains('=') || key.Any(char.IsControl) || !Variable(value) || !result.TryAdd(key, value))
                throw new FieldFormatException(Loc.T("Settings.0173"), field);
        }
        return result;
    }
    /// <summary>
    /// One argument per line. An empty line in the middle is a real empty argument; a single final
    /// line break is ignored, while a final empty argument is written as one extra blank line.
    /// This keeps JSON args such as ["--name", "", "--mode"] lossless through the form.
    /// </summary>
    internal static string[] SplitArgs(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.Length == 0) return [];
        if (normalized.EndsWith('\n')) normalized = normalized[..^1];
        return normalized.Split('\n');
    }

    internal static string JoinArgs(IReadOnlyList<string> values)
    {
        var text = string.Join("\n", values);
        return values.Count > 0 && values[^1].Length == 0 ? text + "\n" : text;
    }
    private static bool Variable(string value) => Regex.IsMatch(value, "^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant);
    private static IReadOnlyList<KeyValuePair<string, string>> Rows(IEnumerable<MappingRow> rows) =>
        rows.Where(row => row.Key.Length > 0 || row.Value.Length > 0)
            .Select(row => new KeyValuePair<string, string>(row.Key, row.Value)).ToArray();
    private void LoadRows(ObservableCollection<MappingRow> target, IReadOnlyDictionary<string, string> values)
    {
        foreach (var item in values) target.Add(new MappingRow(item.Key, item.Value, Changed));
    }
    private void ReplaceRows(ObservableCollection<MappingRow> target, IReadOnlyList<KeyValuePair<string, string>> rows)
    {
        target.Clear();
        foreach (var item in rows) target.Add(new MappingRow(item.Key, item.Value, Changed));
        EnsureRow(target);
    }
    private void AddRow(ObservableCollection<MappingRow> target)
    {
        target.Add(new MappingRow("", "", Changed));
        Changed();
    }
    private void RemoveRow(ObservableCollection<MappingRow> target, object? parameter)
    {
        if (parameter is not MappingRow row || !target.Remove(row)) return;
        EnsureRow(target);
        Changed();
    }
    /// <summary>A blank row is a draft placeholder, never serialized; keep one visible for direct editing.</summary>
    private void EnsureRow(ObservableCollection<MappingRow> target)
    {
        if (target.Count == 0) target.Add(new MappingRow("", "", Changed));
    }
    private void ClearJsonMessages()
    {
        jsonError = null;
        jsonErrorLine = null;
        jsonNotice = null;
        OnPropertyChanged(nameof(JsonError));
        OnPropertyChanged(nameof(JsonErrorLine));
        OnPropertyChanged(nameof(HasJsonError));
        OnPropertyChanged(nameof(JsonErrorText));
        OnPropertyChanged(nameof(JsonNotice));
        OnPropertyChanged(nameof(HasJsonNotice));
    }
    private void TransportChanged() { OnPropertyChanged(nameof(IsHttp)); OnPropertyChanged(nameof(IsStdio)); Changed(); }
    private void Changed()
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveText));
        CommandManager.InvalidateRequerySuggested();
    }

    private sealed record DraftState(string Name, string Description, string Transport, string Url, string Command,
        string ArgsText, string BearerTokenEnv, IReadOnlyList<KeyValuePair<string, string>> Headers,
        IReadOnlyList<KeyValuePair<string, string>> Environment);

    private sealed class FieldFormatException(string message, string propertyName) : FormatException(message)
    {
        public string PropertyName { get; } = propertyName;
    }

    private sealed class JsonDraftException(string message, int? line) : Exception(message)
    {
        public int? Line { get; } = line;
    }
}

/// <summary>One editable name/receiver-variable row in the shared-MCP form.</summary>
public sealed class MappingRow : ObservableObject
{
    private readonly Action changed;
    private string key, value;

    public MappingRow(string key, string value, Action changed)
    {
        this.key = key;
        this.value = value;
        this.changed = changed;
    }

    public string Key
    {
        get => key;
        set { if (SetProperty(ref key, value ?? string.Empty)) changed(); }
    }

    public string Value
    {
        get => value;
        set { if (SetProperty(ref this.value, value ?? string.Empty)) changed(); }
    }
}
