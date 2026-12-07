using System.Text.Json;
using CodexFlow.QueryRuntime.Protocol;

namespace CodexFlow.QueryRuntime.Engine.V2;

/// <summary>
/// Provider-neutral, single-process Agent Loop used by the C6 runtime slice.
/// Tool routing/policy implementations and hosting projections remain external ports.
/// </summary>
public sealed class RuntimeAgentLoop
{
    private readonly IRuntimeModelClient _modelClient;
    private readonly TimeProvider _timeProvider;

    public RuntimeAgentLoop(IRuntimeModelClient modelClient, TimeProvider? timeProvider = null)
    {
        _modelClient = modelClient ?? throw new ArgumentNullException(nameof(modelClient));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<RuntimeAgentLoopResult> RunAsync(
        RuntimeAgentLoopRequest request,
        RuntimeTurnHandle? handle = null,
        CancellationToken ct = default)
        => RunCoreAsync(request, checkpoint: null, handle, ct);

    public Task<RuntimeAgentLoopResult> ResumeAsync(
        RuntimeAgentLoopRequest request,
        RuntimeCheckpointDocument checkpoint,
        RuntimeTurnHandle? handle = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        return RunCoreAsync(request, checkpoint, handle, ct);
    }

    private async Task<RuntimeAgentLoopResult> RunCoreAsync(
        RuntimeAgentLoopRequest request,
        RuntimeCheckpointDocument? checkpoint,
        RuntimeTurnHandle? handle,
        CancellationToken ct)
    {
        ValidateRequest(request);
        request = SnapshotRequest(request);
        var attempt = request.Attempt ?? (checkpoint == null
            ? RuntimeRunAttempt.Create()
            : RuntimeRunAttempt.Resume(checkpoint));
        request = request with { Attempt = attempt };
        if (checkpoint != null)
        {
            ValidateResumeRequest(request, checkpoint, attempt);
        }
        using var linkedCancellation = handle == null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : CancellationTokenSource.CreateLinkedTokenSource(ct, handle.CancellationToken);
        var token = linkedCancellation.Token;
        var contextManager = request.ContextManager ?? new RuntimeContextManager();
        var audit = new RuntimeAuditEmitter(
            request.AuditSink,
            request.AuditFailureMode,
            request.SessionId,
            request.TurnId,
            _timeProvider,
            RuntimeAuditSchema.ForRequest(request.ToolCallRepair));
        var checkpointEmitter = new RuntimeCheckpointEmitter(
            request.CheckpointSink,
            request.CheckpointFailureMode,
            request,
            attempt,
            _timeProvider);
        var history = checkpoint == null
            ? RuntimeHistory.Create(
                request.InitialMessages,
                request.HistoryVersion,
                contextManager.Options)
            : RuntimeHistory.RestoreCanonical(
                checkpoint.CanonicalHistory,
                checkpoint.Session.HistoryVersion,
                checkpoint.NextHistoryMessageSequence,
                contextManager.Options,
                checkpoint.HistoryBlobs,
                checkpoint.HistoryNormalizationEvents);
        var preparedContexts = new List<PreparedRuntimeContext>();
        var contextEvents = new List<RuntimeContextEvent>();
        await PublishHistoryEventsAsync(history, request.ContextEventSink, contextEvents, token).ConfigureAwait(false);
        var session = checkpoint?.Session ?? RuntimeSessionState.Create(request.SessionId, request.HistoryVersion);
        // Every invocation id seen so far; a model output that reuses one is given a new id.
        var usedInvocationIds = history.ToMessages()
            .SelectMany(static message => message.Items)
            .OfType<RuntimeToolCallItem>()
            .Select(static item => item.Call.InvocationId.Value)
            .Concat((session.ActiveTurn?.Steps ?? [])
                .SelectMany(static step => step.ToolInvocations ?? [])
                .Select(static invocation => invocation.Call.InvocationId.Value))
            .ToHashSet(StringComparer.Ordinal);
        RuntimeCheckpointKind? resumeKind = checkpoint?.Kind;
        if (checkpoint == null)
        {
            session = RuntimeStateReducer.StartTurn(
                session,
                new RuntimeTurnContext(
                    request.SessionId,
                    request.TurnId,
                    request.Objective,
                    request.CreatedAt ?? _timeProvider.GetUtcNow(),
                    request.ModelParameters.RequiredToolName));
        }
        else
        {
            (session, resumeKind) = PrepareResumeState(session, history, checkpoint);
            await PublishHistoryEventsAsync(
                history,
                request.ContextEventSink,
                contextEvents,
                token).ConfigureAwait(false);
        }
        var finalText = checkpoint?.FinalText ?? string.Empty;
        var checkedContextEvents = 0;
        var duplicateCounts = request.DuplicateToolCallPolicy == null
            ? null
            : SeedDuplicateToolCallCounts(history.ToMessages());

        try
        {
            await audit.EmitAsync(
                RuntimeAuditEventKind.TurnStarted,
                RuntimeAuditSensitivity.Sensitive,
                new RuntimeTurnStartedAuditPayload(
                    request.Objective,
                    session.HistoryVersion,
                    history.ToMessages(),
                    request.Policy,
                    request.Environment,
                    request.Budget),
                token).ConfigureAwait(false);
            if (checkpoint == null)
            {
                await checkpointEmitter.SaveAsync(
                    RuntimeCheckpointKind.TurnStarted,
                    session,
                    history,
                    finalText,
                    token).ConfigureAwait(false);
            }

            if (resumeKind == RuntimeCheckpointKind.StepCommitted)
            {
                var postStep = await ApplyPostStepDecisionAsync(
                    session,
                    history,
                    request,
                    handle,
                    contextEvents,
                    audit,
                    token).ConfigureAwait(false);
                session = postStep.Session;
                if (postStep.Complete)
                {
                    return await CompleteResultAsync(
                        session,
                        history,
                        finalText,
                        preparedContexts,
                        contextEvents,
                        audit,
                        checkpointEmitter).ConfigureAwait(false);
                }
                await checkpointEmitter.SaveAsync(
                    RuntimeCheckpointKind.ContinuationCommitted,
                    session,
                    history,
                    finalText,
                    token).ConfigureAwait(false);
            }

            for (var stepIndex = session.ActiveTurn!.Steps.Count;
                 stepIndex < request.Budget.MaxSteps;
                 stepIndex++)
            {
                token.ThrowIfCancellationRequested();
                if (handle != null)
                {
                    var steering = handle.DrainSteering();
                    if (steering.Count > 0)
                    {
                        session = CommitHistoryBatch(session, history, steering);
                        await PublishHistoryEventsAsync(history, request.ContextEventSink, contextEvents, token).ConfigureAwait(false);
                    }
                }

                var turn = session.ActiveTurn!;
                var stepId = new RuntimeStepId($"{request.TurnId.Value}:step:{stepIndex}");
                // Finalization and ContinueWithoutTools force a Step that exposes no tools.
                var forcedToolFree = turn.Progress.ToolFreeStepRequired;
                var requiredToolName = forcedToolFree || turn.Progress.RequiredToolSatisfied
                    ? null
                    : turn.Progress.RequiredToolName;
                var historySnapshot = history.Snapshot();
                PreparedRuntimeContext preparedContext;
                IReadOnlyList<RuntimeToolDescriptor> stepTools;
                IReadOnlyList<RuntimeToolDescriptor>? declaredOnlyTools = null;
                try
                {
                    // What the provider counted for the Steps already taken, per token the estimator expected: the budget is tightened by it.
                    var estimateScale = ResolveEstimateScale(turn.Steps);
                    if (forcedToolFree)
                    {
                        stepTools = [];
                    }
                    else if (request.ToolCatalogSelector == null)
                    {
                        stepTools = request.Tools;
                    }
                    else
                    {
                        var selectionContext = contextManager.Prepare(
                            historySnapshot,
                            request.Objective,
                            requiredToolName,
                            0,
                            estimateScale);
                        stepTools = ValidateSelectedTools(
                            request.ToolCatalogSelector.SelectTools(
                                selectionContext,
                                request.Tools,
                                stepIndex),
                            request.Tools);
                    }
                    if (!string.IsNullOrWhiteSpace(requiredToolName) && !stepTools.Any(tool => string.Equals(
                            tool.CanonicalName,
                            requiredToolName,
                            StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new RuntimeAgentLoopFailure(
                            RuntimeTerminationReason.FailClosed,
                            new RuntimeError(
                                RuntimeErrorCategory.RuntimeInvariantViolation,
                                "required_tool_omitted_from_context",
                                $"The C5 tool catalog omitted required tool '{requiredToolName}'."));
                    }
                    if (forcedToolFree && request.KeepToolDeclarationsOnToolFreeSteps &&
                        !request.ModelParameters.RequireJsonObject &&
                        RuntimeResponseFormats.ResolveForStep(request.ModelParameters.ResponseFormat, 0)
                            is null or { Kind: RuntimeResponseFormatKind.Text })
                    {
                        // The same declarations as the last Step that exposed tools keep
                        // the provider request prefix, and its prompt cache, unchanged.
                        declaredOnlyTools = turn.Steps
                            .Select(static step => step.Context.ModelRequest.Tools)
                            .LastOrDefault(static tools => tools.Count > 0);
                    }
                    var reservedToolTokens = checked(
                        stepTools.Sum(RuntimeTokenEstimator.Estimate) +
                        (declaredOnlyTools?.Sum(RuntimeTokenEstimator.Estimate) ?? 0));
                    preparedContext = contextManager.Prepare(
                        historySnapshot,
                        request.Objective,
                        requiredToolName,
                        reservedToolTokens,
                        estimateScale);
                }
                catch (RuntimeAgentLoopFailure)
                {
                    throw;
                }
                catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "reservedToolTokens")
                {
                    throw new RuntimeAgentLoopFailure(
                        RuntimeTerminationReason.FailClosed,
                        new RuntimeError(
                            RuntimeErrorCategory.ResourceExhausted,
                            "tool_catalog_context_budget_exhausted",
                            ex.Message));
                }
                catch (RuntimeContextBudgetExceededException ex)
                {
                    throw new RuntimeAgentLoopFailure(
                        RuntimeTerminationReason.FailClosed,
                        new RuntimeError(
                            RuntimeErrorCategory.ContextOverflow,
                            "context_budget_exceeded",
                            ex.Message));
                }
                catch (Exception ex)
                {
                    throw new RuntimeAgentLoopFailure(
                        RuntimeTerminationReason.FailClosed,
                        new RuntimeError(
                            RuntimeErrorCategory.RuntimeInvariantViolation,
                            "context_preparation_failed",
                            ex.Message));
                }
                preparedContexts.Add(preparedContext);
                foreach (var runtimeEvent in preparedContext.Events)
                {
                    contextEvents.Add(runtimeEvent);
                    if (request.ContextEventSink != null)
                    {
                        await request.ContextEventSink.OnEventAsync(runtimeEvent, token).ConfigureAwait(false);
                    }
                }
                // The model sees truncated evidence only through a prepared Step, so the
                // opt-in policy is enforced here over every event since the last Step.
                var truncationRejection = RuntimeContextTruncation.Check(
                    contextEvents.Skip(checkedContextEvents),
                    contextManager.Options.TruncationPolicy,
                    request.HistoryVersion);
                checkedContextEvents = contextEvents.Count;
                await audit.EmitAsync(
                    RuntimeAuditEventKind.ContextPrepared,
                    RuntimeAuditSensitivity.Internal,
                    new RuntimeContextPreparedAuditPayload(
                        preparedContext.HistoryVersion,
                        preparedContext.EstimatedTokens,
                        preparedContext.ReservedToolTokens,
                        preparedContext.Compacted,
                        preparedContext.IncludedItemIds,
                        preparedContext.OmittedItemIds,
                        preparedContext.ReplacedItemIds,
                        preparedContext.Events),
                    token,
                    stepId).ConfigureAwait(false);
                if (truncationRejection != null)
                {
                    throw new RuntimeAgentLoopFailure(RuntimeTerminationReason.FailClosed, truncationRejection);
                }
                var modelRequest = new RuntimeModelRequest(
                    request.SessionId,
                    request.TurnId,
                    stepId,
                    preparedContext.Messages,
                    stepTools.ToArray(),
                    request.ModelParameters with
                    {
                        RequiredToolName = requiredToolName,
                        ResponseFormat = RuntimeResponseFormats.ResolveForStep(
                            request.ModelParameters.ResponseFormat,
                            stepTools.Count)
                    },
                    session.HistoryVersion)
                {
                    DeclaredOnlyTools = declaredOnlyTools
                };
                var stepContext = RuntimeStepContext.Create(
                    stepId,
                    stepIndex,
                    modelRequest,
                    request.Policy,
                    request.Environment,
                    request.Budget,
                    session.HistoryVersion,
                    _timeProvider.GetUtcNow(),
                    preparedContext);
                session = RuntimeStateReducer.PrepareStep(session, stepContext);
                session = RuntimeStateReducer.TransitionStep(
                    session,
                    stepId,
                    RuntimeStepPhase.Sampling);

                await audit.EmitAsync(
                    RuntimeAuditEventKind.ModelRequestPrepared,
                    RuntimeAuditSensitivity.Sensitive,
                    RuntimeModelRequestAuditPayload.Create(modelRequest),
                    token,
                    stepId).ConfigureAwait(false);

                await checkpointEmitter.SaveAsync(
                    RuntimeCheckpointKind.StepPrepared,
                    session,
                    history,
                    finalText,
                    token).ConfigureAwait(false);

                var maxReactiveCompactions = contextManager is RuntimeContextManager &&
                    contextManager.Options.TruncationPolicy == RuntimeContextTruncationPolicy.Allow
                        ? contextManager.Options.MaxReactiveCompactionsPerStep
                        : 0;
                Func<int, RuntimeModelRequest, CancellationToken, Task<(RuntimeModelRequest Request, int EstimatedTokens)?>>? tryReactiveCompact =
                    maxReactiveCompactions <= 0
                        ? null
                        : async (currentTokens, currentRequest, cancelToken) =>
                        {
                            var concreteManager = (RuntimeContextManager)contextManager;
                            var targetMax = Math.Max(
                                preparedContext.ReservedToolTokens + 256,
                                (int)(currentTokens * 0.70));
                            PreparedRuntimeContext compacted;
                            try
                            {
                                compacted = concreteManager.PrepareWithBudgetOverride(
                                    historySnapshot,
                                    request.Objective,
                                    requiredToolName,
                                    preparedContext.ReservedToolTokens,
                                    targetMax);
                            }
                            catch (RuntimeContextBudgetExceededException)
                            {
                                return null;
                            }
                            if (compacted.EstimatedTokens >= currentTokens)
                            {
                                return null;
                            }
                            foreach (var evt in compacted.Events)
                            {
                                contextEvents.Add(evt);
                                if (request.ContextEventSink != null)
                                {
                                    await request.ContextEventSink.OnEventAsync(evt, cancelToken).ConfigureAwait(false);
                                }
                            }
                            checkedContextEvents = contextEvents.Count;
                            return (currentRequest with { Messages = compacted.Messages }, compacted.EstimatedTokens);
                        };

                RuntimeModelOutput output;
                try
                {
                    (session, output) = await SampleAsync(
                        session,
                        stepContext,
                        attempt.AttemptId.Value,
                        request.ModelRetryPolicy,
                        token,
                        repairEligible: request.ToolCallRepair != null && !forcedToolFree && stepTools.Count > 0,
                        maxReactiveCompactions: maxReactiveCompactions,
                        tryReactiveCompact: tryReactiveCompact)
                        .ConfigureAwait(false);
                }
                catch (ToolCallRepairCandidate candidate)
                {
                    (session, output) = await RepairToolCallAsync(
                        candidate,
                        request,
                        stepContext,
                        stepTools,
                        contextManager.Options,
                        history,
                        finalText,
                        audit,
                        checkpointEmitter,
                        token).ConfigureAwait(false);
                }
                output = EnsureUniqueInvocationIds(output, usedInvocationIds, stepIndex);
                RuntimeError? toolFreeViolation = null;
                if (forcedToolFree)
                {
                    (output, toolFreeViolation) = ApplyToolFreeStepToolCallHandling(
                        output,
                        request.ToolFinalization,
                        finalization: turn.Progress.FinalizationReason != null);
                }
                session = RuntimeStateReducer.CommitModelOutput(session, stepId, output);
                finalText = output.Text;
                await audit.EmitAsync(
                    RuntimeAuditEventKind.ModelResponseCommitted,
                    RuntimeAuditSensitivity.Sensitive,
                    new RuntimeModelResponseAuditPayload(stepId, output),
                    token,
                    stepId).ConfigureAwait(false);
                if (toolFreeViolation != null)
                {
                    throw new RuntimeAgentLoopFailure(RuntimeTerminationReason.FailClosed, toolFreeViolation);
                }

                if (ExceedsTokenBudget(session.ActiveTurn!.Progress.Usage, request.Budget))
                {
                    var error = new RuntimeError(
                        RuntimeErrorCategory.ResourceExhausted,
                        "token_budget_exhausted",
                        "The Turn exceeded its model token budget.");
                    session = ObserveOutstandingTools(session, error, cancelled: false);
                    throw new RuntimeAgentLoopFailure(RuntimeTerminationReason.Error, error);
                }

                if (output.StopReason == RuntimeModelStopReason.Cancelled)
                {
                    throw new RuntimeAgentLoopCancelled(session);
                }
                if (output.ToolCalls.Count == 0 && string.IsNullOrEmpty(output.Text))
                {
                    throw new RuntimeAgentLoopFailure(
                        RuntimeTerminationReason.FailClosed,
                        new RuntimeError(
                            RuntimeErrorCategory.ProviderProtocol,
                            "empty_model_response",
                            "The model completed without text or tool calls."));
                }
                if (output.ToolCalls.Count > 0)
                {
                    EnsureToolStopReason(output.StopReason);
                }

                await checkpointEmitter.SaveAsync(
                    RuntimeCheckpointKind.ModelCommitted,
                    session,
                    history,
                    finalText,
                    token).ConfigureAwait(false);

                if (output.ToolCalls.Count > 0)
                {
                    var execution = await ExecuteToolsAsync(
                        session,
                        request,
                        stepContext,
                        handle,
                        duplicateCounts,
                        token).ConfigureAwait(false);
                    session = execution.Session;
                    session = RuntimeStateReducer.TransitionStep(
                        session,
                        stepId,
                        RuntimeStepPhase.CommittingObservation);
                    session = RuntimeStateReducer.TransitionStep(
                        session,
                        stepId,
                        RuntimeStepPhase.Completed);
                    session = CommitHistoryBatch(
                        session,
                        history,
                        [
                            CreateAssistantMessage(output),
                            new RuntimeMessage(
                                RuntimeMessageRole.Tool,
                                execution.Results.Select(static result => (RuntimeItem)new RuntimeToolResultItem(result)).ToArray())
                        ]);
                    await PublishHistoryEventsAsync(history, request.ContextEventSink, contextEvents, token).ConfigureAwait(false);
                    for (var resultIndex = 0; resultIndex < execution.Results.Count; resultIndex++)
                    {
                        await audit.EmitAsync(
                            RuntimeAuditEventKind.ToolObservationCommitted,
                            RuntimeAuditSensitivity.Sensitive,
                            new RuntimeToolObservationAuditPayload(
                                stepId,
                                output.ToolCalls[resultIndex],
                                execution.Results[resultIndex]),
                            token,
                            stepId,
                            output.ToolCalls[resultIndex].InvocationId).ConfigureAwait(false);
                    }
                    var policyFailure = execution.Results
                        .Select(static result => result.Error)
                        .FirstOrDefault(IsTerminalPolicyFailure);
                    if (policyFailure != null)
                    {
                        throw new RuntimeAgentLoopFailure(RuntimeTerminationReason.FailClosed, policyFailure);
                    }
                    if (execution.FatalError != null &&
                        !IsFinalizableToolBudgetDenial(execution.FatalError, request, session, stepIndex))
                    {
                        throw new RuntimeAgentLoopFailure(RuntimeTerminationReason.Error, execution.FatalError);
                    }
                    if (stepIndex + 1 >= request.Budget.MaxSteps)
                    {
                        throw new RuntimeAgentLoopFailure(
                            RuntimeTerminationReason.MaxSteps,
                            new RuntimeError(
                                RuntimeErrorCategory.ResourceExhausted,
                                "step_budget_exhausted",
                                "The Turn ended after tool observations because no Step budget remained."));
                    }
                    if (request.ToolFinalization is { } finalization &&
                        session.ActiveTurn!.Progress.FinalizationReason == null)
                    {
                        var elapsed = _timeProvider.GetUtcNow() - session.ActiveTurn.Context.CreatedAt;
                        if (elapsed < TimeSpan.Zero)
                        {
                            elapsed = TimeSpan.Zero;
                        }
                        var reason = EvaluateToolFinalization(
                            finalization,
                            session.ActiveTurn.Progress.ToolCallCount,
                            elapsed,
                            nextStepIndex: stepIndex + 1,
                            request.Budget.MaxSteps);
                        if (reason is { } finalizationReason)
                        {
                            // The decision is persisted in reducer state (and the
                            // checkpoint below) so recovery never re-reads the clock.
                            session = CommitHistoryBatch(
                                session,
                                history,
                                [new RuntimeMessage(
                                    RuntimeMessageRole.User,
                                    [new RuntimeTextItem(finalization.Instruction)])]);
                            await PublishHistoryEventsAsync(history, request.ContextEventSink, contextEvents, token).ConfigureAwait(false);
                            session = RuntimeStateReducer.RecordToolFinalization(session, finalizationReason);
                            await audit.EmitAsync(
                                RuntimeAuditEventKind.ToolFinalizationTriggered,
                                RuntimeAuditSensitivity.Internal,
                                new RuntimeToolFinalizationAuditPayload(
                                    FinalizationReasonName(finalizationReason),
                                    session.ActiveTurn!.Progress.ToolCallCount,
                                    (long)elapsed.TotalMilliseconds,
                                    stepId),
                                token,
                                stepId).ConfigureAwait(false);
                        }
                    }
                    await checkpointEmitter.SaveAsync(
                        RuntimeCheckpointKind.ToolBatchCommitted,
                        session,
                        history,
                        finalText,
                        token).ConfigureAwait(false);
                    if (request.ToolCatalogSelector != null)
                    {
                        for (var resultIndex = 0; resultIndex < execution.Results.Count; resultIndex++)
                        {
                            request.ToolCatalogSelector.Observe(
                                output.ToolCalls[resultIndex],
                                execution.Results[resultIndex]);
                        }
                    }
                    continue;
                }

                session = RuntimeStateReducer.TransitionStep(
                    session,
                    stepId,
                    RuntimeStepPhase.Completed);
                session = CommitHistoryBatch(session, history, [CreateAssistantMessage(output)]);
                await PublishHistoryEventsAsync(history, request.ContextEventSink, contextEvents, token).ConfigureAwait(false);
                await checkpointEmitter.SaveAsync(
                    RuntimeCheckpointKind.StepCommitted,
                    session,
                    history,
                    finalText,
                    token).ConfigureAwait(false);
                var postStep = await ApplyPostStepDecisionAsync(
                    session,
                    history,
                    request,
                    handle,
                    contextEvents,
                    audit,
                    token).ConfigureAwait(false);
                session = postStep.Session;
                if (postStep.Complete)
                {
                    return await CompleteResultAsync(
                        session,
                        history,
                        finalText,
                        preparedContexts,
                        contextEvents,
                        audit,
                        checkpointEmitter).ConfigureAwait(false);
                }
                await checkpointEmitter.SaveAsync(
                    RuntimeCheckpointKind.ContinuationCommitted,
                    session,
                    history,
                    finalText,
                    token).ConfigureAwait(false);
            }

            throw new RuntimeAgentLoopFailure(
                RuntimeTerminationReason.MaxSteps,
                new RuntimeError(
                    RuntimeErrorCategory.ResourceExhausted,
                    "step_budget_exhausted",
                    "The Turn exhausted its Step budget."));
        }
        catch (RuntimeAgentLoopCancelled cancelled)
        {
            session = cancelled.Session ?? session;
            session = CancelTurn(session);
            return await CompleteResultAsync(session, history, finalText, preparedContexts, contextEvents, audit, checkpointEmitter)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            session = CancelTurn(session);
            return await CompleteResultAsync(session, history, finalText, preparedContexts, contextEvents, audit, checkpointEmitter)
                .ConfigureAwait(false);
        }
        catch (RuntimeCheckpointWriteFailure failure)
        {
            session = FailTurn(
                session,
                RuntimeTerminationReason.FailClosed,
                failure.Error);
            return await CompleteResultAsync(session, history, finalText, preparedContexts, contextEvents, audit, checkpointEmitter)
                .ConfigureAwait(false);
        }
        catch (RuntimeAuditWriteFailure failure)
        {
            session = FailTurn(
                session,
                RuntimeTerminationReason.FailClosed,
                failure.Error);
            return await CompleteResultAsync(session, history, finalText, preparedContexts, contextEvents, audit, checkpointEmitter)
                .ConfigureAwait(false);
        }
        catch (RuntimeAgentLoopFailure failure)
        {
            session = failure.Session ?? session;
            session = FailTurn(session, failure.TerminationReason, failure.Error);
            return await CompleteResultAsync(session, history, finalText, preparedContexts, contextEvents, audit, checkpointEmitter)
                .ConfigureAwait(false);
        }
    }

    private async Task<(RuntimeSessionState Session, RuntimeModelOutput Output)> SampleAsync(
        RuntimeSessionState session,
        RuntimeStepContext step,
        string runAttemptId,
        RuntimeRetryPolicy? retryPolicy,
        CancellationToken ct,
        bool repairEligible = false,
        int maxReactiveCompactions = 0,
        Func<int, RuntimeModelRequest, CancellationToken, Task<(RuntimeModelRequest Request, int EstimatedTokens)?>>? tryReactiveCompact = null)
    {
        // Only populated with a retry policy or reactive compaction, so legacy outputs are unchanged.
        List<RuntimeWarning>? retryWarnings = null;
        var activeRequest = step.ModelRequest;
        var currentEstimatedTokens = step.PreparedContext?.EstimatedTokens ?? 0;
        var reactiveCompactions = 0;
        while (true)
        {
            session = RuntimeStateReducer.RecordModelAttempt(session, step.StepId);
            var validator = new RuntimeModelStreamValidator();
            var items = new List<RuntimeItem>();
            var warnings = new List<RuntimeWarning>();
            var usage = RuntimeUsageTotals.Empty;
            try
            {
                // Attempt-aware clients receive the reducer's authoritative ordinal;
                // legacy clients keep the original call shape and no ordinal.
                var stream = _modelClient is IRuntimeModelAttemptClient attemptClient
                    ? attemptClient.StreamAsync(
                        activeRequest,
                        new RuntimeModelAttemptContext(
                            session.ActiveTurn!.Steps[^1].ModelAttempts,
                            runAttemptId),
                        ct)
                    : _modelClient.StreamAsync(activeRequest, ct);
                await foreach (var runtimeEvent in stream.ConfigureAwait(false))
                {
                    validator.Apply(runtimeEvent);
                    switch (runtimeEvent)
                    {
                        case RuntimeTextDeltaEvent text:
                            items.Add(new RuntimeTextItem(text.Text));
                            break;
                        case RuntimeReasoningDeltaEvent reasoning:
                            items.Add(new RuntimeReasoningItem(reasoning.Text, reasoning.ProtectedData));
                            break;
                        case RuntimeToolCallEvent toolCall:
                            items.Add(new RuntimeToolCallItem(toolCall.Call with
                            {
                                Arguments = toolCall.Call.Arguments.Clone()
                            }));
                            break;
                        case RuntimeUsageEvent usageEvent:
                            usage = AddUsage(usage, usageEvent.Usage);
                            break;
                        case RuntimeWarningEvent warning:
                            warnings.Add(warning.Warning);
                            break;
                    }
                }
                validator.Complete();
                var hasToolCalls = items.OfType<RuntimeToolCallItem>().Any();
                var hasText = items.OfType<RuntimeTextItem>().Any(static item => !string.IsNullOrEmpty(item.Text));
                if (retryPolicy is { RetryEmptyResponse: true } &&
                    validator.StopReason != RuntimeModelStopReason.Cancelled &&
                    !hasToolCalls &&
                    !hasText &&
                    session.ActiveTurn!.Steps[^1].ModelAttempts <= step.Budget.MaxModelRetries)
                {
                    var failedAttempt = session.ActiveTurn!.Steps[^1].ModelAttempts;
                    var delay = retryPolicy.ComputeDelay(failedAttempt);
                    (retryWarnings ??= []).Add(new RuntimeWarning(
                        "model_retry_empty_response",
                        $"Model attempt {failedAttempt} completed with empty output; " +
                        $"retrying after {(long)delay.TotalMilliseconds} ms."));
                    if (delay > TimeSpan.Zero)
                    {
                        try
                        {
                            await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw new RuntimeAgentLoopCancelled(session);
                        }
                    }
                    continue;
                }
                if (retryWarnings != null)
                {
                    warnings.InsertRange(0, retryWarnings);
                }
                return (session, new RuntimeModelOutput(
                    items,
                    usage,
                    warnings,
                    validator.StopReason ?? RuntimeModelStopReason.Unknown));
            }
            catch (RuntimeModelClientException ex) when (
                ex.Error.Retryable &&
                validator.EventCount == 0 &&
                session.ActiveTurn!.Steps[^1].ModelAttempts <= step.Budget.MaxModelRetries)
            {
                if (retryPolicy == null)
                {
                    continue;
                }
                var failedAttempt = session.ActiveTurn!.Steps[^1].ModelAttempts;
                var delay = retryPolicy.ComputeDelay(failedAttempt, ex.Error.RetryAfter);
                (retryWarnings ??= []).Add(new RuntimeWarning(
                    "model_retry",
                    $"Model attempt {failedAttempt} failed with {ex.Error.Code} ({ex.Error.Category}); " +
                    $"retrying after {(long)delay.TotalMilliseconds} ms."));
                if (delay > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw new RuntimeAgentLoopCancelled(session);
                    }
                }
                continue;
            }
            catch (RuntimeModelClientException ex) when (
                ex.Error.Category == RuntimeErrorCategory.ContextOverflow &&
                validator.EventCount == 0 &&
                reactiveCompactions < maxReactiveCompactions &&
                tryReactiveCompact != null &&
                session.ActiveTurn!.Steps[^1].ModelAttempts <= step.Budget.MaxModelRetries)
            {
                var compacted = await tryReactiveCompact(currentEstimatedTokens, activeRequest, ct).ConfigureAwait(false);
                if (compacted is not { } next)
                {
                    throw new RuntimeAgentLoopFailure(RuntimeTerminationReason.Error, ex.Error, session);
                }
                reactiveCompactions++;
                (retryWarnings ??= []).Add(new RuntimeWarning(
                    "reactive_context_compaction",
                    $"Provider rejected context size ({currentEstimatedTokens} estimated tokens); " +
                    $"compacted to {next.EstimatedTokens} estimated tokens and retried."));
                activeRequest = next.Request;
                currentEstimatedTokens = next.EstimatedTokens;
                continue;
            }
            catch (RuntimeModelStreamValidationException ex) when (
                repairEligible &&
                ex.Error.Code == RuntimeToolCallRepairCodes.TriggerInvalidToolCallIdentity &&
                !items.OfType<RuntimeToolCallItem>().Any())
            {
                throw new ToolCallRepairCandidate(
                    session, ex.Error, RuntimeTerminationReason.FailClosed, usage, retryWarnings ?? [], warnings);
            }
            catch (RuntimeModelStreamValidationException ex)
            {
                throw new RuntimeAgentLoopFailure(RuntimeTerminationReason.FailClosed, ex.Error, session);
            }
            catch (RuntimeModelClientException ex) when (
                repairEligible &&
                ex.Error.Code == RuntimeToolCallRepairCodes.TriggerMalformedToolCall &&
                !items.OfType<RuntimeToolCallItem>().Any())
            {
                throw new ToolCallRepairCandidate(
                    session, ex.Error, RuntimeTerminationReason.Error, usage, retryWarnings ?? [], warnings);
            }
            catch (RuntimeModelClientException ex)
            {
                throw new RuntimeAgentLoopFailure(RuntimeTerminationReason.Error, ex.Error, session);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new RuntimeAgentLoopCancelled(session);
            }
            catch (Exception ex)
            {
                throw new RuntimeAgentLoopFailure(
                    RuntimeTerminationReason.Error,
                    new RuntimeError(
                        RuntimeErrorCategory.ProviderTransport,
                        "model_stream_failed",
                        ex.Message,
                        Retryable: false),
                    session);
            }
        }
    }

    /// <summary>
    /// Q6 bounded repair. The reservation is recorded in Turn progress, audited and
    /// durably checkpointed before the repair request is sent, so a recovery never
    /// re-opens the quota. A failed, rejected or cancelled repair ends the Turn; it
    /// is never retried and never repeats the original sampling.
    /// </summary>
    private async Task<(RuntimeSessionState Session, RuntimeModelOutput Output)> RepairToolCallAsync(
        ToolCallRepairCandidate candidate,
        RuntimeAgentLoopRequest request,
        RuntimeStepContext step,
        IReadOnlyList<RuntimeToolDescriptor> stepTools,
        RuntimeContextOptions contextOptions,
        RuntimeHistory history,
        string finalText,
        RuntimeAuditEmitter audit,
        RuntimeCheckpointEmitter checkpointEmitter,
        CancellationToken ct)
    {
        var policy = request.ToolCallRepair!;
        var session = candidate.Session;
        var stepId = step.StepId;
        var progress = session.ActiveTurn!.Progress;
        if (progress.ToolCallRepair?.Contains(stepId) == true ||
            progress.ToolCallRepairCount + progress.ContinuationCount >= policy.MaxPerTurn)
        {
            // Already reserved (including before a crash) or the shared quota is spent.
            throw new RuntimeAgentLoopFailure(candidate.TerminationReason, candidate.Error, session);
        }
        var repairRequest = RuntimeToolCallRepair.BuildRequest(step.ModelRequest, stepTools, policy);
        var estimated = RuntimeToolCallRepair.Estimate(repairRequest);
        if (estimated > contextOptions.MaxContextTokens)
        {
            throw new RuntimeAgentLoopFailure(
                RuntimeTerminationReason.FailClosed,
                new RuntimeError(
                    RuntimeErrorCategory.ContextOverflow,
                    RuntimeToolCallRepairCodes.ContextBudgetExceededErrorCode,
                    $"The tool-call repair request needs {estimated} estimated tokens, above the {contextOptions.MaxContextTokens} token context budget."),
                session);
        }

        session = RuntimeStateReducer.RecordToolCallRepairReservation(session, stepId, policy.MaxPerTurn);
        var reservationIndex = session.ActiveTurn!.Progress.ToolCallRepairCount;
        var trigger = candidate.Error.Code;
        await audit.EmitAsync(
            RuntimeAuditEventKind.ToolCallRepairAttempted,
            RuntimeAuditSensitivity.Sensitive,
            new RuntimeToolCallRepairAuditPayload(
                stepId,
                RuntimeToolCallRepairCodes.PhaseReservation,
                trigger,
                reservationIndex,
                policy.MaxPerTurn)
            {
                RepairRequest = repairRequest
            },
            ct,
            stepId).ConfigureAwait(false);
        // Durable before the request: a recovery from this StepPrepared sees the reservation.
        await checkpointEmitter.SaveAsync(
            RuntimeCheckpointKind.StepPrepared,
            session,
            history,
            finalText,
            ct).ConfigureAwait(false);

        var text = new System.Text.StringBuilder();
        var repairUsage = RuntimeUsageTotals.Empty;
        var repairWarnings = new List<RuntimeWarning>();
        var returnedToolCall = false;
        RuntimeError? requestError = null;
        try
        {
            var validator = new RuntimeModelStreamValidator();
            await foreach (var runtimeEvent in _modelClient.StreamAsync(repairRequest, ct).ConfigureAwait(false))
            {
                validator.Apply(runtimeEvent);
                switch (runtimeEvent)
                {
                    case RuntimeTextDeltaEvent delta:
                        text.Append(delta.Text);
                        break;
                    case RuntimeToolCallEvent:
                        returnedToolCall = true;
                        break;
                    case RuntimeUsageEvent usageEvent:
                        repairUsage = AddUsage(repairUsage, usageEvent.Usage);
                        break;
                    case RuntimeWarningEvent warning:
                        repairWarnings.Add(warning.Warning);
                        break;
                }
            }
            validator.Complete();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryEmitRepairOutcomeAsync(
                audit,
                new RuntimeToolCallRepairAuditPayload(
                    stepId,
                    RuntimeToolCallRepairCodes.PhaseOutcome,
                    trigger,
                    reservationIndex,
                    policy.MaxPerTurn)
                {
                    Outcome = RuntimeToolCallRepairCodes.OutcomeRequestCancelled
                },
                stepId).ConfigureAwait(false);
            throw new RuntimeAgentLoopCancelled(session);
        }
        catch (RuntimeModelClientException ex)
        {
            requestError = ex.Error;
        }
        catch (RuntimeModelStreamValidationException ex)
        {
            requestError = ex.Error;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            requestError = new RuntimeError(
                RuntimeErrorCategory.ProviderTransport,
                "model_stream_failed",
                ex.Message,
                Retryable: false);
        }

        if (requestError != null)
        {
            await audit.EmitAsync(
                RuntimeAuditEventKind.ToolCallRepairAttempted,
                RuntimeAuditSensitivity.Sensitive,
                new RuntimeToolCallRepairAuditPayload(
                    stepId,
                    RuntimeToolCallRepairCodes.PhaseOutcome,
                    trigger,
                    reservationIndex,
                    policy.MaxPerTurn)
                {
                    Outcome = RuntimeToolCallRepairCodes.OutcomeRequestFailed,
                    ErrorCode = requestError.Code,
                    Usage = repairUsage
                },
                ct,
                stepId).ConfigureAwait(false);
            throw new RuntimeAgentLoopFailure(
                RuntimeTerminationReason.Error,
                requestError with { Retryable = false },
                session);
        }

        var responseText = text.ToString();
        var parsed = returnedToolCall
            ? RepairParseResult.Rejected(RuntimeToolCallRepairCodes.OutcomeInvalidShape)
            : RuntimeToolCallRepair.Parse(responseText, stepTools, stepId);
        await audit.EmitAsync(
            RuntimeAuditEventKind.ToolCallRepairAttempted,
            RuntimeAuditSensitivity.Sensitive,
            new RuntimeToolCallRepairAuditPayload(
                stepId,
                RuntimeToolCallRepairCodes.PhaseOutcome,
                trigger,
                reservationIndex,
                policy.MaxPerTurn)
            {
                Outcome = parsed.Outcome,
                ResponseText = responseText,
                ResponseSha256 = parsed.ResponseSha256 ?? RuntimeToolCallRepair.TextDigest(responseText),
                RecoveredToolName = parsed.Call?.Name,
                ArgumentsSha256 = parsed.ArgumentsSha256,
                Usage = repairUsage,
                ErrorCode = parsed.Success ? null : RuntimeToolCallRepairCodes.RejectedErrorCode
            },
            ct,
            stepId).ConfigureAwait(false);
        if (!parsed.Success)
        {
            throw new RuntimeAgentLoopFailure(
                RuntimeTerminationReason.FailClosed,
                new RuntimeError(
                    RuntimeErrorCategory.ProviderProtocol,
                    RuntimeToolCallRepairCodes.RejectedErrorCode,
                    $"The tool-call repair response was rejected ({parsed.Outcome}) after {trigger}."),
                session);
        }

        var usage = candidate.Usage;
        usage = new RuntimeUsageTotals(
            checked(usage.InputTokens + repairUsage.InputTokens),
            checked(usage.OutputTokens + repairUsage.OutputTokens),
            checked(usage.TotalTokens + repairUsage.TotalTokens),
            MergeAdditional(usage.Additional, repairUsage.Additional));
        var warnings = candidate.RetryWarnings
            .Concat(candidate.Warnings)
            .Concat(repairWarnings)
            .Append(new RuntimeWarning(
                "tool_call_repaired",
                $"Recovered from {trigger} with one tool-free repair request ({parsed.Outcome})."))
            .ToArray();
        RuntimeModelOutput output = parsed.Call is { } call
            ? new RuntimeModelOutput(
                [new RuntimeToolCallItem(call)],
                usage,
                warnings,
                RuntimeModelStopReason.ToolCall)
            : new RuntimeModelOutput(
                [new RuntimeTextItem(responseText)],
                usage,
                warnings,
                RuntimeModelStopReason.EndTurn);
        return (session, output);
    }

    private static async ValueTask TryEmitRepairOutcomeAsync(
        RuntimeAuditEmitter audit,
        RuntimeToolCallRepairAuditPayload payload,
        RuntimeStepId stepId)
    {
        try
        {
            await audit.EmitAsync(
                RuntimeAuditEventKind.ToolCallRepairAttempted,
                RuntimeAuditSensitivity.Sensitive,
                payload,
                CancellationToken.None,
                stepId).ConfigureAwait(false);
        }
        catch (RuntimeAuditWriteFailure)
        {
            // Cancellation remains authoritative; the reservation already recorded the attempt.
        }
    }

    private static IReadOnlyDictionary<string, long> MergeAdditional(
        IReadOnlyDictionary<string, long> left,
        IReadOnlyDictionary<string, long> right)
    {
        var merged = new Dictionary<string, long>(left, StringComparer.Ordinal);
        foreach (var pair in right)
        {
            merged[pair.Key] = checked(merged.GetValueOrDefault(pair.Key) + pair.Value);
        }
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, long>(merged);
    }

    private static async Task<ToolBatchExecution> ExecuteToolsAsync(
        RuntimeSessionState session,
        RuntimeAgentLoopRequest request,
        RuntimeStepContext step,
        RuntimeTurnHandle? handle,
        Dictionary<string, int>? duplicateCounts,
        CancellationToken ct)
    {
        if (request.ToolPipeline != null)
        {
            return await ExecuteToolsWithPipelineAsync(
                session,
                request,
                step,
                handle,
                duplicateCounts,
                ct).ConfigureAwait(false);
        }

        var results = new List<RuntimeToolResult>();
        RuntimeError? fatalError = null;
        var descriptors = step.ModelRequest.Tools.ToDictionary(
            static descriptor => descriptor.CanonicalName,
            StringComparer.OrdinalIgnoreCase);
        foreach (var invocation in session.ActiveTurn!.Steps[^1].ToolInvocations ?? [])
        {
            ct.ThrowIfCancellationRequested();
            var call = invocation.Call;
            if (!descriptors.TryGetValue(call.Name, out var descriptor))
            {
                var result = FailureResult(
                    call,
                    RuntimeErrorCategory.UnknownTool,
                    "unknown_tool",
                    $"Tool '{call.Name}' was not exposed in the Step snapshot.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Denied,
                    result);
                results.Add(result);
                continue;
            }
            if (session.ActiveTurn!.Progress.ToolCallCount >= request.Budget.MaxToolCalls)
            {
                var result = FailureResult(
                    call,
                    RuntimeErrorCategory.ResourceExhausted,
                    "tool_call_budget_exhausted",
                    "The Turn exhausted its tool-call budget.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Denied,
                    result);
                results.Add(result);
                fatalError ??= result.Error;
                continue;
            }

            int? duplicateCallCount = null;
            if (duplicateCounts != null && request.DuplicateToolCallPolicy is { } dupPolicy)
            {
                var dupKey = DuplicateCallKey(
                    descriptor.CanonicalName,
                    RuntimeToolArgumentNormalizer.ComputeCanonicalDigest(call.Arguments));
                var nextCount = duplicateCounts.GetValueOrDefault(dupKey) + 1;
                duplicateCounts[dupKey] = nextCount;
                if (nextCount >= dupPolicy.BlockAfterCount)
                {
                    var blocked = DuplicateBlockedResult(call, nextCount - 1);
                    session = RuntimeStateReducer.TransitionTool(
                        session,
                        step.StepId,
                        call.InvocationId,
                        RuntimeToolInvocationStatus.Denied,
                        blocked);
                    results.Add(blocked);
                    continue;
                }
                if (nextCount >= dupPolicy.WarnAfterCount)
                {
                    duplicateCallCount = nextCount;
                }
            }

            var executionContext = new RuntimeToolExecutionContext(
                request.SessionId,
                request.TurnId,
                step.StepId,
                step.Policy,
                step.Environment,
                step.Budget);
            RuntimeToolAuthorizationDecision authorization;
            try
            {
                authorization = request.ToolAuthorization == null
                    ? RuntimeToolAuthorizationDecision.Allow()
                    : await request.ToolAuthorization
                        .AuthorizeAsync(descriptor, call, executionContext, ct)
                        .ConfigureAwait(false);
                authorization ??= RuntimeToolAuthorizationDecision.Deny(
                    "Tool authorization returned no decision.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                var cancelled = FailureResult(
                    call,
                    RuntimeErrorCategory.Cancelled,
                    "tool_authorization_cancelled",
                    "Tool authorization was cancelled.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Cancelled,
                    cancelled);
                throw new RuntimeAgentLoopCancelled(session);
            }
            catch (Exception ex)
            {
                authorization = RuntimeToolAuthorizationDecision.Deny(ex.Message);
                fatalError ??= new RuntimeError(
                    RuntimeErrorCategory.PolicyDenied,
                    "tool_authorization_failed",
                    ex.Message);
            }

            if (authorization.Kind == RuntimeToolAuthorizationKind.Deny)
            {
                var denied = FailureResult(
                    call,
                    RuntimeErrorCategory.PolicyDenied,
                    "tool_denied",
                    authorization.Reason ?? "Tool execution was denied.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Denied,
                    denied);
                results.Add(denied);
                continue;
            }
            if (authorization.Kind is not (RuntimeToolAuthorizationKind.Allow or RuntimeToolAuthorizationKind.RequireApproval))
            {
                var invalid = FailureResult(
                    call,
                    RuntimeErrorCategory.PolicyDenied,
                    "invalid_tool_authorization_decision",
                    "Tool authorization returned an unknown decision.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Denied,
                    invalid);
                results.Add(invalid);
                fatalError ??= invalid.Error;
                continue;
            }
            if (authorization.Kind == RuntimeToolAuthorizationKind.RequireApproval)
            {
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.AwaitingApproval);
                if (handle == null)
                {
                    var unavailable = FailureResult(
                        call,
                        RuntimeErrorCategory.ApprovalDeclined,
                        "approval_handle_unavailable",
                        "Tool approval was required but no provisional Turn handle was supplied.");
                    session = RuntimeStateReducer.TransitionTool(
                        session,
                        step.StepId,
                        call.InvocationId,
                        RuntimeToolInvocationStatus.Denied,
                        unavailable);
                    results.Add(unavailable);
                    fatalError ??= unavailable.Error;
                    continue;
                }

                bool approved;
                try
                {
                    approved = await handle.WaitForApprovalAsync(call.InvocationId, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    var cancelled = FailureResult(
                        call,
                        RuntimeErrorCategory.Cancelled,
                        "approval_cancelled",
                        "Tool approval was cancelled.");
                    session = RuntimeStateReducer.TransitionTool(
                        session,
                        step.StepId,
                        call.InvocationId,
                        RuntimeToolInvocationStatus.Cancelled,
                        cancelled);
                    throw new RuntimeAgentLoopCancelled(session);
                }
                if (!approved)
                {
                    var declined = FailureResult(
                        call,
                        RuntimeErrorCategory.ApprovalDeclined,
                        "approval_declined",
                        "Tool approval was declined.");
                    session = RuntimeStateReducer.TransitionTool(
                        session,
                        step.StepId,
                        call.InvocationId,
                        RuntimeToolInvocationStatus.Denied,
                        declined);
                    results.Add(declined);
                    continue;
                }
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Approved);
            }

            session = RuntimeStateReducer.TransitionTool(
                session,
                step.StepId,
                call.InvocationId,
                RuntimeToolInvocationStatus.Executing);
            RuntimeToolResult toolResult;
            try
            {
                toolResult = await request.ToolExecutor!
                    .ExecuteAsync(descriptor, call, executionContext, ct)
                    .ConfigureAwait(false);
                if (toolResult == null)
                {
                    toolResult = FailureResult(
                        call,
                        RuntimeErrorCategory.ToolFailed,
                        "null_tool_result",
                        "The tool returned no observation.");
                }
                else if (toolResult.InvocationId != call.InvocationId)
                {
                    toolResult = FailureResult(
                        call,
                        RuntimeErrorCategory.ToolFailed,
                        "tool_result_identity_mismatch",
                        "The tool returned an observation for another invocation.");
                }
                else if (!toolResult.Success && toolResult.Error == null)
                {
                    toolResult = FailureResult(
                        call,
                        RuntimeErrorCategory.ToolFailed,
                        "tool_failed_without_error",
                        "The tool returned an unsuccessful observation without a typed error.");
                }
                else if (toolResult.Success && toolResult.Error != null)
                {
                    toolResult = FailureResult(
                        call,
                        RuntimeErrorCategory.ToolFailed,
                        "tool_success_with_error",
                        "The tool returned a successful observation with a typed error.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                var cancelled = FailureResult(
                    call,
                    RuntimeErrorCategory.Cancelled,
                    "tool_execution_cancelled",
                    "Tool execution was cancelled.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Cancelled,
                    cancelled);
                throw new RuntimeAgentLoopCancelled(session);
            }
            catch (Exception ex)
            {
                toolResult = FailureResult(
                    call,
                    RuntimeErrorCategory.ToolFailed,
                    "tool_execution_failed",
                    ex.Message);
            }

            if (duplicateCallCount is { } dupOrdinal && toolResult.Success && request.DuplicateToolCallPolicy is { } activeDupPolicy)
            {
                toolResult = AppendDuplicateToolWarning(toolResult, dupOrdinal, activeDupPolicy.BlockAfterCount);
            }

            session = RuntimeStateReducer.TransitionTool(
                session,
                step.StepId,
                call.InvocationId,
                toolResult.Success
                    ? RuntimeToolInvocationStatus.Succeeded
                    : RuntimeToolInvocationStatus.Failed,
                toolResult);
            results.Add(toolResult);
        }

        return new ToolBatchExecution(session, results, fatalError);
    }

    private static async Task<ToolBatchExecution> ExecuteToolsWithPipelineAsync(
        RuntimeSessionState session,
        RuntimeAgentLoopRequest request,
        RuntimeStepContext step,
        RuntimeTurnHandle? handle,
        Dictionary<string, int>? duplicateCounts,
        CancellationToken ct)
    {
        var invocations = session.ActiveTurn!.Steps[^1].ToolInvocations ?? [];
        var results = new RuntimeToolResult?[invocations.Count];
        var prepared = new List<(int Index, RuntimePreparedToolInvocation Invocation)>();
        var warnedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        RuntimeError? fatalError = null;
        var exposedTools = step.ModelRequest.Tools.ToDictionary(
            static descriptor => descriptor.CanonicalName,
            StringComparer.OrdinalIgnoreCase);
        var executionContext = new RuntimeToolExecutionContext(
            request.SessionId,
            request.TurnId,
            step.StepId,
            step.Policy,
            step.Environment,
            step.Budget);

        for (var index = 0; index < invocations.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var call = invocations[index].Call;
            if (!exposedTools.ContainsKey(call.Name))
            {
                var unknown = FailureResult(
                    call,
                    RuntimeErrorCategory.UnknownTool,
                    "tool_not_exposed_in_context",
                    $"Tool '{call.Name}' was not exposed in the prepared Step context.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Denied,
                    unknown);
                results[index] = unknown;
                continue;
            }
            // Each admitted call already entered Executing below, which counted it in ToolCallCount.
            if (session.ActiveTurn!.Progress.ToolCallCount >= request.Budget.MaxToolCalls)
            {
                var exhausted = FailureResult(
                    call,
                    RuntimeErrorCategory.ResourceExhausted,
                    "tool_call_budget_exhausted",
                    "The Turn exhausted its tool-call budget.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Denied,
                    exhausted);
                results[index] = exhausted;
                fatalError ??= exhausted.Error;
                continue;
            }

            RuntimePreparedToolInvocation plan;
            try
            {
                plan = await request.ToolPipeline!
                    .PrepareAsync(call, executionContext, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                var cancelled = FailureResult(
                    call,
                    RuntimeErrorCategory.Cancelled,
                    "tool_preparation_cancelled",
                    "Tool preparation was cancelled.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Cancelled,
                    cancelled);
                throw new RuntimeAgentLoopCancelled(session);
            }
            catch (Exception ex)
            {
                plan = new RuntimePreparedToolInvocation(
                    RuntimeToolPreparationKind.Denied,
                    call,
                    null,
                    null,
                    FailureResult(
                        call,
                        RuntimeErrorCategory.RuntimeInvariantViolation,
                        "tool_preparation_failed",
                        ex.Message));
                fatalError ??= plan.Observation!.Error;
            }

            if (plan.Kind == RuntimeToolPreparationKind.Denied || plan.Plan == null || plan.Tool == null)
            {
                var denied = plan.Observation ?? FailureResult(
                    call,
                    RuntimeErrorCategory.RuntimeInvariantViolation,
                    "invalid_tool_preparation",
                    "The tool pipeline returned an invalid preparation result.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Denied,
                    denied);
                results[index] = denied;
                continue;
            }

            if (duplicateCounts != null && request.DuplicateToolCallPolicy is { } dupPolicy)
            {
                var dupKey = DuplicateCallKey(plan.Plan.ToolCanonicalName, plan.Plan.NormalizedArgumentsDigest);
                var nextCount = duplicateCounts.GetValueOrDefault(dupKey) + 1;
                duplicateCounts[dupKey] = nextCount;
                if (nextCount >= dupPolicy.BlockAfterCount)
                {
                    var blocked = DuplicateBlockedResult(call, nextCount - 1);
                    session = RuntimeStateReducer.TransitionTool(
                        session,
                        step.StepId,
                        call.InvocationId,
                        RuntimeToolInvocationStatus.Denied,
                        blocked);
                    results[index] = blocked;
                    continue;
                }
                if (nextCount >= dupPolicy.WarnAfterCount)
                {
                    warnedCounts[call.InvocationId.Value] = nextCount;
                }
            }

            if (plan.RequiresApproval)
            {
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.AwaitingApproval);
                if (request.ToolApproval == null)
                {
                    var unavailable = FailureResult(
                        call,
                        RuntimeErrorCategory.ApprovalDeclined,
                        "bound_approval_unavailable",
                        "Tool approval was required but no plan-bound approval provider was supplied.");
                    session = RuntimeStateReducer.TransitionTool(
                        session,
                        step.StepId,
                        call.InvocationId,
                        RuntimeToolInvocationStatus.Denied,
                        unavailable);
                    results[index] = unavailable;
                    continue;
                }

                RuntimeToolApprovalDecision approval;
                try
                {
                    approval = await request.ToolApproval
                        .DecideAsync(plan.Plan, call, executionContext with { Plan = plan.Plan }, ct)
                        .ConfigureAwait(false) ?? RuntimeToolApprovalDecision.Decline(
                            "The plan-bound approval provider returned no decision.");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    var cancelled = FailureResult(
                        call,
                        RuntimeErrorCategory.Cancelled,
                        "approval_cancelled",
                        "Tool approval was cancelled.");
                    session = RuntimeStateReducer.TransitionTool(
                        session,
                        step.StepId,
                        call.InvocationId,
                        RuntimeToolInvocationStatus.Cancelled,
                        cancelled);
                    throw new RuntimeAgentLoopCancelled(session);
                }
                if (!approval.Approved)
                {
                    var declined = FailureResult(
                        call,
                        RuntimeErrorCategory.ApprovalDeclined,
                        "approval_declined",
                        approval.Reason ?? "Tool approval was declined.");
                    session = RuntimeStateReducer.TransitionTool(
                        session,
                        step.StepId,
                        call.InvocationId,
                        RuntimeToolInvocationStatus.Denied,
                        declined);
                    results[index] = declined;
                    continue;
                }
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    call.InvocationId,
                    RuntimeToolInvocationStatus.Approved);
            }

            session = RuntimeStateReducer.TransitionTool(
                session,
                step.StepId,
                call.InvocationId,
                RuntimeToolInvocationStatus.Executing);
            prepared.Add((index, plan));
        }

        try
        {
            var scheduler = new RuntimeToolScheduler();
            var executed = await scheduler.ExecuteAsync(
                prepared.Select(item => new RuntimeScheduledToolInvocation(
                    item.Invocation.Plan!.Concurrency,
                    token => request.ToolPipeline!.ExecuteAsync(item.Invocation, executionContext, token),
                    $"session:{request.SessionId.Value}:tool:{item.Invocation.Plan.ToolCanonicalName}",
                    item.Invocation.Plan.WorkspaceIdentity))
                    .ToArray(),
                ct).ConfigureAwait(false);
            for (var preparedIndex = 0; preparedIndex < prepared.Count; preparedIndex++)
            {
                var (resultIndex, plan) = prepared[preparedIndex];
                var result = ValidateToolResult(plan.Call, executed[preparedIndex]);
                if (result.Success &&
                    warnedCounts.TryGetValue(plan.Call.InvocationId.Value, out var dupOrdinal) &&
                    request.DuplicateToolCallPolicy is { } activeDupPolicy)
                {
                    result = AppendDuplicateToolWarning(result, dupOrdinal, activeDupPolicy.BlockAfterCount);
                }
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    plan.Call.InvocationId,
                    result.Success
                        ? RuntimeToolInvocationStatus.Succeeded
                        : RuntimeToolInvocationStatus.Failed,
                    result);
                results[resultIndex] = result;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            foreach (var (_, plan) in prepared)
            {
                var current = session.ActiveTurn!.Steps[^1].ToolInvocations!
                    .Single(item => item.Call.InvocationId == plan.Call.InvocationId);
                if (current.Status != RuntimeToolInvocationStatus.Executing)
                {
                    continue;
                }
                var cancelled = FailureResult(
                    plan.Call,
                    RuntimeErrorCategory.Cancelled,
                    "tool_execution_cancelled",
                    "Tool execution was cancelled.");
                session = RuntimeStateReducer.TransitionTool(
                    session,
                    step.StepId,
                    plan.Call.InvocationId,
                    RuntimeToolInvocationStatus.Cancelled,
                    cancelled);
            }
            throw new RuntimeAgentLoopCancelled(session);
        }

        return new ToolBatchExecution(
            session,
            Array.AsReadOnly(results.Select((result, index) => result ?? FailureResult(
                    invocations[index].Call,
                    RuntimeErrorCategory.RuntimeInvariantViolation,
                    "missing_tool_observation",
                    "The tool pipeline did not produce an observation."))
                .ToArray()),
            fatalError);
    }

