using CodexFlow.QueryRuntime.Engine.V2;
using CodexFlow.QueryRuntime.Protocol;
using Xunit;
using static CodexFlow.QueryRuntime.UnitTests.Runtime.RuntimeLoopTestSupport;

namespace CodexFlow.QueryRuntime.UnitTests.Runtime;

public sealed class RuntimeStabilityHardeningTests
{
    [Fact]
    public async Task ReactiveCompaction_OnProviderContextOverflow_CompactsAndPassesStrictAuditReplay()
    {
        var options = new RuntimeContextOptions
        {
            MaxContextTokens = 4_000,
            MaxItemTokens = 1_000,
            MaxToolResultTokens = 1_000,
            LargeToolResultTokens = 1_000,
            SummaryTokens = 250,
            RecentTrajectoryMessages = 4,
            TruncationPolicy = RuntimeContextTruncationPolicy.Allow,
            MaxReactiveCompactionsPerStep = 1
        };

        var initialMessages = new List<RuntimeMessage>
        {
            new(RuntimeMessageRole.System, [new RuntimeTextItem("system rule")]),
        };
        for (var i = 0; i < 10; i++)
        {
            initialMessages.Add(new RuntimeMessage(
                i % 2 == 0 ? RuntimeMessageRole.User : RuntimeMessageRole.Assistant,
                [new RuntimeTextItem($"history-{i} " + new string('x', 800))]));
        }
        initialMessages.Add(new RuntimeMessage(RuntimeMessageRole.User, [new RuntimeTextItem("latest question")]));

        var model = new ScriptedModelClient(
            _ => Throw(new RuntimeModelClientException(new RuntimeError(
                RuntimeErrorCategory.ContextOverflow,
                "context_length_exceeded",
                "Prompt exceeded provider window."))),
            req =>
            {
                Assert.True(req.Messages.Count < initialMessages.Count);
                return Text("final answer after reactive compaction");
            });

        var audit = new InMemoryRuntimeAuditSink();
        var contextSink = new RecordingContextEventSink();
        var request = CreateRequest(budget: new RuntimeBudgetSnapshot(3, 3, maxModelRetries: 1)) with
        {
            InitialMessages = initialMessages,
            ContextManager = new RuntimeContextManager(options),
            ContextEventSink = contextSink,
            AuditSink = audit
        };

        var result = await RunLoopAsync(new RuntimeAgentLoop(model), request);

        Assert.Equal(RuntimeTurnStatus.Completed, result.Status);
        Assert.Equal("final answer after reactive compaction", result.FinalText);
        Assert.Equal(2, model.Requests.Count);
        var step = Assert.Single(result.Turn.Steps);
        Assert.Contains(step.Output!.Warnings, w => w.Code == "reactive_context_compaction");
        Assert.Contains(contextSink.Events, e => e.Kind == RuntimeContextEventKind.ContextCompacted);

        var replay = RuntimeRecordedReplay.Replay(new RuntimeAuditRecording(
            RuntimeAuditDataMode.SanitizedFixture,
            RuntimeAuditReplayCapability.Recorded,
            audit.Events));
        Assert.Equal(RuntimeTurnStatus.Completed, replay.Status);
        Assert.Equal(result.FinalText, replay.FinalText);
        Assert.Equal(1, replay.TotalSteps);
    }

