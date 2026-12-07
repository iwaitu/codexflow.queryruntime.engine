using System.Buffers;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CodexFlow.QueryRuntime.Protocol;

namespace CodexFlow.QueryRuntime.Engine.V2;

public readonly record struct RuntimeHistoryMessageId(string Value);

public readonly record struct RuntimeHistoryItemId(string Value);

public sealed record RuntimeHistoryMessage(
    RuntimeHistoryMessageId Id,
    long CommittedVersion,
    RuntimeMessage Message,
    IReadOnlyList<RuntimeHistoryItemId> ItemIds);

public sealed record RuntimeHistorySnapshot(
    long Version,
    IReadOnlyList<RuntimeHistoryMessage> Messages,
    IReadOnlyDictionary<string, RuntimeHistoryBlob> Blobs,
    long NextMessageSequence)
{
    public IReadOnlyList<RuntimeContextEvent> NormalizationEvents { get; init; } = [];
}

public sealed record RuntimeHistoryBlob(
    string Digest,
    string MediaType,
    ReadOnlyMemory<byte> Data);

public enum RuntimeContextPartition
{
    Goal = 0,
    Constraints = 1,
    LatestUser = 2,
    ToolState = 3,
    RecentTrajectory = 4,
    Summary = 5
}

public sealed record RuntimeContextPartitionUsage(
    RuntimeContextPartition Partition,
    int BudgetTokens,
    int UsedTokens);

public enum RuntimeContextEventKind
{
    HistoryNormalized = 0,
    ContextPrepared = 1,
    ContextCompacted = 2,
    ItemReplaced = 3
}

/// <summary>
/// In-memory C5 audit candidate. C6 owns the durable/versioned audit envelope.
/// </summary>
public sealed record RuntimeContextEvent(
    RuntimeContextEventKind Kind,
    long HistoryVersion,
    string Code,
    IReadOnlyList<RuntimeHistoryItemId> ItemIds,
    string? ReplacementId = null,
    string? Detail = null);

public sealed record PreparedRuntimeContext(
    long HistoryVersion,
    IReadOnlyList<RuntimeMessage> Messages,
    IReadOnlyList<RuntimeHistoryItemId> IncludedItemIds,
    IReadOnlyList<RuntimeHistoryItemId> OmittedItemIds,
    IReadOnlyList<RuntimeHistoryItemId> ReplacedItemIds,
    IReadOnlyList<RuntimeContextPartitionUsage> Partitions,
    string EstimatorVersion,
    int EstimatedTokens,
    int ReservedToolTokens,
    bool Compacted,
    IReadOnlyList<RuntimeContextEvent> Events);

/// <summary>How the Runtime treats context truncation that the model would observe.</summary>
public enum RuntimeContextTruncationPolicy
{
    /// <summary>Truncate, replace and compact as needed (legacy behavior).</summary>
    Allow = 0,

    /// <summary>Fail closed when an item of the Turn's initial messages is truncated or compacted away.</summary>
    FailClosedOnInitialMessages = 1,

    /// <summary>Fail closed on any budget-driven truncation, replacement or compaction.</summary>
    FailClosedOnAny = 2,

    /// <summary>
    /// Fail closed when any item, initial or later, hits a hard cap or is replaced,
    /// while allowing projection compaction that leaves the initial messages intact.
    /// Normalization still happens at append time; the Runtime rejects before the
    /// next model request so no truncated evidence is sent.
    /// </summary>
    FailClosedOnHardCaps = 3
}

/// <summary>
/// Token budgets (estimated with <see cref="RuntimeTokenEstimator"/>) for the
/// canonical history and the per-Step model projection. See
/// docs/queryruntime-technical-guide.zh-CN.md §5.11 for guidance.
/// </summary>
public sealed record RuntimeContextOptions
{
    public static RuntimeContextOptions Default { get; } = new();

    /// <summary>
    /// Scales the per-item budgets with the default ratios for a model projection
    /// of <paramref name="maxContextTokens"/>: MaxItemTokens = 1/4,
    /// MaxToolResultTokens = 1/8, LargeToolResultTokens = 1/16 and SummaryTokens
    /// = 1/16 of the window. <c>ForModelWindow(32_000)</c> equals <see cref="Default"/>.
    /// Pass the model window minus the output-token reservation and a safety
    /// margin, not the raw window.
    /// </summary>
    public static RuntimeContextOptions ForModelWindow(int maxContextTokens)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxContextTokens, 1_024);
        var options = new RuntimeContextOptions
        {
            MaxContextTokens = maxContextTokens,
            MaxItemTokens = maxContextTokens / 4,
            MaxToolResultTokens = maxContextTokens / 8,
            LargeToolResultTokens = maxContextTokens / 16,
            SummaryTokens = maxContextTokens / 16
        };
        options.Validate();
        return options;
    }

    /// <summary>Opt-in fail-closed handling of truncated context; defaults to <see cref="RuntimeContextTruncationPolicy.Allow"/>.</summary>
    public RuntimeContextTruncationPolicy TruncationPolicy { get; init; }

    public int MaxContextTokens { get; init; } = 32_000;

    public int MaxItemTokens { get; init; } = 8_000;

    public int MaxToolResultTokens { get; init; } = 4_000;

    public int LargeToolResultTokens { get; init; } = 2_000;

    public int SummaryTokens { get; init; } = 2_000;

    /// <summary>
    /// Recent messages kept by the fallback compaction, which runs only when no
    /// stable boundary fits the budget. Stable-boundary compaction keeps as much
    /// recent history as fits.
    /// </summary>
    public int RecentTrajectoryMessages { get; init; } = 12;

    public int MaxArtifactsPerResult { get; init; } = 16;

    public int MaxBlobBytes { get; init; } = 1_048_576;

    public int MaxTotalBlobBytes { get; init; } = 8_388_608;

    /// <summary>
    /// Maximum number of reactive compaction retries within a single Step when the
    /// model provider rejects the request with <see cref="RuntimeErrorCategory.ContextOverflow"/>
    /// and <see cref="TruncationPolicy"/> is <see cref="RuntimeContextTruncationPolicy.Allow"/>.
    /// </summary>
    public int MaxReactiveCompactionsPerStep { get; init; } = 1;

    internal void Validate()
    {
        if (MaxContextTokens <= 0 || MaxItemTokens <= 0 || MaxToolResultTokens <= 0 ||
            LargeToolResultTokens <= 0 || SummaryTokens <= 0 || RecentTrajectoryMessages <= 0 ||
            MaxArtifactsPerResult <= 0 || MaxBlobBytes <= 0 || MaxTotalBlobBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(RuntimeContextOptions), "C5 context limits must be positive.");
        }
        if (MaxItemTokens > MaxContextTokens || MaxToolResultTokens > MaxContextTokens ||
            LargeToolResultTokens > MaxToolResultTokens || SummaryTokens > MaxContextTokens)
        {
            throw new ArgumentException("C5 context limits are inconsistent.", nameof(RuntimeContextOptions));
        }
        if (MaxBlobBytes > MaxTotalBlobBytes)
        {
            throw new ArgumentException("A single C5 history blob cannot exceed the total blob budget.", nameof(RuntimeContextOptions));
        }
        if (MaxReactiveCompactionsPerStep is < 0 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxReactiveCompactionsPerStep), "MaxReactiveCompactionsPerStep must be in [0, 3].");
        }
        if (!Enum.IsDefined(TruncationPolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(TruncationPolicy));
        }
    }
}