    private static RuntimeToolResult ValidateToolResult(RuntimeToolCall call, RuntimeToolResult? result)
    {
        if (result == null)
        {
            return FailureResult(call, RuntimeErrorCategory.ToolFailed, "null_tool_result", "The tool returned no observation.");
        }
        if (result.InvocationId != call.InvocationId)
        {
            return FailureResult(call, RuntimeErrorCategory.ToolFailed, "tool_result_identity_mismatch", "The tool returned an observation for another invocation.");
        }
        if (!result.Success && result.Error == null)
        {
            return FailureResult(call, RuntimeErrorCategory.ToolFailed, "tool_failed_without_error", "The tool returned an unsuccessful observation without a typed error.");
        }
        if (result.Success && result.Error != null)
        {
            return FailureResult(call, RuntimeErrorCategory.ToolFailed, "tool_success_with_error", "The tool returned a successful observation with a typed error.");
        }
        return result;
    }

    private static async ValueTask<RuntimeTerminationDecision> DecideTerminationAsync(
        RuntimeSessionState session,
        IReadOnlyList<RuntimeMessage> history,
        RuntimeAgentLoopRequest request,
        RuntimeTurnHandle? handle,
        bool canContinue,
        CancellationToken ct)
    {
        var turn = session.ActiveTurn!;
        var step = turn.Steps[^1];
        var stopReason = step.Output!.StopReason;
        if (stopReason == RuntimeModelStopReason.Error)
        {
            return RuntimeTerminationDecision.FailClosed(new RuntimeError(
                RuntimeErrorCategory.ProviderProtocol,
                "provider_reported_error",
                "The provider completed the stream with an error stop reason."));
        }
        if (stopReason == RuntimeModelStopReason.ContentFilter)
        {
            return RuntimeTerminationDecision.FailClosed(new RuntimeError(
                RuntimeErrorCategory.ProviderProtocol,
                "content_filtered",
                "The provider stopped because content was filtered."));
        }
        if (stopReason == RuntimeModelStopReason.ToolCall)
        {
            return RuntimeTerminationDecision.FailClosed(new RuntimeError(
                RuntimeErrorCategory.ProviderProtocol,
                "tool_stop_without_tool_call",
                "The provider reported a tool-call stop without a structured tool call."));
        }
        if (!turn.Progress.RequiredToolSatisfied && !string.IsNullOrWhiteSpace(turn.Progress.RequiredToolName))
        {
            return RuntimeTerminationDecision.RequireTool(
                turn.Progress.RequiredToolName,
                $"You must call the required tool '{turn.Progress.RequiredToolName}' before completing.");
        }
        if (handle?.HasPendingSteering == true)
        {
            return RuntimeTerminationDecision.Continue("Apply the pending host steering message before completing.");
        }
        if (stopReason == RuntimeModelStopReason.MaxOutputTokens)
        {
            return RuntimeTerminationDecision.Continue("Continue the previous response without repeating completed content.");
        }
        if (request.TerminationPolicy == null)
        {
            return RuntimeTerminationDecision.Accept();
        }
        try
        {
            return await request.TerminationPolicy.DecideAsync(
                new RuntimeTerminationContext(session, step, history, canContinue),
                ct).ConfigureAwait(false) ?? RuntimeTerminationDecision.FailClosed(new RuntimeError(
                    RuntimeErrorCategory.RuntimeInvariantViolation,
                    "null_termination_decision",
                    "The termination policy returned no decision."));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return RuntimeTerminationDecision.FailClosed(new RuntimeError(
                RuntimeErrorCategory.RuntimeInvariantViolation,
                "termination_policy_failed",
                ex.Message));
        }
    }

