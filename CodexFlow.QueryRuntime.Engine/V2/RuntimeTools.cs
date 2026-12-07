using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodexFlow.QueryRuntime.Protocol;

namespace CodexFlow.QueryRuntime.Engine.V2;

public enum RuntimeToolConcurrency
{
    Serial = 0,
    ParallelSafe = 1,
    ExclusiveWorkspace = 2
}

public enum RuntimeSandboxKind
{
    None = 0,
    LocalProcess = 1,
    Docker = 2
}

public enum RuntimeNetworkMode
{
    Deny = 0,
    Allow = 1
}

public enum RuntimeWorkspaceMountMode
{
    ReadOnly = 0,
    ReadWrite = 1
}

public sealed record RuntimeSandboxRequirements(
    RuntimeSandboxKind Kind,
    RuntimeNetworkMode Network,
    RuntimeWorkspaceMountMode WorkspaceMount)
{
    public static RuntimeSandboxRequirements None { get; } = new(
        RuntimeSandboxKind.None,
        RuntimeNetworkMode.Deny,
        RuntimeWorkspaceMountMode.ReadOnly);
}

public sealed record RuntimeToolLimits(
    TimeSpan Timeout,
    int MaxOutputBytes,
    long? MemoryBytes = null,
    double? CpuCount = null)
{
    public static RuntimeToolLimits Default { get; } = new(TimeSpan.FromSeconds(60), 1024 * 1024);
}

public sealed record RuntimeToolDefinition(
    RuntimeToolDescriptor Descriptor,
    IReadOnlySet<string> Capabilities,
    RuntimeToolConcurrency Concurrency,
    RuntimeSandboxRequirements Sandbox,
    RuntimeToolLimits Limits);

public interface IRuntimeTool
{
    RuntimeToolDefinition Definition { get; }

    ValueTask<RuntimeToolResult> InvokeAsync(
        RuntimeToolInvocation invocation,
        RuntimeToolExecutionContext context,
        CancellationToken ct);
}

public sealed record RuntimeToolInvocation(
    RuntimeToolCall OriginalCall,
    JsonElement NormalizedArguments,
    ResolvedExecutionPlan Plan);

public sealed record RuntimeSandboxCommand(
    IReadOnlyList<string> Command,
    string WorkingDirectory,
    string? WorkspaceRoot,
    IReadOnlyDictionary<string, string> Environment,
    RuntimeToolLimits Limits,
    RuntimeNetworkMode Network,
    RuntimeWorkspaceMountMode WorkspaceMount);

public sealed record RuntimeSandboxResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    long DurationMs,
    bool Truncated = false,
    string? WorkspaceChangeEvidence = null);

public interface IRuntimeSandbox
{
    RuntimeSandboxKind Kind { get; }

    ValueTask<RuntimeSandboxResult> ExecuteAsync(RuntimeSandboxCommand command, CancellationToken ct);
}

public interface IRuntimeSandboxRouter
{
    IRuntimeSandbox? Resolve(RuntimeSandboxRequirements requirements);
}

public sealed class RuntimeSandboxRouter : IRuntimeSandboxRouter
{
    private readonly IReadOnlyDictionary<RuntimeSandboxKind, IRuntimeSandbox> _sandboxes;

    public RuntimeSandboxRouter(IEnumerable<IRuntimeSandbox> sandboxes)
    {
        ArgumentNullException.ThrowIfNull(sandboxes);
        var resolved = new Dictionary<RuntimeSandboxKind, IRuntimeSandbox>();
        foreach (var sandbox in sandboxes)
        {
            ArgumentNullException.ThrowIfNull(sandbox);
            if (sandbox.Kind == RuntimeSandboxKind.None || !resolved.TryAdd(sandbox.Kind, sandbox))
            {
                throw new ArgumentException($"Duplicate or invalid sandbox kind '{sandbox.Kind}'.", nameof(sandboxes));
            }
        }
        _sandboxes = resolved;
    }

    public IRuntimeSandbox? Resolve(RuntimeSandboxRequirements requirements)
        => requirements.Kind == RuntimeSandboxKind.None
            ? null
            : _sandboxes.GetValueOrDefault(requirements.Kind);
}

public interface IRuntimeToolRegistry
{
    IReadOnlyList<RuntimeToolDescriptor> Descriptors { get; }

    bool TryGet(string canonicalName, out IRuntimeTool? tool);
}

