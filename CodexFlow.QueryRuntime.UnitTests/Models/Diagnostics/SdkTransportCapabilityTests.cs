using System.Net;
using System.Text;
using System.Text.Json;
using CodexFlow.QueryRuntime.Cli.Diagnostics;
using CodexFlow.QueryRuntime.Models;
using CodexFlow.QueryRuntime.Models.Diagnostics;
using CodexFlow.QueryRuntime.Protocol;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodexFlow.QueryRuntime.UnitTests.Models.Diagnostics;

/// <summary>
/// P0 evidence for <see cref="QreTransportCapabilityMatrix"/>: every cell is
/// exercised against the locked VllmChatClient with an in-memory terminal
/// transport. If an SDK upgrade changes a fact, these tests fail instead of the
/// matrix silently overstating coverage.
/// </summary>
public sealed class SdkTransportCapabilityTests
{
    private static readonly Dictionary<string, string> ModelByProvider = new(StringComparer.Ordinal)
    {
        ["openai-gpt-oss"] = "gpt-oss-20b",
        ["openai-gpt"] = "openai/gpt-4o",
        ["gemini"] = "gemini-3-pro",
        ["claude"] = "claude-sonnet-4",
        ["kimi"] = "kimi-k2",
        ["minimax"] = "minimax-m2",
        ["glm"] = "glm-4.6",
        ["qwen"] = "qwen3-next-80b",
        ["deepseek"] = "deepseek-v3"
    };

    public static TheoryData<string, string> Cells()
    {
        var data = new TheoryData<string, string>();
        foreach (var cell in QreTransportCapabilityMatrix.All)
        {
            data.Add(cell.ProviderId, cell.ApiMode);
        }
        return data;
    }

    [Fact]
    public void Matrix_CoversEveryDefaultProviderAndApiMode()
    {
        Assert.True(QreTransportCapabilityMatrix.IsVerifiedSdk, $"Running SDK {QreTransportCapabilityMatrix.SdkVersion}");
        Assert.Equal(QreModelProviderSelector.DefaultProviders.Count * 3, QreTransportCapabilityMatrix.All.Count);
        foreach (var provider in QreModelProviderSelector.DefaultProviders)
        {
            foreach (var mode in Enum.GetValues<QreModelApiMode>())
            {
                var cell = QreTransportCapabilityMatrix.Get(provider.Id, QreApiModeNames.ToWireName(mode));
                Assert.Equal(provider.SupportedApiModes.Contains(mode), cell.SelectorAccepts);
                Assert.Equal(
                    cell.SelectorAccepts ? QreCapabilityStatus.Verified : QreCapabilityStatus.Unsupported,
                    cell.Status);
            }
        }
        Assert.Equal(QreCapabilityStatus.Unsupported, QreTransportCapabilityMatrix.SharedHostHttpClientScenario);
    }

