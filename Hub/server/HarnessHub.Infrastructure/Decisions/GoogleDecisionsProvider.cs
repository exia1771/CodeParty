using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HarnessHub.Application.Decisions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;

namespace HarnessHub.Infrastructure.Decisions;

/// <summary>
/// Google Gemini Decisions API (<c>POST /v1beta/decisions</c>) provider adapter.
/// Maps normalized binary/choice/score questions to Google's noul/choice/score wire primitives
/// using internal ASCII aliases and performs strict response validation without leaking request content.
/// </summary>
public sealed class GoogleDecisionsProvider : IDecisionProvider
{
    public const string ProviderTypeKey = "google_decisions";
    public const string ApiKeyField = "api_key";
    public const string ModelField = "model";
    public const string DefaultModel = "gemini-decision-1";
    public const string EndpointUrl = "https://generativelanguage.googleapis.com/v1beta/decisions";
    public const string DocumentationUrl = "https://aistudio.google.com/docs/decisions-api";
    public const string DataTermsUrl = "https://aistudio.google.com/docs/terms";

    public const int MaxQuestions = 1_000;
    public const int MinChoices = 2;
    public const int MaxChoices = 255;
    public const int MinScoreLevels = 2;
    public const int MaxScoreLevels = 255;

    private const double ProbabilitySumTolerance = 0.02;
    private const double TopChoiceTolerance = 1e-6;

    private static readonly Uri EndpointUri = new(EndpointUrl, UriKind.Absolute);

    private static readonly HashSet<string> SupportedModels = new(StringComparer.Ordinal)
    {
        DefaultModel
    };