public sealed class RuntimeToolRegistry : IRuntimeToolRegistry
{
    private static readonly Regex CanonicalNamePattern = new(
        "^[a-z][a-z0-9_.-]{0,127}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex MixedCaseCanonicalNamePattern = new(
        "^[a-zA-Z][a-zA-Z0-9_.-]{0,127}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex VersionPattern = new(
        "^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[0-9A-Za-z.-]+)?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly IReadOnlyDictionary<string, IRuntimeTool> _tools;

    /// <summary>Strict registry: canonical names must be lower case.</summary>
    public RuntimeToolRegistry(IEnumerable<IRuntimeTool> tools)
        : this(tools, allowMixedCaseNames: false)
    {
    }

    /// <summary>
    /// With <paramref name="allowMixedCaseNames"/> the registry also accepts ASCII
    /// upper-case letters and keeps the host's original name everywhere; it never
    /// lower-cases names. Names that differ only by case still collide.
    /// </summary>
    public RuntimeToolRegistry(IEnumerable<IRuntimeTool> tools, bool allowMixedCaseNames)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var namePattern = allowMixedCaseNames ? MixedCaseCanonicalNamePattern : CanonicalNamePattern;
        var resolved = new Dictionary<string, IRuntimeTool>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            ValidateDefinition(tool.Definition, namePattern);
            var definition = tool.Definition with
            {
                Descriptor = SnapshotDescriptor(tool.Definition.Descriptor),
                Capabilities = tool.Definition.Capabilities.ToFrozenSet(StringComparer.Ordinal)
            };
            var name = definition.Descriptor.CanonicalName;
            if (!resolved.TryAdd(name, new FrozenRuntimeTool(tool, definition)))
            {
                throw new ArgumentException($"Tool canonical name collision: '{name}'.", nameof(tools));
            }
        }
        _tools = resolved;
        Descriptors = Array.AsReadOnly(resolved.Values
            .Select(static tool => SnapshotDescriptor(tool.Definition.Descriptor))
            .OrderBy(static descriptor => descriptor.CanonicalName, StringComparer.Ordinal)
            .ToArray());
    }

    public IReadOnlyList<RuntimeToolDescriptor> Descriptors { get; }

    public bool TryGet(string canonicalName, out IRuntimeTool? tool)
    {
        tool = null;
        return !string.IsNullOrWhiteSpace(canonicalName) &&
               _tools.TryGetValue(canonicalName.Trim(), out tool);
    }

    private static void ValidateDefinition(RuntimeToolDefinition definition, Regex namePattern)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(definition.Descriptor);
        ArgumentNullException.ThrowIfNull(definition.Capabilities);
        ArgumentNullException.ThrowIfNull(definition.Sandbox);
        ArgumentNullException.ThrowIfNull(definition.Limits);
        var descriptor = definition.Descriptor;
        if (!namePattern.IsMatch(descriptor.CanonicalName))
        {
            throw new ArgumentException($"Invalid canonical tool name '{descriptor.CanonicalName}'.");
        }
        if (!VersionPattern.IsMatch(descriptor.Version))
        {
            throw new ArgumentException($"Invalid semantic tool version '{descriptor.Version}'.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Description);
        RuntimeToolArgumentNormalizer.ValidateSchema(descriptor.InputSchema);
        if (definition.Limits.Timeout <= TimeSpan.Zero || definition.Limits.MaxOutputBytes <= 0)
        {
            throw new ArgumentException("Tool limits must be positive.");
        }
        if (descriptor.SideEffect == RuntimeToolSideEffect.WorkspaceWrite &&
            definition.Sandbox.WorkspaceMount != RuntimeWorkspaceMountMode.ReadWrite)
        {
            throw new ArgumentException("Workspace-writing tools require a read-write workspace plan.");
        }
    }

    private static RuntimeToolDescriptor SnapshotDescriptor(RuntimeToolDescriptor descriptor)
        => descriptor with { InputSchema = descriptor.InputSchema.Clone() };

    private sealed class FrozenRuntimeTool(
        IRuntimeTool inner,
        RuntimeToolDefinition definition) : IRuntimeTool
    {
        public RuntimeToolDefinition Definition { get; } = definition;

        public ValueTask<RuntimeToolResult> InvokeAsync(
            RuntimeToolInvocation invocation,
            RuntimeToolExecutionContext context,
            CancellationToken ct)
            => inner.InvokeAsync(invocation, context, ct);
    }
}

public sealed class RuntimeToolRouter(IRuntimeToolRegistry registry)
{
    private readonly IRuntimeToolRegistry _registry = registry ?? throw new ArgumentNullException(nameof(registry));

    public bool TryRoute(string canonicalName, out IRuntimeTool? tool)
        => _registry.TryGet(canonicalName, out tool);
}

public enum RuntimeToolArgumentValidationMode
{
    Strict = 0,
    CoerceSafe = 1
}

public static class RuntimeToolArgumentNormalizer
{
    private const int MaxSchemaDepth = 64;

    public static RuntimeNormalizedArguments NormalizeAndValidate(
        JsonElement schema,
        JsonElement arguments)
        => NormalizeAndValidate(schema, arguments, RuntimeToolArgumentValidationMode.Strict);

