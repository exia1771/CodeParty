using System.Text.Json;
using System.Text.Json.Nodes;

namespace HarnessHub.Acp.Kit;

/// <summary>
/// One observed frame, reduced to the facts a conformance check needs. Never holds prompt text,
/// message bodies, URLs, header values or anything else a receiver may treat as secret.
/// </summary>
public sealed record TranscriptEntry(
    long Seq,
    string Direction,
    string Kind,
    string? Method,
    string? Id,
    JsonObject Facts)
{
    public const string In = "in";
    public const string Out = "out";

    public string? Fact(string name) => Facts.TryGetPropertyValue(name, out var value) && value is not null
        ? value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString()
        : null;
}

/// <summary>Appends transcript entries as JSON lines; thread-safe, flushed per entry so a crash keeps what happened.</summary>
public sealed class TranscriptWriter : IDisposable
{
    private readonly TextWriter writer;
    private readonly Lock gate = new();
    private long seq;

    public TranscriptWriter(TextWriter writer)
    {
        this.writer = writer;
    }

    public static TranscriptWriter Open(string path) =>
        new(new StreamWriter(path, append: false) { AutoFlush = true, NewLine = "\n" });

    public List<TranscriptEntry> Entries { get; } = [];

    public void Write(string direction, string kind, string? method, string? id, JsonObject? facts = null)
    {
        lock (gate)
        {
            var entry = new TranscriptEntry(++seq, direction, kind, method, id, facts ?? new JsonObject());
            Entries.Add(entry);
            var line = new JsonObject
            {
                ["seq"] = entry.Seq,
                ["dir"] = direction,
                ["kind"] = kind,
                ["method"] = method,
                ["id"] = id,
                ["facts"] = entry.Facts.DeepClone()
            };
            writer.WriteLine(line.ToJsonString());
        }
    }

    public static IReadOnlyList<TranscriptEntry> Read(string path) => File.ReadLines(path)
        .Where(line => !string.IsNullOrWhiteSpace(line))
        .Select(line =>
        {
            var node = JsonNode.Parse(line)!.AsObject();
            return new TranscriptEntry(
                node["seq"]!.GetValue<long>(),
                node["dir"]!.GetValue<string>(),
                node["kind"]!.GetValue<string>(),
                node["method"]?.GetValue<string>(),
                node["id"]?.GetValue<string>(),
                node["facts"]?.AsObject().DeepClone().AsObject() ?? new JsonObject());
        })
        .ToList();

    public void Dispose() => writer.Dispose();
}
