using System.Text.Json;
using ScreenTrigger.Contracts;
using ScreenTrigger.Host;
using ScreenTrigger.User.Status;

namespace ScreenTrigger.User;

internal sealed class PendingLaunch
{
    internal required string Session { get; init; }
    internal required string Command { get; init; }
    internal required string Kind { get; init; }
    internal required string Title { get; init; }
    internal string? ScriptId { get; init; }
    internal required string ClientRunId { get; init; }
    internal required Dictionary<string, object?> Parameters { get; init; }
    internal HostRequest? LastRequest { get; set; }
}

internal readonly record struct LaunchOutcome(string ExecutionId, ActiveExecution? Active, ActiveExecution? Terminal);

internal sealed class ActiveExecution
{
    public string Id { get; }
    public string Kind { get; set; }
    public string Title { get; set; }
    public string? ScriptId { get; set; }
    public string Status { get; set; } = "starting";
    public string? Reason { get; set; }
    public int Iteration { get; set; }
    public int? CurrentLine { get; set; }
    public long? SampleNo { get; set; }
    public double? EffectiveHz { get; set; }
    public bool Throttled { get; set; }
    public string? MatchSummary { get; set; }
    public string? LastFrame { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorScriptId { get; set; }
    public int? ErrorLine { get; set; }
    public string[]? ErrorCallStack { get; set; }
    public long? WrittenBytes { get; set; }
    public bool IsTerminal => Status is "completed" or "cancelled" or "failed";
    public string ShortId => Id[..Math.Min(8, Id.Length)];
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? (Kind == "monitor" ? "区域监控" : "脚本") : Title;

    public string CompactSummary
    {
        get
        {
            var statusText = Status == "debug_paused" ? "调试暂停" : ScriptRow.StatusText(Status);
            var text = $"「{DisplayTitle}」{statusText}";
            if (Iteration > 0) text += $" · 第 {Iteration} 次";
            if (EffectiveHz is double hz) text += $" · {hz:0.##} Hz" + (Throttled ? "(节流)" : "");
            if (!string.IsNullOrEmpty(MatchSummary)) text += $" · {MatchSummary}";
            if (WrittenBytes is long bytes) text += $" · 已写 {bytes} B";
            return text;
        }
    }

    public ActiveExecution(string id, string kind, string title, string? scriptId = null)
    {
        Id = id;
        Kind = kind;
        Title = title;
        ScriptId = scriptId;
    }

    public override string ToString() => $"{DisplayTitle} ({ShortId}) · {(Status == "debug_paused" ? "调试暂停" : ScriptRow.StatusText(Status))}";
}

internal sealed class ExecutionHub(UserSession session)
{
    internal const int MaxConcurrentRoots = 3;
    private readonly Dictionary<string, ActiveExecution> active = [];
    private readonly List<ActiveExecution> ordered = [];
    private readonly HashSet<string> fetchingTerminal = [];

    internal IReadOnlyList<ActiveExecution> Active => ordered;
    internal string? SelectedId { get; private set; }
    internal ActiveExecution? Selected => SelectedId != null ? active.GetValueOrDefault(SelectedId) : null;
    internal ActiveExecution? LastTerminal { get; private set; }
    internal event Action? Changed;
    internal event Action<ActiveExecution>? StateUpdated;
    internal event Action<string, long>? TextExported;
    internal event Action<string, string>? LogMessageReceived;

    internal Task<ActiveExecution> TrackStartedAsync(string executionId, string kind, string title, string? scriptId = null) =>
        TrackStartedInSessionAsync(session.Host?.Events.Session, executionId, kind, title, scriptId);

    private async Task<ActiveExecution> TrackStartedInSessionAsync(string? boundSession, string executionId, string kind, string title, string? scriptId = null)
    {
        var item = GetOrAdd(executionId, kind, title, scriptId);
        SelectedId = executionId;
        await SyncHostSelectionAsync(executionId, boundSession);
        try
        {
            var host = session.Host;
            var data = host != null && boundSession != null
                ? await host.RequestInSessionAsync(boundSession, "get_script_state", new { execution_id = executionId })
                : await session.Call("get_script_state", new { execution_id = executionId });
            ApplyStatePayload(data.GetProperty("state"), titleOverride: title);
        }
        catch { /* Terminal or transient lookup will be delivered by event stream. */ }
        Changed?.Invoke();
        return item;
    }