    public static RuntimeNormalizedArguments NormalizeAndValidate(
        JsonElement schema,
        JsonElement arguments,
        RuntimeToolArgumentValidationMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }
        ValidateSchema(schema);
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw new RuntimeToolPreparationException(new RuntimeError(
                RuntimeErrorCategory.MalformedToolArguments,
                "tool_arguments_not_object",
                "Tool arguments must be a JSON object."));
        }

        var normalizedInput = ValidateAndNormalizeValue(schema, schema, arguments, "$", mode, depth: 0);
        var normalizedBytes = Canonicalize(normalizedInput);
        using var document = JsonDocument.Parse(normalizedBytes);
        var normalized = document.RootElement.Clone();
        var digest = Convert.ToHexString(SHA256.HashData(normalizedBytes)).ToLowerInvariant();
        return new RuntimeNormalizedArguments(normalized, digest);
    }

    public static void ValidateSchema(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String ||
            !string.Equals(type.GetString(), "object", StringComparison.Ordinal))
        {
            throw new ArgumentException("Tool input schema must be a JSON Schema object with type=object.");
        }
        ValidateSchemaNode(schema, "$", depth: 0);
    }

    private static void ValidateSchemaNode(JsonElement schema, string path, int depth)
    {
        if (depth > MaxSchemaDepth)
        {
            throw new ArgumentException($"Schema at '{path}' is nested too deeply.");
        }
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return;
        }
        if (schema.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"Schema node '{path}' must be an object.");
        }
        if (schema.TryGetProperty("$ref", out var refValue) &&
            (refValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(refValue.GetString())))
        {
            throw new ArgumentException($"Schema $ref at '{path}' must be a non-empty string.");
        }
        if (schema.TryGetProperty("type", out var type) &&
            type.ValueKind != JsonValueKind.String &&
            !TryGetNullableUnionType(type, out _))
        {
            throw new ArgumentException(
                $"Schema type at '{path}' must be a string or a two-member union of one supported type and null.");
        }
        if (schema.TryGetProperty("properties", out var properties))
        {
            if (properties.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException($"Schema properties at '{path}' must be an object.");
            }
            foreach (var property in properties.EnumerateObject())
            {
                ValidateSchemaNode(property.Value, path + "." + property.Name, depth + 1);
            }
        }
        foreach (var defsKeyword in (ReadOnlySpan<string>)["$defs", "definitions"])
        {
            if (!schema.TryGetProperty(defsKeyword, out var defs))
            {
                continue;
            }
            if (defs.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException($"Schema {defsKeyword} at '{path}' must be an object.");
            }
            foreach (var entry in defs.EnumerateObject())
            {
                ValidateSchemaNode(entry.Value, $"{path}.{defsKeyword}.{entry.Name}", depth + 1);
            }
        }
        if (schema.TryGetProperty("items", out var items))
        {
            ValidateSchemaNode(items, path + "[]", depth + 1);
        }
        foreach (var unionKeyword in (ReadOnlySpan<string>)["anyOf", "oneOf"])
        {
            if (!schema.TryGetProperty(unionKeyword, out var branches))
            {
                continue;
            }
            if (branches.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException($"Schema {unionKeyword} at '{path}' must be an array.");
            }
            var branchIndex = 0;
            foreach (var branch in branches.EnumerateArray())
            {
                ValidateSchemaNode(branch, $"{path}.{unionKeyword}[{branchIndex++}]", depth + 1);
            }
        }
        if (schema.TryGetProperty("required", out var required) &&
            (required.ValueKind != JsonValueKind.Array ||
             required.EnumerateArray().Any(static value => value.ValueKind != JsonValueKind.String)))
        {
            throw new ArgumentException($"Schema required at '{path}' must be a string array.");
        }
        if (schema.TryGetProperty("additionalProperties", out var additional) &&
            additional.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ArgumentException($"Only boolean additionalProperties is supported at '{path}'.");
        }
    }

    private static readonly FrozenSet<string> NullableUnionMemberTypes = new[]
    {
        "object", "array", "string", "integer", "number", "boolean"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Accepts exactly two distinct string members, one "null" and one supported
    /// non-null primitive type, in either order. Anything else is not a union.
    /// </summary>
    private static bool TryGetNullableUnionType(JsonElement type, out string nonNullType)
    {
        nonNullType = string.Empty;
        if (type.ValueKind != JsonValueKind.Array || type.GetArrayLength() != 2)
        {
            return false;
        }
        var first = type[0];
        var second = type[1];
        if (first.ValueKind != JsonValueKind.String || second.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        var a = first.GetString()!;
        var b = second.GetString()!;
        var other = a == "null" ? b : b == "null" ? a : null;
        if (other == null || other == "null" || !NullableUnionMemberTypes.Contains(other))
        {
            return false;
        }
        nonNullType = other;
        return true;
    }

    private static JsonElement ValidateAndNormalizeValue(
        JsonElement rootSchema,
        JsonElement schema,
        JsonElement value,
        string path,
        RuntimeToolArgumentValidationMode mode,
        int depth)
    {
        if (depth > MaxSchemaDepth)
        {
            throw Malformed("tool_argument_schema_unsupported", $"Schema evaluation exceeded max depth at '{path}'.");
        }
        if (schema.ValueKind == JsonValueKind.True)
        {
            return value;
        }
        if (schema.ValueKind == JsonValueKind.False)
        {
            throw Malformed("tool_argument_schema_rejected", $"Argument '{path}' is forbidden by schema.");
        }
        if (schema.TryGetProperty("$ref", out var refElement))
        {
            var resolved = ResolveLocalRef(rootSchema, refElement.GetString(), path);
            return ValidateAndNormalizeValue(rootSchema, resolved, value, path, mode, depth + 1);
        }

        if (schema.TryGetProperty("anyOf", out var anyOfBranches))
        {
            RuntimeToolPreparationException? firstFailure = null;
            JsonElement? matched = null;
            foreach (var branch in anyOfBranches.EnumerateArray())
            {
                try
                {
                    matched = ValidateAndNormalizeValue(rootSchema, branch, value, path, mode, depth + 1);
                    break;
                }
                catch (RuntimeToolPreparationException ex)
                {
                    firstFailure ??= ex;
                }
            }
            if (matched is not { } anyOfResult)
            {
                throw firstFailure ?? Malformed("tool_argument_union_mismatch", $"Argument '{path}' did not match anyOf schema.");
            }
            value = anyOfResult;
        }

        if (schema.TryGetProperty("oneOf", out var oneOfBranches))
        {
            RuntimeToolPreparationException? firstFailure = null;
            JsonElement? matched = null;
            var matchCount = 0;
            foreach (var branch in oneOfBranches.EnumerateArray())
            {
                try
                {
                    var candidate = ValidateAndNormalizeValue(rootSchema, branch, value, path, mode, depth + 1);
                    matched ??= candidate;
                    matchCount++;
                }
                catch (RuntimeToolPreparationException ex)
                {
                    firstFailure ??= ex;
                }
            }
            if (matchCount == 0)
            {
                throw firstFailure ?? Malformed("tool_argument_union_mismatch", $"Argument '{path}' did not match oneOf schema.");
            }
            if (matchCount > 1)
            {
                throw Malformed("tool_argument_oneof_ambiguous", $"Argument '{path}' matched multiple oneOf branches.");
            }
            value = matched!.Value;
        }

        if (schema.TryGetProperty("type", out var typeElement))
        {
            string? type;
            if (typeElement.ValueKind == JsonValueKind.String)
            {
                type = typeElement.GetString();
            }
            else if (TryGetNullableUnionType(typeElement, out var nonNullType))
            {
                // null matches the union; enum (if any) still applies below.
                type = value.ValueKind == JsonValueKind.Null ? "null" : nonNullType;
            }
            else
            {
                throw Malformed("tool_argument_schema_unsupported", $"Schema type at '{path}' is not supported.");
            }

            if (mode == RuntimeToolArgumentValidationMode.CoerceSafe)
            {
                value = TryCoerceScalar(type, value);
            }

            var valid = type switch
            {
                "object" => value.ValueKind == JsonValueKind.Object,
                "array" => value.ValueKind == JsonValueKind.Array,
                "string" => value.ValueKind == JsonValueKind.String,
                "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                "number" => value.ValueKind == JsonValueKind.Number,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "null" => value.ValueKind == JsonValueKind.Null,
                _ => false
            };
            if (!valid)
            {
                throw Malformed("tool_argument_type_mismatch", $"Argument '{path}' does not match schema type '{type}'.");
            }
        }
        if (schema.TryGetProperty("enum", out var enumValues) &&
            enumValues.ValueKind == JsonValueKind.Array &&
            !enumValues.EnumerateArray().Any(candidate => JsonElement.DeepEquals(candidate, value)))
        {
            throw Malformed("tool_argument_enum_mismatch", $"Argument '{path}' is not an allowed enum value.");
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            var propertySchemas = schema.TryGetProperty("properties", out var properties)
                ? properties
                : default;
            if (schema.TryGetProperty("required", out var required))
            {
                foreach (var requiredName in required.EnumerateArray().Select(static item => item.GetString()!))
                {
                    if (!value.TryGetProperty(requiredName, out _))
                    {
                        throw Malformed("tool_argument_required_missing", $"Required argument '{path}.{requiredName}' is missing.");
                    }
                }
            }
            var allowAdditional = !schema.TryGetProperty("additionalProperties", out var additional) || additional.GetBoolean();
            var normalizedProperties = mode == RuntimeToolArgumentValidationMode.CoerceSafe
                ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : null;
            var changed = false;
            foreach (var property in value.EnumerateObject())
            {
                if (propertySchemas.ValueKind == JsonValueKind.Object && propertySchemas.TryGetProperty(property.Name, out var propertySchema))
                {
                    var normalizedProp = ValidateAndNormalizeValue(
                        rootSchema,
                        propertySchema,
                        property.Value,
                        path + "." + property.Name,
                        mode,
                        depth + 1);
                    if (normalizedProperties != null)
                    {
                        normalizedProperties[property.Name] = normalizedProp;
                        if (!JsonElement.DeepEquals(normalizedProp, property.Value))
                        {
                            changed = true;
                        }
                    }
                }
                else if (!allowAdditional)
                {
                    throw Malformed("tool_argument_unknown_property", $"Argument '{path}.{property.Name}' is not allowed.");
                }
                else if (normalizedProperties != null)
                {
                    normalizedProperties[property.Name] = property.Value;
                }
            }
            if (changed && normalizedProperties != null)
            {
                value = BuildObjectElement(normalizedProperties);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var itemSchema))
        {
            var index = 0;
            var normalizedItems = mode == RuntimeToolArgumentValidationMode.CoerceSafe
                ? new List<JsonElement>()
                : null;
            var changed = false;
            foreach (var item in value.EnumerateArray())
            {
                var normalizedItem = ValidateAndNormalizeValue(
                    rootSchema,
                    itemSchema,
                    item,
                    $"{path}[{index++}]",
                    mode,
                    depth + 1);
                if (normalizedItems != null)
                {
                    normalizedItems.Add(normalizedItem);
                    if (!JsonElement.DeepEquals(normalizedItem, item))
                    {
                        changed = true;
                    }
                }
            }
            if (changed && normalizedItems != null)
            {
                value = BuildArrayElement(normalizedItems);
            }
        }
        return value;
    }

    private static JsonElement ResolveLocalRef(JsonElement rootSchema, string? reference, string path)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw Malformed("tool_argument_schema_unsupported", $"Empty $ref at '{path}'.");
        }
        string? containerName = null;
        string? defName = null;
        if (reference.StartsWith("#/$defs/", StringComparison.Ordinal))
        {
            containerName = "$defs";
            defName = reference["#/$defs/".Length..];
        }
        else if (reference.StartsWith("#/definitions/", StringComparison.Ordinal))
        {
            containerName = "definitions";
            defName = reference["#/definitions/".Length..];
        }
        if (containerName != null && !string.IsNullOrWhiteSpace(defName) &&
            rootSchema.TryGetProperty(containerName, out var container) &&
            container.ValueKind == JsonValueKind.Object &&
            container.TryGetProperty(defName, out var target))
        {
            return target;
        }
        throw Malformed("tool_argument_schema_unsupported", $"Unsupported or unresolved $ref '{reference}' at '{path}'.");
    }

    private static JsonElement TryCoerceScalar(string? targetType, JsonElement value)
    {
        switch (targetType)
        {
            case "integer":
                if (value.ValueKind == JsonValueKind.Number)
                {
                    if (value.TryGetInt64(out _))
                    {
                        return value;
                    }
                    if (value.TryGetDecimal(out var dec) &&
                        dec == decimal.Truncate(dec) &&
                        dec >= long.MinValue &&
                        dec <= long.MaxValue)
                    {
                        return ParseJsonScalar(((long)dec).ToString(CultureInfo.InvariantCulture));
                    }
                    if (value.TryGetDouble(out var dbl) &&
                        double.IsFinite(dbl) &&
                        dbl == Math.Truncate(dbl) &&
                        dbl >= -9223372036854775808.0 &&
                        dbl < 9223372036854774784.0)
                    {
                        return ParseJsonScalar(((long)dbl).ToString(CultureInfo.InvariantCulture));
                    }
                }
                else if (value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(text) &&
                        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedInt))
                    {
                        return ParseJsonScalar(parsedInt.ToString(CultureInfo.InvariantCulture));
                    }
                }
                break;

            case "number":
                if (value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDec))
                        {
                            return ParseJsonScalar(parsedDec.ToString(CultureInfo.InvariantCulture));
                        }
                        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDbl) &&
                            double.IsFinite(parsedDbl))
                        {
                            return ParseJsonScalar(parsedDbl.ToString("G17", CultureInfo.InvariantCulture));
                        }
                    }
                }
                break;

            case "boolean":
                if (value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString()?.Trim();
                    if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        return ParseJsonScalar("true");
                    }
                    if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase))
                    {
                        return ParseJsonScalar("false");
                    }
                }
                break;
        }
        return value;
    }

    private static JsonElement ParseJsonScalar(string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson);
        return document.RootElement.Clone();
    }

    private static JsonElement BuildObjectElement(Dictionary<string, JsonElement> properties)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach (var (name, val) in properties.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(name);
                val.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static JsonElement BuildArrayElement(List<JsonElement> items)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartArray();
            foreach (var item in items)
            {
                item.WriteTo(writer);
            }
            writer.WriteEndArray();
        }
        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    internal static string ComputeCanonicalDigest(JsonElement value)
        => Convert.ToHexString(SHA256.HashData(Canonicalize(value))).ToLowerInvariant();

    private static byte[] Canonicalize(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            WriteCanonical(writer, value);
        }
        return stream.ToArray();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject().OrderBy(static item => item.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value);
            }
            writer.WriteEndObject();
            return;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
            {
                WriteCanonical(writer, item);
            }
            writer.WriteEndArray();
            return;
        }
        value.WriteTo(writer);
    }

    private static RuntimeToolPreparationException Malformed(string code, string message)
        => new(new RuntimeError(RuntimeErrorCategory.MalformedToolArguments, code, message));
}