    private static async ValueTask<PostStepDecision> ApplyPostStepDecisionAsync(
        RuntimeSessionState session,
        RuntimeHistory history,
        RuntimeAgentLoopRequest request,
        RuntimeTurnHandle? handle,
        ICollection<RuntimeContextEvent> contextEvents,
        RuntimeAuditEmitter audit,
        CancellationToken ct)
    {
        var step = session.ActiveTurn?.Steps.LastOrDefault() ??
            throw new RuntimeAgentLoopFailure(
                RuntimeTerminationReason.FailClosed,
                new RuntimeError(
                    RuntimeErrorCategory.RuntimeInvariantViolation,
                    "resume_step_missing",
                    "A committed Step is required before applying the termination decision."));
        if (step.Phase != RuntimeStepPhase.Completed || step.Output == null)
        {
            throw new RuntimeAgentLoopFailure(
                RuntimeTerminationReason.FailClosed,
                new RuntimeError(
                    RuntimeErrorCategory.RuntimeInvariantViolation,
                    "resume_step_not_committed",
                    "The post-Step decision requires a completed Step with committed output."));
        }
        var canContinue = step.Context.Index + 1 < request.Budget.MaxSteps &&
            session.ActiveTurn!.Progress.ContinuationCount < request.Budget.MaxContinuations;
        var decision = await DecideTerminationAsync(
            session,
            history.ToMessages(),
            request,
            handle,
            canContinue,
            ct).ConfigureAwait(false);
        if (decision.Kind == RuntimeTerminationDecisionKind.ContinueWithoutTools &&
            request.ToolCallRepair is { } repairPolicy &&
            session.ActiveTurn!.Progress.ToolCallRepairCount + session.ActiveTurn.Progress.ContinuationCount >=
            repairPolicy.MaxPerTurn)
        {
            // JSON-repair continuations share the Q6 repair budget.
            canContinue = false;
        }
        switch (decision.Kind)
        {
            case RuntimeTerminationDecisionKind.Accept:
                return new PostStepDecision(
                    RuntimeStateReducer.FinishTurn(
                        session,
                        RuntimeTurnStatus.Completed,
                        RuntimeTerminationReason.Completed),
                    Complete: true);
            case RuntimeTerminationDecisionKind.FailClosed:
                throw new RuntimeAgentLoopFailure(
                    RuntimeTerminationReason.FailClosed,
                    decision.Error ?? new RuntimeError(
                        RuntimeErrorCategory.RuntimeInvariantViolation,
                        "termination_policy_failed_closed",
                        "The termination policy failed closed."));
            case RuntimeTerminationDecisionKind.Continue:
            case RuntimeTerminationDecisionKind.ContinueWithoutTools:
            case RuntimeTerminationDecisionKind.RequireTool:
                if (!canContinue)
                {
                    var reason = decision.Kind == RuntimeTerminationDecisionKind.RequireTool
                        ? RuntimeTerminationReason.RequiredToolMissing
                        : RuntimeTerminationReason.MaxSteps;
                    throw new RuntimeAgentLoopFailure(
                        reason,
                        new RuntimeError(
                            RuntimeErrorCategory.ResourceExhausted,
                            "continuation_budget_exhausted",
                            "The runtime could not honor the requested semantic continuation."));
                }
                if (decision.Kind == RuntimeTerminationDecisionKind.RequireTool)
                {
                    EnsureRequiredToolAvailable(decision.RequiredToolName, request.Tools);
                }
                if (!string.IsNullOrWhiteSpace(decision.Feedback))
                {
                    session = CommitHistoryBatch(
                        session,
                        history,
                        [new RuntimeMessage(
                            RuntimeMessageRole.User,
                            [new RuntimeTextItem(decision.Feedback)])]);
                    await PublishHistoryEventsAsync(
                        history,
                        request.ContextEventSink,
                        contextEvents,
                        ct).ConfigureAwait(false);
                }
                var withoutTools = decision.Kind == RuntimeTerminationDecisionKind.ContinueWithoutTools;
                session = RuntimeStateReducer.RecordContinuation(
                    session,
                    decision.Kind == RuntimeTerminationDecisionKind.RequireTool
                        ? decision.RequiredToolName
                        : null,
                    withoutTools);
                if (withoutTools)
                {
                    await audit.EmitAsync(
                        RuntimeAuditEventKind.TerminationDecided,
                        RuntimeAuditSensitivity.Sensitive,
                        new RuntimeTerminationDecisionAuditPayload(
                            step.Context.StepId,
                            "continue_without_tools",
                            decision.Feedback),
                        ct,
                        step.Context.StepId).ConfigureAwait(false);
                }
                return new PostStepDecision(session, Complete: false);
            default:
                throw new RuntimeAgentLoopFailure(
                    RuntimeTerminationReason.FailClosed,
                    new RuntimeError(
                        RuntimeErrorCategory.RuntimeInvariantViolation,
                        "unknown_termination_decision",
                        "The termination policy returned an unknown decision."));
        }
    }

