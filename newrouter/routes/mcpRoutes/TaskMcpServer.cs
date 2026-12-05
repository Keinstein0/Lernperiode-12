using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using newrouter.services;

namespace newrouter.routes.mcpRoutes;

[McpServerToolType]
public sealed class TaskMcpServer
{
    [McpServerTool(Name = "send_task"), Description("Checks invoke permission, proxies A2A SendMessage to node_id, and records taskId -> node_id for the calling node. A message.taskId must be one of the caller's own tasks on that node.")]
    public static async Task<JsonElement> SendTaskAsync(
        IAuthService authService,
        INodeRegistryService registry,
        ITaskRoutingService taskRouting,
        IA2AProxyService a2aProxy,
        string node_id,
        JsonElement message,
        JsonElement? configuration = null,
        CancellationToken ct = default)
    {
        var callerId = await AuthorizeAsync(authService, node_id, "invoke", ct);
        var node = LiveNode(registry, node_id);
        EnsureContinuedTaskIsOwn(taskRouting, message, node_id, callerId);

        var payload = BuildSendPayload(message, configuration);
        var result = await a2aProxy.SendMessageAsync(node_id, node.HostUrl, payload, ct);

        if (TryExtractTaskId(result, out var taskId))
        {
            RecordOrRefuse(taskRouting, taskId!, node_id, ExtractContextId(result), callerId);
        }

        return result;
    }

    [McpServerTool(Name = "send_task_stream"), Description("Checks invoke permission, proxies A2A SendStreamingMessage to node_id, records taskId -> node_id for the calling node, and streams SSE events.")]
    public static async IAsyncEnumerable<string> SendTaskStreamAsync(
        IAuthService authService,
        INodeRegistryService registry,
        ITaskRoutingService taskRouting,
        IA2AProxyService a2aProxy,
        string node_id,
        JsonElement message,
        JsonElement? configuration = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var callerId = await AuthorizeAsync(authService, node_id, "invoke", ct);
        var node = LiveNode(registry, node_id);
        EnsureContinuedTaskIsOwn(taskRouting, message, node_id, callerId);

        var payload = BuildSendPayload(message, configuration);
        string? recorded = null;
        await foreach (var line in a2aProxy.SendStreamingMessageAsync(node_id, node.HostUrl, payload, ct))
        {
            if (recorded is null && TryExtractTaskIdFromSseLine(line, out var taskId))
            {
                RecordOrRefuse(taskRouting, taskId!, node_id, null, callerId);
                recorded = taskId;
            }

            yield return line;
        }
    }

    [McpServerTool(Name = "get_task"), Description("Resolves node_id for task_id (only the caller's own tasks), verifies read permission, and proxies A2A GetTask.")]
    public static async Task<JsonElement> GetTaskAsync(
        IAuthService authService,
        INodeRegistryService registry,
        ITaskRoutingService taskRouting,
        IA2AProxyService a2aProxy,
        string task_id,
        int? historyLength = null,
        CancellationToken ct = default)
    {
        var node = await ResolveOwnTaskAsync(authService, registry, taskRouting, task_id, "read", ct);
        return await a2aProxy.GetTaskAsync(node.NodeId, node.HostUrl, task_id, historyLength, ct);
    }

    [McpServerTool(Name = "subscribe_task"), Description("Resolves node_id for task_id (only the caller's own tasks), verifies read permission, and proxies A2A SubscribeToTask.")]
    public static async IAsyncEnumerable<string> SubscribeTaskAsync(
        IAuthService authService,
        INodeRegistryService registry,
        ITaskRoutingService taskRouting,
        IA2AProxyService a2aProxy,
        string task_id,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var node = await ResolveOwnTaskAsync(authService, registry, taskRouting, task_id, "read", ct);
        await foreach (var line in a2aProxy.SubscribeToTaskAsync(node.NodeId, node.HostUrl, task_id, ct))
        {
            yield return line;
        }
    }

    [McpServerTool(Name = "cancel_task"), Description("Resolves node_id for task_id (only the caller's own tasks), verifies invoke permission, and proxies A2A CancelTask.")]
    public static async Task<JsonElement> CancelTaskAsync(
        IAuthService authService,
        INodeRegistryService registry,
        ITaskRoutingService taskRouting,
        IA2AProxyService a2aProxy,
        string task_id,
        CancellationToken ct = default)
    {
        var node = await ResolveOwnTaskAsync(authService, registry, taskRouting, task_id, "invoke", ct);
        return await a2aProxy.CancelTaskAsync(node.NodeId, node.HostUrl, task_id, ct);
    }

    private static async Task<string> AuthorizeAsync(IAuthService authService, string nodeId, string action, CancellationToken ct)
    {
        var callerId = await authService.AuthorizeCallerAsync(nodeId, action, ct);
        if (string.IsNullOrWhiteSpace(callerId))
        {
            throw new UnauthorizedAccessException("The auth node did not identify the caller.");
        }

        return callerId;
    }