public sealed record RuntimeNormalizedArguments(JsonElement Value, string Sha256Digest);

public enum RuntimeToolPolicyDecisionKind
{
    Allow = 0,
    Deny = 1,
    RequireApproval = 2
}

public sealed record RuntimeToolPolicyDecision(
    RuntimeToolPolicyDecisionKind Kind,
    string Reason,
    IReadOnlySet<string>? EffectiveCapabilities = null,
    RuntimeSandboxRequirements? Sandbox = null,
    TimeSpan? ApprovalLifetime = null)
{
    public static RuntimeToolPolicyDecision Allow(string reason = "allowed")
        => new(RuntimeToolPolicyDecisionKind.Allow, reason);

    public static RuntimeToolPolicyDecision Deny(string reason)
        => new(RuntimeToolPolicyDecisionKind.Deny, reason);

    public static RuntimeToolPolicyDecision RequireApproval(string reason, TimeSpan? lifetime = null)
        => new(RuntimeToolPolicyDecisionKind.RequireApproval, reason, ApprovalLifetime: lifetime);
}

public sealed record RuntimeToolPolicyContext(
    RuntimeToolDefinition Tool,
    RuntimeToolCall Call,
    RuntimeNormalizedArguments Arguments,
    RuntimeToolExecutionContext Execution);