    private ActiveExecution GetOrAdd(string id, string kind = "script", string? title = null, string? scriptId = null)
    {
        if (!active.TryGetValue(id, out var item))
        {
            item = new ActiveExecution(id, kind, title ?? (kind == "monitor" ? "区域监控" : "脚本"), scriptId);
            active[id] = item;
            ordered.Add(item);
        }
        else if (!string.IsNullOrWhiteSpace(title))
        {
            item.Title = title;
        }
        return item;
    }

    internal async Task SelectAsync(string? executionId)
    {
        SelectedId = executionId != null && active.ContainsKey(executionId) ? executionId : ordered.FirstOrDefault()?.Id;
        await SyncHostSelectionAsync(SelectedId);
        Changed?.Invoke();
    }

    private async Task SyncHostSelectionAsync(string? executionId, string? boundSession = null)
    {
        if (session.Host?.Events.Session is string sid && (boundSession == null || string.Equals(sid, boundSession, StringComparison.Ordinal)))
        {
            try { await session.Host.CallAsync(new { op = "select_execution", session_id = boundSession ?? sid, execution_id = executionId }); }
            catch { /* Ignore teardown/session-end selection sync error. */ }
        }
    }

    internal void ApplyEvent(EngineEvent evt)
    {
        var payload = evt.Payload;
        if (evt.Name == "log_message" && payload.TryGetProperty("log", out var logObj) &&
            logObj.TryGetProperty("execution_id", out var logExec) && logExec.GetString() is string logExecId)
        {
            var msg = logObj.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            LogMessageReceived?.Invoke(logExecId, msg);
            return;
        }
        if (!payload.TryGetProperty("execution_id", out var idProp) || idProp.GetString() is not string id) return;
        switch (evt.Name)
        {
            case "script_state_changed":
            {
                var status = payload.GetProperty("status").GetString() ?? "";
                var reason = payload.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                var kind = payload.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
                    ? k.GetString()!
                    : (active.GetValueOrDefault(id)?.Kind ?? "script");
                var item = active.GetValueOrDefault(id) ?? (status is "completed" or "cancelled" or "failed" ? null : GetOrAdd(id, kind));
                if (item == null) return;
                item.Status = status;
                item.Reason = reason;
                if (item.IsTerminal)
                {
                    _ = FinalizeTerminalAsync(item);
                }
                else
                {
                    StateUpdated?.Invoke(item);
                    Changed?.Invoke();
                }
                break;
            }
            case "script_iteration":
            {
                if (active.TryGetValue(id, out var item) && payload.TryGetProperty("iteration", out var it))
                {
                    item.Iteration = it.GetInt32();
                    StateUpdated?.Invoke(item);
                    Changed?.Invoke();
                }
                break;
            }
            case "recognition_stats":
            {
                if (active.TryGetValue(id, out var item))
                {
                    if (payload.TryGetProperty("effective_hz", out var hz) && hz.ValueKind == JsonValueKind.Number)
                        item.EffectiveHz = hz.GetDouble();
                    if (payload.TryGetProperty("throttled", out var th) && th.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        item.Throttled = th.GetBoolean();
                    if (payload.TryGetProperty("result_v2", out var view) && RecognitionView.IsValid(view))
                    {
                        item.LastFrame = view.GetProperty("frame_id").GetString();
                        item.MatchSummary = $"命中 {view.GetProperty("count")} 处" + RecognitionView.Detail(view);
                    }
                    else if (payload.TryGetProperty("last_found", out var found) && found.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        item.MatchSummary = found.GetBoolean() ? "已命中" : "未命中";
                    StateUpdated?.Invoke(item);
                    Changed?.Invoke();
                }
                break;
            }
            case "target_detected":
            {
                if (active.TryGetValue(id, out var item) && payload.TryGetProperty("result", out var result))
                {
                    if (result.TryGetProperty("sample_no", out var sno) && sno.ValueKind == JsonValueKind.Number)
                        item.SampleNo = sno.GetInt64();
                    if (item.LastFrame != null && result.TryGetProperty("frame_id", out var frame)
                        && frame.GetString() != item.LastFrame) break;
                    item.MatchSummary = RunFeedback.Match(result) + RecognitionView.Detail(result);
                    StateUpdated?.Invoke(item);
                    Changed?.Invoke();
                }
                break;
            }
            case "text_exported":
            {
                if (payload.TryGetProperty("bytes_written", out var bytes) && bytes.ValueKind == JsonValueKind.Number)
                {
                    long count = bytes.GetInt64();
                    if (active.TryGetValue(id, out var item)) item.WrittenBytes = count;
                    TextExported?.Invoke(id, count);
                    Changed?.Invoke();
                }
                break;
            }
        }
    }

    private async Task FinalizeTerminalAsync(ActiveExecution item)
    {
        if (!fetchingTerminal.Add(item.Id)) return;
        try
        {
            if (session.Host?.Events.Session != null)
            {
                try
                {
                    var reply = await session.Call("get_script_state", new { execution_id = item.Id });
                    ApplyStatePayload(reply.GetProperty("state"), allowTerminalAdd: true);
                    return;
                }
                catch { /* Fall back to lightweight payload already captured. */ }
            }
            Retire(item);
        }
        finally
        {
            fetchingTerminal.Remove(item.Id);
        }
    }

    internal void ApplyRecovery(RecoverySnapshot snapshot, Func<string, string?> scriptNameResolver)
    {
        active.Clear();
        ordered.Clear();
        foreach (var state in snapshot.Executions.Values)
        {
            string? scriptId = state.TryGetProperty("script_id", out var sid) && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null;
            string kind = state.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString()! : "script";
            string title = kind == "monitor" ? "区域监控" : (scriptId != null ? scriptNameResolver(scriptId) ?? "脚本" : "脚本");
            ApplyStatePayload(state, titleOverride: title);
        }
        if (SelectedId == null || !active.ContainsKey(SelectedId))
            SelectedId = ordered.FirstOrDefault()?.Id;
        _ = SyncHostSelectionAsync(SelectedId);
        Changed?.Invoke();
    }

    internal void ApplyStatePayload(JsonElement state, string? titleOverride = null, bool allowTerminalAdd = false)
    {
        var id = state.GetProperty("execution_id").GetString()!;
        var status = state.GetProperty("status").GetString()!;
        var kind = state.GetProperty("kind").GetString()!;
        bool terminal = status is "completed" or "cancelled" or "failed";
        var item = active.GetValueOrDefault(id);
        if (item == null)
        {
            if (terminal && !allowTerminalAdd) return;
            item = GetOrAdd(id, kind, titleOverride);
        }
        if (!string.IsNullOrWhiteSpace(titleOverride)) item.Title = titleOverride;
        item.Kind = kind;
        item.Status = status;
        item.Reason = state.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        if (state.TryGetProperty("iteration", out var it) && it.ValueKind == JsonValueKind.Number) item.Iteration = it.GetInt32();
        item.CurrentLine = state.TryGetProperty("current_line", out var line) && line.ValueKind == JsonValueKind.Number ? line.GetInt32() : null;
        if (state.TryGetProperty("script_id", out var sid) && sid.ValueKind == JsonValueKind.String) item.ScriptId = sid.GetString();
        if (state.TryGetProperty("effective_hz", out var hz) && hz.ValueKind == JsonValueKind.Number) item.EffectiveHz = hz.GetDouble();
        if (state.TryGetProperty("throttled", out var th) && th.ValueKind is JsonValueKind.True or JsonValueKind.False) item.Throttled = th.GetBoolean();
        if (state.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
        {
            item.ErrorCode = err.GetProperty("code").GetString();
            item.ErrorMessage = err.GetProperty("message").GetString();
            if (err.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                item.ErrorScriptId = details.TryGetProperty("script_id", out var es) && es.ValueKind == JsonValueKind.String ? es.GetString() : null;
                item.ErrorLine = details.TryGetProperty("line", out var el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : null;
                item.ErrorCallStack = details.TryGetProperty("call_stack", out var cs) && cs.ValueKind == JsonValueKind.Array
                    ? cs.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToArray()
                    : null;
            }
            else { item.ErrorScriptId = null; item.ErrorLine = null; item.ErrorCallStack = null; }
        }
        else { item.ErrorCode = item.ErrorMessage = item.ErrorScriptId = null; item.ErrorLine = null; item.ErrorCallStack = null; }
        if (kind == "monitor" && state.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object &&
            res.TryGetProperty("last_match", out var lm) && lm.ValueKind == JsonValueKind.Object)
        {
            item.MatchSummary = RunFeedback.Match(lm);
        }
        if (terminal) Retire(item);
        else { StateUpdated?.Invoke(item); Changed?.Invoke(); }
    }

    private void Retire(ActiveExecution item)
    {
        active.Remove(item.Id);
        ordered.RemoveAll(x => x.Id == item.Id);
        LastTerminal = item;
        if (SelectedId == item.Id)
        {
            SelectedId = ordered.FirstOrDefault()?.Id;
            _ = SyncHostSelectionAsync(SelectedId);
        }
        session.Log(FormatTerminalMessage(item));
        StateUpdated?.Invoke(item);
        Changed?.Invoke();
    }

    internal static string FormatTerminalMessage(ActiveExecution item, Func<string, string?>? scriptNameResolver = null)
    {
        string text = $"「{item.DisplayTitle}」{ScriptRow.StatusText(item.Status)}";
        if (!string.IsNullOrEmpty(item.ErrorMessage))
        {
            text += $"　{item.ErrorMessage}";
            string trace = RunFeedback.FormatErrorTrace(item.ErrorScriptId, item.ErrorLine, item.ErrorCallStack, scriptNameResolver);
            if (trace.Length > 0) text += $"（{trace}）";
        }
        else if (item.Status == "failed" && item.Reason == "MODEL_UNAVAILABLE")
            text += "　请检查「设置」中的离线 OCR 模型及识别模型 ID。";
        else if (!string.IsNullOrEmpty(item.Reason))
        {
            string reasonLabel = item.Reason switch
            {
                "target_detected" => "目标已命中",
                "timeout" => "已超时",
                "timeout_handled" => "已执行超时处理",
                "user_requested" => "用户停止",
                "hotkey" => "热键停止",
                _ => item.Reason
            };
            text += $"　{reasonLabel}";
        }
        return text;
    }

    internal async Task ControlAsync(string id, string command)
    {
        HostException? stopStateEx = null;
        try
        {
            await session.Call(command, new { execution_id = id });
        }
        catch (HostException ex) when (command == "stop_script" && ex.Error.Code == "INVALID_STATE")
        {
            stopStateEx = ex;
        }
        var data = await session.Call("get_script_state", new { execution_id = id });
        var state = data.GetProperty("state");
        ApplyStatePayload(state, allowTerminalAdd: true);
        if (stopStateEx != null)
        {
            var status = state.GetProperty("status").GetString();
            if (status is not ("stopping" or "completed" or "cancelled" or "failed"))
                throw stopStateEx;
        }
    }

    internal async Task StopAllAsync()
    {
        var ids = ordered.Select(a => a.Id).ToArray();
        if (ids.Length == 0) return;
        var results = await Task.WhenAll(ids.Select(async id =>
        {
            try
            {
                await ControlAsync(id, "stop_script");
                return (Id: id, Error: (Exception?)null);
            }
            catch (Exception ex)
            {
                return (Id: id, Error: ex);
            }
        }));
        var errors = results.Where(r => r.Error != null).ToList();
        if (errors.Count > 0)
        {
            string summary = string.Join("；", errors.Select(e => $"{e.Id}: {e.Error!.Message}"));
            throw new InvalidOperationException($"部分任务停止失败：{summary}");
        }
    }

    internal async Task<LaunchOutcome> LaunchWithVerificationAsync(
        PendingLaunch launch,
        Action onResolved,
        Action onInvalidated)
    {
        var host = session.Host ?? throw new InvalidOperationException("引擎尚未就绪。");
        string boundSession = launch.Session;

        void EnsureBoundSession()
        {
            if (!string.Equals(host.Events.Session, boundSession, StringComparison.Ordinal))
            {
                onInvalidated();
                throw new InvalidOperationException("引擎会话已切换，原启动请求已失效，请重新发起。");
            }
        }

        EnsureBoundSession();

        async Task DiscardTokenSafelyAsync()
        {
            if (launch.Parameters.GetValueOrDefault("output_token") is string token &&
                string.Equals(host.Events.Session, boundSession, StringComparison.Ordinal))
            {
                try { await host.CallAsync(new { op = "discard_text_output", session_id = boundSession, output_token = token }); }
                catch { /* Best-effort token cleanup on non-timeout failure. */ }
            }
        }

        async Task<(bool Found, LaunchOutcome Outcome)> TryAdoptExistingAsync()
        {
            EnsureBoundSession();
            try
            {
                var qexec = await host.RequestInSessionAsync(boundSession, "query_execution", new { client_run_id = launch.ClientRunId });
                EnsureBoundSession();
                var st = qexec.GetProperty("state");
                string execId = st.GetProperty("execution_id").GetString()!;
                onResolved();
                ApplyStatePayload(st, titleOverride: launch.Title, allowTerminalAdd: true);
                var currentActive = active.GetValueOrDefault(execId);
                if (currentActive != null)
                {
                    SelectedId = execId;
                    await SyncHostSelectionAsync(execId, boundSession);
                    Changed?.Invoke();
                }
                var terminal = currentActive == null && LastTerminal?.Id == execId ? LastTerminal : null;
                return (true, new(execId, currentActive, terminal));
            }
            catch (HostException ex) when (ex.Error.Code == "INVALID_STATE")
            {
                EnsureBoundSession();
                return (false, default);
            }
        }

        if (launch.LastRequest != null)
        {
            if (!string.Equals(launch.LastRequest.Session, boundSession, StringComparison.Ordinal))
            {
                onInvalidated();
                throw new InvalidOperationException("引擎会话已切换，原启动请求已失效，请重新发起。");
            }

            JsonElement qreq;
            try
            {
                EnsureBoundSession();
                qreq = await host.QueryAsync(launch.LastRequest);
                EnsureBoundSession();
            }
            catch (HostException ex) when (ex.Error.Code == "ENGINE_UNAVAILABLE")
            {
                onInvalidated();
                throw;
            }
            string qstatus = qreq.GetProperty("status").GetString() ?? "unknown";
            if (qstatus == "completed")
            {
                var resp = qreq.GetProperty("response");
                if (resp.ValueKind == JsonValueKind.Object && resp.TryGetProperty("code", out var errCodeEl))
                {
                    string errCode = errCodeEl.GetString() ?? "INTERNAL_ERROR";
                    if (errCode != "INTERNAL_ERROR")
                    {
                        onInvalidated();
                        await DiscardTokenSafelyAsync();
                        throw new HostException(resp.Deserialize<ProtocolError>(WireContracts.Json)!);
                    }
                }
                else if (resp.ValueKind == JsonValueKind.Object && resp.TryGetProperty("execution_id", out var eidEl))
                {
                    EnsureBoundSession();
                    string execId = eidEl.GetString()!;
                    onResolved();
                    await TrackStartedInSessionAsync(boundSession, execId, launch.Kind, launch.Title, launch.ScriptId);
                    return new(execId, active.GetValueOrDefault(execId), LastTerminal?.Id == execId ? LastTerminal : null);
                }
            }

            var adopted = await TryAdoptExistingAsync();
            if (adopted.Found) return adopted.Outcome;

            if (qstatus == "pending")
                throw new InvalidOperationException($"原启动请求 ({launch.LastRequest.Id}) 仍在处理中，请稍后再次核对。");
        }

        EnsureBoundSession();
        if (Active.Count >= MaxConcurrentRoots)
            throw new InvalidOperationException($"已有 {MaxConcurrentRoots} 个任务在运行，请先停止其中一个再启动。");

        var req = host.BeginRequestInSession(boundSession, launch.Command, launch.Parameters);
        launch.LastRequest = req;
        try
        {
            var accepted = await req.Completion;
            EnsureBoundSession();
            string execId = accepted.GetProperty("execution_id").GetString()!;
            onResolved();
            await TrackStartedInSessionAsync(boundSession, execId, launch.Kind, launch.Title, launch.ScriptId);
            return new(execId, active.GetValueOrDefault(execId), LastTerminal?.Id == execId ? LastTerminal : null);
        }
        catch (HostException ex) when (
            ex.Error.Code == "INTERNAL_ERROR" &&
            ex.Error.Details.ValueKind == JsonValueKind.Object &&
            ex.Error.Details.TryGetProperty("deadline_ms", out _) &&
            string.Equals(host.Events.Session, boundSession, StringComparison.Ordinal))
        {
            throw;
        }
        catch
        {
            onInvalidated();
            await DiscardTokenSafelyAsync();
            throw;
        }
    }

    internal void Reset()
    {
        active.Clear();
        ordered.Clear();
        fetchingTerminal.Clear();
        SelectedId = null;
        LastTerminal = null;
        Changed?.Invoke();
    }

    internal static JsonElement ParseJsonObject(string? raw, string label)
    {
        var text = string.IsNullOrWhiteSpace(raw) ? "{}" : raw;
        JsonElement doc;
        try { doc = JsonSerializer.Deserialize<JsonElement>(text); }
        catch (JsonException ex) { throw new InvalidOperationException($"{label}格式不是有效的 JSON 对象：{ex.Message}"); }
        if (doc.ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"{label}需要是 JSON 对象。");
        return doc;
    }
}