    /// <summary>
    /// A task is only visible to the caller that created it. Someone else's task id looks exactly
    /// like an unknown one, so task ids can't be probed.
    /// </summary>
    private static async Task<models.NodeModel> ResolveOwnTaskAsync(
        IAuthService authService,
        INodeRegistryService registry,
        ITaskRoutingService taskRouting,
        string taskId,
        string action,
        CancellationToken ct)
    {
        var route = taskRouting.GetRoute(taskId)
            ?? throw new KeyNotFoundException($"No route recorded for task '{taskId}'.");
        var callerId = await AuthorizeAsync(authService, route.NodeId, action, ct);
        if (!string.Equals(route.CallerNodeId, callerId, StringComparison.Ordinal))
        {
            throw new KeyNotFoundException($"No route recorded for task '{taskId}'.");
        }

        return LiveNode(registry, route.NodeId);
    }

    /// <summary>Fails fast for a node that is offline or stopped heartbeating, instead of waiting for a timeout.</summary>
    internal static models.NodeModel LiveNode(INodeRegistryService registry, string nodeId) =>
        registry.GetLiveNode(nodeId)
        ?? (registry.GetNode(nodeId) is null
            ? throw new KeyNotFoundException($"Node '{nodeId}' not found in registry.")
            : throw new InvalidOperationException($"Node '{nodeId}' is offline (no recent heartbeat)."));

    /// <summary>A message that continues a task (message.taskId) may only name the caller's own task on that node.</summary>
    private static void EnsureContinuedTaskIsOwn(ITaskRoutingService taskRouting, JsonElement message, string nodeId, string callerId)
    {
        if (message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("taskId", out var taskIdProp) ||
            taskIdProp.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(taskIdProp.GetString()))
        {
            return;
        }

        var taskId = taskIdProp.GetString()!;
        var route = taskRouting.GetRoute(taskId);
        if (route is null ||
            !string.Equals(route.NodeId, nodeId, StringComparison.Ordinal) ||
            !string.Equals(route.CallerNodeId, callerId, StringComparison.Ordinal))
        {
            throw new KeyNotFoundException($"No route recorded for task '{taskId}' on node '{nodeId}'.");
        }
    }

    private static void RecordOrRefuse(ITaskRoutingService taskRouting, string taskId, string nodeId, string? contextId, string callerId)
    {
        if (!taskRouting.RecordTaskRoute(taskId, nodeId, contextId, callerId))
        {
            throw new InvalidOperationException(
                $"Node '{nodeId}' answered with task id '{taskId}', which already belongs to another task; the answer was withheld.");
        }
    }

    private static string? ExtractContextId(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object &&
        result.TryGetProperty("contextId", out var ctx) &&
        ctx.ValueKind == JsonValueKind.String
            ? ctx.GetString()
            : null;

    private static JsonElement BuildSendPayload(JsonElement message, JsonElement? configuration)
    {
        var dict = new Dictionary<string, JsonElement> { ["message"] = message };
        if (configuration.HasValue && configuration.Value.ValueKind != JsonValueKind.Undefined)
        {
            dict["configuration"] = configuration.Value;
        }

        return JsonSerializer.SerializeToElement(dict);
    }

    private static bool TryExtractTaskIdFromSseLine(string line, out string? taskId)
    {
        taskId = null;
        var jsonPart = line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? line["data:".Length..].Trim()
            : line.Trim();

        if (!jsonPart.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonPart);
            var root = doc.RootElement;
            // A JSON-RPC envelope ({"jsonrpc","id","result"}): its "id" is the request id, never a task id.
            if (root.TryGetProperty("result", out var resultProp) && resultProp.ValueKind == JsonValueKind.Object)
            {
                root = resultProp;
                if (root.TryGetProperty("taskId", out var updateTaskId) && updateTaskId.ValueKind == JsonValueKind.String)
                {
                    taskId = updateTaskId.GetString();
                    return !string.IsNullOrWhiteSpace(taskId);
                }

                return TryExtractTaskId(root, out taskId);
            }

            if (root.TryGetProperty("taskId", out var taskIdProp) && taskIdProp.ValueKind == JsonValueKind.String)
            {
                taskId = taskIdProp.GetString();
                return !string.IsNullOrWhiteSpace(taskId);
            }
        }
        catch (JsonException)
        {
            // Ignore non-JSON SSE lines
        }

        return false;
    }

    private static bool TryExtractTaskId(JsonElement result, out string? taskId)
    {
        taskId = null;
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("id", out var idProp) &&
            idProp.ValueKind == JsonValueKind.String)
        {
            taskId = idProp.GetString();
            return !string.IsNullOrWhiteSpace(taskId);
        }

        return false;
    }
}
