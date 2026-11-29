using System.Diagnostics;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Network;
using HarnessHub.Domain;

namespace HarnessHub.Application.Decisions;

public sealed partial class DecisionService
{
    private const int MaxProviderCount = 64;
    private const int MaxCredentialChars = 16_384;

    public async Task<DecisionProviderCatalogView> GetProviderCatalogAsync(CancellationToken cancellationToken = default)
    {
        RequireAdministrator();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        return Catalog(ReadSettings(session), session.QueryNoTracking<DecisionProviderRecord>().ToList());
    }

    public Task<CommandResult<DecisionProviderCatalogView>> SaveProviderAsync(SaveDecisionProviderCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => WriteAsync("admin.decision.providers.save", null, options, command, context =>
        {
            if (command.Draft is null) throw Fail.Validation("A provider draft is required.", "draft");
            var state = WriteSettings(context.Session);
            RequireVersion(command.ExpectedVersion, state.CatalogVersion);
            var records = context.Session.Query<DecisionProviderRecord>().ToList();
            var existing = command.ProviderId is { } id
                ? records.SingleOrDefault(row => row.Id == id) ?? throw Fail.NotFound("Decision provider")
                : null;
            if (existing is null && records.Count >= MaxProviderCount)
                throw Fail.Validation("Too many Decision provider configurations.");
            var prepared = Prepare(existing?.Id ?? Guid.NewGuid(), existing, command.Draft);
            if (state.ActiveProviderId == prepared.Id)
            {
                RequireComplete(prepared);
                _ = PlainSecrets(prepared);
            }
            var encrypted = PersistSecrets(prepared);
            var record = existing ?? DecisionProviderRecord.Create(prepared.Id, prepared.Provider.Descriptor.TypeKey);
            record.Update(prepared.Name, JsonSerializer.Serialize(prepared.Values), JsonSerializer.Serialize(encrypted),
                prepared.ProxyMode, prepared.TimeoutMs);
            if (existing is null)
            {
                context.Session.Add(record);
                records.Add(record);
            }
            state.UpdateCatalog(state.ActiveProviderId);
            return Catalog(state, records);
        }, cancellationToken);

    public Task<CommandResult<DecisionProviderCatalogView>> SetActiveProviderAsync(SetActiveDecisionProviderCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => WriteAsync("admin.decision.providers.activate", null, options, command, context =>
        {
            var state = WriteSettings(context.Session);
            RequireVersion(command.ExpectedVersion, state.CatalogVersion);
            var records = context.Session.Query<DecisionProviderRecord>().ToList();
            if (command.ProviderId is { } id)
            {
                var row = records.SingleOrDefault(record => record.Id == id) ?? throw Fail.NotFound("Decision provider");
                var prepared = Prepare(id, row, null);
                RequireComplete(prepared);
                _ = PlainSecrets(prepared);
            }
            state.UpdateCatalog(command.ProviderId);
            return Catalog(state, records);
        }, cancellationToken);

    public Task<CommandResult<DecisionProviderCatalogView>> DeleteProviderAsync(DeleteDecisionProviderCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => WriteAsync("admin.decision.providers.delete", null, options, command, context =>
        {
            if (command is null) throw Fail.Validation("A delete command is required.", "command");
            if (command.ProviderId == Guid.Empty) throw Fail.Validation("A provider id is required.", "provider_id");
            var state = WriteSettings(context.Session);
            RequireVersion(command.ExpectedVersion, state.CatalogVersion);
            var records = context.Session.Query<DecisionProviderRecord>().ToList();
            var existing = records.SingleOrDefault(record => record.Id == command.ProviderId)
                ?? throw Fail.NotFound("Decision provider");
            var nextActive = state.ActiveProviderId == existing.Id ? null : state.ActiveProviderId;
            state.UpdateCatalog(nextActive);
            context.Session.Remove(existing);
            records.Remove(existing);
            return Catalog(state, records);
        }, cancellationToken);

    public async Task<DecisionProviderTestResult> TestProviderAsync(TestDecisionProviderRequest request,
        CancellationToken cancellationToken = default)
    {
        RequireAdministrator();
        var timer = Stopwatch.StartNew();
        try
        {
            Invocation invocation;
            await using (var session = await sessions.BeginReadAsync(cancellationToken))
            {
                var existing = request.ProviderId is { } id
                    ? session.QueryNoTracking<DecisionProviderRecord>().SingleOrDefault(row => row.Id == id)
                        ?? throw Fail.NotFound("Decision provider")
                    : null;
                if (existing is null && request.Draft is null)
                    throw Fail.Validation("A provider or draft is required.", "provider_id");
                var prepared = Prepare(existing?.Id ?? Guid.NewGuid(), existing, request.Draft);
                invocation = CreateInvocation(prepared, ReadSettings(session));
            }
            var kinds = invocation.Provider.Descriptor.Capabilities.QuestionKinds;
            var question = kinds.Contains("binary", StringComparer.Ordinal)
                ? new DecisionQuestion { Id = "test", Kind = "binary", Instructions = "Is the display on?" }
                : kinds.Contains("choice", StringComparer.Ordinal)
                    ? new DecisionQuestion { Id = "test", Kind = "choice", Instructions = "What is the display state?",
                        Options = [new("on", "The display is on."), new("off", "The display is off.")] }
                    : kinds.Contains("score", StringComparer.Ordinal)
                        ? new DecisionQuestion { Id = "test", Kind = "score", Instructions = "Rate display brightness.",
                            Levels = ["dark", "bright"] }
                        : throw ProviderFailure(BusinessErrorCodes.DecisionUnsupportedCapability);
            var result = await CallProviderAsync(invocation,
                new DecisionEvaluationRequest { Input = "The display is on.", Questions = [question] },
                Guid.Empty, cancellationToken);
            return new DecisionProviderTestResult { Ok = true, ElapsedMs = timer.ElapsedMilliseconds, Usage = result.Usage };
        }
        catch (BusinessException exception)
        {
            // Configuration/validation and normalized provider messages never contain submitted values.
            return new DecisionProviderTestResult
            {
                Ok = false, ErrorKind = exception.Code, ElapsedMs = timer.ElapsedMilliseconds, Message = exception.Message
            };
        }
    }

    public async Task<DecisionServerProxyView> GetServerProxyAsync(CancellationToken cancellationToken = default)
    {
        RequireAdministrator();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        return ProxyView(ReadSettings(session));
    }

    public Task<CommandResult<DecisionServerProxyView>> SetServerProxyAsync(SetDecisionServerProxyCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => WriteAsync("admin.decision.proxy.set", null, options, command, context =>
        {
            var state = WriteSettings(context.Session);
            RequireVersion(command.ExpectedVersion, state.ProxyVersion);
            string? address = null;
            if (command.Mode == "http")
            {
                if (command.Address?.Length > 300 || !HttpProxyAddress.TryNormalize(command.Address, out address))
                    throw Fail.Validation("Enter an HTTP proxy host and explicit port, without credentials.", "address");
            }
            else if (command.Mode != "direct")
                throw Fail.Validation("Proxy mode must be direct or http.", "mode");
            state.UpdateProxy(command.Mode, address);
            return ProxyView(state);
        }, cancellationToken);

    private static DecisionServerProxyView ProxyView(DecisionTenantSettings? state)
        => new() { Version = state?.ProxyVersion ?? 0, Mode = state?.ProxyMode ?? "direct", Address = state?.ProxyAddress };

    private DecisionProviderCatalogView Catalog(DecisionTenantSettings? state, IEnumerable<DecisionProviderRecord> rows)
        => new()
        {
            Version = state?.CatalogVersion ?? 0,
            ActiveProviderId = state?.ActiveProviderId,
            Types = providers.Values.Select(provider => provider.Descriptor)
                .OrderBy(type => type.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray(),
            Providers = rows.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Id)
                .Select(row => ProviderView(row, state?.ActiveProviderId)).ToArray()
        };

    private DecisionProviderView ProviderView(DecisionProviderRecord row, Guid? activeId)
    {
        var values = StoredJson<Dictionary<string, JsonElement>>(row.ValuesJson);
        var ciphertext = StoredJson<Dictionary<string, string>>(row.SecretsJson);
        var descriptor = providers.GetValueOrDefault(row.TypeKey)?.Descriptor;
        var secretKeys = descriptor?.Fields.Where(field => field.Kind == "secret").Select(field => field.Key)
            .ToArray() ?? ciphertext.Keys.ToArray();
        foreach (var key in secretKeys) values.Remove(key);
        return new DecisionProviderView
        {
            ProviderId = row.Id, Name = row.Name, TypeKey = row.TypeKey, Enabled = row.Id == activeId,
            Values = values, HasSecrets = secretKeys.ToDictionary(key => key, key => ciphertext.ContainsKey(key), StringComparer.Ordinal),
            ProxyMode = row.ProxyMode, TimeoutMs = row.TimeoutMs
        };
    }

    private sealed class PreparedConfiguration
    {
        public required Guid Id { get; init; }
        public required string Name { get; init; }
        public required IDecisionProvider Provider { get; init; }
        public required Dictionary<string, JsonElement> Values { get; init; }
        public required Dictionary<string, string> Ciphertext { get; init; }
        public required IReadOnlyDictionary<string, DecisionSecretEdit> Edits { get; init; }
        public required string ProxyMode { get; init; }
        public required int TimeoutMs { get; init; }

        public bool HasSecret(string key) => Edits.TryGetValue(key, out var edit)
            ? edit.Action == "replace" || (edit.Action == "keep" && Ciphertext.ContainsKey(key))
            : Ciphertext.ContainsKey(key);
    }

    private PreparedConfiguration Prepare(Guid id, DecisionProviderRecord? existing, DecisionProviderDraft? draft)
    {
        var type = draft?.TypeKey ?? existing?.TypeKey
            ?? throw Fail.Validation("Provider type is required.", "type_key");
        if (existing is not null && existing.TypeKey != type)
            throw Fail.Validation("The type of an existing provider cannot be changed.", "type_key");
        var provider = ResolveProvider(type);
        var fields = provider.Descriptor.Fields.ToDictionary(field => field.Key, StringComparer.Ordinal);
        var name = RequiredText(draft?.Name ?? existing?.Name, "name", 100);
        var proxyMode = draft?.ProxyMode ?? existing?.ProxyMode ?? "inherit";
        if (proxyMode is not ("inherit" or "direct"))
            throw Fail.Validation("Provider proxy mode must be inherit or direct.", "proxy_mode");
        var timeout = draft?.TimeoutMs ?? existing?.TimeoutMs ?? DecisionContract.DefaultTimeoutMs;
        if (timeout is < DecisionContract.MinTimeoutMs or > DecisionContract.MaxTimeoutMs)
            throw Fail.Validation("Decision timeout must be between 1000 and 60000 milliseconds.", "timeout_ms");

        var storedValues = existing is null ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            : StoredJson<Dictionary<string, JsonElement>>(existing.ValuesJson);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in fields.Values.Where(field => field.Kind != "secret"))
        {
            if (storedValues.TryGetValue(field.Key, out var value)) values[field.Key] = value;
            else if (field.DefaultValue is { } defaultValue) values[field.Key] = defaultValue;
        }
        if (draft is not null)
        {
            if (draft.Values is null || draft.Secrets is null)
                throw Fail.Validation("Decision configuration maps are required.", "values");
            foreach (var (key, value) in draft.Values)
            {
                if (!fields.TryGetValue(key, out var field) || field.Kind == "secret")
                    throw Fail.Validation("Unknown non-secret configuration field.", "values");
                if (value.ValueKind == JsonValueKind.Null) values.Remove(key);
                else values[key] = value.Clone();
            }
        }
        foreach (var (key, value) in values)
        {
            var field = fields[key];
            if (field.Kind == "number")
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
                    throw Fail.Validation("A finite numeric configuration value is required.", key);
            }
            else if (field.Kind is "text" or "url" or "select")
            {
                if (value.ValueKind != JsonValueKind.String || value.GetString()!.Length > 4096)
                    throw Fail.Validation("A text configuration value is required.", key);
                if (field.Kind == "select" && field.Options.Count > 0 && !string.IsNullOrWhiteSpace(value.GetString()) &&
                    !field.Options.Any(option => option.Value == value.GetString()))
                    throw Fail.Validation("Choose a supported configuration value.", key);
            }
            else throw ProviderFailure(BusinessErrorCodes.DecisionUnsupportedCapability);
        }
        try { provider.ValidateValues(values); }
        catch (DecisionProviderException exception) { throw ProviderFailure(exception); }
        catch (Exception) { throw ProviderFailure(BusinessErrorCodes.DecisionProviderConfigError); }

        var ciphertext = existing is null ? new Dictionary<string, string>(StringComparer.Ordinal)
            : StoredJson<Dictionary<string, string>>(existing.SecretsJson)
                .Where(pair => fields.TryGetValue(pair.Key, out var field) && field.Kind == "secret")
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var edits = draft?.Secrets ?? new Dictionary<string, DecisionSecretEdit>(StringComparer.Ordinal);
        foreach (var (key, edit) in edits)
        {
            if (!fields.TryGetValue(key, out var field) || field.Kind != "secret")
                throw Fail.Validation("Unknown credential configuration field.", "secrets");
            if (edit is null || edit.Action is not ("keep" or "replace" or "clear") ||
                (edit.Action == "replace" && (string.IsNullOrWhiteSpace(edit.Value) ||
                    edit.Value.Length > MaxCredentialChars || edit.Value.Any(char.IsControl))) ||
                (edit.Action != "replace" && !string.IsNullOrEmpty(edit.Value)))
                throw Fail.Validation("Use keep, replace with a new credential, or clear.", "secrets");
        }
        return new PreparedConfiguration
        {
            Id = id, Name = name, Provider = provider, Values = values, Ciphertext = ciphertext, Edits = edits,
            ProxyMode = proxyMode, TimeoutMs = timeout
        };
    }

    private static void RequireComplete(PreparedConfiguration prepared)
    {
        foreach (var field in prepared.Provider.Descriptor.Fields.Where(field => field.Required))
        {
            if (field.Kind == "secret" ? !prepared.HasSecret(field.Key)
                : !prepared.Values.TryGetValue(field.Key, out var value) || value.ValueKind == JsonValueKind.Null ||
                    (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())))
                throw Fail.Validation("A required Decision configuration field is missing.", field.Key);
        }
    }

    private Dictionary<string, string> PersistSecrets(PreparedConfiguration prepared)
    {
        var stored = new Dictionary<string, string>(prepared.Ciphertext, StringComparer.Ordinal);
        try
        {
            foreach (var (key, edit) in prepared.Edits)
            {
                if (edit.Action == "clear") stored.Remove(key);
                else if (edit.Action == "replace") stored[key] = secretProtector.Protect(prepared.Id, key, edit.Value!);
            }
            return stored;
        }
        catch (DecisionProviderException exception) { throw ProviderFailure(exception); }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException)
        { throw ProviderFailure(BusinessErrorCodes.DecisionProviderConfigError); }
    }

