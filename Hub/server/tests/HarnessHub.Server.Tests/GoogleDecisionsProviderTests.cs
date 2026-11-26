using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Decisions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Infrastructure.Decisions;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class GoogleDecisionsProviderTests
{
    private const string FakeApiKey = "fake-google-decision-key-do-not-leak-987654";
    private const string FakeInputSentinel = "PRIVATE_TASK_TEXT_SENTINEL_DO_NOT_LEAK";

    [Fact]
    public void Descriptor_exposes_google_decisions_preview_contract_and_fields()
    {
        var provider = new GoogleDecisionsProvider(new RecordingTransport(_ => OkJson("{}")));
        var descriptor = provider.Descriptor;

        Assert.Equal("google_decisions", descriptor.TypeKey);
        Assert.True(descriptor.Experimental);
        Assert.Equal(GoogleDecisionsProvider.DocumentationUrl, descriptor.DocumentationUrl);
        Assert.Equal(GoogleDecisionsProvider.DataTermsUrl, descriptor.DataTermsUrl);

        Assert.Equal(["text"], descriptor.Capabilities.InputKinds);
        Assert.Equal(["binary", "choice", "score"], descriptor.Capabilities.QuestionKinds);
        Assert.Equal(1_000, descriptor.Capabilities.MaxQuestions);
        Assert.Equal(255, descriptor.Capabilities.MaxOptions);
        Assert.Equal(255, descriptor.Capabilities.MaxScoreLevels);
        Assert.True(descriptor.Capabilities.ProvidesConfidence);
        Assert.True(descriptor.Capabilities.ProvidesProbabilities);

        Assert.Collection(
            descriptor.Fields,
            apiKeyField =>
            {
                Assert.Equal("api_key", apiKeyField.Key);
                Assert.Equal("secret", apiKeyField.Kind);
                Assert.True(apiKeyField.Required);
            },
            modelField =>
            {
                Assert.Equal("model", modelField.Key);
                Assert.Equal("select", modelField.Kind);
                Assert.True(modelField.Required);
                Assert.Equal("gemini-decision-1", modelField.DefaultValue?.GetString());
                Assert.Contains(modelField.Options, o => o.Value == "gemini-decision-1");
            });
    }

    [Fact]
    public void ValidateValues_allows_missing_and_supported_model_and_rejects_invalid_entries()
    {
        var provider = new GoogleDecisionsProvider(new RecordingTransport(_ => OkJson("{}")));

        provider.ValidateValues(new Dictionary<string, JsonElement>());
        provider.ValidateValues(new Dictionary<string, JsonElement>
        {
            ["model"] = JsonSerializer.SerializeToElement<string?>(null)
        });
        provider.ValidateValues(new Dictionary<string, JsonElement>
        {
            ["model"] = JsonSerializer.SerializeToElement("gemini-decision-1")
        });

        var unknownFieldError = Assert.Throws<BusinessException>(() => provider.ValidateValues(
            new Dictionary<string, JsonElement>
            {
                ["base_url"] = JsonSerializer.SerializeToElement("https://evil.example")
            }));
        Assert.Equal(BusinessErrorCodes.ValidationError, unknownFieldError.Code);

        var secretInValuesError = Assert.Throws<BusinessException>(() => provider.ValidateValues(
            new Dictionary<string, JsonElement>
            {
                ["api_key"] = JsonSerializer.SerializeToElement(FakeApiKey)
            }));
        Assert.Equal(BusinessErrorCodes.ValidationError, secretInValuesError.Code);
        Assert.DoesNotContain(FakeApiKey, secretInValuesError.ToString());

        var wrongTypeError = Assert.Throws<BusinessException>(() => provider.ValidateValues(
            new Dictionary<string, JsonElement>
            {
                ["model"] = JsonSerializer.SerializeToElement(42)
            }));
        Assert.Equal(BusinessErrorCodes.ValidationError, wrongTypeError.Code);

        var blankModelError = Assert.Throws<BusinessException>(() => provider.ValidateValues(
            new Dictionary<string, JsonElement>
            {
                ["model"] = JsonSerializer.SerializeToElement("   ")
            }));
        Assert.Equal(BusinessErrorCodes.ValidationError, blankModelError.Code);

        var unsupportedModelError = Assert.Throws<BusinessException>(() => provider.ValidateValues(
            new Dictionary<string, JsonElement>
            {
                ["model"] = JsonSerializer.SerializeToElement("gemini-2.5-flash")
            }));
        Assert.Equal(BusinessErrorCodes.ValidationError, unsupportedModelError.Code);
    }

    [Fact]
    public async Task EvaluateAsync_maps_all_three_primitives_aliases_unicode_ids_and_preserves_order()
    {
        const string chineseOptionId = "好友/前端 组#1";
        const string uuidOptionId = "ca39ea3a-0c59-42cd-9c14-0d241f2b0090";
        const string unmatchedOptionId = "__unmatched__";

        var transport = new RecordingTransport(_ => OkJson("""
            {
              "answers": {
                "q_3": {
                  "type": "score",
                  "score": 1.75,
                  "legend": {
                    "0": "Low",
                    "1": "Medium",
                    "2": "High"
                  },
                  "probabilities": {
                    "0": 0.05,
                    "1": 0.15,
                    "2": 0.80
                  },
                  "confidence": 0.88
                },
                "q_1": {
                  "type": "noul",
                  "noul": 0.12,
                  "confidence": 0.91
                },
                "q_2": {
                  "type": "choice",
                  "choice": "opt_0",
                  "probabilities": {
                    "opt_2": 0.04,
                    "opt_0": 0.84,
                    "opt_1": 0.12
                  },
                  "confidence": 0.84
                },
                "q_0": {
                  "type": "noul",
                  "noul": 0.93,
                  "confidence": 0.95
                }
              },
              "usage": {
                "total_input_tokens": 128,
                "input_tokens_by_modality": [
                  { "modality": "text", "tokens": 128 }
                ],
                "total_output_tokens": 0,
                "total_tokens": 128
              }
            }
            """));

        var provider = new GoogleDecisionsProvider(transport);
        var request = new DecisionEvaluationRequest
        {
            Input = "Adjust the WPF settings layout and copy.",
            Questions =
            [
                new DecisionQuestion
                {
                    Id = "是否UI任务/1",
                    Kind = "binary",
                    Instructions = "Is this a UI layout or copy task?",
                    TrueDescription = "Involves XAML, styles, or user-facing wording.",
                    FalseDescription = "Backend database or network protocol only."
                },
                new DecisionQuestion
                {
                    Id = "needs-migration",
                    Kind = "binary",
                    Instructions = "Does this require a database migration?"
                },
                new DecisionQuestion
                {
                    Id = "route.candidate:1",
                    Kind = "choice",
                    Instructions = "Pick the best friend for this subtask.",
                    Options =
                    [
                        new DecisionChoiceOption(chineseOptionId, "WPF frontend and copy"),
                        new DecisionChoiceOption(uuidOptionId, "Server architecture and contracts"),
                        new DecisionChoiceOption(unmatchedOptionId, "No candidate matches")
                    ]
                },
                new DecisionQuestion
                {
                    Id = "complexity score",
                    Kind = "score",
                    Instructions = "Rate implementation complexity.",
                    Levels = ["Low", "Medium", "High"]
                }
            ]
        };

        var result = await provider.EvaluateAsync(CreateConfig(), request, CancellationToken.None);

        Assert.Equal(1, transport.CallCount);
        var captured = Assert.Single(transport.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal(GoogleDecisionsProvider.EndpointUrl, captured.Uri.AbsoluteUri);
        Assert.Empty(captured.Uri.Query);
        Assert.Equal(FakeApiKey, captured.ApiKeyHeader);
        Assert.Equal("application/json", captured.ContentType);
        Assert.DoesNotContain(FakeApiKey, captured.BodyText);

        using (var wireDoc = JsonDocument.Parse(captured.BodyText))
        {
            var root = wireDoc.RootElement;
            Assert.Equal("gemini-decision-1", root.GetProperty("model").GetString());
            Assert.Equal("Adjust the WPF settings layout and copy.", root.GetProperty("input").GetString());

            var questions = root.GetProperty("questions");
            var q0 = questions.GetProperty("q_0");
            Assert.Equal("noul", q0.GetProperty("type").GetString());
            Assert.Equal("Involves XAML, styles, or user-facing wording.", q0.GetProperty("criteria").GetProperty("true_description").GetString());
            Assert.Equal("Backend database or network protocol only.", q0.GetProperty("criteria").GetProperty("false_description").GetString());

            var q1 = questions.GetProperty("q_1");
            Assert.Equal("noul", q1.GetProperty("type").GetString());
            Assert.False(q1.TryGetProperty("criteria", out _));

            var q2 = questions.GetProperty("q_2");
            Assert.Equal("choice", q2.GetProperty("type").GetString());
            var q2Criteria = q2.GetProperty("criteria");
            Assert.Equal("WPF frontend and copy", q2Criteria.GetProperty("opt_0").GetString());
            Assert.Equal("Server architecture and contracts", q2Criteria.GetProperty("opt_1").GetString());
            Assert.Equal("No candidate matches", q2Criteria.GetProperty("opt_2").GetString());
            Assert.DoesNotContain(chineseOptionId, captured.BodyText);
            Assert.DoesNotContain(uuidOptionId, captured.BodyText);

            var q3 = questions.GetProperty("q_3");
            Assert.Equal("score", q3.GetProperty("type").GetString());
            var levels = q3.GetProperty("criteria").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(["Low", "Medium", "High"], levels);
        }

        Assert.Equal(4, result.Answers.Count);

        Assert.Equal("是否UI任务/1", result.Answers[0].Id);
        Assert.Equal("binary", result.Answers[0].Kind);
        Assert.Equal(0.93, result.Answers[0].ProbabilityTrue);
        Assert.Equal(0.95, result.Answers[0].Confidence);

        Assert.Equal("needs-migration", result.Answers[1].Id);
        Assert.Equal("binary", result.Answers[1].Kind);
        Assert.Equal(0.12, result.Answers[1].ProbabilityTrue);
        Assert.Equal(0.91, result.Answers[1].Confidence);

        var choiceAnswer = result.Answers[2];
        Assert.Equal("route.candidate:1", choiceAnswer.Id);
        Assert.Equal("choice", choiceAnswer.Kind);
        Assert.Equal(chineseOptionId, choiceAnswer.SelectedOptionId);
        Assert.Equal(0.84, choiceAnswer.Confidence);
        Assert.NotNull(choiceAnswer.Probabilities);
        Assert.Equal(0.84, choiceAnswer.Probabilities![chineseOptionId]);
        Assert.Equal(0.12, choiceAnswer.Probabilities[uuidOptionId]);
        Assert.Equal(0.04, choiceAnswer.Probabilities[unmatchedOptionId]);

        var scoreAnswer = result.Answers[3];
        Assert.Equal("complexity score", scoreAnswer.Id);
        Assert.Equal("score", scoreAnswer.Kind);
        Assert.Equal(1.75, scoreAnswer.ExpectedScore);
        Assert.Equal(0.88, scoreAnswer.Confidence);
        Assert.Equal("High", scoreAnswer.Legend!["2"]);
        Assert.Equal(0.80, scoreAnswer.Probabilities!["2"]);

        Assert.NotNull(result.Usage);
        Assert.Equal(128, result.Usage!.InputTokens);
        Assert.Equal(0, result.Usage.OutputTokens);
        Assert.Equal(128, result.Usage.TotalTokens);

        // Verify ExactKeyMapConverter preserves caller option IDs verbatim under HarnessJson.Options.
        var serialized = JsonSerializer.Serialize(result, HarnessJson.Options);
        var roundTripped = JsonSerializer.Deserialize<DecisionEvaluationResult>(serialized, HarnessJson.Options);
        Assert.NotNull(roundTripped);
        Assert.Equal(0.84, roundTripped!.Answers[2].Probabilities![chineseOptionId]);
        Assert.Equal(0.12, roundTripped.Answers[2].Probabilities![uuidOptionId]);
    }

    [Fact]
    public async Task EvaluateAsync_supports_camelCase_usage_and_synthesizes_score_legend_when_omitted()
    {
        var transport = new RecordingTransport(_ => OkJson("""
            {
              "answers": {
                "q_0": {
                  "score": 0.5,
                  "probabilities": { "0": 0.5, "1": 0.5 },
                  "confidence": 0.5
                }
              },
              "usageMetadata": {
                "totalInputTokens": 42,
                "totalOutputTokens": 0
              }
            }
            """));

        var provider = new GoogleDecisionsProvider(transport);
        var result = await provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "Short text.",
                Questions =
                [
                    new DecisionQuestion
                    {
                        Id = "q",
                        Kind = "score",
                        Instructions = "Rate",
                        Levels = ["Zero", "One"]
                    }
                ]
            },
            CancellationToken.None);

        var answer = Assert.Single(result.Answers);
        Assert.Equal(0.5, answer.ExpectedScore);
        Assert.Equal("Zero", answer.Legend!["0"]);
        Assert.Equal("One", answer.Legend["1"]);
        Assert.NotNull(result.Usage);
        Assert.Equal(42, result.Usage!.InputTokens);
        Assert.Equal(0, result.Usage.OutputTokens);
        Assert.Equal(42, result.Usage.TotalTokens);
    }

    [Fact]
    public async Task EvaluateAsync_accepts_maximum_255_choice_options_and_255_score_levels()
    {
        var options = Enumerable.Range(0, 255)
            .Select(i => new DecisionChoiceOption($"cand-{i}", $"Candidate {i}"))
            .ToArray();
        var levels = Enumerable.Range(0, 255)
            .Select(i => $"Level {i}")
            .ToArray();

        var choiceProbs = string.Join(",", Enumerable.Range(0, 255)
            .Select(i => $"\"opt_{i}\":{(i == 254 ? "1.0" : "0.0")}"));
        var scoreProbs = string.Join(",", Enumerable.Range(0, 255)
            .Select(i => $"\"{i}\":{(i == 0 ? "1.0" : "0.0")}"));

        var transport = new RecordingTransport(_ => OkJson(
            "{\"answers\":{\"q_0\":{\"choice\":\"opt_254\",\"probabilities\":{" + choiceProbs +
            "},\"confidence\":0.99},\"q_1\":{\"score\":0.0,\"probabilities\":{" + scoreProbs +
            "},\"confidence\":0.99}}}"));

        var provider = new GoogleDecisionsProvider(transport);
        var result = await provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "Boundary test input.",
                Questions =
                [
                    new DecisionQuestion { Id = "c", Kind = "choice", Instructions = "Pick", Options = options },
                    new DecisionQuestion { Id = "s", Kind = "score", Instructions = "Rate", Levels = levels }
                ]
            },
            CancellationToken.None);

        Assert.Equal("cand-254", result.Answers[0].SelectedOptionId);
        Assert.Equal(255, result.Answers[0].Probabilities!.Count);
        Assert.Equal(0.0, result.Answers[1].ExpectedScore);
        Assert.Equal(255, result.Answers[1].Probabilities!.Count);
    }

    [Fact]
    public async Task EvaluateAsync_uses_option_id_as_wire_description_when_choice_description_is_empty()
    {
        var transport = new RecordingTransport(_ => OkJson("""
            {
              "answers": {
                "q_0": {
                  "type": "choice",
                  "choice": "opt_1",
                  "probabilities": { "opt_0": 0.1, "opt_1": 0.9 },
                  "confidence": 0.9
                }
              }
            }
            """));

        var provider = new GoogleDecisionsProvider(transport);
        var result = await provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "Billing refund request.",
                Questions =
                [
                    new DecisionQuestion
                    {
                        Id = "queue",
                        Kind = "choice",
                        Instructions = "Pick queue",
                        Options =
                        [
                            new DecisionChoiceOption("shipping", ""),
                            new DecisionChoiceOption("billing", "   ")
                        ]
                    }
                ]
            },
            CancellationToken.None);

        var captured = Assert.Single(transport.Requests);
        using var doc = JsonDocument.Parse(captured.BodyText);
        var criteria = doc.RootElement.GetProperty("questions").GetProperty("q_0").GetProperty("criteria");
        Assert.Equal("shipping", criteria.GetProperty("opt_0").GetString());
        Assert.Equal("billing", criteria.GetProperty("opt_1").GetString());
        Assert.Equal("billing", result.Answers[0].SelectedOptionId);
    }

    [Fact]
    public async Task EvaluateAsync_validates_configuration_and_request_boundaries_before_calling_transport()
    {
        var transport = new RecordingTransport(_ => OkJson("{}"));
        var provider = new GoogleDecisionsProvider(transport);

        // Missing API key
        var missingKey = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(apiKey: ""),
            MinimalBinaryRequest(),
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, missingKey.Code);

        // Control char in API key
        var badKey = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(apiKey: "key\r\nInjected: 1"),
            MinimalBinaryRequest(),
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, badKey.Code);

        // Unsupported model in config
        var badModel = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(model: "unsupported-model"),
            MinimalBinaryRequest(),
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, badModel.Code);

        // Blank input
        var blankInput = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest { Input = "  ", Questions = MinimalBinaryRequest().Questions },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionInvalidRequest, blankInput.Code);

        // 0 questions
        var noQuestions = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest { Input = "hello", Questions = [] },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionInvalidRequest, noQuestions.Code);

        // > 1000 questions
        var tooManyQuestions = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "hello",
                Questions = Enumerable.Range(0, 1001)
                    .Select(i => new DecisionQuestion { Id = $"q{i}", Kind = "binary", Instructions = "Yes?" })
                    .ToArray()
            },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionInvalidRequest, tooManyQuestions.Code);

        // Duplicate question id
        var dupQuestion = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "hello",
                Questions =
                [
                    new DecisionQuestion { Id = "dup", Kind = "binary", Instructions = "A?" },
                    new DecisionQuestion { Id = "dup", Kind = "binary", Instructions = "B?" }
                ]
            },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionInvalidRequest, dupQuestion.Code);

        // Unsupported question kind
        var unsupportedKind = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "hello",
                Questions = [new DecisionQuestion { Id = "q", Kind = "free_text", Instructions = "Explain." }]
            },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionUnsupportedCapability, unsupportedKind.Code);

        // Choice < 2 options and > 255 options
        var oneChoice = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "hello",
                Questions =
                [
                    new DecisionQuestion
                    {
                        Id = "c",
                        Kind = "choice",
                        Instructions = "Pick",
                        Options = [new DecisionChoiceOption("only", "Only one")]
                    }
                ]
            },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionInvalidRequest, oneChoice.Code);

        var tooManyChoices = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "hello",
                Questions =
                [
                    new DecisionQuestion
                    {
                        Id = "c",
                        Kind = "choice",
                        Instructions = "Pick",
                        Options = Enumerable.Range(0, 256).Select(i => new DecisionChoiceOption($"o{i}", $"d{i}")).ToArray()
                    }
                ]
            },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionInvalidRequest, tooManyChoices.Code);

        // Score < 2 levels and > 255 levels
        var oneLevel = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "hello",
                Questions = [new DecisionQuestion { Id = "s", Kind = "score", Instructions = "Rate", Levels = ["Only"] }]
            },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionInvalidRequest, oneLevel.Code);

        var tooManyLevels = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "hello",
                Questions =
                [
                    new DecisionQuestion
                    {
                        Id = "s",
                        Kind = "score",
                        Instructions = "Rate",
                        Levels = Enumerable.Range(0, 256).Select(i => $"L{i}").ToArray()
                    }
                ]
            },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionInvalidRequest, tooManyLevels.Code);

        // Cross-kind criteria mismatch
        var mismatchedCriteria = await Assert.ThrowsAsync<DecisionProviderException>(() => provider.EvaluateAsync(
            CreateConfig(),
            new DecisionEvaluationRequest
            {
                Input = "hello",
                Questions =
                [
                    new DecisionQuestion
                    {
                        Id = "b",
                        Kind = "binary",
                        Instructions = "Yes?",
                        Options = [new DecisionChoiceOption("a", "A"), new DecisionChoiceOption("b", "B")]
                    }
                ]
            },
            CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionInvalidRequest, mismatchedCriteria.Code);

        Assert.Equal(0, transport.CallCount);
    }

    [Theory]
    [InlineData("safety")]
    [InlineData("prohibited_content")]
    [InlineData("blocklist")]
    [InlineData("image_safety")]
    [InlineData("content_blocked")]
    public async Task EvaluateAsync_maps_400_content_blocks_without_retry_or_content_leakage(string blockCode)
    {
        var transport = new RecordingTransport(_ => new DecisionHttpResponse(
            HttpStatusCode.BadRequest,
            Encoding.UTF8.GetBytes(
                $$$"""{"error":{"code":"{{{blockCode}}}","message":"Blocked input {{{FakeInputSentinel}}} with key {{{FakeApiKey}}}"}}""")));

        var provider = new GoogleDecisionsProvider(transport);
        var error = await Assert.ThrowsAsync<DecisionProviderException>(() =>
            provider.EvaluateAsync(CreateConfig(), MinimalBinaryRequest(FakeInputSentinel), CancellationToken.None));

        Assert.Equal(1, transport.CallCount);
        Assert.Equal(BusinessErrorCodes.DecisionContentBlocked, error.Code);
        Assert.False(error.Retryable);
        Assert.Null(error.RetryAfterSeconds);
        Assert.DoesNotContain(FakeInputSentinel, error.ToString());
        Assert.DoesNotContain(FakeApiKey, error.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":400,"status":"INVALID_ARGUMENT","message":"echo PRIVATE_TASK_TEXT_SENTINEL_DO_NOT_LEAK"}}""", BusinessErrorCodes.DecisionInvalidRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":{"message":"bad key fake-google-decision-key-do-not-leak-987654"}}""", BusinessErrorCodes.DecisionProviderAuthFailed, false)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"message":"forbidden"}}""", BusinessErrorCodes.DecisionProviderAuthFailed, false)]
    [InlineData(HttpStatusCode.ProxyAuthenticationRequired, "", BusinessErrorCodes.DecisionProxyError, false)]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"message":"model not found"}}""", BusinessErrorCodes.DecisionProviderConfigError, false)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "", BusinessErrorCodes.DecisionInvalidRequest, false)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":{"status":"RESOURCE_EXHAUSTED"}}""", BusinessErrorCodes.DecisionRateLimited, true)]
    [InlineData(HttpStatusCode.RequestTimeout, "", BusinessErrorCodes.DecisionProviderUnavailable, true)]
    [InlineData(HttpStatusCode.InternalServerError, """{"error":{"message":"internal PRIVATE_TASK_TEXT_SENTINEL_DO_NOT_LEAK"}}""", BusinessErrorCodes.DecisionProviderUnavailable, true)]
    [InlineData(HttpStatusCode.BadGateway, "<html>502</html>", BusinessErrorCodes.DecisionProviderUnavailable, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", BusinessErrorCodes.DecisionProviderUnavailable, true)]
    [InlineData(HttpStatusCode.GatewayTimeout, "", BusinessErrorCodes.DecisionProviderUnavailable, true)]
    public async Task EvaluateAsync_maps_http_error_statuses_without_retrying_or_leaking_upstream_body(
        HttpStatusCode statusCode,
        string body,
        string expectedCode,
        bool expectedRetryable)
    {
        TimeSpan? retryAfter = statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
            ? TimeSpan.FromSeconds(12.2)
            : null;

        var transport = new RecordingTransport(_ => new DecisionHttpResponse(
            statusCode,
            Encoding.UTF8.GetBytes(body),
            retryAfter));

        var provider = new GoogleDecisionsProvider(transport);
        var error = await Assert.ThrowsAsync<DecisionProviderException>(() =>
            provider.EvaluateAsync(CreateConfig(), MinimalBinaryRequest(FakeInputSentinel), CancellationToken.None));

        Assert.Equal(1, transport.CallCount);
        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(expectedRetryable, error.Retryable);
        if (retryAfter is not null)
        {
            Assert.Equal(13, error.RetryAfterSeconds);
        }

        Assert.DoesNotContain(FakeInputSentinel, error.ToString());
        Assert.DoesNotContain(FakeApiKey, error.ToString());
    }

    [Fact]
    public async Task EvaluateAsync_propagates_transport_timeout_proxy_and_cancellation_errors_unchanged()
    {
        var timeoutProvider = new GoogleDecisionsProvider(new RecordingTransport(_ =>
            throw new DecisionProviderException(BusinessErrorCodes.DecisionProviderTimeout, "Request timed out.", retryable: true)));
        var timeoutError = await Assert.ThrowsAsync<DecisionProviderException>(() =>
            timeoutProvider.EvaluateAsync(CreateConfig(), MinimalBinaryRequest(), CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionProviderTimeout, timeoutError.Code);
        Assert.True(timeoutError.Retryable);

        var proxyProvider = new GoogleDecisionsProvider(new RecordingTransport(_ =>
            throw new DecisionProviderException(BusinessErrorCodes.DecisionProxyError, "Proxy unreachable.", retryable: true)));
        var proxyError = await Assert.ThrowsAsync<DecisionProviderException>(() =>
            proxyProvider.EvaluateAsync(CreateConfig(), MinimalBinaryRequest(), CancellationToken.None));
        Assert.Equal(BusinessErrorCodes.DecisionProxyError, proxyError.Code);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelProvider = new GoogleDecisionsProvider(new RecordingTransport((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return OkJson("{}");
        }));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            cancelProvider.EvaluateAsync(CreateConfig(), MinimalBinaryRequest(), cts.Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"answers":{}}""")]
    [InlineData("""{"answers":{"q_0":{"noul":0.5,"confidence":0.9},"q_extra":{"noul":0.5,"confidence":0.9}}}""")]
    [InlineData("""{"answers":{"q_0":{"type":"choice","noul":0.5,"confidence":0.9}}}""")]
    [InlineData("""{"answers":{"q_0":{"noul":1.2,"confidence":0.9}}}""")]
    [InlineData("""{"answers":{"q_0":{"noul":-0.01,"confidence":0.9}}}""")]
    [InlineData("""{"answers":{"q_0":{"noul":1e309,"confidence":0.9}}}""")]
    [InlineData("""{"answers":{"q_0":{"noul":"0.5","confidence":0.9}}}""")]
    [InlineData("""{"answers":{"q_0":{"noul":0.5}}}""")]
    [InlineData("""{"answers":{"q_0":{"noul":0.5,"confidence":1.5}}}""")]
    [InlineData("""{"answers":{"q_0":{"noul":0.5,"confidence":0.9}},"usage":{"total_input_tokens":-1}}""")]
    public async Task EvaluateAsync_rejects_malformed_binary_responses_with_protocol_error(string responseJson)
    {
        var transport = new RecordingTransport(_ => OkJson(responseJson));
        var provider = new GoogleDecisionsProvider(transport);

        var error = await Assert.ThrowsAsync<DecisionProviderException>(() =>
            provider.EvaluateAsync(CreateConfig(), MinimalBinaryRequest(FakeInputSentinel), CancellationToken.None));

        Assert.Equal(BusinessErrorCodes.DecisionProviderProtocolError, error.Code);
        Assert.False(error.Retryable);
        Assert.DoesNotContain(FakeInputSentinel, error.ToString());
        Assert.DoesNotContain(FakeApiKey, error.ToString());
    }

    [Theory]
    [InlineData("""{"answers":{"q_0":{"choice":"unknown_opt","probabilities":{"opt_0":0.6,"opt_1":0.4},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"choice":"opt_0","probabilities":{"opt_0":1.0},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"choice":"opt_0","probabilities":{"opt_0":0.5,"opt_1":0.3,"opt_2":0.2},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"choice":"opt_0","probabilities":{"opt_0":0.2,"opt_1":0.2},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"choice":"opt_0","probabilities":{"opt_0":1.2,"opt_1":-0.2},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"choice":"opt_0","probabilities":{"opt_0":0.2,"opt_1":0.8},"confidence":0.8}}}""")]
    public async Task EvaluateAsync_rejects_malformed_choice_responses_with_protocol_error(string responseJson)
    {
        var transport = new RecordingTransport(_ => OkJson(responseJson));
        var provider = new GoogleDecisionsProvider(transport);

        var request = new DecisionEvaluationRequest
        {
            Input = "Choose one.",
            Questions =
            [
                new DecisionQuestion
                {
                    Id = "route",
                    Kind = "choice",
                    Instructions = "Pick",
                    Options =
                    [
                        new DecisionChoiceOption("a", "Option A"),
                        new DecisionChoiceOption("b", "Option B")
                    ]
                }
            ]
        };

        var error = await Assert.ThrowsAsync<DecisionProviderException>(() =>
            provider.EvaluateAsync(CreateConfig(), request, CancellationToken.None));

        Assert.Equal(BusinessErrorCodes.DecisionProviderProtocolError, error.Code);
    }

    [Theory]
    [InlineData("""{"answers":{"q_0":{"score":2.5,"probabilities":{"0":0.5,"1":0.5},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"score":-0.5,"probabilities":{"0":0.5,"1":0.5},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"score":0.5,"probabilities":{"0":1.0},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"score":0.5,"probabilities":{"0":0.5,"01":0.5},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"score":0.5,"probabilities":{"0":0.1,"1":0.1},"confidence":0.8}}}""")]
    [InlineData("""{"answers":{"q_0":{"score":0.5,"probabilities":{"0":0.5,"1":0.5},"legend":{"0":"OnlyZero"},"confidence":0.8}}}""")]
    public async Task EvaluateAsync_rejects_malformed_score_responses_with_protocol_error(string responseJson)
    {
        var transport = new RecordingTransport(_ => OkJson(responseJson));
        var provider = new GoogleDecisionsProvider(transport);

        var request = new DecisionEvaluationRequest
        {
            Input = "Rate this.",
            Questions =
            [
                new DecisionQuestion
                {
                    Id = "rate",
                    Kind = "score",
                    Instructions = "Rate",
                    Levels = ["Low", "High"]
                }
            ]
        };

        var error = await Assert.ThrowsAsync<DecisionProviderException>(() =>
            provider.EvaluateAsync(CreateConfig(), request, CancellationToken.None));

        Assert.Equal(BusinessErrorCodes.DecisionProviderProtocolError, error.Code);
    }

    [Fact]
    public async Task EvaluateAsync_works_end_to_end_over_injected_HttpMessageHandler_for_minimal_probe()
    {
        string? capturedHeaderKey = null;
        string? capturedBody = null;
        Uri? capturedUri = null;

        using var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedHeaderKey = req.Headers.TryGetValues("x-goog-api-key", out var values) ? values.SingleOrDefault() : null;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"answers":{"q_0":{"type":"noul","noul":0.99,"confidence":0.99}},"usage":{"total_input_tokens":12,"total_output_tokens":0,"total_tokens":12}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        using var httpClient = new HttpClient(handler);
        var transport = new HttpClientBridgeTransport(httpClient);
        var provider = new GoogleDecisionsProvider(transport);

        var result = await provider.EvaluateAsync(CreateConfig(), MinimalBinaryRequest("Synthetic health check."), CancellationToken.None);

        Assert.Equal(GoogleDecisionsProvider.EndpointUrl, capturedUri?.AbsoluteUri);
        Assert.Equal(FakeApiKey, capturedHeaderKey);
        Assert.NotNull(capturedBody);
        Assert.DoesNotContain(FakeApiKey, capturedBody);
        Assert.Single(result.Answers);
        Assert.Equal(0.99, result.Answers[0].ProbabilityTrue);
        Assert.Equal(12, result.Usage?.InputTokens);
        Assert.Equal(0, result.Usage?.OutputTokens);
    }

    [Fact(Skip = "Opt-in live smoke test; never runs in CI. Run locally only with an authorized GEMINI_API_KEY.")]
    public async Task Live_smoke_minimal_binary_probe_against_google_v1beta_decisions()
    {
        var apiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        Assert.False(string.IsNullOrWhiteSpace(apiKey));

        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var provider = new GoogleDecisionsProvider(new HttpClientBridgeTransport(httpClient));
        var result = await provider.EvaluateAsync(
            CreateConfig(apiKey: apiKey!),
            MinimalBinaryRequest("The customer reported that the item arrived cracked."),
            CancellationToken.None);

        var answer = Assert.Single(result.Answers);
        Assert.Equal("binary", answer.Kind);
        Assert.InRange(answer.ProbabilityTrue!.Value, 0.0, 1.0);
        Assert.InRange(answer.Confidence!.Value, 0.0, 1.0);
    }

    private static DecisionProviderConfiguration CreateConfig(string apiKey = FakeApiKey, string? model = "gemini-decision-1")
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (model is not null)
        {
            values["model"] = JsonSerializer.SerializeToElement(model);
        }

        return new DecisionProviderConfiguration
        {
            Values = values,
            Secrets = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["api_key"] = apiKey
            },
            Outbound = new DecisionOutboundOptions
            {
                ProviderId = Guid.NewGuid(),
                CatalogVersion = 1,
                Proxy = new DecisionServerProxyView { Version = 0, Mode = "direct" },
                TimeoutMs = DecisionContract.DefaultTimeoutMs
            }
        };
    }

    private static DecisionEvaluationRequest MinimalBinaryRequest(string input = "The package arrived damaged.") =>
        new()
        {
            Input = input,
            Questions =
            [
                new DecisionQuestion
                {
                    Id = "is_damaged",
                    Kind = "binary",
                    Instructions = "Did the item arrive damaged?"
                }
            ]
        };

    private static DecisionHttpResponse OkJson(string json) =>
        new(HttpStatusCode.OK, Encoding.UTF8.GetBytes(json));

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? ApiKeyHeader, string? ContentType, string BodyText);

    private sealed class RecordingTransport : IDecisionHttpTransport
    {
        private readonly Func<CapturedRequest, CancellationToken, DecisionHttpResponse> _handler;

        public RecordingTransport(Func<CapturedRequest, DecisionHttpResponse> handler)
            : this((req, _) => handler(req))
        {
        }

        public RecordingTransport(Func<CapturedRequest, CancellationToken, DecisionHttpResponse> handler)
        {
            _handler = handler;
        }

        public int CallCount { get; private set; }
        public List<CapturedRequest> Requests { get; } = [];

        public async Task<DecisionHttpResponse> SendAsync(
            DecisionOutboundOptions options,
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var apiKeyHeader = request.Headers.TryGetValues("x-goog-api-key", out var values)
                ? values.SingleOrDefault()
                : null;
            var captured = new CapturedRequest(
                request.Method,
                request.RequestUri!,
                apiKeyHeader,
                request.Content?.Headers.ContentType?.MediaType,
                body);
            Requests.Add(captured);

            return _handler(captured, cancellationToken);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class HttpClientBridgeTransport(HttpClient client) : IDecisionHttpTransport
    {
        public async Task<DecisionHttpResponse> SendAsync(
            DecisionOutboundOptions options,
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var retryAfter = response.Headers.RetryAfter?.Delta;
            return new DecisionHttpResponse(response.StatusCode, body, retryAfter);
        }
    }
}