/// <summary>Identifies context events that mean model-visible evidence was cut.</summary>
internal static class RuntimeContextTruncation
{
    public const string RejectedCode = "context_truncation_rejected";

    private static readonly HashSet<string> TruncationCodes = new(StringComparer.Ordinal)
    {
        "text_fragment_hard_cap",
        "reasoning_fragment_hard_cap",
        "tool_arguments_hard_cap",
        "tool_result_hard_cap",
        "large_tool_result_replaced",
        "large_tool_result_blob_budget_exhausted"
    };

    /// <summary>
    /// Returns the rejection for the first event the policy forbids, or null.
    /// Initial-message items are those committed at <paramref name="initialHistoryVersion"/>.
    /// </summary>
    public static RuntimeError? Check(
        IEnumerable<RuntimeContextEvent> events,
        RuntimeContextTruncationPolicy policy,
        long initialHistoryVersion)
    {
        if (policy == RuntimeContextTruncationPolicy.Allow)
        {
            return null;
        }
        var initialPrefix = $"h{initialHistoryVersion}:m";
        foreach (var contextEvent in events)
        {
            var hardCap = TruncationCodes.Contains(contextEvent.Code);
            var truncation = contextEvent.Kind == RuntimeContextEventKind.ContextCompacted || hardCap;
            if (!truncation)
            {
                continue;
            }
            var affectsAnyItem = policy == RuntimeContextTruncationPolicy.FailClosedOnAny ||
                                 policy == RuntimeContextTruncationPolicy.FailClosedOnHardCaps && hardCap;
            var affected = affectsAnyItem
                ? contextEvent.ItemIds
                : contextEvent.ItemIds
                    .Where(id => id.Value.StartsWith(initialPrefix, StringComparison.Ordinal))
                    .ToArray();
            if (affected.Count == 0)
            {
                continue;
            }
            return new RuntimeError(
                RuntimeErrorCategory.ContextOverflow,
                RejectedCode,
                $"Context truncation '{contextEvent.Code}' affected {affected.Count} item(s) " +
                $"({string.Join(", ", affected.Take(8).Select(static id => id.Value))}) under policy {policy}.");
        }
        return null;
    }
}

public interface IRuntimeContextManager
{
    RuntimeContextOptions Options { get; }

    PreparedRuntimeContext Prepare(
        RuntimeHistorySnapshot history,
        string objective,
        string? requiredToolName,
        int reservedToolTokens = 0);

    /// <summary>
    /// <see cref="Prepare(RuntimeHistorySnapshot, string, string?, int)"/> with the ratio of what the provider counted to what
    /// <see cref="RuntimeTokenEstimator"/> estimated for the Steps already taken. An implementation that does not calibrate ignores it.
    /// </summary>
    PreparedRuntimeContext Prepare(
        RuntimeHistorySnapshot history,
        string objective,
        string? requiredToolName,
        int reservedToolTokens,
        double estimateScale)
        => Prepare(history, objective, requiredToolName, reservedToolTokens);
}

public interface IRuntimeContextEventSink
{
    ValueTask OnEventAsync(RuntimeContextEvent runtimeEvent, CancellationToken ct);
}

/// <summary>
/// Selects a per-Step model-visible subset from the frozen execution registry.
/// The execution pipeline remains the authority and rejects calls that were not
/// exposed in the prepared Step.
/// </summary>
public interface IRuntimeToolCatalogSelector
{
    IReadOnlyList<RuntimeToolDescriptor> SelectTools(
        PreparedRuntimeContext context,
        IReadOnlyList<RuntimeToolDescriptor> frozenCatalog,
        int stepIndex);

    void Observe(RuntimeToolCall call, RuntimeToolResult result);
}

/// <summary>
/// Canonical, bounded, in-memory history. Context preparation never mutates this
/// collection; normalization happens only at append boundaries.
/// </summary>
public sealed class RuntimeHistory
{
    private readonly RuntimeContextOptions _options;
    private readonly List<RuntimeHistoryMessage> _messages = [];
    private readonly List<RuntimeContextEvent> _pendingEvents = [];
    private readonly List<RuntimeContextEvent> _normalizationEvents = [];
    private readonly HashSet<string> _systemFragments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _toolCalls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _toolResults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RuntimeHistoryBlob> _blobs = new(StringComparer.Ordinal);
    private int _blobBytes;
    private long _messageSequence;

    private RuntimeHistory(long version, RuntimeContextOptions options)
    {
        Version = version;
        _options = options;
    }

    public long Version { get; private set; }