    [Theory]
    [MemberData(nameof(Cells))]
    public async Task Cell_MatchesLockedSdkBehavior(string providerId, string apiMode)
    {
        var cell = QreTransportCapabilityMatrix.Get(providerId, apiMode);
        var mode = ToMode(apiMode);
        var captured = new List<(string Path, HttpContent? Content, long? Length, string Body)>();
        var transport = new DelegateHandler(async (request, ct) =>
        {
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            captured.Add((request.RequestUri!.AbsolutePath, request.Content, null, body));
            return DiagnosticsTestSupport.Sse(mode, QreOfflineResponse.TextResponse(mode == QreModelApiMode.AnthropicMessages ? "{\"ok\":true}" : "hello"));
        });
        var http = new HttpClient(transport);
        var descriptor = new QreModelClientDescriptor
        {
            ApiUrl = new Uri("http://offline.test/v1"),
            ApiKey = "probe-key",
            Model = ModelByProvider[providerId],
            ApiMode = mode,
            HttpClient = http
        };

        if (!cell.SelectorAccepts)
        {
            Assert.Throws<QreUnsupportedApiModeException>(() => QreModelProviderSelector.CreateDefault().CreateClient(descriptor));
            return;
        }

        var client = QreModelProviderSelector.CreateDefault().CreateClient(descriptor);
        var finishReasons = new List<ChatFinishReason>();
        var sawCompletion = false;
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")],
                           new ChatOptions { MaxOutputTokens = 12, Temperature = 0.25f, ResponseFormat = mode == QreModelApiMode.AnthropicMessages
                               ? ChatResponseFormat.ForJsonSchema(JsonSerializer.SerializeToElement(new { type = "object", properties = new { ok = new { type = "boolean" } }, required = new[] { "ok" }, additionalProperties = false }), "probe")
                               : ChatResponseFormat.Json },
                           TestContext.Current.CancellationToken))
        {
            Assert.False(sawCompletion, "The SDK emitted another update after its completion.");
            if (update.FinishReason is { } reason)
            {
                finishReasons.Add(reason);
                sawCompletion = true;
                Assert.Empty(update.Contents);
            }
        }

        var send = Assert.Single(captured);
        Assert.Equal(cell.VisibleSendsPerStreamingCall, captured.Count);
        Assert.Equal(cell.RouteTemplate!.Replace("{endpoint}", "/v1", StringComparison.Ordinal), send.Path);
        Assert.Equal("JsonContent", send.Content!.GetType().Name);
        Assert.Null(Assert.Single(transport.ContentLengthsBeforeSend));
        if (providerId == "gemini")
        {
            // The dedicated client's OpenAI-compatible text stream still omits Stop.
            Assert.Equal("tool_calls_only", cell.StreamingFinishReason);
            Assert.Empty(finishReasons);
        }
        else
        {
            Assert.Equal("provider_finish_reasons", cell.StreamingFinishReason);
            Assert.Equal(ChatFinishReason.Stop, Assert.Single(finishReasons));
        }
        Assert.True(cell.MutatesInjectedDefaultHeaders);
        Assert.True(http.DefaultRequestHeaders.Authorization != null || http.DefaultRequestHeaders.Contains("x-api-key"));

        // Registered transforms and known limitations are checked against the
        // projection of the body the SDK actually produced.
        var diagnostics = QreOutboundDiagnostics.Create(
            new QreOutboundDiagnosticsOptions { Mode = QreOutboundDiagnosticMode.Structure },
            new InMemoryDiagnosticSink());
        var (semantic, status, _) = QreSemanticProjector.FromHttpJson(
            Encoding.UTF8.GetBytes(send.Body), apiMode, 32, diagnostics);
        Assert.Equal(QreDiagnosticCaptureStatus.Complete, status);
        Assert.NotNull(semantic);
        Assert.Equal(
            cell.KnownLimitations.Contains(QreTransportCapabilityMatrix.MaxTokensDropped) ? QreDiagnosticFieldStates.Absent : QreDiagnosticFieldStates.Present,
            semantic!.MaxOutputTokens.State);
        if (cell.RegisteredTransforms.Contains(QreTransportCapabilityMatrix.TemperatureNestedOptions))
        {
            Assert.Equal("options.temperature", semantic.Temperature.SourcePath);
        }
        var jsonDropped = cell.KnownLimitations.Contains(QreTransportCapabilityMatrix.ResponseFormatDropped) ||
                          cell.KnownLimitations.Contains(QreTransportCapabilityMatrix.JsonFormatUnsupportedByProtocol);
        if (mode == QreModelApiMode.AnthropicMessages)
        {
            Assert.Equal("json_schema", semantic.ResponseFormat.Value);
            Assert.Equal("output_config.format", semantic.ResponseFormat.SourcePath);
            using var body = JsonDocument.Parse(send.Body);
            var format = body.RootElement.GetProperty("output_config").GetProperty("format");
            Assert.Equal("json_schema", format.GetProperty("type").GetString());
            Assert.False(format.GetProperty("schema").GetProperty("additionalProperties").GetBoolean());
            Assert.Contains(QreTransportCapabilityMatrix.JsonSchemaOutputConfigFormat, cell.RegisteredTransforms);
            Assert.Contains(QreTransportCapabilityMatrix.JsonObjectRequiresSchema, cell.KnownLimitations);
            Assert.DoesNotContain(QreTransportCapabilityMatrix.JsonFormatUnsupportedByProtocol, cell.KnownLimitations);
        }
        else if (jsonDropped)
        {
            Assert.NotEqual("json_object", semantic.ResponseFormat.Value);
        }
        else if (mode == QreModelApiMode.Responses)
        {
            Assert.Equal("json_object", semantic.ResponseFormat.Value);
            Assert.Equal("text.format", semantic.ResponseFormat.SourcePath);
            using var body = JsonDocument.Parse(send.Body);
            Assert.False(body.RootElement.TryGetProperty("response_format", out _));
            Assert.False(body.RootElement.TryGetProperty("structured_outputs", out _));
            Assert.DoesNotContain(QreTransportCapabilityMatrix.StructuredOutputsExtraBody, cell.RegisteredTransforms);
            Assert.Equal("json_object", body.RootElement.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
        }
        else
        {
            Assert.Equal("json_object", semantic.ResponseFormat.Value);
        }
        Assert.Equal(
            cell.RegisteredTransforms.Contains(QreTransportCapabilityMatrix.SdkInjectedSystemPrompt),
            semantic.Messages.Items.Count > 1 && semantic.Messages.Items[0].Role == "system");

        // Disposing the chat client disposes the injected HttpClient.
        client.Dispose();
        Assert.True(cell.DisposesInjectedHttpClient);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            http.GetAsync("http://offline.test/after-dispose", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(QreModelApiMode.ChatCompletions)]
    [InlineData(QreModelApiMode.Responses)]
    [InlineData(QreModelApiMode.AnthropicMessages)]
    public async Task StreamingPath_DoesNotRetryHttpFailureAndPutsErrorBodyIntoExceptionMessage(QreModelApiMode mode)
    {
        const string canary = "CANARY-ERROR-BODY-7f3a";
        var sends = 0;
        var transport = new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref sends);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent($"{{\"error\":\"{canary}\"}}", Encoding.UTF8, "application/json")
            });
        });
        var client = QreModelProviderSelector.CreateDefault().CreateClient(new QreModelClientDescriptor
        {
            ApiUrl = new Uri("http://offline.test/v1"),
            ApiKey = "probe-key",
            Model = DiagnosticsTestSupport.ChatModel,
            ApiMode = mode,
            HttpClient = new HttpClient(transport)
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                               [new ChatMessage(ChatRole.User, "hi")],
                               cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(1, sends);
        // Evidence for the out-of-scope risk: the SDK copies the provider error
        // body into Exception.Message, so diagnostics must never persist Message.
        Assert.Contains(canary, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(QreModelApiMode.ChatCompletions)]
    [InlineData(QreModelApiMode.Responses)]
    [InlineData(QreModelApiMode.AnthropicMessages)]
    public async Task StreamingPath_SurfacesToolCallFinishReasonOnly(QreModelApiMode mode)
    {
        var transport = new DelegateHandler((_, _) => Task.FromResult(DiagnosticsTestSupport.Sse(
            mode,
            QreOfflineResponse.ToolCall("qre_read_file", "call-fixed-1", "{\"path\":\"fixture.txt\"}"))));
        var client = QreModelProviderSelector.CreateDefault().CreateClient(new QreModelClientDescriptor
        {
            ApiUrl = new Uri("http://offline.test/v1"),
            ApiKey = "probe-key",
            Model = DiagnosticsTestSupport.ChatModel,
            ApiMode = mode,
            HttpClient = new HttpClient(transport)
        });

        var finish = new List<ChatFinishReason>();
        var calls = new List<FunctionCallContent>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")],
                           cancellationToken: TestContext.Current.CancellationToken))
        {
            if (update.FinishReason is { } reason)
            {
                finish.Add(reason);
            }
            calls.AddRange(update.Contents.OfType<FunctionCallContent>());
        }

        var call = Assert.Single(calls);
        Assert.Equal("qre_read_file", call.Name);
        Assert.Equal("call-fixed-1", call.CallId);
        Assert.Equal(ChatFinishReason.ToolCalls, Assert.Single(finish));
    }

    [Fact]
    public async Task ChatCompletions_WithTools_PreservesTextDeltasAfterSplitCitation()
    {
        const string sse = """
            data: {"choices":[{"index":0,"delta":{"content":"See ["}}]}

            data: {"choices":[{"index":0,"delta":{"content":"1]."}}]}

            data: {"choices":[{"index":0,"delta":{"content":" Next paragraph."}}]}

            data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

            data: [DONE]
            """;
        using var transport = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        }));
        using var client = DiagnosticsTestSupport.CreateModelClient(null, transport, model: "qwen4-35b-a3b");
        var request = DiagnosticsTestSupport.Request(
            tools: [DiagnosticsTestSupport.Tool("search")],
            parameters: new RuntimeModelParameters(Model: "qwen4-35b-a3b"));
        var events = await DiagnosticsTestSupport.DrainAsync(
            client.StreamAsync(request, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        var deltas = events.OfType<RuntimeTextDeltaEvent>().Select(e => e.Text).ToArray();
        Assert.Equal("See [1]. Next paragraph.", string.Concat(deltas));
        Assert.Equal(" Next paragraph.", deltas[^1]);
        Assert.Empty(events.OfType<RuntimeToolCallEvent>());
    }

    [Fact]
    public async Task GeminiGoogleOpenAiCompat_NonStreaming_SendsStandardFieldsAndReasoningEffort()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;
        var transport = new DelegateHandler(async (request, ct) =>
        {
            capturedUri = request.RequestUri;
            capturedBody = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"chatcmpl-g","object":"chat.completion","created":1,"model":"gemini-4-helium","choices":[{"index":0,"message":{"role":"assistant","content":"{\"ok\":true}"},"finish_reason":"stop"}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var chatClient = QreModelProviderSelector.CreateDefault().CreateClient(new QreModelClientDescriptor
        {
            ApiUrl = new Uri("https://generativelanguage.googleapis.com/v1beta/openai"),
            ApiKey = "probe-key",
            Model = "gemini-4-helium",
            ApiMode = QreModelApiMode.ChatCompletions,
            HttpClient = new HttpClient(transport)
        });
        using var client = new MeaiRuntimeModelClient(
            chatClient,
            _ => new VllmChatOptions { ThinkingEnabled = false, MaxOutputTokens = 128 },
            new MeaiRuntimeModelClientOptions { StreamingMode = MeaiStreamingMode.NonStreaming });
        var request = DiagnosticsTestSupport.Request(
            parameters: new RuntimeModelParameters(Model: "gemini-4-helium", MaxOutputTokens: 128)
            {
                ResponseFormat = RuntimeResponseFormat.JsonObject()
            });

        var events = await DiagnosticsTestSupport.DrainAsync(
            client.StreamAsync(request, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);

        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", capturedUri?.ToString());
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(128, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("low", root.GetProperty("reasoning_effort").GetString());
        Assert.False(root.TryGetProperty("format", out _));
        Assert.False(root.TryGetProperty("options", out _));
        Assert.Equal("{\"ok\":true}", string.Concat(events.OfType<RuntimeTextDeltaEvent>().Select(e => e.Text)));
    }

    [Theory]
    [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen4-35b-a3b")]
    [InlineData("https://openrouter.ai/api/v1", "claude-sonnet-4")]
    public async Task ChatCompletions_AliyunQwenAndClaude_OmitsFormatAndStructuredOutputs(string apiUrl, string model)
    {
        string? capturedBody = null;
        var transport = new DelegateHandler(async (request, ct) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$$"""{"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"{{{model}}}","choices":[{"index":0,"message":{"role":"assistant","content":"{\"ok\":true}"},"finish_reason":"stop"}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        using var client = QreModelProviderSelector.CreateDefault().CreateClient(new QreModelClientDescriptor
        {
            ApiUrl = new Uri(apiUrl),
            ApiKey = "probe-key",
            Model = model,
            ApiMode = QreModelApiMode.ChatCompletions,
            HttpClient = new HttpClient(transport)
        });

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Return JSON.")],
            new ChatOptions { ResponseFormat = ChatResponseFormat.Json },
            TestContext.Current.CancellationToken);

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("format", out _));
        Assert.False(root.TryGetProperty("extra_body", out var extra) && extra.TryGetProperty("structured_outputs", out _));
    }

    [Fact]
    public async Task ChatCompletions_PreservesRequiredToolNameCaseExactly()
    {
        string? body = null;
        var transport = new DelegateHandler(async (request, ct) =>
        {
            body = await request.Content!.ReadAsStringAsync(ct);
            return DiagnosticsTestSupport.Sse(QreModelApiMode.ChatCompletions, QreOfflineResponse.TextResponse("ok"));
        });
        var client = QreModelProviderSelector.CreateDefault().CreateClient(new QreModelClientDescriptor
        {
            ApiUrl = new Uri("http://offline.test/v1"),
            ApiKey = "probe-key",
            Model = DiagnosticsTestSupport.ChatModel,
            HttpClient = new HttpClient(transport)
        });

        await foreach (var _ in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")],
                           new ChatOptions
                           {
                               Tools = [AIFunctionFactory.Create((string path) => path, "qre_read_file")],
                               ToolMode = ChatToolMode.RequireSpecific("QRE_READ_FILE")
                           },
                           TestContext.Current.CancellationToken))
        {
        }

        Assert.Contains("\"name\":\"qre_read_file\"", body, StringComparison.Ordinal);
        Assert.Contains("\"function\":{\"name\":\"QRE_READ_FILE\"}", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResponsesStreaming_Qwen4HandlesReasoningTextDeltaW3cSseAndIncomplete()
    {
        const string sse =
            "id: 1\n" +
            "retry: 1000\n" +
            "event: response.reasoning_text.delta\n" +
            "data: {\"type\":\"response.reasoning_text.delta\",\"delta\":\"thinking step\"}\n\n" +
            "id: 2\n" +
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial answer\"}\n\n" +
            "id: 3\n" +
            "event: response.incomplete\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_qwen4\",\"status\":\"incomplete\",\"usage\":{\"input_tokens\":10,\"output_tokens\":25,\"total_tokens\":35}}}\n\n";

        var transport = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        }));
        using var client = QreModelProviderSelector.CreateDefault().CreateClient(new QreModelClientDescriptor
        {
            ApiUrl = new Uri("http://offline.test/v1"),
            ApiKey = "probe-key",
            Model = "qwen4-35b-a3b",
            ApiMode = QreModelApiMode.Responses,
            HttpClient = new HttpClient(transport)
        });

        var reasoning = new StringBuilder();
        var text = new StringBuilder();
        var finishReasons = new List<ChatFinishReason>();
        UsageDetails? usage = null;
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "hi")],
                           cancellationToken: TestContext.Current.CancellationToken))
        {
            if (update is ReasoningChatResponseUpdate reasoningUpdate && reasoningUpdate.Thinking)
            {
                reasoning.Append(reasoningUpdate.Text);
            }
            else
            {
                foreach (var content in update.Contents)
                {
                    if (content is TextContent tc)
                    {
                        text.Append(tc.Text);
                    }
                }
            }
            if (update is UsageChatResponseUpdate usageUpdate && usageUpdate.Usage is not null)
            {
                usage = usageUpdate.Usage;
            }
            if (update.FinishReason is { } reason)
            {
                finishReasons.Add(reason);
            }
        }

        Assert.Equal("thinking step", reasoning.ToString());
        Assert.Equal("partial answer", text.ToString());
        Assert.Equal(ChatFinishReason.Length, Assert.Single(finishReasons));
        Assert.NotNull(usage);
        Assert.Equal(10, usage!.InputTokenCount);
        Assert.Equal(25, usage.OutputTokenCount);
    }

    private static QreModelApiMode ToMode(string apiMode) => apiMode switch
    {
        QreApiModeNames.Responses => QreModelApiMode.Responses,
        QreApiModeNames.AnthropicMessages => QreModelApiMode.AnthropicMessages,
        _ => QreModelApiMode.ChatCompletions
    };
}