public interface IRuntimeToolPolicyEvaluator
{
    ValueTask<RuntimeToolPolicyDecision> EvaluateAsync(RuntimeToolPolicyContext context, CancellationToken ct);
}

public sealed class RuntimeToolPolicyChain(IEnumerable<IRuntimeToolPolicyEvaluator> evaluators)
    : IRuntimeToolPolicyEvaluator
{
    private readonly IReadOnlyList<IRuntimeToolPolicyEvaluator> _evaluators =
        (evaluators ?? throw new ArgumentNullException(nameof(evaluators))).ToArray();

    public async ValueTask<RuntimeToolPolicyDecision> EvaluateAsync(
        RuntimeToolPolicyContext context,
        CancellationToken ct)
    {
        var effectiveCapabilities = new HashSet<string>(context.Tool.Capabilities, StringComparer.Ordinal);
        var sandbox = context.Tool.Sandbox;
        var approval = false;
        var approvalReason = string.Empty;
        TimeSpan? approvalLifetime = null;
        foreach (var evaluator in _evaluators)
        {
            var decision = await evaluator.EvaluateAsync(context, ct).ConfigureAwait(false) ??
                           RuntimeToolPolicyDecision.Deny("A policy evaluator returned no decision.");
            if (decision.Kind == RuntimeToolPolicyDecisionKind.Deny)
            {
                return decision;
            }
            if (decision.EffectiveCapabilities != null)
            {
                effectiveCapabilities.IntersectWith(decision.EffectiveCapabilities);
            }
            if (decision.Sandbox != null)
            {
                sandbox = decision.Sandbox;
            }
            if (decision.Kind == RuntimeToolPolicyDecisionKind.RequireApproval)
            {
                approval = true;
                approvalReason = decision.Reason;
                approvalLifetime = decision.ApprovalLifetime;
            }
        }
        return new RuntimeToolPolicyDecision(
            approval ? RuntimeToolPolicyDecisionKind.RequireApproval : RuntimeToolPolicyDecisionKind.Allow,
            approval ? approvalReason : "All policy evaluators allowed the invocation.",
            effectiveCapabilities,
            sandbox,
            approvalLifetime);
    }
}

