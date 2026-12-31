using HarnessHub.Client.Localization;
using HarnessHub.Client.Presentation;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>The host owns its draft and decides when to submit it.</summary>
internal interface IModelEffortEditor
{
    void SelectEffort(string value);
    void CycleSpeed();
}

/// <summary>One model's advertised values, in the same order as the draft picker.</summary>
public sealed class ModelPickerRowState
{
    public string ModelName { get; }
    public string DisplayName => ModelLabel.PickerTitle(ModelName);
    public string? Provider { get; }
    public string Brand { get; }
    public IReadOnlyList<RouteEffortChoice> Efforts { get; }
    public int SelectedIndex { get; }
    public bool HasEfforts => Efforts.Count != 0;
    public bool CanPick { get; }
    public RouteServiceTierChoice? Speed { get; }
    public bool HasSpeed => Speed is not null;
    internal bool SpeedAvailable { get; init; } = true;
    public string SpeedIcon => ModelSpeedPresentation.Icon(Speed?.Value);
    public string SpeedButtonName => Loc.F("Chat.0358", Speed?.DisplayName ?? string.Empty);

    private readonly (Guid? Membership, Guid? Branch, Guid? Connector, long Connection) target;

    internal ModelPickerRowState(ModelPickerMemberItem item, RouteModelChoice? inherited, IReadOnlyList<RouteEffortChoice> efforts,
        RouteServiceTierChoice? speed, bool canPick)
        : this(item.ModelName, item.Picker.DraftProvider ?? inherited?.Provider,
            item.Picker.DraftModelId ?? inherited?.ModelId, item.Member.HarnessName, efforts, speed, canPick)
    {
        var picker = item.Picker;
        target = (picker.MembershipId, picker.BranchId, picker.Settings?.ConnectorId, picker.CatalogConnection);
    }

    internal ModelPickerRowState(Guid connectorId, string modelId, string? provider, string? harness,
        IReadOnlyList<RouteEffortChoice> efforts, RouteServiceTierChoice? defaultSpeed, bool canPick)
        : this(modelId, provider, modelId, harness, efforts, defaultSpeed, canPick)
    {
        target = (null, null, connectorId, 0);
    }

    private ModelPickerRowState(string name, string? provider, string? id, string? harness,
        IReadOnlyList<RouteEffortChoice> efforts, RouteServiceTierChoice? speed, bool canPick)
    {
        ModelName = name;
        Provider = provider;
        Brand = ResolveBrand(provider, id ?? name, harness);
        Efforts = efforts;
        Speed = speed;
        CanPick = canPick;
        SelectedIndex = -1;
        for (var i = 0; i < efforts.Count; i++)
            if (efforts[i].IsCurrent) { SelectedIndex = i; break; }
    }

    internal bool SameTarget(ModelPickerRowState other) => target == other.target;

    internal bool SameScale(ModelPickerRowState? other) =>
        other is not null && SameTarget(other) && ModelName == other.ModelName && Provider == other.Provider
        && Efforts.Select(e => e.Value).SequenceEqual(other.Efforts.Select(e => e.Value));

    internal static string ResolveBrand(string? provider, string model, string? harness)
    {
        static string? Known(string? value) => value?.Trim().ToLowerInvariant() switch
        {
            "openai" or "gpt" or "chatgpt" or "codex" or "codex-app-server" or "o1" or "o3" or "o4" => "OpenAI",
            "anthropic" or "claude" or "claude-code" => "Claude",
            "google" or "gemini" => "Gemini",
            "antigravity" or "antigravity-cli" => "Antigravity",
            "deepseek" or "dsh-acp" => "DeepSeek",
            "minimax" or "minimax-code" => "MiniMax",
            _ => null
        };
        // One compatible endpoint can publish multiple brands. Use the actual model
        // segment (including namespaced catalog IDs) before the route's provider.
        var id = model[(model.LastIndexOf('/') + 1)..];
        var family = id.Split(['-', '_', ' ', ':'], 2)[0];
        return Known(family) ?? Known(provider) ?? Known(harness) ?? "Bot";
    }

    internal static string Label(string value) => value.Equals("persistent", StringComparison.OrdinalIgnoreCase)
        ? Loc.T("Chat.ModelPicker.Persistent") : ModelPickerPopupViewModel.EffortTitleName(value);
}

/// <summary>The pitch is local to the row. The tempo is a visual cue, never a model performance estimate.</summary>
public readonly record struct EffortTone(string Note, double Frequency, string Tempo, int Bpm)
{
    public string Description => Loc.F("Chat.ModelPicker.Play", Note, Tempo, Bpm);
    private static readonly int[] Semitones = [0, 2, 4, 5, 7, 9, 11];
    private static readonly (string Name, int Bpm)[] Tempos =
    [
        ("Largo", 52), ("Adagio", 70), ("Andante", 88), ("Moderato", 106),
        ("Allegro", 132), ("Vivace", 158), ("Presto", 184)
    ];

    internal static EffortTone At(int index, int count)
    {
        var degree = index % 7;
        var octave = index / 7;
        var note = "CDEFGAB"[degree] + (4 + octave).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var frequency = 440 * Math.Pow(2, (12 * octave + Semitones[degree] - 9) / 12.0);
        var tempo = Tempos[count <= 1 ? 0 : (int)Math.Round(index * 6.0 / (count - 1))];
        return new EffortTone(note, frequency, tempo.Name, tempo.Bpm);
    }
}
