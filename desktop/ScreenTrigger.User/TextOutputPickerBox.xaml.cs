using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class TextOutputPickerBox : UserControl
{
    private sealed record OutputFile(string Token, string Path, string Mode, string Session, long SelectedAt);
    private readonly Dictionary<string, OutputFile> destinations = [];
    private UserSession? session;
    private WorkspaceSurface? surface;
    private string currentKey = "default";
    private (string Key, string Path)? lastOutput;

    internal event Action? Changed;

    public string ModeAutomationId
    {
        get => AutomationProperties.GetAutomationId(OutputMode);
        set => AutomationProperties.SetAutomationId(OutputMode, value);
    }
    public string PickAutomationId
    {
        get => AutomationProperties.GetAutomationId(PickOutputButton);
        set => AutomationProperties.SetAutomationId(PickOutputButton, value);
    }
    public string PathAutomationId
    {
        get => AutomationProperties.GetAutomationId(OutputPath);
        set => AutomationProperties.SetAutomationId(OutputPath, value);
    }

    internal string WriteMode => OutputMode.SelectedIndex == 3 ? "png" : OutputMode.SelectedIndex == 2 ? "overwrite" : "append";
    internal void EnablePng() => ((ComboBoxItem)OutputMode.Items[3]).Visibility = Visibility.Visible;
    internal async Task<(bool Proceed, string? Token)> AcquireScriptTokenAsync(string key, string source)
    {
        bool png = LuaSyntax.Lex(source).Any(t => t.Text == "save_png");
        bool text = ScriptAssembly.OcrUsage(source).Export;
        if (text && (png || WriteMode == "png"))
            throw new InvalidOperationException("一次运行只能授权一种输出，请分开保存 TXT 和 PNG。");
        if (!png && !text && !ExplicitModeSelected && Destination(key) == null) return (true, null);
        // Automatic detection applies only to this launch, including debug and hotkey runs.
        var token = await AcquireTokenAsync(key, true, png ? "png" : WriteMode);
        return token == null ? (false, null) : (true, token);
    }
    internal bool ExplicitModeSelected => OutputMode.SelectedIndex > 0;

    public TextOutputPickerBox()
    {
        InitializeComponent();
    }

    internal void Bind(UserSession userSession, WorkspaceSurface workspaceSurface)
    {
        session = userSession;
        surface = workspaceSurface;
    }

    internal void SetActiveKey(string? key, bool enabled = true)
    {
        currentKey = string.IsNullOrEmpty(key) ? "default" : key;
        PickOutputButton.IsEnabled = enabled && key != null;
        Refresh();
    }

    private OutputFile? Destination(string key) =>
        destinations.TryGetValue(key, out var file) && file.Session == session?.Host?.Events.Session ? file : null;

    internal string? PathFor(string key) => Destination(key)?.Path;

    internal void Refresh()
    {
        if (OutputPath == null) return;
        var file = Destination(currentKey);
        AutomationProperties.SetName(ClearOutputButton, file?.Mode == "png" ? "清除 PNG 保存位置" : "清除 TXT 保存位置");
        ClearOutputButton.Visibility = file == null ? Visibility.Collapsed : Visibility.Visible;
        OutputPath.Text = file?.Mode == WriteMode ? file.Path : file != null ? "请为当前写入方式重新选择文件"
            : lastOutput is { } last && last.Key == currentKey ? "上次运行选择的文件　" + last.Path : "尚未选择文件";
        ToolTipService.SetToolTip(OutputPath, OutputPath.Text);
    }

    private async Task DiscardFileAsync(OutputFile file)
    {
        var host = session?.Host;
        if (host?.Events.Session == file.Session)
            await host.CallAsync(new { op = "discard_text_output", session_id = file.Session, output_token = file.Token });
    }

    internal async Task DiscardAsync(string key)
    {
        if (destinations.Remove(key, out var prior)) await DiscardFileAsync(prior);
        if (key == currentKey) Refresh();
    }

    internal async Task AssignAsync(string draftKey, string scriptKey)
    {
        if (!destinations.Remove(draftKey, out var file)) return;
        await DiscardAsync(scriptKey);
        destinations[scriptKey] = file;
        Refresh();
    }

    internal async Task<string?> ChooseAsync(string key, string? mode = null)
    {
        if (session == null || surface == null) return null;
        string writeMode = mode ?? WriteMode;
        var choice = await surface.PickOutput(writeMode);
        if (choice == null) return null;
        var file = new OutputFile(choice.Value.Token, choice.Value.Path, writeMode, session.Host!.Events.Session!, Environment.TickCount64);
        var prior = Destination(key);
        destinations[key] = file;
        if (prior != null) await DiscardFileAsync(prior);
        Refresh();
        return file.Path;
    }

    internal async Task<string?> AcquireTokenAsync(string key, bool required, string? mode = null)
    {
        mode ??= WriteMode;
        var file = Destination(key);
        if (!required && file == null) return null;
        if (file == null || file.Mode != mode || Environment.TickCount64 - file.SelectedAt > 295000)
        {
            if (await ChooseAsync(key, mode) == null) return null;
            file = Destination(key)!;
        }
        destinations.Remove(key);
        lastOutput = (key, file.Path);
        Refresh();
        return file.Token;
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        Refresh();
        Changed?.Invoke();
    }

    private async void PickOutputLocation(object sender, RoutedEventArgs e)
    {
        if (session == null) return;
        await session.Run(async () => await ChooseAsync(currentKey));
    }

    private async void ClearOutputLocation(object sender, RoutedEventArgs e)
    {
        if (session == null) return;
        await session.Run(async () => await DiscardAsync(currentKey));
    }

    internal void Reset()
    {
        destinations.Clear();
        lastOutput = null;
        Refresh();
    }
}