    private Dictionary<string, string> PlainSecrets(PreparedConfiguration prepared)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var field in prepared.Provider.Descriptor.Fields.Where(field => field.Kind == "secret"))
            {
                if (prepared.Edits.TryGetValue(field.Key, out var edit))
                {
                    if (edit.Action == "clear") continue;
                    if (edit.Action == "replace") { result[field.Key] = edit.Value!; continue; }
                }
                if (prepared.Ciphertext.TryGetValue(field.Key, out var ciphertext))
                {
                    var secret = secretProtector.Unprotect(prepared.Id, field.Key, ciphertext);
                    if (string.IsNullOrWhiteSpace(secret))
                        throw ProviderFailure(BusinessErrorCodes.DecisionProviderConfigError);
                    result[field.Key] = secret;
                }
            }
            return result;
        }
        catch (DecisionProviderException exception) { throw ProviderFailure(exception); }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException)
        { throw ProviderFailure(BusinessErrorCodes.DecisionProviderConfigError); }
    }

    private Invocation CreateInvocation(PreparedConfiguration prepared, DecisionTenantSettings? state)
    {
        RequireComplete(prepared);
        var proxy = ProxyView(state);
        if (prepared.ProxyMode == "direct") proxy = proxy with { Mode = "direct", Address = null };
        return new Invocation(prepared.Provider, new DecisionProviderConfiguration
        {
            Values = prepared.Values, Secrets = PlainSecrets(prepared),
            Outbound = new DecisionOutboundOptions
            {
                ProviderId = prepared.Id, CatalogVersion = state?.CatalogVersion ?? 0, Proxy = proxy,
                TimeoutMs = prepared.TimeoutMs
            }
        });
    }

    private Invocation ActiveInvocation(IDataSession session)
    {
        var state = ReadSettings(session);
        if (state?.ActiveProviderId is not { } id)
            throw ProviderFailure(BusinessErrorCodes.DecisionNotConfigured);
        var record = session.QueryNoTracking<DecisionProviderRecord>().SingleOrDefault(row => row.Id == id)
            ?? throw ProviderFailure(BusinessErrorCodes.DecisionProviderConfigError);
        return CreateInvocation(Prepare(id, record, null), state);
    }
}