    internal static RuntimeToolFinalizationReason? EvaluateToolFinalization(
        RuntimeToolFinalizationPolicy policy,
        int toolCallCount,
        TimeSpan elapsed,
        int nextStepIndex,
        int maxSteps)
    {
        if (policy.AfterToolCalls is { } afterToolCalls && toolCallCount >= afterToolCalls)
        {
            return RuntimeToolFinalizationReason.ToolCallBudget;
        }
        if (policy.Deadline is { } deadline && elapsed >= deadline * policy.DeadlineFraction)
        {
            return RuntimeToolFinalizationReason.Deadline;
        }
        if (policy.ReserveFinalStep && nextStepIndex == maxSteps - 1)
        {
            return RuntimeToolFinalizationReason.StepReserve;
        }
        return null;
    }

    private static string FinalizationReasonName(RuntimeToolFinalizationReason reason)
        => reason switch
        {
            RuntimeToolFinalizationReason.ToolCallBudget => "tool_call_budget",
            RuntimeToolFinalizationReason.Deadline => "deadline",
            RuntimeToolFinalizationReason.StepReserve => "step_reserve",
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };

    /// <summary>
    /// A Step that exposes no tools never executes tool calls. They are either
    /// dropped (keeping the text answer, with a warning) or rejected, per policy.
    /// The returned error, if any, fails the Turn after the output is committed.
    /// </summary>
    /// <summary>
    /// Some providers number tool calls per response ("name:0"), so an id can
    /// repeat in a later Step or even within one response. The Runtime pairs
    /// calls with results by id for the whole Turn, so a repeated id gets a new,
    /// unique one before the output is committed; the model later sees the call
    /// and its result under that id.
    /// </summary>
    private static RuntimeModelOutput EnsureUniqueInvocationIds(
        RuntimeModelOutput output,
        HashSet<string> usedInvocationIds,
        int stepIndex)
    {
        List<string>? reassigned = null;
        var items = new RuntimeItem[output.Items.Count];
        for (var index = 0; index < items.Length; index++)
        {
            var item = output.Items[index];
            items[index] = item;
            if (item is not RuntimeToolCallItem toolCall ||
                string.IsNullOrWhiteSpace(toolCall.Call.InvocationId.Value) ||
                usedInvocationIds.Add(toolCall.Call.InvocationId.Value))
            {
                continue;
            }
            var original = toolCall.Call.InvocationId.Value;
            var candidate = $"{original}_s{stepIndex}";
            for (var suffix = 2; !usedInvocationIds.Add(candidate); suffix++)
            {
                candidate = $"{original}_s{stepIndex}_{suffix}";
            }
            items[index] = toolCall with
            {
                Call = toolCall.Call with { InvocationId = new RuntimeInvocationId(candidate) }
            };
            (reassigned ??= []).Add($"{original} -> {candidate}");
        }
        if (reassigned == null)
        {
            return output;
        }
        return output with
        {
            Items = Array.AsReadOnly(items),
            Warnings = Array.AsReadOnly(output.Warnings.Append(new RuntimeWarning(
                "tool_call_id_reassigned",
                "The model reused tool call id(s) from this Turn; they were given unique ids: " +
                string.Join(", ", reassigned))).ToArray())
        };
    }