public sealed class RuntimeAllowToolPolicy : IRuntimeToolPolicyEvaluator
{
    public ValueTask<RuntimeToolPolicyDecision> EvaluateAsync(RuntimeToolPolicyContext context, CancellationToken ct)
        => ValueTask.FromResult(RuntimeToolPolicyDecision.Allow());
}

public sealed record RuntimeApprovalBinding(string Scope, string Nonce, DateTimeOffset ExpiresAt);

public sealed record ResolvedExecutionPlan(
    string AttemptId,
    string ToolCanonicalName,
    string ToolVersion,
    JsonElement NormalizedArguments,
    string NormalizedArgumentsDigest,
    string? WorkspaceIdentity,
    string PolicyVersion,
    string Profile,
    string ExecutionMode,
    IReadOnlySet<string> EffectiveCapabilities,
    RuntimeSandboxRequirements Sandbox,
    RuntimeToolLimits Limits,
    RuntimeToolConcurrency Concurrency,
    RuntimeApprovalBinding? Approval);

public enum RuntimeToolPreparationKind
{
    Ready = 0,
    Denied = 1
}

public sealed record RuntimePreparedToolInvocation(
    RuntimeToolPreparationKind Kind,
    RuntimeToolCall Call,
    IRuntimeTool? Tool,
    ResolvedExecutionPlan? Plan,
    RuntimeToolResult? Observation)
{
    public bool RequiresApproval => Plan?.Approval != null;
}

public interface IRuntimeToolExecutionPipeline
{
    IReadOnlyList<RuntimeToolDescriptor> Descriptors { get; }

    ValueTask<RuntimePreparedToolInvocation> PrepareAsync(
        RuntimeToolCall call,
        RuntimeToolExecutionContext context,
        CancellationToken ct);

    ValueTask<RuntimeToolResult> ExecuteAsync(
        RuntimePreparedToolInvocation prepared,
        RuntimeToolExecutionContext context,
        CancellationToken ct);
}

public sealed class RuntimeToolExecutionPipeline : IRuntimeToolExecutionPipeline
{
    private readonly RuntimeToolRouter _router;
    private readonly IRuntimeToolPolicyEvaluator _policy;
    private readonly IRuntimeSandboxRouter _sandboxes;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string> _nonceFactory;
    private readonly RuntimeToolArgumentValidationMode _argumentValidationMode;

    public RuntimeToolExecutionPipeline(
        IRuntimeToolRegistry registry,
        IRuntimeToolPolicyEvaluator policy,
        IRuntimeSandboxRouter? sandboxes = null,
        TimeProvider? timeProvider = null,
        Func<string>? nonceFactory = null)
        : this(
            registry,
            policy,
            sandboxes,
            timeProvider,
            nonceFactory,
            RuntimeToolArgumentValidationMode.Strict)
    {
    }