    public static RuntimeHistory Create(
        IReadOnlyList<RuntimeMessage> initialMessages,
        long initialVersion,
        RuntimeContextOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(initialMessages);
        if (initialVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialVersion));
        }
        var resolved = options ?? RuntimeContextOptions.Default;
        resolved.Validate();
        var history = new RuntimeHistory(initialVersion, resolved);
        history.AppendCore(initialMessages, initialVersion);
        return history;
    }

    public static RuntimeHistory RestoreCanonical(
        IReadOnlyList<RuntimeHistoryMessage> canonicalMessages,
        long version,
        long nextMessageSequence,
        RuntimeContextOptions? options = null,
        IReadOnlyList<RuntimeHistoryBlob>? blobs = null)
        => RestoreCanonical(canonicalMessages, version, nextMessageSequence, options, blobs, null);

    internal static RuntimeHistory RestoreCanonical(
        IReadOnlyList<RuntimeHistoryMessage> canonicalMessages,
        long version,
        long nextMessageSequence,
        RuntimeContextOptions? options,
        IReadOnlyList<RuntimeHistoryBlob>? blobs,
        IReadOnlyList<RuntimeContextEvent>? normalizationEvents)
    {
        ArgumentNullException.ThrowIfNull(canonicalMessages);
        if (version < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }
        if (nextMessageSequence < 0 || nextMessageSequence >= int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(nextMessageSequence));
        }
        var resolved = options ?? RuntimeContextOptions.Default;
        resolved.Validate();
        var history = new RuntimeHistory(version, resolved);
        history.ValidateOpaqueData(canonicalMessages.Select(static entry =>
            (entry ?? throw new ArgumentNullException(nameof(canonicalMessages))).Message));
        var messageIds = new HashSet<string>(StringComparer.Ordinal);
        var itemIds = new HashSet<string>(StringComparer.Ordinal);
        long previousSequence = -1;
        long previousCommittedVersion = -1;
        foreach (var entry in canonicalMessages)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(entry.Message);
            ArgumentNullException.ThrowIfNull(entry.Message.Items);
            ArgumentNullException.ThrowIfNull(entry.ItemIds);
            var idPrefix = $"h{entry.CommittedVersion}:m";
            var sequenceText = entry.Id.Value?.StartsWith(idPrefix, StringComparison.Ordinal) == true
                ? entry.Id.Value[idPrefix.Length..]
                : string.Empty;
            var hasCanonicalSequence = long.TryParse(
                sequenceText,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var sequence) &&
                sequence > previousSequence &&
                string.Equals(entry.Id.Value, $"{idPrefix}{sequence}", StringComparison.Ordinal);
            if (entry.CommittedVersion < previousCommittedVersion || entry.CommittedVersion > version ||
                string.IsNullOrWhiteSpace(entry.Id.Value) ||
                !hasCanonicalSequence ||
                !messageIds.Add(entry.Id.Value) ||
                entry.ItemIds.Count != entry.Message.Items.Count)
            {
                throw new InvalidDataException("Canonical Runtime history message identity is invalid.");
            }
            for (var itemIndex = 0; itemIndex < entry.ItemIds.Count; itemIndex++)
            {
                var expectedItemId = $"{entry.Id.Value}:i{itemIndex}";
                if (string.IsNullOrWhiteSpace(entry.ItemIds[itemIndex].Value) ||
                    !string.Equals(entry.ItemIds[itemIndex].Value, expectedItemId, StringComparison.Ordinal) ||
                    !itemIds.Add(entry.ItemIds[itemIndex].Value))
                {
                    throw new InvalidDataException("Canonical Runtime history item identity is invalid.");
                }
            }
            var restored = SnapshotMessage(entry);
            history._messages.Add(restored);
            history.SeedCanonicalIndexes(restored.Message);
            previousSequence = sequence;
            previousCommittedVersion = entry.CommittedVersion;
        }
        if (previousSequence >= nextMessageSequence)
        {
            throw new InvalidDataException("Canonical Runtime history next message sequence is invalid.");
        }
        history._messageSequence = nextMessageSequence;
        foreach (var blob in blobs ?? [])
        {
            ArgumentNullException.ThrowIfNull(blob);
            var data = blob.Data.ToArray();
            if (data.Length > resolved.MaxBlobBytes ||
                history._blobBytes + data.Length > resolved.MaxTotalBlobBytes ||
                !history._blobs.TryAdd(blob.Digest, blob with { Data = data }))
            {
                throw new InvalidDataException("Canonical Runtime history blobs exceed limits or contain duplicates.");
            }
            history._blobBytes = checked(history._blobBytes + data.Length);
        }
        foreach (var contextEvent in normalizationEvents ?? [])
        {
            if (contextEvent == null || contextEvent.ItemIds == null ||
                contextEvent.HistoryVersion < 0 || contextEvent.HistoryVersion > version ||
                contextEvent.Kind is not (RuntimeContextEventKind.HistoryNormalized or RuntimeContextEventKind.ItemReplaced) ||
                string.IsNullOrWhiteSpace(contextEvent.Code) ||
                contextEvent.ItemIds.Any(static id => string.IsNullOrWhiteSpace(id.Value)))
            {
                throw new InvalidDataException("Canonical Runtime history normalization event is invalid.");
            }
            var restoredEvent = contextEvent with { ItemIds = Array.AsReadOnly(contextEvent.ItemIds.ToArray()) };
            history._normalizationEvents.Add(restoredEvent);
            history._pendingEvents.Add(restoredEvent);
        }
        return history;
    }

    public long AppendBatch(IReadOnlyList<RuntimeMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ValidateOpaqueData(messages);
        Version = checked(Version + 1);
        AppendCore(messages, Version);
        return Version;
    }

    public RuntimeHistorySnapshot Snapshot()
        => new(
            Version,
            Array.AsReadOnly(_messages.Select(SnapshotMessage).ToArray()),
            new ReadOnlyDictionary<string, RuntimeHistoryBlob>(_blobs.ToDictionary(
                static pair => pair.Key,
                static pair => pair.Value with { Data = pair.Value.Data.ToArray() },
                StringComparer.Ordinal)),
            _messageSequence)
        {
            NormalizationEvents = _normalizationEvents.Count == 0 ? [] :
                Array.AsReadOnly(_normalizationEvents.Select(static value =>
                    value with { ItemIds = Array.AsReadOnly(value.ItemIds.ToArray()) }).ToArray())
        };

    public IReadOnlyList<RuntimeMessage> ToMessages()
        => Array.AsReadOnly(_messages.Select(static entry => Snapshot(entry.Message)).ToArray());

    public IReadOnlyList<RuntimeContextEvent> DrainEvents()
    {
        var events = _pendingEvents.ToArray();
        _pendingEvents.Clear();
        return Array.AsReadOnly(events);
    }

    private void AppendCore(IReadOnlyList<RuntimeMessage> messages, long version)
    {
        // Validate the whole batch before normalization can mutate indexes or history.
        ValidateOpaqueData(messages);
        foreach (var message in messages)
        {
            ArgumentNullException.ThrowIfNull(message);
            var sequence = _messageSequence;
            _messageSequence = checked(_messageSequence + 1);
            var messageId = new RuntimeHistoryMessageId($"h{version}:m{sequence}");
            var normalized = Normalize(message, messageId, version);
            if (normalized == null)
            {
                continue;
            }
            var itemIds = normalized.Items
                .Select((_, index) => new RuntimeHistoryItemId($"{messageId.Value}:i{index}"))
                .ToArray();
            _messages.Add(new RuntimeHistoryMessage(
                messageId,
                version,
                normalized,
                Array.AsReadOnly(itemIds)));
        }
    }

    private void ValidateOpaqueData(IEnumerable<RuntimeMessage> messages)
    {
        foreach (var message in messages)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(message.Items);
            foreach (var item in message.Items)
            {
                var estimatedTokens = item switch
                {
                    RuntimeReasoningItem reasoning => RuntimeTokenEstimator.Estimate(reasoning.ProtectedData),
                    RuntimeToolCallItem toolCall when !string.IsNullOrWhiteSpace(toolCall.Call.ProtectedData)
                        => RuntimeTokenEstimator.Estimate(toolCall),
                    _ => 0
                };
                if (estimatedTokens > _options.MaxItemTokens)
                {
                    throw new RuntimeOpaqueReasoningLimitException(estimatedTokens, _options.MaxItemTokens);
                }
            }
        }
    }

    private void SeedCanonicalIndexes(RuntimeMessage message)
    {
        foreach (var item in message.Items)
        {
            switch (item)
            {
                case RuntimeTextItem text when message.Role == RuntimeMessageRole.System:
                    _systemFragments.Add(text.Text);
                    break;
                case RuntimeToolCallItem toolCall:
                    _toolCalls.Add(toolCall.Call.InvocationId.Value);
                    break;
                case RuntimeToolResultItem toolResult:
                    _toolResults.Add(toolResult.Result.InvocationId.Value);
                    break;
            }
        }
    }

    private RuntimeMessage? Normalize(
        RuntimeMessage message,
        RuntimeHistoryMessageId messageId,
        long version)
    {
        ArgumentNullException.ThrowIfNull(message.Items);
        var items = new List<RuntimeItem>();
        for (var sourceIndex = 0; sourceIndex < message.Items.Count; sourceIndex++)
        {
            var item = message.Items[sourceIndex];
            var sourceId = new RuntimeHistoryItemId($"{messageId.Value}:source:{sourceIndex}");
            switch (item)
            {
                case RuntimeTextItem text:
                {
                    var bounded = Bound(text.Text, _options.MaxItemTokens, out var truncated);
                    if (string.IsNullOrEmpty(bounded))
                    {
                        Record(version, "empty_text_omitted", sourceId);
                        continue;
                    }
                    if (message.Role == RuntimeMessageRole.System && !_systemFragments.Add(bounded))
                    {
                        Record(version, "duplicate_system_fragment_omitted", sourceId);
                        continue;
                    }
                    items.Add(new RuntimeTextItem(bounded));
                    if (truncated)
                    {
                        Record(version, "text_fragment_hard_cap", sourceId, detail: "Text was truncated at the C5 item hard cap.");
                    }
                    break;
                }
                case RuntimeReasoningItem reasoning:
                {
                    var bounded = Bound(reasoning.Text, _options.MaxItemTokens, out var truncated);
                    // Provider-signed opaque data is indivisible; append prevalidation
                    // rejects an oversized value instead of silently corrupting it.
                    var protectedData = reasoning.ProtectedData ?? string.Empty;
                    if (string.IsNullOrEmpty(bounded) && string.IsNullOrEmpty(protectedData))
                    {
                        Record(version, "empty_reasoning_omitted", sourceId);
                        continue;
                    }
                    items.Add(new RuntimeReasoningItem(bounded, protectedData));
                    if (truncated)
                    {
                        Record(version, "reasoning_fragment_hard_cap", sourceId);
                    }
                    break;
                }
                case RuntimeToolCallItem toolCall:
                {
                    var id = toolCall.Call.InvocationId.Value;
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(toolCall.Call.Name))
                    {
                        items.Add(new RuntimeTextItem("[invalid tool call omitted]"));
                        Record(version, "invalid_tool_call_normalized", sourceId);
                        continue;
                    }
                    if (!_toolCalls.Add(id))
                    {
                        items.Add(new RuntimeTextItem($"[duplicate tool call omitted: {Bound(id, 64, out _)}]"));
                        Record(version, "duplicate_tool_call_normalized", sourceId);
                        continue;
                    }
                    var arguments = toolCall.Call.Arguments.Clone();
                    if (RuntimeTokenEstimator.Estimate(arguments.GetRawText()) > _options.MaxItemTokens)
                    {
                        arguments = CreateTruncatedArguments(Digest(toolCall.Call.Arguments.GetRawText()));
                        Record(version, "tool_arguments_hard_cap", sourceId);
                    }
                    items.Add(new RuntimeToolCallItem(toolCall.Call with { Arguments = arguments }));
                    break;
                }
                case RuntimeToolResultItem toolResult:
                {
                    var id = toolResult.Result.InvocationId.Value;
                    if (string.IsNullOrWhiteSpace(id) || !_toolCalls.Contains(id))
                    {
                        items.Add(new RuntimeTextItem($"[orphan tool result omitted: {Bound(id, 64, out _)}]"));
                        Record(version, "orphan_tool_result_normalized", sourceId);
                        continue;
                    }
                    if (!_toolResults.Add(id))
                    {
                        items.Add(new RuntimeTextItem($"[duplicate tool result omitted: {Bound(id, 64, out _)}]"));
                        Record(version, "duplicate_tool_result_normalized", sourceId);
                        continue;
                    }
                    items.Add(new RuntimeToolResultItem(NormalizeToolResult(toolResult.Result, sourceId, version)));
                    break;
                }
                case RuntimeArtifactItem artifact:
                    items.Add(new RuntimeArtifactItem(artifact.Artifact with
                    {
                        Path = Bound(artifact.Artifact.Path, _options.MaxItemTokens, out _),
                        MediaType = Bound(artifact.Artifact.MediaType, 128, out _),
                        Digest = Bound(artifact.Artifact.Digest, 128, out _)
                    }));
                    break;
                case null:
                    items.Add(new RuntimeTextItem("[null runtime item omitted]"));
                    Record(version, "null_item_normalized", sourceId);
                    break;
                default:
                    items.Add(new RuntimeTextItem($"[unsupported runtime item omitted: {item.GetType().Name}]"));
                    Record(version, "unsupported_item_normalized", sourceId);
                    break;
            }
        }

        return items.Count == 0 ? null : new RuntimeMessage(message.Role, Array.AsReadOnly(items.ToArray()));
    }

    private RuntimeToolResult NormalizeToolResult(
        RuntimeToolResult result,
        RuntimeHistoryItemId sourceId,
        long version)
    {
        var original = result.Text;
        var originalTokens = RuntimeTokenEstimator.Estimate(original);
        var text = Bound(original, _options.MaxToolResultTokens, out var truncated);
        var artifacts = (result.Artifacts ?? [])
            .Take(_options.MaxArtifactsPerResult)
            .Select(static artifact => artifact with { })
            .ToList();
        if (originalTokens > _options.LargeToolResultTokens && !string.IsNullOrEmpty(original))
        {
            var digest = Digest(original);
            var bytes = Encoding.UTF8.GetBytes(original);
            var stored = TryStoreBlob(digest, bytes);
            if (stored)
            {
                artifacts.Add(new RuntimeArtifactReference(
                    $"runtime-history://sha256/{digest}",
                    "text/plain",
                    digest,
                    bytes.Length));
            }
            text = Bound(text, _options.LargeToolResultTokens, out _) +
                (stored
                    ? $"\n[large tool output replaced; artifact sha256:{digest}]"
                    : $"\n[large tool output omitted: blob budget exceeded; sha256:{digest}]");
            truncated = true;
            Record(
                version,
                stored ? "large_tool_result_replaced" : "large_tool_result_blob_budget_exhausted",
                sourceId,
                stored ? $"runtime-history://sha256/{digest}" : null);
        }
        else if (truncated)
        {
            Record(version, "tool_result_hard_cap", sourceId);
        }

        var details = result.Details == null
            ? null
            : result.Details with
            {
                StandardOutput = Bound(result.Details.StandardOutput, _options.MaxToolResultTokens, out var stdoutTruncated),
                StandardError = Bound(result.Details.StandardError, _options.MaxToolResultTokens, out var stderrTruncated),
                Truncated = result.Details.Truncated || truncated || stdoutTruncated || stderrTruncated,
                WorkspaceChangeEvidence = Bound(result.Details.WorkspaceChangeEvidence, 512, out _)
            };
        return result with
        {
            Text = text,
            Artifacts = Array.AsReadOnly(artifacts.ToArray()),
            Details = details
        };
    }

    private bool TryStoreBlob(string digest, byte[] bytes)
    {
        if (_blobs.ContainsKey(digest))
        {
            return true;
        }
        if (bytes.Length > _options.MaxBlobBytes || _blobBytes + bytes.Length > _options.MaxTotalBlobBytes)
        {
            return false;
        }
        _blobs.Add(digest, new RuntimeHistoryBlob(digest, "text/plain", bytes));
        _blobBytes = checked(_blobBytes + bytes.Length);
        return true;
    }

    private void Record(
        long version,
        string code,
        RuntimeHistoryItemId itemId,
        string? replacementId = null,
        string? detail = null)
    {
        var contextEvent = new RuntimeContextEvent(
            replacementId == null ? RuntimeContextEventKind.HistoryNormalized : RuntimeContextEventKind.ItemReplaced,
            version,
            code,
            Array.AsReadOnly([itemId]),
            replacementId,
            detail);
        _pendingEvents.Add(contextEvent);
        if (_options.TruncationPolicy != RuntimeContextTruncationPolicy.Allow)
        {
            _normalizationEvents.Add(contextEvent);
        }
    }

    private static RuntimeHistoryMessage SnapshotMessage(RuntimeHistoryMessage entry)
        => entry with
        {
            Message = Snapshot(entry.Message),
            ItemIds = Array.AsReadOnly(entry.ItemIds.ToArray())
        };

    internal static RuntimeMessage Snapshot(RuntimeMessage message)
        => message with
        {
            Items = Array.AsReadOnly(message.Items.Select(SnapshotItem).ToArray())
        };

    private static RuntimeItem SnapshotItem(RuntimeItem item)
        => item switch
        {
            RuntimeTextItem text => text,
            RuntimeReasoningItem reasoning => reasoning,
            RuntimeToolCallItem call => call with { Call = call.Call with { Arguments = call.Call.Arguments.Clone() } },
            RuntimeToolResultItem result => result with
            {
                Result = result.Result with
                {
                    Artifacts = result.Result.Artifacts == null
                        ? null
                        : Array.AsReadOnly(result.Result.Artifacts.Select(static artifact => artifact with { }).ToArray())
                }
            },
            RuntimeArtifactItem artifact => artifact with { Artifact = artifact.Artifact with { } },
            _ => throw new InvalidOperationException("RuntimeHistory contains an unsupported item after normalization.")
        };

    internal static string Bound(string? value, int maxTokens, out bool truncated)
    {
        if (string.IsNullOrEmpty(value))
        {
            truncated = false;
            return value ?? string.Empty;
        }
        if (RuntimeTokenEstimator.Estimate(value) <= maxTokens)
        {
            truncated = false;
            return value;
        }
        var maxBytes = checked(maxTokens * 4);
        var builder = new StringBuilder(Math.Min(value.Length, maxBytes));
        var used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var bytes = rune.Utf8SequenceLength;
            if (used + bytes > maxBytes)
            {
                break;
            }
            builder.Append(rune.ToString());
            used += bytes;
        }
        truncated = true;
        return builder.ToString();
    }

    private static string Digest(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static JsonElement CreateTruncatedArguments(string digest)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("_qre_context_truncated", true);
            writer.WriteString("_qre_original_sha256", digest);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

public static class RuntimeTokenEstimator
{
    public const string Version = "utf8-bytes-div4-v2";

    public static int Estimate(string? value)
        => string.IsNullOrEmpty(value) ? 0 : Math.Max(1, (Encoding.UTF8.GetByteCount(value) + 3) / 4);

    public static int Estimate(RuntimeItem item)
        => item switch
        {
            RuntimeTextItem text => Estimate(text.Text),
            RuntimeReasoningItem reasoning => Estimate(reasoning.Text) + Estimate(reasoning.ProtectedData),
            RuntimeToolCallItem call => Estimate(call.Call.Name) + Estimate(call.Call.Arguments.GetRawText()) +
                Estimate(call.Call.ProtectedData) + 8,
            RuntimeToolResultItem result => Estimate(result.Result.Text) +
                (result.Result.Artifacts?.Count ?? 0) * 16 + 8,
            RuntimeArtifactItem artifact => Estimate(artifact.Artifact.Path) + 8,
            _ => 1
        };

    public static int Estimate(RuntimeMessage message)
        => 4 + message.Items.Sum(Estimate);

    public static int Estimate(RuntimeToolDescriptor tool)
        => 16 +
           Estimate(tool.CanonicalName) +
           Estimate(tool.Version) +
           Estimate(tool.Description) +
           Estimate(tool.InputSchema.GetRawText());
}

internal sealed class RuntimeContextBudgetExceededException(string message) : InvalidOperationException(message);

public sealed class RuntimeContextManager : IRuntimeContextManager
{
    public RuntimeContextManager(RuntimeContextOptions? options = null)
    {
        Options = options ?? RuntimeContextOptions.Default;
        Options.Validate();
    }

    public RuntimeContextOptions Options { get; }

    /// <summary>The largest correction applied: beyond it the ratio says the estimate is wrong in a way scaling will not fix.</summary>
    public const double MaxEstimateScale = 4.0;

    private const int MinCalibratedMessageBudget = 512;

    public PreparedRuntimeContext Prepare(
        RuntimeHistorySnapshot history,
        string objective,
        string? requiredToolName,
        int reservedToolTokens = 0)
        => Prepare(history, objective, requiredToolName, reservedToolTokens, 1.0);

    /// <summary>
    /// The estimate counts UTF-8 bytes / 4, which is two to three times too few for text a tokenizer splits finely (Chinese, and JSON
    /// that writes Chinese as unicode escapes). <paramref name="estimateScale"/> is what the provider really counted per estimated token
    /// in the Steps already taken: the budget is divided by it, so the history is compacted before the PROVIDER's window is reached, not
    /// the estimate's. A scale below one, or one that is not a finite number, changes nothing: calibration only ever tightens the budget.
    /// </summary>
    public PreparedRuntimeContext Prepare(
        RuntimeHistorySnapshot history,
        string objective,
        string? requiredToolName,
        int reservedToolTokens,
        double estimateScale)
        => PrepareCore(history, objective, requiredToolName, reservedToolTokens, Options.MaxContextTokens, estimateScale);

    internal PreparedRuntimeContext PrepareWithBudgetOverride(
        RuntimeHistorySnapshot history,
        string objective,
        string? requiredToolName,
        int reservedToolTokens,
        int effectiveMaxContextTokens)
    {
        var minMax = Math.Min(Options.MaxContextTokens, reservedToolTokens + 256);
        var boundedMax = Math.Clamp(effectiveMaxContextTokens, minMax, Options.MaxContextTokens);
        return PrepareCore(history, objective, requiredToolName, reservedToolTokens, boundedMax, estimateScale: 1.0);
    }

    private PreparedRuntimeContext PrepareCore(
        RuntimeHistorySnapshot history,
        string objective,
        string? requiredToolName,
        int reservedToolTokens,
        int maxContextTokens,
        double estimateScale)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentException.ThrowIfNullOrWhiteSpace(objective);
        if (reservedToolTokens < 0 || reservedToolTokens >= maxContextTokens)
        {
            throw new ArgumentOutOfRangeException(
                nameof(reservedToolTokens),
                $"C5 tool schemas require {reservedToolTokens} estimated tokens, leaving no message budget within {maxContextTokens} tokens.");
        }
        var scale = double.IsFinite(estimateScale) && estimateScale > 1.0 ? Math.Min(estimateScale, MaxEstimateScale) : 1.0;
        var messageBudget = maxContextTokens - reservedToolTokens;
        if (scale > 1.0)
        {
            // (estimate + reserved) * scale <= window. The floor keeps a tiny window from calibrating itself to nothing.
            messageBudget = Math.Max(
                (int)(maxContextTokens / scale) - reservedToolTokens,
                Math.Min(messageBudget, MinCalibratedMessageBudget));
        }
        var allTokens = history.Messages.Sum(static entry => RuntimeTokenEstimator.Estimate(entry.Message));
        if (allTokens <= messageBudget)
        {
            var included = history.Messages.SelectMany(static entry => entry.ItemIds).ToArray();
            var prepared = history.Messages.Select(static entry => RuntimeHistory.Snapshot(entry.Message)).ToArray();
            var partitions = BuildPartitionUsage(history.Messages, messageBudget);
            var contextEvent = new RuntimeContextEvent(
                RuntimeContextEventKind.ContextPrepared,
                history.Version,
                "context_prepared_full",
                Array.AsReadOnly(included));
            return new PreparedRuntimeContext(
                history.Version,
                Array.AsReadOnly(prepared),
                Array.AsReadOnly(included),
                Array.Empty<RuntimeHistoryItemId>(),
                Array.Empty<RuntimeHistoryItemId>(),
                partitions,
                RuntimeTokenEstimator.Version,
                allTokens + reservedToolTokens,
                reservedToolTokens,
                false,
                Array.AsReadOnly([contextEvent]));
        }

        IReadOnlyList<RuntimeHistoryMessage> selected;
        RuntimeHistoryMessage[] omitted;
        string summary;
        if (SelectAtStableBoundary(history, objective, requiredToolName, maxContextTokens, messageBudget) is { } stable)
        {
            (selected, omitted, summary) = stable;
        }
        else
        {
            // No stable boundary fits (for example a tail larger than the budget):
            // fall back to the per-Step recent-message window.
            selected = Select(history, requiredToolName, messageBudget);
            var selectedIds = selected.Select(static entry => entry.Id).ToHashSet();
            omitted = history.Messages.Where(entry => !selectedIds.Contains(entry.Id)).ToArray();
            var remaining = Math.Max(0, messageBudget - selected.Sum(static entry => RuntimeTokenEstimator.Estimate(entry.Message)));
            var summaryTokenBudget = Math.Max(0, Math.Min(Options.SummaryTokens, remaining - 4));
            summary = summaryTokenBudget == 0
                ? string.Empty
                : BuildSummary(omitted, objective, requiredToolName, summaryTokenBudget);
        }
        var messages = selected.Select(static entry => RuntimeHistory.Snapshot(entry.Message)).ToList();
        var replacementIds = omitted.SelectMany(static entry => entry.ItemIds).ToArray();
        if (!string.IsNullOrWhiteSpace(summary))
        {
            // After the leading system messages: they never change, so the summary,
            // which does, must not sit in front of them in the request prefix.
            var leadingSystem = 0;
            while (leadingSystem < messages.Count && messages[leadingSystem].Role == RuntimeMessageRole.System)
            {
                leadingSystem++;
            }
            messages.Insert(
                leadingSystem,
                new RuntimeMessage(RuntimeMessageRole.System, [new RuntimeTextItem(summary)]));
        }

        var includedIds = selected.SelectMany(static entry => entry.ItemIds).ToArray();
        var estimated = messages.Sum(RuntimeTokenEstimator.Estimate);
        if (estimated > messageBudget)
        {
            throw new RuntimeContextBudgetExceededException(
                $"The deterministic C5 context projection ({estimated} tokens) exceeded its message budget ({messageBudget} tokens).");
        }
        var events = new RuntimeContextEvent[]
        {
            new(
                RuntimeContextEventKind.ContextCompacted,
                history.Version,
                "deterministic_local_compaction",
                Array.AsReadOnly(replacementIds),
                "context:local-summary",
                "Canonical RuntimeHistory was preserved; only the model projection was compacted."),
            new(
                RuntimeContextEventKind.ContextPrepared,
                history.Version,
                "context_prepared_compacted",
                Array.AsReadOnly(includedIds))
        };
        return new PreparedRuntimeContext(
            history.Version,
            Array.AsReadOnly(messages.ToArray()),
            Array.AsReadOnly(includedIds),
            Array.AsReadOnly(replacementIds),
            Array.AsReadOnly(replacementIds),
            BuildPartitionUsage(selected, messageBudget),
            RuntimeTokenEstimator.Version,
            estimated + reservedToolTokens,
            reservedToolTokens,
            true,
            Array.AsReadOnly(events));
    }

    /// <summary>
    /// Compacts at a boundary that does not move while the history only grows, so
    /// consecutive Steps send the same prefix and a provider prompt cache keeps
    /// hitting. Candidate boundaries sit where the cumulative estimated tokens of
    /// the non-system history cross a multiple of 2/5 of <see cref="RuntimeContextOptions.MaxContextTokens"/>;
    /// they depend only on the messages before them. The earliest boundary whose
    /// projection fits is used: everything after it is kept verbatim, and from
    /// before it only the system messages, the last user message and tool calls
    /// still paired with a kept result survive; the rest becomes the summary. The
    /// boundary advances only when the projection overflows again. Returns null
    /// when no boundary fits.
    /// </summary>
    private (IReadOnlyList<RuntimeHistoryMessage> Selected, RuntimeHistoryMessage[] Omitted, string Summary)? SelectAtStableBoundary(
        RuntimeHistorySnapshot history,
        string objective,
        string? requiredToolName,
        int maxContextTokens,
        int messageBudget)
    {
        var entries = history.Messages;
        var count = entries.Count;
        var prefixTokens = new long[count + 1];
        // System messages always stay visible, so they do not count towards the
        // stride: every boundary then frees about one stride of history.
        var strideTokens = new long[count + 1];
        var callIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var resultIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            var message = entries[index].Message;
            var messageTokens = RuntimeTokenEstimator.Estimate(message);
            prefixTokens[index + 1] = prefixTokens[index] + messageTokens;
            strideTokens[index + 1] = strideTokens[index] +
                (message.Role == RuntimeMessageRole.System ? 0 : messageTokens);
            foreach (var item in message.Items)
            {
                switch (item)
                {
                    case RuntimeToolCallItem call:
                        callIndex[call.Call.InvocationId.Value] = index;
                        break;
                    case RuntimeToolResultItem result:
                        resultIndex[result.Result.InvocationId.Value] = index;
                        break;
                }
            }
        }

        // The stride ignores the per-Step tool reservation so a changed tool set
        // does not move the candidate boundaries.
        long stride = Math.Max(1, maxContextTokens * 2L / 5);
        // A fixed summary budget keeps the summary text identical while the tail grows.
        var summaryTokenBudget = Math.Max(0, Math.Min(Options.SummaryTokens, messageBudget / 4) - 4);
        var nextThreshold = stride;
        for (var boundary = 1; boundary < count; boundary++)
        {
            if (strideTokens[boundary] < nextThreshold)
            {
                continue;
            }
            nextThreshold = (strideTokens[boundary] / stride + 1) * stride;
            var tailTokens = prefixTokens[count] - prefixTokens[boundary];
            if (tailTokens > messageBudget)
            {
                continue;
            }
            var pinned = PinBeforeBoundary(entries, boundary, callIndex, resultIndex);
            var used = tailTokens;
            var omitted = new List<RuntimeHistoryMessage>();
            for (var index = 0; index < boundary; index++)
            {
                if (pinned[index])
                {
                    used += prefixTokens[index + 1] - prefixTokens[index];
                }
                else
                {
                    omitted.Add(entries[index]);
                }
            }
            if (omitted.Count == 0 || used > messageBudget)
            {
                continue;
            }
            var summary = summaryTokenBudget == 0
                ? string.Empty
                : BuildSummary(omitted, objective, requiredToolName, summaryTokenBudget);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                used += 4 + RuntimeTokenEstimator.Estimate(summary);
            }
            if (used > messageBudget)
            {
                continue;
            }
            var selected = new List<RuntimeHistoryMessage>(count - omitted.Count);
            for (var index = 0; index < count; index++)
            {
                if (index >= boundary || pinned[index])
                {
                    selected.Add(entries[index]);
                }
            }
            return (selected, omitted.ToArray(), summary);
        }
        return null;
    }

    /// <summary>
    /// Marks the messages before <paramref name="boundary"/> that stay visible.
    /// The answer depends only on those messages, so it is stable for a boundary.
    /// </summary>
    private static bool[] PinBeforeBoundary(
        IReadOnlyList<RuntimeHistoryMessage> entries,
        int boundary,
        Dictionary<string, int> callIndex,
        Dictionary<string, int> resultIndex)
    {
        var pinned = new bool[boundary];
        var lastUser = -1;
        for (var index = 0; index < boundary; index++)
        {
            var message = entries[index].Message;
            if (message.Role == RuntimeMessageRole.System)
            {
                pinned[index] = true;
            }
            else if (message.Role == RuntimeMessageRole.User)
            {
                lastUser = index;
            }
            // A call whose result is not before the boundary is either still
            // pending or answered in the kept tail.
            if (message.Items.OfType<RuntimeToolCallItem>().Any(call =>
                    !resultIndex.TryGetValue(call.Call.InvocationId.Value, out var resultAt) || resultAt >= boundary))
            {
                pinned[index] = true;
            }
        }
        if (lastUser >= 0)
        {
            pinned[lastUser] = true;
        }

        // A pinned message never leaves a visible call without its result or a
        // visible result without its call.
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var index = 0; index < boundary; index++)
            {
                if (!pinned[index])
                {
                    continue;
                }
                foreach (var item in entries[index].Message.Items)
                {
                    var partner = item switch
                    {
                        RuntimeToolCallItem call when resultIndex.TryGetValue(call.Call.InvocationId.Value, out var resultAt) => resultAt,
                        RuntimeToolResultItem result when callIndex.TryGetValue(result.Result.InvocationId.Value, out var callAt) => callAt,
                        _ => -1
                    };
                    if (partner >= 0 && partner < boundary && !pinned[partner])
                    {
                        pinned[partner] = true;
                        changed = true;
                    }
                }
            }
        }
        return pinned;
    }

    private IReadOnlyList<RuntimeHistoryMessage> Select(
        RuntimeHistorySnapshot history,
        string? requiredToolName,
        int messageBudget)
    {
        var selected = new HashSet<RuntimeHistoryMessageId>();
        var calls = new Dictionary<string, RuntimeHistoryMessage>(StringComparer.Ordinal);
        var results = new Dictionary<string, RuntimeHistoryMessage>(StringComparer.Ordinal);
        foreach (var entry in history.Messages)
        {
            foreach (var call in entry.Message.Items.OfType<RuntimeToolCallItem>())
            {
                calls[call.Call.InvocationId.Value] = entry;
            }
            foreach (var result in entry.Message.Items.OfType<RuntimeToolResultItem>())
            {
                results[result.Result.InvocationId.Value] = entry;
            }
        }

        static IReadOnlyList<RuntimeHistoryMessage> ExpandToolClosure(
            RuntimeHistoryMessage seed,
            Dictionary<string, RuntimeHistoryMessage> calls,
            Dictionary<string, RuntimeHistoryMessage> results)
        {
            var group = new Dictionary<RuntimeHistoryMessageId, RuntimeHistoryMessage> { [seed.Id] = seed };
            var queue = new Queue<RuntimeHistoryMessage>();
            queue.Enqueue(seed);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var call in current.Message.Items.OfType<RuntimeToolCallItem>())
                {
                    if (results.TryGetValue(call.Call.InvocationId.Value, out var resultEntry) &&
                        group.TryAdd(resultEntry.Id, resultEntry))
                    {
                        queue.Enqueue(resultEntry);
                    }
                }
                foreach (var result in current.Message.Items.OfType<RuntimeToolResultItem>())
                {
                    if (calls.TryGetValue(result.Result.InvocationId.Value, out var callEntry) &&
                        group.TryAdd(callEntry.Id, callEntry))
                    {
                        queue.Enqueue(callEntry);
                    }
                }
            }
            return group.Values.ToArray();
        }

        // Mandatory groups (latest user message + system instructions) are evaluated
        // against the full messageBudget so summary reservation never crowds them out.
        var mandatoryGroups = new List<IReadOnlyList<RuntimeHistoryMessage>>();
        var latestUser = history.Messages.LastOrDefault(static entry => entry.Message.Role == RuntimeMessageRole.User);
        if (latestUser != null)
        {
            mandatoryGroups.Add(ExpandToolClosure(latestUser, calls, results));
        }
        foreach (var system in history.Messages.Where(static entry => entry.Message.Role == RuntimeMessageRole.System))
        {
            mandatoryGroups.Add(ExpandToolClosure(system, calls, results));
        }

        var used = 0;
        foreach (var group in mandatoryGroups)
        {
            var newEntries = group.Where(entry => !selected.Contains(entry.Id)).ToArray();
            var cost = newEntries.Sum(static entry => RuntimeTokenEstimator.Estimate(entry.Message));
            if (newEntries.Length == 0)
            {
                continue;
            }
            if (used + cost > messageBudget)
            {
                throw new RuntimeContextBudgetExceededException(
                    $"Required system/user context ({used + cost} tokens) exceeds the message budget ({messageBudget} tokens).");
            }
            foreach (var entry in newEntries)
            {
                selected.Add(entry.Id);
            }
            used += cost;
        }

        var optionalGroups = new List<IReadOnlyList<RuntimeHistoryMessage>>();
        foreach (var (id, callEntry) in calls.Where(pair => !results.ContainsKey(pair.Key)))
        {
            optionalGroups.Add(ExpandToolClosure(callEntry, calls, results));
        }
        foreach (var entry in history.Messages.TakeLast(Options.RecentTrajectoryMessages).Reverse())
        {
            optionalGroups.Add(ExpandToolClosure(entry, calls, results));
        }

        var reserve = Math.Min(Options.SummaryTokens, messageBudget / 4);
        var optionalBudget = Math.Max(used, messageBudget - reserve);
        foreach (var group in optionalGroups)
        {
            var newEntries = group.Where(entry => !selected.Contains(entry.Id)).ToArray();
            var cost = newEntries.Sum(static entry => RuntimeTokenEstimator.Estimate(entry.Message));
            if (newEntries.Length == 0 || used + cost > optionalBudget)
            {
                continue;
            }
            foreach (var entry in newEntries)
            {
                selected.Add(entry.Id);
            }
            used += cost;
        }

        EnsureToolPairIntegrity(selected, history.Messages, calls, results);
        return Array.AsReadOnly(history.Messages.Where(entry => selected.Contains(entry.Id)).ToArray());
    }

    private static void EnsureToolPairIntegrity(
        HashSet<RuntimeHistoryMessageId> selected,
        IReadOnlyList<RuntimeHistoryMessage> messages,
        Dictionary<string, RuntimeHistoryMessage> calls,
        Dictionary<string, RuntimeHistoryMessage> results)
    {
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var entry in messages)
            {
                if (!selected.Contains(entry.Id))
                {
                    continue;
                }
                var broken = false;
                foreach (var call in entry.Message.Items.OfType<RuntimeToolCallItem>())
                {
                    if (results.TryGetValue(call.Call.InvocationId.Value, out var resultEntry) &&
                        !selected.Contains(resultEntry.Id))
                    {
                        broken = true;
                        break;
                    }
                }
                if (!broken)
                {
                    foreach (var result in entry.Message.Items.OfType<RuntimeToolResultItem>())
                    {
                        if (!calls.TryGetValue(result.Result.InvocationId.Value, out var callEntry) ||
                            !selected.Contains(callEntry.Id))
                        {
                            broken = true;
                            break;
                        }
                    }
                }
                if (broken && selected.Remove(entry.Id))
                {
                    changed = true;
                }
            }
        }
    }

    private static string BuildSummary(
        IReadOnlyList<RuntimeHistoryMessage> omitted,
        string objective,
        string? requiredToolName,
        int maxTokens)
    {
        var omittedResults = new Dictionary<string, RuntimeToolResult>(StringComparer.Ordinal);
        var omittedCalls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in omitted.SelectMany(static entry => entry.Message.Items))
        {
            switch (item)
            {
                case RuntimeToolResultItem result:
                    omittedResults[result.Result.InvocationId.Value] = result.Result;
                    break;
                case RuntimeToolCallItem call:
                    omittedCalls.Add(call.Call.InvocationId.Value);
                    break;
            }
        }

        var progress = new List<string>();
        var completed = new List<string>();
        var failures = new List<string>();
        var outstanding = new List<string>();
        foreach (var entry in omitted)
        {
            foreach (var item in entry.Message.Items)
            {
                switch (item)
                {
                    case RuntimeTextItem text when entry.Message.Role == RuntimeMessageRole.Assistant:
                        progress.Add(Snippet(text.Text));
                        break;
                    case RuntimeToolCallItem call:
                    {
                        // The call line names the tool and its distinguishing arguments, so the model can
                        // tell which work is already done instead of repeating it.
                        var label = $"{call.Call.Name} {FormatCompactArguments(call.Call.Arguments, 64)}";
                        if (!omittedResults.TryGetValue(call.Call.InvocationId.Value, out var result))
                        {
                            outstanding.Add($"{label} (no result yet)");
                        }
                        else if (result.Success)
                        {
                            var truncTag = result.Details?.Truncated == true ? " [truncated]" : string.Empty;
                            completed.Add($"{label}{truncTag} => {Snippet(result.Text, 64)}");
                        }
                        else
                        {
                            failures.Add($"{label} => {Snippet(result.Error?.Message ?? result.Text, 64)}");
                        }
                        break;
                    }
                    case RuntimeToolResultItem result when !omittedCalls.Contains(result.Result.InvocationId.Value):
                        // Its call is still visible, so the id is enough to pair them.
                        var resultTruncTag = result.Result.Success && result.Result.Details?.Truncated == true
                            ? " [truncated]"
                            : string.Empty;
                        (result.Result.Success ? completed : failures).Add(
                            $"{result.Result.InvocationId.Value}{resultTruncTag} => {Snippet(result.Result.Error?.Message ?? result.Result.Text, 64)}");
                        break;
                }
            }
        }

        var builder = new StringBuilder();
        builder.AppendLine("[C5 deterministic local summary; non-authoritative model context]");
        builder.AppendLine(
            "Earlier messages were removed to fit the context window. The tool calls under CompletedToolCalls " +
            "have already run; do not repeat them unless you need a result again.");
        AppendSection(builder, "Goal", [Snippet(objective)], 1);
        AppendSection(builder, "Constraints", requiredToolName == null ? [] : [$"Required tool: {requiredToolName}"], 1);
        AppendSection(builder, "Progress", progress, 12);
        AppendSection(builder, "FailedAttempts", failures, 12);
        AppendSection(builder, "OutstandingTasks", outstanding, 12);
        // The finished calls come last and take what is left of the budget, newest
        // first, so a tight budget drops the oldest of them and nothing else.
        const int HeaderTokens = 24;
        var remaining = maxTokens - RuntimeTokenEstimator.Estimate(builder.ToString()) - HeaderTokens;
        var kept = 0;
        for (var index = completed.Count - 1; index >= 0 && kept < 48; index--)
        {
            var cost = RuntimeTokenEstimator.Estimate(completed[index]) + 2;
            if (cost > remaining)
            {
                break;
            }
            remaining -= cost;
            kept++;
        }
        AppendSection(builder, "CompletedToolCalls", completed, kept);
        return RuntimeHistory.Bound(builder.ToString(), maxTokens, out _);
    }

    /// <summary>Lists the most recent <paramref name="limit"/> entries and says how many older ones were left out.</summary>
    private static void AppendSection(StringBuilder builder, string name, IReadOnlyList<string> values, int limit)
    {
        builder.AppendLine(name + ":");
        var entries = values.Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();
        if (entries.Length == 0)
        {
            builder.AppendLine("- none recorded");
            return;
        }
        if (entries.Length > limit)
        {
            builder.AppendLine($"- ({entries.Length - limit} earlier entries not shown)");
        }
        foreach (var value in entries.Skip(Math.Max(0, entries.Length - limit)))
        {
            builder.Append("- ").AppendLine(value);
        }
    }

    private static string FormatCompactArguments(JsonElement arguments, int maxTokens = 64)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return Snippet(arguments.GetRawText(), maxTokens);
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            foreach (var prop in arguments.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(prop.Name);
                WriteCompactArgumentValue(writer, prop.Value);
            }
            writer.WriteEndObject();
        }
        return RuntimeHistory.Bound(Encoding.UTF8.GetString(buffer.WrittenSpan), maxTokens, out _);
    }

    private static void WriteCompactArgumentValue(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = string.Join(' ', (value.GetString() ?? string.Empty)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length > 40 && (text.Contains('/') || text.Contains('\\')))
            {
                writer.WriteStringValue("…" + text[^36..]);
            }
            else if (text.Length > 48)
            {
                writer.WriteStringValue(text[..45] + "…");
            }
            else
            {
                writer.WriteStringValue(text);
            }
            return;
        }
        if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)
        {
            value.WriteTo(writer);
            return;
        }
        writer.WriteStringValue(Snippet(value.GetRawText(), 24));
    }

    private static string Snippet(string? value, int maxTokens = 96)
    {
        var normalized = string.Join(' ', (value ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return RuntimeHistory.Bound(normalized, maxTokens, out _);
    }

    private static IReadOnlyList<RuntimeContextPartitionUsage> BuildPartitionUsage(
        IReadOnlyList<RuntimeHistoryMessage> messages,
        int totalBudget)
    {
        var usage = Enum.GetValues<RuntimeContextPartition>()
            .ToDictionary(static partition => partition, static _ => 0);
        foreach (var entry in messages)
        {
            var partition = entry.Message.Role switch
            {
                RuntimeMessageRole.System => RuntimeContextPartition.Constraints,
                RuntimeMessageRole.User => RuntimeContextPartition.LatestUser,
                RuntimeMessageRole.Tool => RuntimeContextPartition.ToolState,
                _ => RuntimeContextPartition.RecentTrajectory
            };
            usage[partition] += RuntimeTokenEstimator.Estimate(entry.Message);
        }
        return Array.AsReadOnly(new[]
        {
            new RuntimeContextPartitionUsage(RuntimeContextPartition.Goal, totalBudget / 10, usage[RuntimeContextPartition.Goal]),
            new RuntimeContextPartitionUsage(RuntimeContextPartition.Constraints, totalBudget / 5, usage[RuntimeContextPartition.Constraints]),
            new RuntimeContextPartitionUsage(RuntimeContextPartition.LatestUser, totalBudget * 15 / 100, usage[RuntimeContextPartition.LatestUser]),
            new RuntimeContextPartitionUsage(RuntimeContextPartition.ToolState, totalBudget / 4, usage[RuntimeContextPartition.ToolState]),
            new RuntimeContextPartitionUsage(RuntimeContextPartition.RecentTrajectory, totalBudget * 3 / 10, usage[RuntimeContextPartition.RecentTrajectory]),
            new RuntimeContextPartitionUsage(RuntimeContextPartition.Summary, totalBudget / 10, usage[RuntimeContextPartition.Summary])
        });
    }
}