    private static (RuntimeModelOutput Output, RuntimeError? Violation) ApplyToolFreeStepToolCallHandling(
        RuntimeModelOutput output,
        RuntimeToolFinalizationPolicy? policy,
        bool finalization)
    {
        var calls = output.ToolCalls;
        if (calls.Count == 0 || output.StopReason == RuntimeModelStopReason.Cancelled)
        {
            return (output, null);
        }
        var prefix = finalization ? "finalization" : "tool_free_step";
        var handling = policy?.ToolCallHandling ?? RuntimeFinalizationToolCallHandling.IgnoreAndUseText;
        if (handling == RuntimeFinalizationToolCallHandling.FailClosed)
        {
            return (output, new RuntimeError(
                RuntimeErrorCategory.ProviderProtocol,
                $"{prefix}_tool_calls_rejected",
                $"The model requested {calls.Count} tool call(s) on a Step that exposes no tools."));
        }
        var filtered = output with
        {
            Items = Array.AsReadOnly(output.Items.Where(static item => item is not RuntimeToolCallItem).ToArray()),
            Warnings = Array.AsReadOnly(output.Warnings.Append(new RuntimeWarning(
                $"{prefix}_tool_calls_ignored",
                $"Ignored {calls.Count} tool call(s) ({string.Join(", ", calls.Select(static call => call.Name).Distinct(StringComparer.Ordinal))}) on a Step that exposes no tools.")).ToArray()),
            StopReason = output.StopReason == RuntimeModelStopReason.ToolCall
                ? RuntimeModelStopReason.EndTurn
                : output.StopReason
        };
        if (string.IsNullOrEmpty(filtered.Text))
        {
            return (output, new RuntimeError(
                RuntimeErrorCategory.ProviderProtocol,
                $"{prefix}_empty",
                "The model answered a tool-free Step with tool calls only and no text."));
        }
        return (filtered, null);
    }