    public RuntimeToolExecutionPipeline(
        IRuntimeToolRegistry registry,
        IRuntimeToolPolicyEvaluator policy,
        IRuntimeSandboxRouter? sandboxes,
        TimeProvider? timeProvider,
        Func<string>? nonceFactory,
        RuntimeToolArgumentValidationMode argumentValidationMode)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (!Enum.IsDefined(argumentValidationMode))
        {
            throw new ArgumentOutOfRangeException(nameof(argumentValidationMode));
        }
        _router = new RuntimeToolRouter(registry);
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _sandboxes = sandboxes ?? new RuntimeSandboxRouter([]);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _nonceFactory = nonceFactory ?? (static () =>
            Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());
        _argumentValidationMode = argumentValidationMode;
        Descriptors = registry.Descriptors;
    }

    public IReadOnlyList<RuntimeToolDescriptor> Descriptors { get; }

    public async ValueTask<RuntimePreparedToolInvocation> PrepareAsync(
        RuntimeToolCall call,
        RuntimeToolExecutionContext context,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!_router.TryRoute(call.Name, out var tool) || tool == null)
        {
            return Denied(call, RuntimeErrorCategory.UnknownTool, "unknown_tool", $"Unknown tool '{call.Name}'.");
        }

        RuntimeNormalizedArguments normalized;
        try
        {
            normalized = RuntimeToolArgumentNormalizer.NormalizeAndValidate(
                tool.Definition.Descriptor.InputSchema,
                call.Arguments,
                _argumentValidationMode);
        }
        catch (RuntimeToolPreparationException ex)
        {
            return Denied(call, ex.Error.Category, ex.Error.Code, ex.Error.Message);
        }

        RuntimeToolPolicyDecision decision;
        try
        {
            decision = await _policy.EvaluateAsync(
                new RuntimeToolPolicyContext(tool.Definition, call, normalized, context),
                ct).ConfigureAwait(false) ?? RuntimeToolPolicyDecision.Deny("The policy returned no decision.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Denied(call, RuntimeErrorCategory.PolicyDenied, "policy_evaluation_failed", ex.Message);
        }
        if (decision.Kind == RuntimeToolPolicyDecisionKind.Deny)
        {
            return Denied(call, RuntimeErrorCategory.PolicyDenied, "tool_policy_denied", decision.Reason);
        }

        var sandbox = decision.Sandbox ?? tool.Definition.Sandbox;
        if (sandbox.Kind != RuntimeSandboxKind.None && _sandboxes.Resolve(sandbox) == null)
        {
            return Denied(
                call,
                RuntimeErrorCategory.SandboxDenied,
                "sandbox_unavailable",
                $"Sandbox '{sandbox.Kind}' is unavailable for tool '{tool.Definition.Descriptor.CanonicalName}'.");
        }

        var now = _timeProvider.GetUtcNow();
        var attemptId = _nonceFactory();
        RuntimeApprovalBinding? approval = null;
        if (decision.Kind == RuntimeToolPolicyDecisionKind.RequireApproval)
        {
            var lifetime = decision.ApprovalLifetime.GetValueOrDefault(TimeSpan.FromMinutes(5));
            if (lifetime <= TimeSpan.Zero)
            {
                return Denied(call, RuntimeErrorCategory.PolicyDenied, "invalid_approval_lifetime", "Approval lifetime must be positive.");
            }
            approval = new RuntimeApprovalBinding(
                $"{context.Policy.Profile}:{tool.Definition.Descriptor.CanonicalName}:{normalized.Sha256Digest}",
                _nonceFactory(),
                now.Add(lifetime));
        }

        var plan = new ResolvedExecutionPlan(
            attemptId,
            tool.Definition.Descriptor.CanonicalName,
            tool.Definition.Descriptor.Version,
            normalized.Value,
            normalized.Sha256Digest,
            context.Environment.WorkspaceIdentity,
            context.Policy.Version,
            context.Policy.Profile,
            context.Environment.ExecutionMode,
            (decision.EffectiveCapabilities ?? tool.Definition.Capabilities)
                .ToFrozenSet(StringComparer.Ordinal),
            sandbox,
            tool.Definition.Limits,
            tool.Definition.Concurrency,
            approval);
        return new RuntimePreparedToolInvocation(RuntimeToolPreparationKind.Ready, call, tool, plan, null);
    }

    public async ValueTask<RuntimeToolResult> ExecuteAsync(
        RuntimePreparedToolInvocation prepared,
        RuntimeToolExecutionContext context,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (prepared.Kind != RuntimeToolPreparationKind.Ready || prepared.Tool == null || prepared.Plan == null)
        {
            return prepared.Observation ?? Failure(
                prepared.Call,
                RuntimeErrorCategory.RuntimeInvariantViolation,
                "tool_not_prepared",
                "The invocation was not prepared for execution.");
        }
        var plan = prepared.Plan;
        if (plan.Approval is { } approval && _timeProvider.GetUtcNow() > approval.ExpiresAt)
        {
            return Failure(prepared.Call, RuntimeErrorCategory.ApprovalTimeout, "approval_expired", "Tool approval expired before execution.");
        }
        var sandbox = _sandboxes.Resolve(plan.Sandbox);
        var executionContext = context with { Plan = plan, Sandbox = sandbox };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(plan.Limits.Timeout);
        try
        {
            var result = await prepared.Tool.InvokeAsync(
                new RuntimeToolInvocation(prepared.Call, plan.NormalizedArguments, plan),
                executionContext,
                timeout.Token).ConfigureAwait(false);
            return result == null
                ? Failure(prepared.Call, RuntimeErrorCategory.ToolFailed, "null_tool_result", "The tool returned no observation.")
                : BoundResult(result, plan.Limits.MaxOutputBytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return Failure(
                prepared.Call,
                RuntimeErrorCategory.SandboxTimeout,
                "tool_timeout",
                $"Tool execution exceeded {plan.Limits.Timeout}.",
                RuntimeToolOutcome.TimedOut);
        }
        catch (TimeoutException ex)
        {
            return Failure(prepared.Call, RuntimeErrorCategory.SandboxTimeout, "tool_timeout", ex.Message, RuntimeToolOutcome.TimedOut);
        }
        catch (Exception ex)
        {
            return Failure(prepared.Call, RuntimeErrorCategory.ToolFailed, "tool_execution_failed", ex.Message);
        }
    }

    private static RuntimePreparedToolInvocation Denied(
        RuntimeToolCall call,
        RuntimeErrorCategory category,
        string code,
        string message)
        => new(RuntimeToolPreparationKind.Denied, call, null, null, Failure(call, category, code, message, RuntimeToolOutcome.Denied));

    private static RuntimeToolResult Failure(
        RuntimeToolCall call,
        RuntimeErrorCategory category,
        string code,
        string message,
        RuntimeToolOutcome outcome = RuntimeToolOutcome.Failed)
        => new(
            call.InvocationId,
            null,
            false,
            new RuntimeError(category, code, message),
            Details: new RuntimeToolResultDetails(outcome));

    private static RuntimeToolResult BoundResult(RuntimeToolResult result, int maxOutputBytes)
    {
        var text = BoundResultText(result.Text, maxOutputBytes, out var textTruncated);
        var details = result.Details ?? new RuntimeToolResultDetails(
            result.Success ? RuntimeToolOutcome.Succeeded : RuntimeToolOutcome.Failed);
        var stdout = BoundUtf8(details.StandardOutput, maxOutputBytes, out var stdoutTruncated);
        var stderr = BoundUtf8(details.StandardError, maxOutputBytes, out var stderrTruncated);
        return result with
        {
            Text = text,
            Details = details with
            {
                StandardOutput = stdout,
                StandardError = stderr,
                Truncated = details.Truncated || textTruncated || stdoutTruncated || stderrTruncated
            }
        };
    }

    private static string? BoundResultText(string? value, int maxBytes, out bool truncated)
    {
        truncated = false;
        if (value == null)
        {
            return null;
        }
        var originalBytes = Encoding.UTF8.GetByteCount(value);
        if (originalBytes <= maxBytes)
        {
            return value;
        }
        truncated = true;
        if (maxBytes < 256)
        {
            return BoundUtf8Prefix(value, maxBytes);
        }

        var notice = $"\n... [output truncated: original {originalBytes} bytes, limit {maxBytes} bytes; narrow your query or paginate] ...\n";
        var noticeBytes = Encoding.UTF8.GetByteCount(notice);
        if (noticeBytes + 64 > maxBytes)
        {
            return BoundUtf8Prefix(value, maxBytes);
        }

        var contentBudget = maxBytes - noticeBytes;
        var headBudget = (contentBudget * 3) / 4;
        var tailBudget = contentBudget - headBudget;

        var headChars = 0;
        var headBytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (headBytes + runeBytes > headBudget)
            {
                break;
            }
            headBytes += runeBytes;
            headChars += rune.Utf16SequenceLength;
        }

        var tailStart = value.Length;
        var tailBytes = 0;
        while (tailStart > headChars)
        {
            Rune.DecodeLastFromUtf16(value.AsSpan(headChars, tailStart - headChars), out var rune, out var charsConsumed);
            var runeBytes = rune.Utf8SequenceLength;
            if (tailBytes + runeBytes > tailBudget)
            {
                break;
            }
            tailBytes += runeBytes;
            tailStart -= charsConsumed;
        }

        return string.Concat(value.AsSpan(0, headChars), notice, value.AsSpan(tailStart));
    }

    private static string? BoundUtf8(string? value, int maxBytes, out bool truncated)
    {
        truncated = false;
        if (value == null || Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }
        truncated = true;
        return BoundUtf8Prefix(value, maxBytes);
    }

    private static string BoundUtf8Prefix(string value, int maxBytes)
    {
        var chars = 0;
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > maxBytes)
            {
                break;
            }
            bytes += runeBytes;
            chars += rune.Utf16SequenceLength;
        }
        return value[..chars];
    }
}

