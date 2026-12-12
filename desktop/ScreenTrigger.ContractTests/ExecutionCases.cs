// Link the production ExecutionHub. This test double controls only the session boundary.
// The shared launch path covers both commands, not the UI handlers retaining PendingLaunch.
using System.Text.Json;
using ScreenTrigger.Contracts;
using ScreenTrigger.Host;
using ScreenTrigger.User;

internal static class ExecutionCases
{
    static void Expect(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    internal static async Task<object?> Stop()
    {
        var session = new UserSession();
        var hub = new ExecutionHub(session);
        foreach (var id in new[] { "one", "two" }) await hub.TrackStartedAsync(id, "script", id);
        await hub.ControlAsync("two", "stop_script");
        Expect(hub.Active.Single().Id == "one" && session.Stops.SequenceEqual(["two"]), "Wrong selected root");
        await hub.TrackStartedAsync("ended", "script", "ended");
        await hub.TrackStartedAsync("error", "script", "error");
        session.Stops.Clear();
        try { await hub.StopAllAsync(); throw new Exception("Stop error was hidden"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("error:")) { }
        Expect(session.Stops.Order().SequenceEqual(["ended", "error", "one"]), "Missing or duplicate stop");
        Expect(hub.Active.Single().Id == "error", "Terminal state or failed stop lost");
        return new { session.Stops, remaining = hub.SelectedId };
    }

    internal static async Task<object?> Late(string kind)
    {
        var session = new UserSession();
        var hub = new ExecutionHub(session);
        PendingLaunch New(string id) => new() {
            Command = kind == "monitor" ? "start_monitor" : "execute_script", ClientRunId = id,
            Session = "original", Kind = kind, Title = kind, Parameters = new() { ["client_run_id"] = id }
        };
        bool resolved = false, invalidated = false;
        Task<LaunchOutcome> Submit(PendingLaunch item) =>
            hub.LaunchWithVerificationAsync(item, () => resolved = true, () => invalidated = true);

        var first = New("first");
        try { await Submit(first); throw new Exception("Deadline expected"); }
        catch (HostException ex) when (ex.Error.Code == "INTERNAL_ERROR") { }
        var original = first.LastRequest ?? throw new Exception("Lost request");
        try { await Submit(first); throw new Exception("Pending expected"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(original.Id)) { }
        Expect(!invalidated && !resolved && first.LastRequest == original, "Pending token cleared");
        var result = await Submit(first);
        Expect(resolved && !invalidated && result.ExecutionId == "root-first" && hub.Active.Count == 1,
            "Failed to adopt late execution");
        Expect(session.Queries.SequenceEqual([original.Id, original.Id]) &&
            session.Lookups.SequenceEqual(["first","first"]) && session.Starts.SequenceEqual(["first"]),
            "Wrong identity or duplicate execution");

        await Submit(New("second"));
        await Submit(New("third"));
        try { await Submit(New("over-limit")); throw new Exception("Limit not enforced"); }
        catch (InvalidOperationException) when (hub.Active.Count == ExecutionHub.MaxConcurrentRoots) { }
        session.Events.Session = "new";
        try { await Submit(first); throw new Exception("Old session reused"); }
        catch (InvalidOperationException) when (invalidated) { }
        Expect(session.Starts.SequenceEqual(["first","second","third"]) && session.Queries.Count == 2,
            "Wrong start count or stale request forwarded");
        return new { kind, session.Starts, session.Queries, session.Lookups, result.ExecutionId };
    }
}

namespace ScreenTrigger.User
{
    internal sealed class UserSession
    {
        internal UserSession Host => this;
        internal UserSession Events => this;
        internal string Session = "original";
        internal List<string> Starts = [], Queries = [], Lookups = [], Stops = [];
        string kind = "script";
        static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
        static HostException Fault(string code) => new(new ProtocolError(code, "fixture", Json(new {deadline_ms=10}), false));
        internal void Log(string text) => Console.WriteLine(text);
        internal Task CallAsync(object message) => Task.CompletedTask;
        internal HostRequest BeginRequestInSession(string sid, string command, Dictionary<string, object?> args)
        {
            string key = (string)args["client_run_id"]!;
            Starts.Add(key);
            kind = command == "start_monitor" ? "monitor" : "script";
            return new(sid, "request-" + key, key == "first"
                ? Task.FromException<JsonElement>(Fault("INTERNAL_ERROR"))
                : Task.FromResult(Json(new { execution_id = "root-" + key })));
        }

        internal Task<JsonElement> QueryAsync(HostRequest request)
        {
            Queries.Add(request.Id);
            return Task.FromResult(Json(new { status = "pending" }));
        }
        internal Task<JsonElement> RequestInSessionAsync(string sid, string command, object args)
        {
            if (sid != Session) throw new Exception("Unexpected cross-session call");
            return Call(command, args);
        }
        internal async Task<JsonElement> Call(string command, object args)
        {
            var p = Json(args);
            if (command == "query_execution")
            {
                string key = p.GetProperty("client_run_id").GetString()!;
                Lookups.Add(key);
                if (Lookups.Count == 1) throw Fault("INVALID_STATE");
                return Json(new { state = new { execution_id = "root-" + key, status = "running", kind } });
            }
            string id = p.GetProperty("execution_id").GetString()!;
            if (command == "stop_script")
            {
                Stops.Add(id);
                await Task.CompletedTask;
                if (id == "ended") throw Fault("INVALID_STATE");
                if (id == "error") throw Fault("ENGINE_UNAVAILABLE");
                return Json(new {});
            }
            if (command != "get_script_state") throw new Exception(command);
            var status = !Stops.Contains(id) ? "running" : id == "ended" ? "completed" : "cancelled";
            return Json(new { state = new { execution_id = id, status, kind } });
        }

        internal Task<ConfigDocument> GetConfigAsync() => throw new NotSupportedException();
        internal Task UpdateConfigAsync(long revision, JsonElement changes) => throw new NotSupportedException();
    }

    internal record CatalogItem(string? Id, string Label);
}

// Compile the unused model chooser on the headless contract target. It must never show UI here.
namespace Microsoft.UI.Xaml
{
    internal class XamlRoot { }
    internal enum HorizontalAlignment { Stretch }
}
namespace Microsoft.UI.Xaml.Controls
{
    internal class ComboBox
    {
        public string? Header { get; set; }
        public object? ItemsSource { get; set; }
        public int SelectedIndex { get; set; }
        public object? SelectedItem { get; set; }
        public HorizontalAlignment HorizontalAlignment { get; set; }
    }
    internal enum ContentDialogResult { Primary }
    internal class ContentDialog
    {
        public XamlRoot? XamlRoot { get; set; }
        public string? Title { get; set; }
        public object? Content { get; set; }
        public string? PrimaryButtonText { get; set; }
        public string? CloseButtonText { get; set; }
        public Task<ContentDialogResult> ShowAsync() => throw new NotSupportedException();
    }
}