    private static RuntimeSessionState ObserveOutstandingTools(
        RuntimeSessionState session,
        RuntimeError error,
        bool cancelled)
    {
        var turn = session.ActiveTurn;
        var step = turn?.Steps.LastOrDefault();
        if (step?.ToolInvocations == null)
        {
            return session;
        }
        foreach (var invocation in step.ToolInvocations.Where(static invocation =>
                     invocation.Status is not (RuntimeToolInvocationStatus.Denied or
                         RuntimeToolInvocationStatus.Succeeded or
                         RuntimeToolInvocationStatus.Failed or
                         RuntimeToolInvocationStatus.Cancelled)))
        {
            var result = new RuntimeToolResult(
                invocation.Call.InvocationId,
                null,
                false,
                error);
            var target = cancelled
                ? RuntimeToolInvocationStatus.Cancelled
                : invocation.Status == RuntimeToolInvocationStatus.Executing
                    ? RuntimeToolInvocationStatus.Failed
                    : RuntimeToolInvocationStatus.Denied;
            session = RuntimeStateReducer.TransitionTool(
                session,
                step.Context.StepId,
                invocation.Call.InvocationId,
                target,
                result);
        }
        return session;
    }

    private static RuntimeSessionState CancelTurn(RuntimeSessionState session)
    {
        var error = new RuntimeError(
            RuntimeErrorCategory.Cancelled,
            "turn_cancelled",
            "The Turn was cancelled.");
        session = ObserveOutstandingTools(session, error, cancelled: true);
        var step = session.ActiveTurn?.Steps.LastOrDefault();
        if (step != null && step.Phase is not (RuntimeStepPhase.Completed or RuntimeStepPhase.Failed or RuntimeStepPhase.Cancelled))
        {
            session = RuntimeStateReducer.TransitionStep(
                session,
                step.Context.StepId,
                RuntimeStepPhase.Cancelled);
        }
        return RuntimeStateReducer.FinishTurn(
            session,
            RuntimeTurnStatus.Cancelled,
            RuntimeTerminationReason.Cancelled);
    }

    private static RuntimeSessionState FailTurn(
        RuntimeSessionState session,
        RuntimeTerminationReason reason,
        RuntimeError error)
    {
        session = ObserveOutstandingTools(session, error, cancelled: false);
        var step = session.ActiveTurn?.Steps.LastOrDefault();
        if (step != null && step.Phase is not (RuntimeStepPhase.Completed or RuntimeStepPhase.Failed or RuntimeStepPhase.Cancelled))
        {
            session = RuntimeStateReducer.TransitionStep(
                session,
                step.Context.StepId,
                RuntimeStepPhase.Failed,
                error);
        }
        return RuntimeStateReducer.FinishTurn(session, RuntimeTurnStatus.Failed, reason, error);
    }

    private static RuntimeAgentLoopResult CreateResult(
        RuntimeSessionState session,
        RuntimeHistory history,
        string finalText,
        IReadOnlyList<PreparedRuntimeContext> preparedContexts,
        IReadOnlyList<RuntimeContextEvent> contextEvents,
        RuntimeAuditEmitter audit,
        RuntimeCheckpointEmitter checkpoints)
    {
        var historySnapshot = history.Snapshot();
        return new RuntimeAgentLoopResult(
            session,
            session.TerminalTurns[^1],
            historySnapshot.Messages.Select(static entry => entry.Message).ToArray(),
            finalText)
        {
            PreparedContexts = Array.AsReadOnly(preparedContexts.ToArray()),
            ContextEvents = Array.AsReadOnly(contextEvents.ToArray()),
            AuditEvents = audit.Events,
            AuditWarnings = audit.Warnings,
            CheckpointWarnings = checkpoints.Warnings,
            HistoryBlobs = historySnapshot.Blobs,
            Attempt = checkpoints.Attempt
        };
    }