    private static readonly HashSet<string> ContentBlockedErrorCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "safety",
        "prohibited_content",
        "blocklist",
        "image_safety",
        "content_blocked"
    };

    private readonly IDecisionHttpTransport _transport;

    public GoogleDecisionsProvider(IDecisionHttpTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    public DecisionProviderTypeView Descriptor => BuildDescriptor(HarnessHub.Application.Localization.RequestLanguageContext.Current);

    private static readonly DecisionProviderTypeView EnglishDescriptor = BuildEnglishDescriptor();
    private static readonly DecisionProviderTypeView ChineseDescriptor = BuildChineseDescriptor();

    private static DecisionProviderTypeView BuildDescriptor(string? language) =>
        HarnessHub.Contracts.Localization.HarnessLanguage.IsChinese(language) ? ChineseDescriptor : EnglishDescriptor;

    private static DecisionProviderTypeView BuildEnglishDescriptor() => new()
    {
        TypeKey = ProviderTypeKey,
        DisplayName = "Google Decisions API",
        Experimental = true,
        Description = "Google Gemini Decisions API (v1beta, preview). Submitted task text and context are sent to Google; data usage depends on your Google AI Studio billing tier.",
        DocumentationUrl = DocumentationUrl,
        DataTermsUrl = DataTermsUrl,
        Capabilities = new DecisionProviderCapabilities
        {
            InputKinds = ["text"],
            QuestionKinds = ["binary", "choice", "score"],
            MaxQuestions = MaxQuestions,
            MaxOptions = MaxChoices,
            MaxScoreLevels = MaxScoreLevels,
            ProvidesConfidence = true,
            ProvidesProbabilities = true
        },
        Fields =
        [
            new DecisionProviderField
            {
                Key = ApiKeyField,
                Label = "API Key",
                Kind = "secret",
                Required = true,
                Description = "Google AI Studio API key stored encrypted on the Hub server and sent in the x-goog-api-key header."
            },
            new DecisionProviderField
            {
                Key = ModelField,
                Label = "Model",
                Kind = "select",
                Required = true,
                DefaultValue = JsonSerializer.SerializeToElement(DefaultModel),
                Options =
                [
                    new DecisionProviderOption(DefaultModel, "Gemini Decision 1 (gemini-decision-1)")
                ],
                Description = "Closed-set decision model evaluating binary, choice, and score questions with zero output tokens."
            }
        ]
    };

    private static DecisionProviderTypeView BuildChineseDescriptor() => new()
    {
        TypeKey = ProviderTypeKey,
        DisplayName = "Google Decisions API",
        Experimental = true,
        Description = "Google Gemini Decisions API（v1beta 预览版）。提交的任务文本与上下文会发送到 Google；数据使用方式取决于你的 Google AI Studio 计费方案。",
        DocumentationUrl = DocumentationUrl,
        DataTermsUrl = DataTermsUrl,
        Capabilities = new DecisionProviderCapabilities
        {
            InputKinds = ["text"],
            QuestionKinds = ["binary", "choice", "score"],
            MaxQuestions = MaxQuestions,
            MaxOptions = MaxChoices,
            MaxScoreLevels = MaxScoreLevels,
            ProvidesConfidence = true,
            ProvidesProbabilities = true
        },
        Fields =
        [
            new DecisionProviderField
            {
                Key = ApiKeyField,
                Label = "API 密钥",
                Kind = "secret",
                Required = true,
                Description = "Google AI Studio API 密钥；仅在 Hub 服务端加密存储，并在请求头 x-goog-api-key 中发送。"
            },
            new DecisionProviderField
            {
                Key = ModelField,
                Label = "模型",
                Kind = "select",
                Required = true,
                DefaultValue = JsonSerializer.SerializeToElement(DefaultModel),
                Options =
                [
                    new DecisionProviderOption(DefaultModel, "Gemini Decision 1 (gemini-decision-1)")
                ],
                Description = "固定集合裁决模型：以零输出 Token 评估二元判断、多选与评分问题。"
            }
        ]
    };

    public void ValidateValues(IReadOnlyDictionary<string, JsonElement> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        foreach (var (key, value) in values)
        {
            if (string.Equals(key, ApiKeyField, StringComparison.Ordinal))
            {
                throw Fail.Validation("API key must be submitted via secret fields, not plain values.", ApiKeyField);
            }

            if (!string.Equals(key, ModelField, StringComparison.Ordinal))
            {
                throw Fail.Validation("Unsupported configuration field for Google Decisions provider.", "values");
            }

            if (value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                throw Fail.Validation("Google Decisions model must be a string.", ModelField);
            }

            var model = value.GetString()?.Trim();
            if (string.IsNullOrEmpty(model))
            {
                throw Fail.Validation("Google Decisions model cannot be blank.", ModelField);
            }

            if (!SupportedModels.Contains(model))
            {
                throw Fail.Validation("Unsupported Google Decisions model.", ModelField);
            }
        }
    }

    public async Task<DecisionEvaluationResult> EvaluateAsync(
        DecisionProviderConfiguration configuration,
        DecisionEvaluationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(request);

        var apiKey = ResolveApiKey(configuration.Secrets);
        var model = ResolveModel(configuration.Values);
        var plan = BuildRequestPlan(model, request);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, EndpointUri)
        {
            Content = new ByteArrayContent(plan.PayloadBytes)
        };
        httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
        {
            CharSet = "utf-8"
        };
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

        var response = await _transport.SendAsync(configuration.Outbound, httpRequest, cancellationToken).ConfigureAwait(false);
        EnsureSuccessResponse(response);

        return ParseResponse(response.Body, plan);
    }

    private static string ResolveApiKey(IReadOnlyDictionary<string, string> secrets)
    {
        if (secrets is null || !secrets.TryGetValue(ApiKeyField, out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderConfigError,
                "Google Decisions API key is not configured.");
        }

        foreach (var ch in apiKey)
        {
            if (char.IsControl(ch))
            {
                throw new DecisionProviderException(
                    BusinessErrorCodes.DecisionProviderConfigError,
                    "Google Decisions API key contains invalid control characters.");
            }
        }

        return apiKey.Trim();
    }

    private static string ResolveModel(IReadOnlyDictionary<string, JsonElement> values)
    {
        if (values is null || !values.TryGetValue(ModelField, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return DefaultModel;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderConfigError,
                "Google Decisions model configuration is invalid.");
        }

        var model = element.GetString()?.Trim();
        if (string.IsNullOrEmpty(model) || !SupportedModels.Contains(model))
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderConfigError,
                "Configured Google Decisions model is not supported.");
        }

        return model;
    }

    private static RequestPlan BuildRequestPlan(string model, DecisionEvaluationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Input))
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                "Decision input text is required.");
        }

        if (request.Questions is null || request.Questions.Count == 0)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                "At least one decision question is required.");
        }

        if (request.Questions.Count > MaxQuestions)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                $"Google Decisions API supports at most {MaxQuestions} questions per request.");
        }

        var questionPlans = new List<QuestionPlan>(request.Questions.Count);
        var seenQuestionIds = new HashSet<string>(StringComparer.Ordinal);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model);
            writer.WriteString("input", request.Input);
            writer.WritePropertyName("questions");
            writer.WriteStartObject();

            for (var i = 0; i < request.Questions.Count; i++)
            {
                var question = request.Questions[i]
                    ?? throw new DecisionProviderException(
                        BusinessErrorCodes.DecisionInvalidRequest,
                        "Decision question entry cannot be null.");

                if (string.IsNullOrWhiteSpace(question.Id))
                {
                    throw new DecisionProviderException(
                        BusinessErrorCodes.DecisionInvalidRequest,
                        "Decision question id is required.");
                }

                if (!seenQuestionIds.Add(question.Id))
                {
                    throw new DecisionProviderException(
                        BusinessErrorCodes.DecisionInvalidRequest,
                        "Duplicate decision question ids are not allowed.");
                }

                if (string.IsNullOrWhiteSpace(question.Instructions))
                {
                    throw new DecisionProviderException(
                        BusinessErrorCodes.DecisionInvalidRequest,
                        "Decision question instructions are required.");
                }

                var wireKey = $"q_{i.ToString(CultureInfo.InvariantCulture)}";
                writer.WritePropertyName(wireKey);
                writer.WriteStartObject();

                switch (question.Kind)
                {
                    case "binary":
                        WriteBinaryQuestion(writer, question);
                        questionPlans.Add(new QuestionPlan(wireKey, question, "noul", null));
                        break;

                    case "choice":
                        var optionMap = WriteChoiceQuestion(writer, question);
                        questionPlans.Add(new QuestionPlan(wireKey, question, "choice", optionMap));
                        break;

                    case "score":
                        WriteScoreQuestion(writer, question);
                        questionPlans.Add(new QuestionPlan(wireKey, question, "score", null));
                        break;

                    default:
                        throw new DecisionProviderException(
                            BusinessErrorCodes.DecisionUnsupportedCapability,
                            "Question kind is not supported by Google Decisions API.");
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return new RequestPlan(buffer.ToArray(), questionPlans);
    }

    private static void WriteBinaryQuestion(Utf8JsonWriter writer, DecisionQuestion question)
    {
        if (question.Options is { Count: > 0 } || question.Levels is { Count: > 0 })
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                "Binary decision questions cannot specify choice options or score levels.");
        }

        writer.WriteString("type", "noul");
        writer.WriteString("instructions", question.Instructions);

        var hasTrue = !string.IsNullOrWhiteSpace(question.TrueDescription);
        var hasFalse = !string.IsNullOrWhiteSpace(question.FalseDescription);
        if (hasTrue || hasFalse)
        {
            writer.WritePropertyName("criteria");
            writer.WriteStartObject();
            if (hasTrue)
            {
                writer.WriteString("true_description", question.TrueDescription);
            }

            if (hasFalse)
            {
                writer.WriteString("false_description", question.FalseDescription);
            }

            writer.WriteEndObject();
        }
    }

    private static Dictionary<string, string> WriteChoiceQuestion(Utf8JsonWriter writer, DecisionQuestion question)
    {
        if (question.Levels is { Count: > 0 } ||
            !string.IsNullOrWhiteSpace(question.TrueDescription) ||
            !string.IsNullOrWhiteSpace(question.FalseDescription))
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                "Choice decision questions cannot specify binary criteria or score levels.");
        }

        if (question.Options is null || question.Options.Count < MinChoices || question.Options.Count > MaxChoices)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                $"Choice decision questions must provide between {MinChoices} and {MaxChoices} options.");
        }

        var optionAliases = new Dictionary<string, string>(question.Options.Count, StringComparer.Ordinal);
        var seenOptionIds = new HashSet<string>(StringComparer.Ordinal);

        writer.WriteString("type", "choice");
        writer.WriteString("instructions", question.Instructions);
        writer.WritePropertyName("criteria");
        writer.WriteStartObject();

        for (var j = 0; j < question.Options.Count; j++)
        {
            var option = question.Options[j]
                ?? throw new DecisionProviderException(
                    BusinessErrorCodes.DecisionInvalidRequest,
                    "Choice option entry cannot be null.");

            if (string.IsNullOrWhiteSpace(option.Id))
            {
                throw new DecisionProviderException(
                    BusinessErrorCodes.DecisionInvalidRequest,
                    "Choice option id is required.");
            }

            if (!seenOptionIds.Add(option.Id))
            {
                throw new DecisionProviderException(
                    BusinessErrorCodes.DecisionInvalidRequest,
                    "Duplicate choice option ids are not allowed.");
            }

            if (option.Description is null)
            {
                throw new DecisionProviderException(
                    BusinessErrorCodes.DecisionInvalidRequest,
                    "Choice option description cannot be null.");
            }

            var wireOptionKey = $"opt_{j.ToString(CultureInfo.InvariantCulture)}";
            var wireDescription = string.IsNullOrWhiteSpace(option.Description) ? option.Id : option.Description;
            optionAliases.Add(wireOptionKey, option.Id);
            writer.WriteString(wireOptionKey, wireDescription);
        }

        writer.WriteEndObject();
        return optionAliases;
    }

    private static void WriteScoreQuestion(Utf8JsonWriter writer, DecisionQuestion question)
    {
        if (question.Options is { Count: > 0 } ||
            !string.IsNullOrWhiteSpace(question.TrueDescription) ||
            !string.IsNullOrWhiteSpace(question.FalseDescription))
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                "Score decision questions cannot specify binary criteria or choice options.");
        }

        if (question.Levels is null || question.Levels.Count < MinScoreLevels || question.Levels.Count > MaxScoreLevels)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                $"Score decision questions must provide between {MinScoreLevels} and {MaxScoreLevels} levels.");
        }

        writer.WriteString("type", "score");
        writer.WriteString("instructions", question.Instructions);
        writer.WritePropertyName("criteria");
        writer.WriteStartArray();

        for (var j = 0; j < question.Levels.Count; j++)
        {
            var level = question.Levels[j];
            if (string.IsNullOrWhiteSpace(level))
            {
                throw new DecisionProviderException(
                    BusinessErrorCodes.DecisionInvalidRequest,
                    "Score level description is required.");
            }

            writer.WriteStringValue(level);
        }

        writer.WriteEndArray();
    }

    private static void EnsureSuccessResponse(DecisionHttpResponse response)
    {
        var statusCode = (int)response.StatusCode;
        if (statusCode is >= 200 and <= 299)
        {
            return;
        }

        var retryAfterSeconds = ToRetryAfterSeconds(response.RetryAfter);

        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            if (IsContentBlockedError(response.Body))
            {
                throw new DecisionProviderException(
                    BusinessErrorCodes.DecisionContentBlocked,
                    "Google Decisions API blocked the request due to content safety policy.");
            }

            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                "Google Decisions API rejected the request as invalid.");
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderAuthFailed,
                "Google Decisions API authentication or authorization failed.");
        }

        if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProxyError,
                "Outbound proxy authentication failed.");
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderConfigError,
                "Google Decisions API endpoint or configured model was not found.");
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionRateLimited,
                "Google Decisions API rate limit exceeded.",
                retryable: true,
                retryAfterSeconds: retryAfterSeconds);
        }

        if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                "Google Decisions API rejected the request because the payload was too large.");
        }

        if (response.StatusCode == HttpStatusCode.RequestTimeout || statusCode >= 500)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionProviderUnavailable,
                "Google Decisions API is temporarily unavailable.",
                retryable: true,
                retryAfterSeconds: retryAfterSeconds);
        }

        if (statusCode is >= 400 and <= 499)
        {
            throw new DecisionProviderException(
                BusinessErrorCodes.DecisionInvalidRequest,
                "Google Decisions API rejected the request.");
        }

        throw new DecisionProviderException(
            BusinessErrorCodes.DecisionProviderProtocolError,
            "Google Decisions API returned an unexpected HTTP status.");
    }

    private static bool IsContentBlockedError(byte[]? body)
    {
        if (body is null || body.Length == 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (document.RootElement.TryGetProperty("error", out var errorElement) &&
                errorElement.ValueKind == JsonValueKind.Object)
            {
                if (TryGetNonEmptyString(errorElement, "code", out var errorCode) &&
                    ContentBlockedErrorCodes.Contains(errorCode))
                {
                    return true;
                }

                if (TryGetNonEmptyString(errorElement, "status", out var errorStatus) &&
                    ContentBlockedErrorCodes.Contains(errorStatus))
                {
                    return true;
                }
            }

            return TryGetNonEmptyString(document.RootElement, "code", out var rootCode) &&
                   ContentBlockedErrorCodes.Contains(rootCode);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int? ToRetryAfterSeconds(TimeSpan? retryAfter)
    {
        if (retryAfter is null || retryAfter.Value <= TimeSpan.Zero)
        {
            return null;
        }

        var seconds = Math.Ceiling(retryAfter.Value.TotalSeconds);
        if (!double.IsFinite(seconds) || seconds <= 0)
        {
            return null;
        }

        return seconds >= int.MaxValue ? int.MaxValue : (int)seconds;
    }

    private static DecisionEvaluationResult ParseResponse(byte[]? body, RequestPlan plan)
    {
        if (body is null || body.Length == 0)
        {
            throw ProtocolError("Google Decisions API returned an empty response.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw ProtocolError("Google Decisions API returned invalid JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw ProtocolError("Google Decisions API response root must be a JSON object.");
            }

            if (!root.TryGetProperty("answers", out var answersElement) ||
                answersElement.ValueKind != JsonValueKind.Object)
            {
                throw ProtocolError("Google Decisions API response is missing the answers object.");
            }

            var expectedWireKeys = new HashSet<string>(plan.Questions.Count, StringComparer.Ordinal);
            foreach (var q in plan.Questions)
            {
                expectedWireKeys.Add(q.WireKey);
            }

            var actualAnswerCount = 0;
            foreach (var prop in answersElement.EnumerateObject())
            {
                actualAnswerCount++;
                if (!expectedWireKeys.Contains(prop.Name))
                {
                    throw ProtocolError("Google Decisions API response contained an unexpected answer key.");
                }
            }

            if (actualAnswerCount != plan.Questions.Count)
            {
                throw ProtocolError("Google Decisions API response did not include all requested answers.");
            }

            var answers = new List<DecisionAnswer>(plan.Questions.Count);
            foreach (var qPlan in plan.Questions)
            {
                if (!answersElement.TryGetProperty(qPlan.WireKey, out var answerElement) ||
                    answerElement.ValueKind != JsonValueKind.Object)
                {
                    throw ProtocolError("Google Decisions API response is missing a requested answer object.");
                }

                ValidateOptionalAnswerType(answerElement, qPlan.ExpectedWireType);
                var confidence = ReadRequiredProbability(answerElement, "confidence", "answer confidence");

                var answer = qPlan.Question.Kind switch
                {
                    "binary" => ParseBinaryAnswer(answerElement, qPlan.Question, confidence),
                    "choice" => ParseChoiceAnswer(answerElement, qPlan, confidence),
                    "score" => ParseScoreAnswer(answerElement, qPlan.Question, confidence),
                    _ => throw ProtocolError("Unsupported question kind in response plan.")
                };

                answers.Add(answer);
            }

            var usage = ParseOptionalUsage(root);
            return new DecisionEvaluationResult
            {
                Answers = answers,
                Usage = usage
            };
        }
    }

    private static void ValidateOptionalAnswerType(JsonElement answerElement, string expectedWireType)
    {
        if (!answerElement.TryGetProperty("type", out var typeElement))
        {
            return;
        }

        if (typeElement.ValueKind != JsonValueKind.String ||
            !string.Equals(typeElement.GetString(), expectedWireType, StringComparison.Ordinal))
        {
            throw ProtocolError("Google Decisions API response answer type did not match the requested question type.");
        }
    }

    private static DecisionAnswer ParseBinaryAnswer(
        JsonElement answerElement,
        DecisionQuestion question,
        double confidence)
    {
        var probabilityTrue = ReadRequiredProbability(answerElement, "noul", "binary probability");

        return new DecisionAnswer
        {
            Id = question.Id,
            Kind = "binary",
            ProbabilityTrue = probabilityTrue,
            Confidence = confidence
        };
    }

    private static DecisionAnswer ParseChoiceAnswer(
        JsonElement answerElement,
        QuestionPlan qPlan,
        double confidence)
    {
        var optionMap = qPlan.OptionAliases
            ?? throw ProtocolError("Choice option mapping was missing.");

        if (!answerElement.TryGetProperty("choice", out var choiceElement) ||
            choiceElement.ValueKind != JsonValueKind.String)
        {
            throw ProtocolError("Google Decisions API choice answer is missing a valid selected choice.");
        }

        var wireSelected = choiceElement.GetString();
        if (wireSelected is null || !optionMap.TryGetValue(wireSelected, out var selectedOptionId))
        {
            throw ProtocolError("Google Decisions API returned an unknown choice option.");
        }

        if (!answerElement.TryGetProperty("probabilities", out var probsElement) ||
            probsElement.ValueKind != JsonValueKind.Object)
        {
            throw ProtocolError("Google Decisions API choice answer is missing option probabilities.");
        }

        var rawByOptionId = new Dictionary<string, double>(optionMap.Count, StringComparer.Ordinal);
        var sum = 0.0;

        foreach (var prop in probsElement.EnumerateObject())
        {
            if (!optionMap.TryGetValue(prop.Name, out var callerOptionId))
            {
                throw ProtocolError("Google Decisions API choice probabilities included an unknown option.");
            }

            var probability = ReadProbabilityValue(prop.Value, "choice probability");
            if (!rawByOptionId.TryAdd(callerOptionId, probability))
            {
                throw ProtocolError("Google Decisions API choice probabilities contained duplicate options.");
            }

            sum += probability;
        }

        if (rawByOptionId.Count != optionMap.Count)
        {
            throw ProtocolError("Google Decisions API choice probabilities did not cover all options.");
        }

        if (!double.IsFinite(sum) || Math.Abs(sum - 1.0) > ProbabilitySumTolerance)
        {
            throw ProtocolError("Google Decisions API choice probabilities did not form a valid distribution.");
        }

        var maxProbability = rawByOptionId.Values.Max();
        if (rawByOptionId[selectedOptionId] + TopChoiceTolerance < maxProbability)
        {
            throw ProtocolError("Google Decisions API selected choice did not match the highest probability option.");
        }

        var orderedProbabilities = new Dictionary<string, double>(qPlan.Question.Options.Count, StringComparer.Ordinal);
        foreach (var option in qPlan.Question.Options)
        {
            orderedProbabilities[option.Id] = rawByOptionId[option.Id];
        }

        return new DecisionAnswer
        {
            Id = qPlan.Question.Id,
            Kind = "choice",
            SelectedOptionId = selectedOptionId,
            Probabilities = orderedProbabilities,
            Confidence = confidence
        };
    }

    private static DecisionAnswer ParseScoreAnswer(
        JsonElement answerElement,
        DecisionQuestion question,
        double confidence)
    {
        var expectedScore = ReadRequiredFiniteDouble(answerElement, "score", "score value");
        var maxScore = question.Levels.Count - 1;
        if (expectedScore < 0.0 || expectedScore > maxScore)
        {
            throw ProtocolError("Google Decisions API returned a score outside the configured rubric range.");
        }

        if (!answerElement.TryGetProperty("probabilities", out var probsElement) ||
            probsElement.ValueKind != JsonValueKind.Object)
        {
            throw ProtocolError("Google Decisions API score answer is missing level probabilities.");
        }

        var parsedProbs = new Dictionary<string, double>(question.Levels.Count, StringComparer.Ordinal);
        var sum = 0.0;

        foreach (var prop in probsElement.EnumerateObject())
        {
            if (!TryParseLevelIndex(prop.Name, question.Levels.Count, out var normalizedKey))
            {
                throw ProtocolError("Google Decisions API score probabilities included an invalid level index.");
            }

            var probability = ReadProbabilityValue(prop.Value, "score level probability");
            if (!parsedProbs.TryAdd(normalizedKey, probability))
            {
                throw ProtocolError("Google Decisions API score probabilities contained duplicate level indices.");
            }

            sum += probability;
        }

        if (parsedProbs.Count != question.Levels.Count)
        {
            throw ProtocolError("Google Decisions API score probabilities did not cover all rubric levels.");
        }

        if (!double.IsFinite(sum) || Math.Abs(sum - 1.0) > ProbabilitySumTolerance)
        {
            throw ProtocolError("Google Decisions API score probabilities did not form a valid distribution.");
        }

        var orderedProbs = new Dictionary<string, double>(question.Levels.Count, StringComparer.Ordinal);
        for (var i = 0; i < question.Levels.Count; i++)
        {
            var key = i.ToString(CultureInfo.InvariantCulture);
            orderedProbs[key] = parsedProbs[key];
        }

        var legend = ParseScoreLegend(answerElement, question.Levels);

        return new DecisionAnswer
        {
            Id = question.Id,
            Kind = "score",
            ExpectedScore = expectedScore,
            Probabilities = orderedProbs,
            Legend = legend,
            Confidence = confidence
        };
    }

    private static Dictionary<string, string> ParseScoreLegend(JsonElement answerElement, IReadOnlyList<string> levels)
    {
        if (!answerElement.TryGetProperty("legend", out var legendElement) ||
            legendElement.ValueKind == JsonValueKind.Null)
        {
            var fallback = new Dictionary<string, string>(levels.Count, StringComparer.Ordinal);
            for (var i = 0; i < levels.Count; i++)
            {
                fallback[i.ToString(CultureInfo.InvariantCulture)] = levels[i];
            }

            return fallback;
        }

        if (legendElement.ValueKind != JsonValueKind.Object)
        {
            throw ProtocolError("Google Decisions API score legend must be a JSON object.");
        }

        var parsed = new Dictionary<string, string>(levels.Count, StringComparer.Ordinal);
        foreach (var prop in legendElement.EnumerateObject())
        {
            if (!TryParseLevelIndex(prop.Name, levels.Count, out var normalizedKey) ||
                prop.Value.ValueKind != JsonValueKind.String)
            {
                throw ProtocolError("Google Decisions API score legend contained an invalid entry.");
            }

            var text = prop.Value.GetString();
            if (text is null || !parsed.TryAdd(normalizedKey, text))
            {
                throw ProtocolError("Google Decisions API score legend contained an invalid or duplicate entry.");
            }
        }

        if (parsed.Count != levels.Count)
        {
            throw ProtocolError("Google Decisions API score legend did not cover all rubric levels.");
        }

        var ordered = new Dictionary<string, string>(levels.Count, StringComparer.Ordinal);
        for (var i = 0; i < levels.Count; i++)
        {
            var key = i.ToString(CultureInfo.InvariantCulture);
            ordered[key] = parsed[key];
        }

        return ordered;
    }

    private static DecisionUsage? ParseOptionalUsage(JsonElement root)
    {
        JsonElement usageElement;
        if (root.TryGetProperty("usage", out var directUsage))
        {
            usageElement = directUsage;
        }
        else if (root.TryGetProperty("usage_metadata", out var snakeUsage))
        {
            usageElement = snakeUsage;
        }
        else if (root.TryGetProperty("usageMetadata", out var camelUsage))
        {
            usageElement = camelUsage;
        }
        else
        {
            return null;
        }

        if (usageElement.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (usageElement.ValueKind != JsonValueKind.Object)
        {
            throw ProtocolError("Google Decisions API usage block must be a JSON object.");
        }

        var inputTokens = ReadOptionalTokenCount(usageElement, "total_input_tokens", "totalInputTokens", "input_tokens", "inputTokens");
        var outputTokens = ReadOptionalTokenCount(usageElement, "total_output_tokens", "totalOutputTokens", "output_tokens", "outputTokens");
        var totalTokens = ReadOptionalTokenCount(usageElement, "total_tokens", "totalTokens");

        if (inputTokens is null && outputTokens is null && totalTokens is null)
        {
            return null;
        }

        totalTokens ??= inputTokens is not null ? inputTokens.Value + (outputTokens ?? 0L) : null;

        return new DecisionUsage
        {
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            TotalTokens = totalTokens
        };
    }

    private static long? ReadOptionalTokenCount(JsonElement parent, params string[] names)
    {
        foreach (var name in names)
        {
            if (!parent.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out var count) || count < 0)
            {
                throw ProtocolError("Google Decisions API returned an invalid token count.");
            }

            return count;
        }

        return null;
    }

    private static double ReadRequiredProbability(JsonElement obj, string propertyName, string description)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
        {
            throw ProtocolError($"Google Decisions API response is missing {description}.");
        }

        return ReadProbabilityValue(prop, description);
    }

    private static double ReadProbabilityValue(JsonElement element, string description)
    {
        if (element.ValueKind != JsonValueKind.Number ||
            !element.TryGetDouble(out var value) ||
            !double.IsFinite(value) ||
            value < 0.0 ||
            value > 1.0)
        {
            throw ProtocolError($"Google Decisions API returned an invalid {description}.");
        }

        return value;
    }

    private static double ReadRequiredFiniteDouble(JsonElement obj, string propertyName, string description)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) ||
            prop.ValueKind != JsonValueKind.Number ||
            !prop.TryGetDouble(out var value) ||
            !double.IsFinite(value))
        {
            throw ProtocolError($"Google Decisions API returned an invalid {description}.");
        }

        return value;
    }

    private static bool TryParseLevelIndex(string rawKey, int levelCount, out string normalizedKey)
    {
        normalizedKey = string.Empty;
        if (!int.TryParse(rawKey, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
            index < 0 ||
            index >= levelCount)
        {
            return false;
        }

        var canonical = index.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(rawKey, canonical, StringComparison.Ordinal))
        {
            return false;
        }

        normalizedKey = canonical;
        return true;
    }

    private static bool TryGetNonEmptyString(JsonElement obj, string propertyName, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = prop.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        value = text.Trim();
        return true;
    }

    private static DecisionProviderException ProtocolError(string message) =>
        new(BusinessErrorCodes.DecisionProviderProtocolError, message);

    private sealed record RequestPlan(byte[] PayloadBytes, IReadOnlyList<QuestionPlan> Questions);

    private sealed record QuestionPlan(
        string WireKey,
        DecisionQuestion Question,
        string ExpectedWireType,
        IReadOnlyDictionary<string, string>? OptionAliases);
}