    [Fact]
    public async Task ReactiveCompaction_DoesNotRunWhenTruncationPolicyForbidsCompaction()
    {
        var options = new RuntimeContextOptions
        {
            MaxContextTokens = 4_000,
            MaxItemTokens = 1_000,
            MaxToolResultTokens = 1_000,
            LargeToolResultTokens = 1_000,
            SummaryTokens = 250,
            TruncationPolicy = RuntimeContextTruncationPolicy.FailClosedOnAny,
            MaxReactiveCompactionsPerStep = 1
        };

        var model = new ScriptedModelClient(
            _ => Throw(new RuntimeModelClientException(new RuntimeError(
                RuntimeErrorCategory.ContextOverflow,
                "context_length_exceeded",
                "Too long."))),
            _ => Text("should never run"));

        var request = CreateRequest() with
        {
            ContextManager = new RuntimeContextManager(options)
        };

        var result = await RunLoopAsync(new RuntimeAgentLoop(model), request);

        Assert.Equal(RuntimeTurnStatus.Failed, result.Status);
        Assert.Equal("context_length_exceeded", result.Error!.Code);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task RetryEmptyResponse_RetriesAndSucceedsWithinBudget_AndFailsClosedWhenExhausted()
    {
        var successModel = new ScriptedModelClient(
            _ => Events(new RuntimeModelCompletedEvent(RuntimeModelStopReason.EndTurn)),
            _ => Text("recovered text"));

        var okRequest = CreateRequest(
            budget: new RuntimeBudgetSnapshot(2, 0, maxModelRetries: 2)) with
        {
            ModelRetryPolicy = new RuntimeRetryPolicy
            {
                BaseDelay = TimeSpan.Zero,
                MaxDelay = TimeSpan.Zero,
                JitterRatio = 0,
                RetryEmptyResponse = true
            }
        };

        var okResult = await RunLoopAsync(new RuntimeAgentLoop(successModel), okRequest);
        Assert.Equal(RuntimeTurnStatus.Completed, okResult.Status);
        Assert.Equal("recovered text", okResult.FinalText);
        Assert.Equal(2, okResult.Turn.Steps[0].ModelAttempts);
        Assert.Contains(okResult.Turn.Steps[0].Output!.Warnings, w => w.Code == "model_retry_empty_response");

        var exhaustedModel = new ScriptedModelClient(
            _ => Events(new RuntimeModelCompletedEvent(RuntimeModelStopReason.EndTurn)),
            _ => Events(new RuntimeModelCompletedEvent(RuntimeModelStopReason.EndTurn)));

        var failRequest = okRequest with
        {
            Budget = new RuntimeBudgetSnapshot(2, 0, maxModelRetries: 1)
        };

        var failResult = await RunLoopAsync(new RuntimeAgentLoop(exhaustedModel), failRequest);
        Assert.Equal(RuntimeTurnStatus.Failed, failResult.Status);
        Assert.Equal("empty_model_response", failResult.Error!.Code);
        Assert.Equal(2, failResult.Turn.Steps[0].ModelAttempts);
    }

    [Fact]
    public async Task DuplicateToolCallPolicy_WarnsThenBlocksAndPassesStrictAuditReplay()
    {
        var executor = new RecordingToolExecutor();
        var audit = new InMemoryRuntimeAuditSink();
        var model = new ScriptedModelClient(
            _ => Tool(ToolCall("c1", "search", """{"q":"alpha"}""")),
            req =>
            {
                var lastToolText = req.Messages.Last().Items.OfType<RuntimeToolResultItem>().Single().Result.Text;
                Assert.DoesNotContain("loop guard warning", lastToolText, StringComparison.Ordinal);
                return Tool(ToolCall("c2", "search", """{"q":"alpha"}"""));
            },
            req =>
            {
                var lastToolText = req.Messages.Last().Items.OfType<RuntimeToolResultItem>().Single().Result.Text;
                Assert.Contains("loop guard warning", lastToolText, StringComparison.Ordinal);
                return Tool(ToolCall("c3", "search", """{"q":"alpha"}"""));
            },
            req =>
            {
                var blockedResult = req.Messages.Last().Items.OfType<RuntimeToolResultItem>().Single().Result;
                Assert.False(blockedResult.Success);
                Assert.Equal("duplicate_tool_call_blocked", blockedResult.Error!.Code);
                Assert.Contains("[loop guard]", blockedResult.Text, StringComparison.Ordinal);
                return Text("pivoted and completed");
            });

        var request = CreateRequest(
            tools: [ToolDescriptor("search")],
            executor: executor,
            budget: new RuntimeBudgetSnapshot(6, 6)) with
        {
            AuditSink = audit,
            DuplicateToolCallPolicy = new RuntimeDuplicateToolCallPolicy
            {
                WarnAfterCount = 2,
                BlockAfterCount = 3
            }
        };

        var result = await RunLoopAsync(new RuntimeAgentLoop(model), request);

        Assert.Equal(RuntimeTurnStatus.Completed, result.Status);
        Assert.Equal("pivoted and completed", result.FinalText);
        // Only the first 2 calls actually ran; the 3rd was blocked without executing.
        Assert.Equal(2, executor.Calls.Count);
        Assert.Equal(2, result.Turn.Progress.ToolCallCount);

        var replay = RuntimeRecordedReplay.Replay(new RuntimeAuditRecording(
            RuntimeAuditDataMode.SanitizedFixture,
            RuntimeAuditReplayCapability.Recorded,
            audit.Events));
        Assert.Equal(RuntimeTurnStatus.Completed, replay.Status);
        Assert.Equal(2, replay.TotalToolCalls);
    }

    private sealed class RecordingContextEventSink : IRuntimeContextEventSink
    {
        public List<RuntimeContextEvent> Events { get; } = [];

        public ValueTask OnEventAsync(RuntimeContextEvent runtimeEvent, CancellationToken ct)
        {
            Events.Add(runtimeEvent);
            return ValueTask.CompletedTask;
        }
    }
}