    private static async Task<RuntimeAgentLoopResult> CompleteResultAsync(
        RuntimeSessionState session,
        RuntimeHistory history,
        string finalText,
        IReadOnlyList<PreparedRuntimeContext> preparedContexts,
        IReadOnlyList<RuntimeContextEvent> contextEvents,
        RuntimeAuditEmitter audit,
        RuntimeCheckpointEmitter checkpoints)
    {
        var result = CreateResult(session, history, finalText, preparedContexts, contextEvents, audit, checkpoints);
        try
        {
            await checkpoints.SaveAsync(
                RuntimeCheckpointKind.Terminal,
                session,
                history,
                finalText,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (RuntimeCheckpointWriteFailure failure)
        {
            session = ReplaceTerminalFailure(session, failure.Error);
            result = CreateResult(session, history, finalText, preparedContexts, contextEvents, audit, checkpoints);
        }
        try
        {
            await audit.EmitAsync(
                RuntimeAuditEventKind.TurnTerminal,
                RuntimeAuditSensitivity.Sensitive,
                new RuntimeTurnTerminalAuditPayload(
                    result.Status,
                    result.TerminationReason,
                    result.Error,
                    result.FinalText,
                    result.Usage,
                    result.Turn.Steps.Count,
                    result.Turn.Progress.ToolCallCount,
                    result.Turn.Progress.ContinuationCount,
                    result.Session.HistoryVersion,
                    result.History),
                CancellationToken.None).ConfigureAwait(false);
            return CreateResult(session, history, finalText, preparedContexts, contextEvents, audit, checkpoints);
        }
        catch (RuntimeAuditWriteFailure failure)
        {
            session = ReplaceTerminalFailure(session, failure.Error);
            await checkpoints.TrySaveTerminalBestEffortAsync(
                session,
                history,
                finalText).ConfigureAwait(false);
            return CreateResult(session, history, finalText, preparedContexts, contextEvents, audit, checkpoints);
        }
    }

    private static RuntimeSessionState ReplaceTerminalFailure(
        RuntimeSessionState session,
        RuntimeError error)
    {
        var terminal = session.TerminalTurns[^1] with
        {
            Status = RuntimeTurnStatus.Failed,
            TerminationReason = RuntimeTerminationReason.FailClosed,
            Error = error
        };
        var turns = session.TerminalTurns.ToArray();
        turns[^1] = terminal;
        return session with { TerminalTurns = Array.AsReadOnly(turns) };
    }

    private static RuntimeSessionState CommitHistoryBatch(
        RuntimeSessionState session,
        RuntimeHistory history,
        IReadOnlyList<RuntimeMessage> messages)
    {
        var historyVersion = history.AppendBatch(messages);
        session = RuntimeStateReducer.AdvanceHistory(session);
        if (session.HistoryVersion != historyVersion)
        {
            throw new InvalidOperationException("RuntimeHistory and reducer historyVersion diverged.");
        }
        return session;
    }

    private static async ValueTask PublishHistoryEventsAsync(
        RuntimeHistory history,
        IRuntimeContextEventSink? sink,
        ICollection<RuntimeContextEvent> collected,
        CancellationToken ct)
    {
        foreach (var runtimeEvent in history.DrainEvents())
        {
            collected.Add(runtimeEvent);
            if (sink != null)
            {
                await sink.OnEventAsync(runtimeEvent, ct).ConfigureAwait(false);
            }
        }
    }

    private static IReadOnlyList<RuntimeToolDescriptor> ValidateSelectedTools(
        IReadOnlyList<RuntimeToolDescriptor> selected,
        IReadOnlyList<RuntimeToolDescriptor> frozenCatalog)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var catalog = frozenCatalog.ToDictionary(
            static descriptor => descriptor.CanonicalName,
            StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var snapshot = new List<RuntimeToolDescriptor>(selected.Count);
        foreach (var descriptor in selected)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (!names.Add(descriptor.CanonicalName) ||
                !catalog.TryGetValue(descriptor.CanonicalName, out var registered) ||
                !string.Equals(descriptor.Version, registered.Version, StringComparison.Ordinal) ||
                !JsonElement.DeepEquals(descriptor.InputSchema, registered.InputSchema))
            {
                throw new InvalidOperationException(
                    $"Tool catalog selector returned an unknown, duplicate, or mutated descriptor '{descriptor.CanonicalName}'.");
            }
            snapshot.Add(descriptor with { InputSchema = descriptor.InputSchema.Clone() });
        }
        return Array.AsReadOnly(snapshot.ToArray());
    }

    private static RuntimeMessage CreateAssistantMessage(RuntimeModelOutput output)
        => new(RuntimeMessageRole.Assistant, output.Items.Select(SnapshotItem).ToArray());

    private static RuntimeMessage SnapshotMessage(RuntimeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message with { Items = message.Items.Select(SnapshotItem).ToArray() };
    }

    private static RuntimeItem SnapshotItem(RuntimeItem item)
        => item switch
        {
            RuntimeTextItem text => text,
            RuntimeReasoningItem reasoning => reasoning,
            RuntimeToolCallItem toolCall => toolCall with
            {
                Call = toolCall.Call with { Arguments = toolCall.Call.Arguments.Clone() }
            },
            RuntimeToolResultItem toolResult => toolResult with
            {
                Result = toolResult.Result with { Artifacts = toolResult.Result.Artifacts?.ToArray() }
            },
            RuntimeArtifactItem artifact => artifact,
            _ => throw new ArgumentException(
                $"Unsupported Runtime item type '{item.GetType().FullName}'.",
                nameof(item))
        };

    /// <summary>
    /// The largest ratio, over the Steps taken, of the input tokens the provider reported to the tokens the estimator expected for that
    /// Step's context; one when nothing is known or the provider counts no more than the estimate. Read from the Step states, so a resumed
    /// run has it too.
    /// </summary>
    private static double ResolveEstimateScale(IReadOnlyList<RuntimeStepState> steps)
    {
        var scale = 1.0;
        foreach (var step in steps)
        {
            var estimated = step.Context.PreparedContext?.EstimatedTokens ?? 0;
            var reported = step.Output?.Usage.InputTokens ?? 0;
            if (estimated > 0 && reported > 0)
            {
                scale = Math.Max(scale, (double)reported / estimated);
            }
        }

        return Math.Min(scale, RuntimeContextManager.MaxEstimateScale);
    }

    private static RuntimeUsageTotals AddUsage(RuntimeUsageTotals current, RuntimeUsage added)
    {
        var additional = new Dictionary<string, long>(current.Additional, StringComparer.Ordinal);
        if (added.Additional != null)
        {
            foreach (var pair in added.Additional)
            {
                additional[pair.Key] = checked(additional.GetValueOrDefault(pair.Key) + pair.Value);
            }
        }
        return new RuntimeUsageTotals(
            checked(current.InputTokens + added.InputTokens.GetValueOrDefault()),
            checked(current.OutputTokens + added.OutputTokens.GetValueOrDefault()),
            checked(current.TotalTokens + added.TotalTokens.GetValueOrDefault()),
            additional);
    }

    // With opt-in finalization, the accounted denial at the hard cap hands over to the
    // tool-free final Step that EvaluateToolFinalization triggers right after; any other
    // fatal error, a missing threshold or no remaining Step keeps the original failure.
    private static bool IsFinalizableToolBudgetDenial(
        RuntimeError error,
        RuntimeAgentLoopRequest request,
        RuntimeSessionState session,
        int stepIndex)
        => error.Category == RuntimeErrorCategory.ResourceExhausted &&
           error.Code == "tool_call_budget_exhausted" &&
           request.ToolFinalization?.AfterToolCalls is { } afterToolCalls &&
           session.ActiveTurn!.Progress.FinalizationReason == null &&
           session.ActiveTurn.Progress.ToolCallCount >= afterToolCalls &&
           session.ActiveTurn.Progress.ToolCallCount >= request.Budget.MaxToolCalls &&
           stepIndex + 1 < request.Budget.MaxSteps;

    private static bool IsTerminalPolicyFailure(RuntimeError? error)
        => error is
        {
            Retryable: false,
            Category: RuntimeErrorCategory.ApprovalDeclined or
                      RuntimeErrorCategory.ApprovalTimeout
        };

    private static Dictionary<string, int> SeedDuplicateToolCallCounts(IReadOnlyList<RuntimeMessage> messages)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var callItem in message.Items.OfType<RuntimeToolCallItem>())
            {
                var key = DuplicateCallKey(
                    callItem.Call.Name,
                    RuntimeToolArgumentNormalizer.ComputeCanonicalDigest(callItem.Call.Arguments));
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
        return counts;
    }

    private static string DuplicateCallKey(string toolName, string canonicalArgumentsDigest)
        => $"{toolName.Trim().ToLowerInvariant()}\n{canonicalArgumentsDigest}";

    private static RuntimeToolResult DuplicateBlockedResult(RuntimeToolCall call, int priorCount)
        => FailureResult(
            call,
            RuntimeErrorCategory.PolicyDenied,
            "duplicate_tool_call_blocked",
            $"Duplicate tool call '{call.Name}' blocked after {priorCount} identical invocation(s).",
            text: $"[loop guard] Tool '{call.Name}' was already called {priorCount} time(s) with identical arguments. Do not repeat the same call; use existing observations, change arguments, or produce your final answer.");

    private static RuntimeToolResult AppendDuplicateToolWarning(
        RuntimeToolResult result,
        int occurrenceCount,
        int blockAfterCount)
    {
        var warning = $"\n[loop guard warning: identical tool call repeated ({occurrenceCount}/{blockAfterCount}); avoid repeating the same arguments.]";
        return result with { Text = string.Concat(result.Text ?? string.Empty, warning) };
    }

    private static RuntimeToolResult FailureResult(
        RuntimeToolCall call,
        RuntimeErrorCategory category,
        string code,
        string message,
        string? text = null)
        => new(
            call.InvocationId,
            text,
            false,
            new RuntimeError(category, code, message),
            Details: new RuntimeToolResultDetails(category switch
            {
                RuntimeErrorCategory.Cancelled => RuntimeToolOutcome.Cancelled,
                RuntimeErrorCategory.SandboxTimeout => RuntimeToolOutcome.TimedOut,
                RuntimeErrorCategory.ToolFailed or RuntimeErrorCategory.UncertainSideEffect => RuntimeToolOutcome.Failed,
                _ => RuntimeToolOutcome.Denied
            }));

    private static bool ExceedsTokenBudget(RuntimeUsageTotals usage, RuntimeBudgetSnapshot budget)
        => budget.MaxInputTokens.HasValue && usage.InputTokens > budget.MaxInputTokens.Value ||
           budget.MaxOutputTokens.HasValue && usage.OutputTokens > budget.MaxOutputTokens.Value;

    private static void EnsureToolStopReason(RuntimeModelStopReason stopReason)
    {
        if (stopReason is RuntimeModelStopReason.Cancelled or
            RuntimeModelStopReason.Error or
            RuntimeModelStopReason.ContentFilter or
            RuntimeModelStopReason.MaxOutputTokens)
        {
            throw new RuntimeAgentLoopFailure(
                RuntimeTerminationReason.FailClosed,
                new RuntimeError(
                    RuntimeErrorCategory.ProviderProtocol,
                    "unsafe_tool_stop_reason",
                    $"Tool calls cannot execute after provider stop reason '{stopReason}'."));
        }
    }

    private static void EnsureRequiredToolAvailable(
        string? requiredToolName,
        IReadOnlyList<RuntimeToolDescriptor> tools)
    {
        if (string.IsNullOrWhiteSpace(requiredToolName) ||
            !tools.Any(tool => string.Equals(
                tool.CanonicalName,
                requiredToolName,
                StringComparison.OrdinalIgnoreCase)))
        {
            throw new RuntimeAgentLoopFailure(
                RuntimeTerminationReason.RequiredToolMissing,
                new RuntimeError(
                    RuntimeErrorCategory.UnknownTool,
                    "required_tool_unavailable",
                    "The termination policy required a tool that is not exposed in the Step snapshot."));
        }
    }