public sealed class RuntimeToolScheduler
{
    private static readonly RuntimeKeyedSemaphore ConcurrencyLocks = new();

    public async Task<IReadOnlyList<RuntimeToolResult>> ExecuteAsync(
        IReadOnlyList<RuntimeScheduledToolInvocation> invocations,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocations);
        var results = new RuntimeToolResult[invocations.Count];
        for (var index = 0; index < invocations.Count;)
        {
            if (invocations[index].Concurrency != RuntimeToolConcurrency.ParallelSafe)
            {
                results[index] = await ExecuteConstrainedAsync(invocations[index], ct).ConfigureAwait(false);
                index++;
                continue;
            }
            var start = index;
            while (index < invocations.Count && invocations[index].Concurrency == RuntimeToolConcurrency.ParallelSafe)
            {
                index++;
            }
            var tasks = invocations
                .Skip(start)
                .Take(index - start)
                .Select(invocation => invocation.Execute(ct).AsTask())
                .ToArray();
            var batch = await Task.WhenAll(tasks).ConfigureAwait(false);
            Array.Copy(batch, 0, results, start, batch.Length);
        }
        return Array.AsReadOnly(results);
    }

    private static async ValueTask<RuntimeToolResult> ExecuteConstrainedAsync(
        RuntimeScheduledToolInvocation invocation,
        CancellationToken ct)
    {
        var key = invocation.Concurrency switch
        {
            RuntimeToolConcurrency.Serial => "tool:" +
                (string.IsNullOrWhiteSpace(invocation.ConcurrencyKey)
                    ? "default"
                    : invocation.ConcurrencyKey),
            RuntimeToolConcurrency.ExclusiveWorkspace => "workspace:" +
                (string.IsNullOrWhiteSpace(invocation.WorkspaceIdentity)
                    ? "default"
                    : invocation.WorkspaceIdentity),
            _ => null
        };
        if (key == null)
        {
            return await invocation.Execute(ct).ConfigureAwait(false);
        }
        await using var lease = await ConcurrencyLocks.AcquireAsync(key, ct).ConfigureAwait(false);
        return await invocation.Execute(ct).ConfigureAwait(false);
    }

    private sealed class RuntimeKeyedSemaphore
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

        public async ValueTask<IAsyncDisposable> AcquireAsync(string key, CancellationToken ct)
        {
            Entry entry;
            lock (_sync)
            {
                if (!_entries.TryGetValue(key, out entry!))
                {
                    entry = new Entry();
                    _entries.Add(key, entry);
                }
                entry.ReferenceCount++;
            }
            try
            {
                await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
                return new Lease(this, key, entry);
            }
            catch
            {
                ReleaseReference(key, entry, releaseSemaphore: false);
                throw;
            }
        }

        private void ReleaseReference(string key, Entry entry, bool releaseSemaphore)
        {
            if (releaseSemaphore)
            {
                entry.Semaphore.Release();
            }
            lock (_sync)
            {
                entry.ReferenceCount--;
                if (entry.ReferenceCount == 0)
                {
                    _entries.Remove(key);
                    entry.Semaphore.Dispose();
                }
            }
        }

        private sealed class Entry
        {
            public SemaphoreSlim Semaphore { get; } = new(1, 1);

            public int ReferenceCount { get; set; }
        }

        private sealed class Lease(
            RuntimeKeyedSemaphore owner,
            string key,
            Entry entry) : IAsyncDisposable
        {
            private int _disposed;

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    owner.ReleaseReference(key, entry, releaseSemaphore: true);
                }
                return ValueTask.CompletedTask;
            }
        }
    }
}

public sealed record RuntimeScheduledToolInvocation(
    RuntimeToolConcurrency Concurrency,
    Func<CancellationToken, ValueTask<RuntimeToolResult>> Execute,
    string? ConcurrencyKey = null,
    string? WorkspaceIdentity = null);

public sealed class RuntimeToolPreparationException(RuntimeError error) : Exception(error.Message)
{
    public RuntimeError Error { get; } = error;
}
