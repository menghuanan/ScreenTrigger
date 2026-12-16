using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class LogsView : UserControl
{
    private sealed record Run(string Id, string Label, bool Active, string? ScriptId, JsonElement Document)
    { public override string ToString() => Label; }

    private const int PageSize = 50;
    private readonly UserSession session;
    private readonly Func<string, string?> scriptName;
    private readonly Func<string, Task>? openScript;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stack<int> previousOffsets = new();
    private bool watching, historyDirty, pageDirty, reading, filling, preferActive, followLatest;
    private int offset, nextOffset, version;

    internal LogsView(UserSession session, Func<string, string?> scriptName, Func<string, Task>? openScript = null)
    {
        this.session = session;
        this.scriptName = scriptName;
        this.openScript = openScript;
        InitializeComponent();
        AppLog.ItemsSource = session.Messages;
        Loaded += (_, _) => StartWatching();
        Unloaded += (_, _) => StopWatching();
        timer.Tick += (_, _) => {
            if (!reading && !Runs.IsDropDownOpen) RequestPage();
        };
    }

    private void CategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (History == null) return;
        bool history = Category.SelectedIndex == 0;
        History.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        Runs.Visibility = History.Visibility;
        ShowDetailsBox.Visibility = ClearLogsButton.Visibility = History.Visibility;
        AppLog.Visibility = history ? Visibility.Collapsed : Visibility.Visible;
        if (history && IsLoaded) StartWatching(); else StopWatching();
    }

    private void StartWatching()
    {
        if (Category.SelectedIndex != 0) return;
        watching = preferActive = true;
        HistoryChanged();
        RequestPage();
    }

    internal void StopWatching()
    {
        watching = false;
        timer.Stop();
        version++;
    }

    internal void HistoryChanged()
    {
        historyDirty = true;
        if (watching && session.Ready) timer.Start();
    }

    private Run Describe(JsonElement row)
    {
        var id = row.GetProperty("execution_id").GetString()!;
        var status = row.GetProperty("status").GetString();
        var started = row.GetProperty("started_at").GetDateTimeOffset().ToLocalTime();
        var scriptId = row.TryGetProperty("script_id", out var sid) && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null;
        var name = "监控";
        if (row.GetProperty("kind").GetString() != "monitor")
        {
            if (row.TryGetProperty("script_name", out var saved) && saved.GetString() is { Length: > 0 } title)
                name = title;
            else
                name = scriptId == null ? "未知脚本" : scriptName(scriptId) ?? $"已删除的脚本（{scriptId}）";
        }
        return new(id, $"{started:MM-dd HH:mm:ss}　{name} · {ScriptRow.StatusText(status)}",
            status is "starting" or "running" or "paused" or "debug_paused" or "stopping", scriptId, row);
    }

    private void ApplyHistory(List<JsonElement> history)
    {
        var runs = history.Select(Describe).ToList();
        var previous = Runs.SelectedItem as Run;
        var selected = (preferActive ? runs.Find(r => r.Active) : null)
            ?? runs.Find(r => r.Id == previous?.Id) ?? runs.FirstOrDefault();
        preferActive = false;
        filling = true;
        try
        {
            Runs.ItemsSource = runs;
            Runs.SelectedItem = selected;
        }
        finally { filling = false; }
        UpdateSummary(selected);
        if (selected?.Id != previous?.Id) ResetPage(selected);
    }

    private void UpdateSummary(Run? run)
    {
        if (RunSummaryBar == null) return;
        if (run == null)
        {
            RunSummaryBar.Visibility = Visibility.Collapsed;
            ClearLogsButton.IsEnabled = false;
            return;
        }
        var doc = run.Document;
        var status = doc.GetProperty("status").GetString();
        bool terminal = status is "completed" or "cancelled" or "failed";
        ClearLogsButton.IsEnabled = terminal && session.Ready;

        var parts = new List<string> { $"执行 ID：{run.Id[..Math.Min(8, run.Id.Length)]}", $"状态：{ScriptRow.StatusText(status)}" };
        if (doc.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String && reason.GetString() is { Length: > 0 } r)
            parts.Add($"原因：{r}");
        if (doc.TryGetProperty("error_code", out var err) && err.ValueKind == JsonValueKind.String && err.GetString() is { Length: > 0 } ec)
            parts.Add($"错误码：{ec}");
        if (doc.TryGetProperty("iteration", out var iter) && iter.ValueKind == JsonValueKind.Number && iter.GetInt32() > 0)
            parts.Add($"循环 {iter.GetInt32()} 次");
        if (doc.TryGetProperty("sample_no", out var sno) && sno.ValueKind == JsonValueKind.Number)
            parts.Add($"命中样本 #{sno.GetInt64()}");
        if (doc.TryGetProperty("effective_hz", out var hz) && hz.ValueKind == JsonValueKind.Number)
        {
            bool throttled = doc.TryGetProperty("throttled", out var th) && th.ValueKind == JsonValueKind.True;
            parts.Add($"实测 {hz.GetDouble():0.##} Hz" + (throttled ? "（节流）" : ""));
        }
        if (doc.TryGetProperty("updated_at", out var upd))
            parts.Add($"更新 {upd.GetDateTimeOffset().ToLocalTime():HH:mm:ss}");

        RunSummaryText.Text = string.Join(" · ", parts);
        OpenScriptButton.Visibility = openScript != null && run.ScriptId != null && scriptName(run.ScriptId) != null
            ? Visibility.Visible : Visibility.Collapsed;
        RunSummaryBar.Visibility = Visibility.Visible;
    }

    private void ResetPage(Run? run)
    {
        offset = 0;
        previousOffsets.Clear();
        followLatest = run?.Active == true;
        Entries.Text = "";
        Previous.IsEnabled = Next.IsEnabled = false;
        LogScroll.ChangeView(null, 0, null, true);
    }

    private void RequestPage()
    {
        version++;
        pageDirty = true;
        if (!reading && watching && session.Ready) _ = Update();
    }

    private async Task Update()
    {
        reading = true;
        try
        {
            while (watching && pageDirty)
            {
                pageDirty = false;
                if (historyDirty)
                {
                    historyDirty = false;
                    var history = await session.List("list_execution_history");
                    if (!watching) return;
                    ApplyHistory(history);
                }
                if (Runs.SelectedItem is Run run) await Read(run, version);
            }
            if (!historyDirty && Runs.SelectedItem is not Run { Active: true }) timer.Stop();
        }
        catch (Exception error)
        {
            timer.Stop();
            if (watching) session.Error(error);
        }
        finally { reading = false; }
    }

    private async Task Read(Run run, int ticket)
    {
        Task<JsonElement> Page(int start) => session.Call("get_execution_logs", new { execution_id = run.Id, offset = start, limit = PageSize });
        var page = await Page(offset);
        if (ticket != version) return;
        var total = page.GetProperty("total").GetInt32();
        int last = Math.Max(0, total - 1) / PageSize * PageSize;
        if ((followLatest || offset > last) && offset != last)
        {
            offset = last;
            previousOffsets.Clear();
            page = await Page(offset);
            if (ticket != version) return;
        }
        bool includeDetails = ShowDetailsBox.IsChecked == true;
        var items = page.GetProperty("items");
        var text = string.Join("\n\n", items.EnumerateArray().Select(v =>
        {
            var line = $"{v.GetProperty("timestamp").GetDateTimeOffset().ToLocalTime():HH:mm:ss}   {v.GetProperty("level")}   {v.GetProperty("message")}";
            if (v.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                var errDetails = details.TryGetProperty("details", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : details;
                string? sid = errDetails.TryGetProperty("script_id", out var es) && es.ValueKind == JsonValueKind.String ? es.GetString() : null;
                int? ln = errDetails.TryGetProperty("line", out var el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : null;
                string[]? stk = errDetails.TryGetProperty("call_stack", out var cs) && cs.ValueKind == JsonValueKind.Array
                    ? cs.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray() : null;
                string trace = Status.RunFeedback.FormatErrorTrace(sid, ln, stk, scriptName);
                if (trace.Length > 0) line += $"\n    位置: {trace}";
                if (includeDetails && details.EnumerateObject().Any())
                    line += $"\n    详情: {details.GetRawText()}";
            }
            return line;
        }));
        if (Entries.Text != text)
        {
            bool atEnd = LogScroll.ScrollableHeight - LogScroll.VerticalOffset < 2;
            Entries.Text = text;
            if (followLatest && atEnd)
            {
                LogScroll.UpdateLayout();
                LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, true);
            }
        }
        nextOffset = offset + items.GetArrayLength();
        Previous.IsEnabled = offset > 0;
        Next.IsEnabled = nextOffset > offset && nextOffset < page.GetProperty("total").GetInt32();
    }

    private void RunChanged(object sender, SelectionChangedEventArgs e)
    {
        if (filling || !watching) return;
        var run = Runs.SelectedItem as Run;
        UpdateSummary(run);
        ResetPage(run);
        if (run?.Active == true) timer.Start();
        RequestPage();
    }

    private void DetailsToggled(object sender, RoutedEventArgs e)
    {
        if (watching) RequestPage();
    }

    private async void ClearLogs(object sender, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (Runs.SelectedItem is not Run run || run.Active) return;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "清除这次执行的日志？",
            Content = "将删除该次执行的详细日志分卷文件，但保留执行摘要记录。",
            PrimaryButtonText = "清除日志",
            CloseButtonText = "取消"
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        await session.Call("clear_execution_logs", new { execution_id = run.Id });
        ResetPage(run);
        RequestPage();
    });

    private async void OpenRunScript(object sender, RoutedEventArgs e)
    {
        if (openScript == null || Runs.SelectedItem is not Run { ScriptId: string id }) return;
        try { await openScript(id); }
        catch (Exception ex) { session.Error(ex); }
    }

    private void ToggleQueryPanel(object sender, RoutedEventArgs e)
    {
        QueryPanel.Visibility = QueryToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void QueryRequest(object sender, RoutedEventArgs e) => await session.Run(async () =>
    {
        var reqId = RequestIdBox.Text.Trim();
        if (string.IsNullOrEmpty(reqId)) throw new InvalidOperationException("请先输入 request_id。");
        var res = await session.Call("query_request", new { request_id = reqId });
        var status = res.GetProperty("status").GetString();
        var summary = status switch
        {
            "completed" => "状态：已完成 (completed) —— 可对照右侧响应或执行历史核实结果。",
            "pending" => "状态：处理中 (pending) —— 引擎仍在处理该请求。",
            _ => "状态：未知 (unknown) —— 当前会话台账未记录该 request_id（可能来自更早会话或尚未发出）。"
        };
        if (res.TryGetProperty("response", out var resp) && resp.ValueKind != JsonValueKind.Null)
            summary += "\n响应载荷：" + resp.GetRawText();
        QueryResultText.Text = summary;
    });

    private void Refresh(object sender, RoutedEventArgs e) { HistoryChanged(); RequestPage(); }
    private void Prev(object sender, RoutedEventArgs e)
    {
        followLatest = false;
        offset = previousOffsets.TryPop(out var previous) ? previous : Math.Max(0, offset - PageSize);
        RequestPage();
    }
    private void More(object sender, RoutedEventArgs e)
    {
        if (nextOffset <= offset) return;
        previousOffsets.Push(offset);
        offset = nextOffset;
        RequestPage();
    }
}