    private static void ValidateRequest(RuntimeAgentLoopRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId.Value);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TurnId.Value);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Objective);
        ArgumentNullException.ThrowIfNull(request.InitialMessages);
        ArgumentNullException.ThrowIfNull(request.Tools);
        ArgumentNullException.ThrowIfNull(request.ModelParameters);
        ArgumentNullException.ThrowIfNull(request.Policy);
        ArgumentNullException.ThrowIfNull(request.Environment);
        ArgumentNullException.ThrowIfNull(request.Budget);
        RuntimeResponseFormats.Validate(request.ModelParameters, nameof(request));
        request.ToolFinalization?.Validate();
        request.ModelRetryPolicy?.Validate();
        request.DuplicateToolCallPolicy?.Validate();
        request.ToolCallRepair?.Validate();
        if (request.ToolCallRepair != null && request.Tools.Count > 0 && request.Budget.MaxSteps < 2)
        {
            // A recovered tool call consumes its Step; one more model Step must remain to answer.
            throw new ArgumentException(
                "Tool-call repair requires a Step budget of at least two so a model Step remains after a recovered call.",
                nameof(request));
        }
        if (request.HistoryVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request.HistoryVersion));
        }
        if (request.CheckpointSink != null &&
            (string.IsNullOrWhiteSpace(request.RecoveryCompatibilityId) ||
             !string.Equals(
                 request.RecoveryCompatibilityId,
                 request.RecoveryCompatibilityId.Trim(),
                 StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                "Durable checkpointing requires a non-empty, normalized host RecoveryCompatibilityId.",
                nameof(request));
        }
        if (request.CheckpointSink != null &&
            request.CheckpointFailureMode != RuntimeCheckpointFailureMode.FailClosed)
        {
            throw new ArgumentException(
                "Durable H1 recovery requires fail-closed checkpoint writes.",
                nameof(request));
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in request.Tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.CanonicalName);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Version);
            if (!names.Add(tool.CanonicalName))
            {
                throw new ArgumentException(
                    $"Duplicate tool canonical name '{tool.CanonicalName}'.",
                    nameof(request));
            }
        }
        if (request.Tools.Count > 0 && request.ToolExecutor == null && request.ToolPipeline == null)
        {
            throw new ArgumentException(
                "A tool executor is required when tools are exposed to the model.",
                nameof(request));
        }
        if (request.ToolPipeline != null)
        {
            var pipelineTools = request.ToolPipeline.Descriptors.ToDictionary(
                static descriptor => descriptor.CanonicalName,
                StringComparer.OrdinalIgnoreCase);
            foreach (var descriptor in request.Tools)
            {
                if (!pipelineTools.TryGetValue(descriptor.CanonicalName, out var pipelineDescriptor) ||
                    !string.Equals(descriptor.Version, pipelineDescriptor.Version, StringComparison.Ordinal) ||
                    !JsonElement.DeepEquals(descriptor.InputSchema, pipelineDescriptor.InputSchema))
                {
                    throw new ArgumentException(
                        $"Step tool '{descriptor.CanonicalName}' does not match the execution pipeline catalog.",
                        nameof(request));
                }
            }
            if (pipelineTools.Count != request.Tools.Count)
            {
                throw new ArgumentException(
                    "The model-visible tool catalog must exactly match the execution pipeline catalog.",
                    nameof(request));
            }
        }
        if (!string.IsNullOrWhiteSpace(request.ModelParameters.RequiredToolName))
        {
            var requiredToolName = request.ModelParameters.RequiredToolName.Trim();
            if (!request.Tools.Any(tool => string.Equals(
                    tool.CanonicalName,
                    requiredToolName,
                    StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException(
                    $"Required tool '{requiredToolName}' is not exposed by the request.",
                    nameof(request));
            }
        }
    }

    private static void ValidateResumeRequest(
        RuntimeAgentLoopRequest request,
        RuntimeCheckpointDocument checkpoint,
        RuntimeRunAttempt attempt)
    {
        RuntimeJsonCheckpointStore.ValidateDocument(checkpoint);
        if (request.CheckpointSink == null)
        {
            throw new RuntimeResumeException(new RuntimeError(
                RuntimeErrorCategory.RuntimeInvariantViolation,
                "resume_checkpoint_sink_required",
                "A resumed attempt requires a checkpoint sink."));
        }
        if (request.ToolCatalogSelector != null)
        {
            throw new RuntimeResumeException(new RuntimeError(
                RuntimeErrorCategory.RuntimeInvariantViolation,
                "resume_dynamic_tool_catalog_unsupported",
                "H1 cannot resume a mutable dynamic tool catalog because its activation state is not durable."));
        }
        if (checkpoint.Disposition == RuntimeCheckpointDisposition.Terminal ||
            checkpoint.Kind == RuntimeCheckpointKind.Terminal)
        {
            throw new RuntimeResumeException(new RuntimeError(
                RuntimeErrorCategory.RuntimeInvariantViolation,
                "checkpoint_already_terminal",
                "A terminal checkpoint cannot be resumed."));
        }
        if (checkpoint.Disposition == RuntimeCheckpointDisposition.NeedsReconciliation)
        {
            throw new RuntimeResumeException(new RuntimeError(
                RuntimeErrorCategory.UncertainSideEffect,
                "checkpoint_needs_reconciliation",
                checkpoint.ReconciliationReason ??
                "The checkpoint contains tool calls with an uncertain execution outcome."));
        }
        var fingerprint = RuntimeCheckpointFingerprint.Compute(
            RuntimeCheckpointRequestSnapshot.Capture(request));
        if (!string.Equals(fingerprint, checkpoint.RequestFingerprint, StringComparison.Ordinal))
        {
            throw new RuntimeResumeException(new RuntimeError(
                RuntimeErrorCategory.RuntimeInvariantViolation,
                "checkpoint_request_mismatch",
                "The recovery request does not match the frozen checkpoint request."));
        }
        if (request.ContextManager?.Options.TruncationPolicy is { } truncationPolicy &&
            truncationPolicy != RuntimeContextTruncationPolicy.Allow &&
            checkpoint.HistoryNormalizationEvents == null)
        {
            throw new RuntimeResumeException(new RuntimeError(
                RuntimeErrorCategory.SchemaIncompatible,
                "checkpoint_context_history_missing",
                "A fail-closed context policy requires durable history normalization evidence."));
        }
        if (attempt.AttemptId == checkpoint.Attempt.AttemptId ||
            attempt.ParentAttemptId != checkpoint.Attempt.AttemptId ||
            attempt.RootAttemptId != checkpoint.Attempt.RootAttemptId ||
            attempt.Ordinal != checkpoint.Attempt.Ordinal + 1)
        {
            throw new RuntimeResumeException(new RuntimeError(
                RuntimeErrorCategory.RuntimeInvariantViolation,
                "checkpoint_attempt_lineage_invalid",
                "The recovery attempt does not extend the checkpoint attempt lineage."));
        }
    }

    private static (RuntimeSessionState Session, RuntimeCheckpointKind Kind) PrepareResumeState(
        RuntimeSessionState session,
        RuntimeHistory history,
        RuntimeCheckpointDocument checkpoint)
    {
        var turn = session.ActiveTurn ??
            throw new RuntimeResumeException(new RuntimeError(
                RuntimeErrorCategory.TraceCorrupt,
                "checkpoint_active_turn_missing",
                "A resumable checkpoint must contain one active Turn."));
        switch (checkpoint.Kind)
        {
            case RuntimeCheckpointKind.TurnStarted:
            case RuntimeCheckpointKind.ToolBatchCommitted:
            case RuntimeCheckpointKind.ContinuationCommitted:
                return (session, checkpoint.Kind);
            case RuntimeCheckpointKind.StepPrepared:
            {
                var step = turn.Steps.LastOrDefault();
                if (step == null || step.Phase is not (RuntimeStepPhase.Preparing or RuntimeStepPhase.Sampling))
                {
                    throw ResumeCorrupt(
                        "checkpoint_prepared_step_invalid",
                        "A StepPrepared checkpoint must contain one incomplete preparing or sampling Step.");
                }
                var remaining = Array.AsReadOnly(turn.Steps.Take(turn.Steps.Count - 1).ToArray());
                return (session with { ActiveTurn = turn with { Steps = remaining } }, checkpoint.Kind);
            }
            case RuntimeCheckpointKind.ModelCommitted:
            {
                var step = turn.Steps.LastOrDefault();
                if (step?.Output == null || step.Phase != RuntimeStepPhase.CommittingObservation ||
                    step.Output.ToolCalls.Count != 0)
                {
                    throw ResumeCorrupt(
                        "checkpoint_model_boundary_invalid",
                        "A resumable ModelCommitted checkpoint must contain a text-only committed model output.");
                }
                if (ExceedsTokenBudget(turn.Progress.Usage, checkpoint.Request.Budget) ||
                    step.Output.StopReason == RuntimeModelStopReason.Cancelled ||
                    string.IsNullOrEmpty(step.Output.Text))
                {
                    throw ResumeCorrupt(
                        "checkpoint_model_output_invalid",
                        "The committed model output is cancelled, empty, or exceeds the frozen token budget.");
                }
                session = RuntimeStateReducer.TransitionStep(
                    session,
                    step.Context.StepId,
                    RuntimeStepPhase.Completed);
                session = CommitHistoryBatch(session, history, [CreateAssistantMessage(step.Output)]);
                return (session, RuntimeCheckpointKind.StepCommitted);
            }
            case RuntimeCheckpointKind.StepCommitted:
                if (turn.Steps.LastOrDefault()?.Phase != RuntimeStepPhase.Completed)
                {
                    throw ResumeCorrupt(
                        "checkpoint_committed_step_invalid",
                        "A StepCommitted checkpoint must contain a completed Step.");
                }
                return (session, checkpoint.Kind);
            case RuntimeCheckpointKind.Terminal:
                throw new RuntimeResumeException(new RuntimeError(
                    RuntimeErrorCategory.RuntimeInvariantViolation,
                    "checkpoint_already_terminal",
                    "A terminal checkpoint cannot be resumed."));
            default:
                throw ResumeCorrupt(
                    "checkpoint_kind_invalid",
                    "The checkpoint kind is not supported.");
        }
    }

    private static RuntimeResumeException ResumeCorrupt(string code, string message)
        => new(new RuntimeError(RuntimeErrorCategory.TraceCorrupt, code, message));

    private static RuntimeAgentLoopRequest SnapshotRequest(RuntimeAgentLoopRequest request)
        => request with
        {
            InitialMessages = Array.AsReadOnly(
                request.InitialMessages.Select(SnapshotMessage).ToArray()),
            Tools = Array.AsReadOnly(request.Tools
                .Select(static tool => tool with { InputSchema = tool.InputSchema.Clone() })
                .ToArray()),
            ModelParameters = request.ModelParameters.ResponseFormat is { } responseFormat
                ? request.ModelParameters with { ResponseFormat = RuntimeResponseFormats.Snapshot(responseFormat) }
                : request.ModelParameters
        };

    private sealed record ToolBatchExecution(
        RuntimeSessionState Session,
        IReadOnlyList<RuntimeToolResult> Results,
        RuntimeError? FatalError);

    private sealed record PostStepDecision(RuntimeSessionState Session, bool Complete);

    private sealed class RuntimeCheckpointEmitter(
        IRuntimeCheckpointSink? sink,
        RuntimeCheckpointFailureMode failureMode,
        RuntimeAgentLoopRequest request,
        RuntimeRunAttempt attempt,
        TimeProvider timeProvider)
    {
        private readonly List<RuntimeWarning> _warnings = [];
        private long _sequence;

        public RuntimeRunAttempt Attempt => attempt;

        public IReadOnlyList<RuntimeWarning> Warnings => Array.AsReadOnly(_warnings.ToArray());

        public async ValueTask SaveAsync(
            RuntimeCheckpointKind kind,
            RuntimeSessionState session,
            RuntimeHistory history,
            string finalText,
            CancellationToken ct)
        {
            if (sink == null)
            {
                return;
            }
            var historySnapshot = history.Snapshot();
            var checkpoint = RuntimeCheckpointDocument.Capture(
                Interlocked.Increment(ref _sequence),
                attempt,
                kind,
                request,
                session,
                historySnapshot,
                finalText,
                timeProvider.GetUtcNow());
            try
            {
                await sink.SaveAsync(checkpoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var error = new RuntimeError(
                    RuntimeErrorCategory.TraceCorrupt,
                    "checkpoint_write_failed",
                    $"The H1 checkpoint could not be durably committed: {ex.Message}");
                if (failureMode == RuntimeCheckpointFailureMode.FailClosed)
                {
                    throw new RuntimeCheckpointWriteFailure(error, ex);
                }
                _warnings.Add(new RuntimeWarning(error.Code, error.Message));
            }
        }

        public async ValueTask TrySaveTerminalBestEffortAsync(
            RuntimeSessionState session,
            RuntimeHistory history,
            string finalText)
        {
            if (sink == null)
            {
                return;
            }
            try
            {
                var historySnapshot = history.Snapshot();
                var checkpoint = RuntimeCheckpointDocument.Capture(
                    Interlocked.Increment(ref _sequence),
                    attempt,
                    RuntimeCheckpointKind.Terminal,
                    request,
                    session,
                    historySnapshot,
                    finalText,
                    timeProvider.GetUtcNow());
                await sink.SaveAsync(checkpoint, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The primary terminal/audit error remains authoritative.
            }
        }
    }

    private sealed class RuntimeCheckpointWriteFailure(RuntimeError error, Exception innerException)
        : Exception(error.Message, innerException)
    {
        public RuntimeError Error { get; } = error;
    }

    private sealed class RuntimeAuditEmitter(
        IRuntimeAuditSink? sink,
        RuntimeAuditFailureMode failureMode,
        RuntimeSessionId sessionId,
        RuntimeTurnId turnId,
        TimeProvider timeProvider,
        int schemaVersion)
    {
        private readonly List<RuntimeAuditEnvelope> _events = [];
        private readonly List<RuntimeWarning> _warnings = [];
        private RuntimeAuditEventId? _previous;
        private long _sequence;
        private bool _eventLimitReported;

        public IReadOnlyList<RuntimeAuditEnvelope> Events => Array.AsReadOnly(_events.ToArray());

        public IReadOnlyList<RuntimeWarning> Warnings => Array.AsReadOnly(_warnings.ToArray());

        public async ValueTask EmitAsync(
            RuntimeAuditEventKind kind,
            RuntimeAuditSensitivity sensitivity,
            RuntimeAuditPayload payload,
            CancellationToken ct,
            RuntimeStepId? stepId = null,
            RuntimeInvocationId? invocationId = null)
        {
            if (sink == null)
            {
                return;
            }
            if (_events.Count >= RuntimeAuditSchema.MaxEventsPerTurn)
            {
                var error = new RuntimeError(
                    RuntimeErrorCategory.ResourceExhausted,
                    "audit_event_budget_exhausted",
                    $"The C6 audit exceeded the {RuntimeAuditSchema.MaxEventsPerTurn} event memory quota.");
                if (failureMode == RuntimeAuditFailureMode.FailClosed)
                {
                    throw new RuntimeAuditWriteFailure(error, new InvalidDataException(error.Message));
                }
                if (!_eventLimitReported)
                {
                    _warnings.Add(new RuntimeWarning(error.Code, error.Message));
                    _eventLimitReported = true;
                }
                return;
            }
            var sequence = checked(++_sequence);
            var eventId = new RuntimeAuditEventId($"{turnId.Value}:audit:{sequence}");
            var envelope = new RuntimeAuditEnvelope(
                schemaVersion,
                sequence,
                eventId,
                timeProvider.GetUtcNow(),
                kind,
                sessionId,
                turnId,
                stepId,
                invocationId,
                _previous,
                turnId.Value,
                sensitivity,
                payload);
            _events.Add(envelope);
            _previous = eventId;
            try
            {
                await sink.OnEventAsync(envelope, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var error = new RuntimeError(
                    RuntimeErrorCategory.TraceCorrupt,
                    "audit_write_failed",
                    $"The C6 durable audit sink failed: {ex.Message}");
                if (failureMode == RuntimeAuditFailureMode.FailClosed)
                {
                    throw new RuntimeAuditWriteFailure(error, ex);
                }
                _warnings.Add(new RuntimeWarning(error.Code, error.Message));
            }
        }
    }

    private sealed class RuntimeAuditWriteFailure(RuntimeError error, Exception innerException)
        : Exception(error.Message, innerException)
    {
        public RuntimeError Error { get; } = error;
    }

    private sealed class RuntimeAgentLoopFailure(
        RuntimeTerminationReason terminationReason,
        RuntimeError error,
        RuntimeSessionState? session = null) : Exception(error.Message)
    {
        public RuntimeTerminationReason TerminationReason { get; } = terminationReason;

        public RuntimeError Error { get; } = error;

        public RuntimeSessionState? Session { get; } = session;
    }

    /// <summary>A repair-eligible sampling failure handed from SampleAsync to the Turn loop.</summary>
    private sealed class ToolCallRepairCandidate(
        RuntimeSessionState session,
        RuntimeError error,
        RuntimeTerminationReason terminationReason,
        RuntimeUsageTotals usage,
        IReadOnlyList<RuntimeWarning> retryWarnings,
        IReadOnlyList<RuntimeWarning> warnings) : Exception(error.Message)
    {
        public RuntimeSessionState Session { get; } = session;

        public RuntimeError Error { get; } = error;

        public RuntimeTerminationReason TerminationReason { get; } = terminationReason;

        public RuntimeUsageTotals Usage { get; } = usage;

        public IReadOnlyList<RuntimeWarning> RetryWarnings { get; } = retryWarnings.ToArray();

        public IReadOnlyList<RuntimeWarning> Warnings { get; } = warnings.ToArray();
    }

    private sealed class RuntimeAgentLoopCancelled(RuntimeSessionState? session = null)
        : OperationCanceledException
    {
        public RuntimeSessionState? Session { get; } = session;
    }
}
