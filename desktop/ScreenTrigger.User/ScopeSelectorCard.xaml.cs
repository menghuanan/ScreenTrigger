using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using ScreenTrigger.Contracts;
using Windows.Graphics;

namespace ScreenTrigger.User;

public sealed partial class ScopeSelectorCard : UserControl
{
    internal sealed record Area(string Id, string Label, bool Window, RectInt32 Bounds)
    { public override string ToString() => Label; }

    private UserSession? session;
    private WorkspaceSurface? surface;
    private ExecutionHub? hub;
    private List<Area> areas = [];
    private RectInt32? selection;
    private string? selectedId;
    private bool filling;

    internal event Action? Changed;

    public string ScopeAutomationId
    {
        get => AutomationProperties.GetAutomationId(Scope);
        set => AutomationProperties.SetAutomationId(Scope, value);
    }
    public string RefreshAutomationId
    {
        get => AutomationProperties.GetAutomationId(RefreshButton);
        set => AutomationProperties.SetAutomationId(RefreshButton, value);
    }
    public string PickAutomationId
    {
        get => AutomationProperties.GetAutomationId(PickButton);
        set => AutomationProperties.SetAutomationId(PickButton, value);
    }
    public string BackgroundAutomationId
    {
        get => AutomationProperties.GetAutomationId(BackgroundMode);
        set => AutomationProperties.SetAutomationId(BackgroundMode, value);
    }

    internal bool HasSelection => Scope.SelectedItem != null;
    internal Area? CurrentArea => Scope.SelectedItem as Area;
    internal bool IsBackgroundChecked => BackgroundMode.IsChecked == true;
    internal RectInt32? CurrentRegion => selection;

    public ScopeSelectorCard()
    {
        InitializeComponent();
    }

    internal void Bind(UserSession userSession, WorkspaceSurface workspaceSurface, ExecutionHub executionHub)
    {
        session = userSession;
        surface = workspaceSurface;
        hub = executionHub;
    }

    internal async Task LoadAreasAsync()
    {
        if (session == null) return;
        var displays = (await session.Call("get_display_list", new { })).GetProperty("displays");
        var windows = (await session.Call("list_windows", new { })).GetProperty("windows");
        List<Area> choices = [];
        foreach (var d in displays.EnumerateArray())
        {
            string id = d.GetProperty("id").GetString()!;
            var rect = WorkspaceSurface.Rect(d.GetProperty("rect"));
            choices.Add(new(id, $"显示器 {choices.Count + 1}　{rect.Width} × {rect.Height}", false, rect));
        }
        foreach (var w in windows.EnumerateArray())
            choices.Add(new(w.GetProperty("window_id").GetString()!, $"{w.GetProperty("title")}　·　{w.GetProperty("process_name")}",
                true, WorkspaceSurface.Rect(w.GetProperty("client_rect"))));
        areas = choices;
        filling = true;
        var old = selectedId;
        try
        {
            Scope.ItemsSource = choices;
            Scope.SelectedItem = old == null ? choices.FirstOrDefault() : choices.Find(a => a.Id == old);
        }
        finally { filling = false; }
        ApplyScope();
    }

    private void ScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!filling) ApplyScope();
    }

    private void ApplyScope()
    {
        var area = Scope.SelectedItem as Area;
        if (selectedId != area?.Id)
        {
            ClearSelection();
            BackgroundMode.IsChecked = false;
            BackgroundStatus.Text = "";
            BackgroundStatus.Visibility = Visibility.Collapsed;
        }
        selectedId = area?.Id;
        CheckBackgroundButton.IsEnabled = BackgroundMode.IsEnabled = area?.Window == true;
        Changed?.Invoke();
    }

    private async void RefreshWindows(object sender, RoutedEventArgs e)
    {
        if (session != null) await session.Run(LoadAreasAsync);
    }

    private void ClearSelection()
    {
        selection = null;
        RegionDetails.Visibility = Visibility.Collapsed;
    }

    private void ClearRegion(object sender, RoutedEventArgs e)
    {
        ClearSelection();
        Changed?.Invoke();
    }

    private async Task<RectInt32?> SelectRectCoreAsync()
    {
        if (session == null || surface == null) return null;
        if (areas.Count == 0) await LoadAreasAsync();
        var area = Scope.SelectedItem as Area ?? areas.FirstOrDefault(a => !a.Window);
        if (area == null) throw new InvalidOperationException("找不到可用的显示器。");
        var before = area.Window ? (await WindowInfoAsync(area)).GetProperty("client_rect") : default;
        var display = area.Window ? areas.Where(a => !a.Window).MaxBy(a => Intersection(a.Bounds, WorkspaceSurface.Rect(before))) : area;
        if (display == null) throw new InvalidOperationException("找不到可用的显示器。");
        var picked = await surface.Select(display.Id);
        if (picked == null) return null;
        try
        {
            var rect = WorkspaceSurface.Rect(picked.Value.GetProperty("region"));
            if (area.Window)
            {
                var bounds = WorkspaceSurface.Rect((await WindowInfoAsync(area)).GetProperty("client_rect"));
                if (!bounds.Equals(WorkspaceSurface.Rect(before)) || Intersection(rect, bounds) != (long)rect.Width * rect.Height)
                    throw new InvalidOperationException("请在所选窗口的客户区内重新框选。");
                rect.X -= bounds.X; rect.Y -= bounds.Y;
            }
            return rect;
        }
        finally { await session.Call("release_image", new { image_id = picked.Value.GetProperty("image").GetProperty("image_id").GetString() }); }
    }

    internal async Task<FlowRegion?> PickRectAsync()
    {
        var rect = await SelectRectCoreAsync();
        return rect is { } r ? new FlowRegion(r.X, r.Y, r.Width, r.Height) : null;
    }

    private async void PickRegion(object sender, RoutedEventArgs e)
    {
        await session!.Run(async () =>
        {
            var rect = await SelectRectCoreAsync();
            if (rect is not { } r) return;
            selection = r;
            RegionText.Text = $"已选区域　({r.X}, {r.Y})　{r.Width} × {r.Height} px";
            RegionDetails.Visibility = Visibility.Visible;
            Changed?.Invoke();
        });
    }

    private async void CheckBackgroundCapabilities(object sender, RoutedEventArgs e)
    {
        if (session == null) return;
        await session.Run(async () =>
        {
            if (Scope.SelectedItem is not Area { Window: true } area) return;
            var bound = (await session.Call("get_bound_window", new { })).GetProperty("binding");
            if (bound.ValueKind != JsonValueKind.Object || bound.GetProperty("window_id").GetString() != area.Id)
                bound = (await session.Call("bind_window", new { window_id = area.Id })).GetProperty("binding");
            var bindingId = bound.GetProperty("binding_id").GetString()!;
            var capFrame = await session.Call("capture_window", new { binding_id = bindingId, window_mode = "background" });
            var img = capFrame.GetProperty("image");
            var imgText = $"{img.GetProperty("width")} × {img.GetProperty("height")} px";
            await session.Call("release_image", new { image_id = img.GetProperty("image_id").GetString() });
            var capSnap = (await session.Call("get_window_capture_capabilities", new { binding_id = bindingId })).GetProperty("capture");
            var inputSnap = await session.Call("get_window_input_capabilities", new { binding_id = bindingId });
            WireContracts.Validate("windowInputCapabilities", inputSnap);
            static string CapText(JsonElement v) => v.GetString() switch
            {
                "available" => "已实测", "unavailable" => "不可用", _ => "待实测"
            };
            static string InText(JsonElement v) => v.GetString() switch
            {
                "available" => "支持", "unavailable" => "不可用", _ => "待验证"
            };
            var input = inputSnap.GetProperty("input");
            var reason = inputSnap.GetProperty("reason").GetString();
            BackgroundStatus.Text =
                $"后台取像 {imgText}（切前台{CapText(capSnap.GetProperty("non_foreground"))}，遮挡{CapText(capSnap.GetProperty("fully_occluded"))}）" +
                $" · 后台输入：点击{InText(input.GetProperty("click"))} / 拖动{InText(input.GetProperty("drag"))} / 滚轮{InText(input.GetProperty("scroll"))} / 按键{InText(input.GetProperty("key"))} / 组合键{InText(input.GetProperty("hotkey"))}" +
                (string.IsNullOrWhiteSpace(reason) ? "" : $"（{reason}）");
            BackgroundStatus.Visibility = Visibility.Visible;
        });
    }

    internal async Task<(int X, int Y)?> PickPointAsync(RecordingPoint? anchor)
    {
        if (session == null || surface == null) return null;
        if (areas.Count == 0) await LoadAreasAsync();
        var area = Scope.SelectedItem as Area ?? areas.FirstOrDefault(a => !a.Window);
        if (area == null) throw new InvalidOperationException("找不到取点显示器。");
        var bounds = area.Window ? WorkspaceSurface.Rect((await WindowInfoAsync(area)).GetProperty("client_rect")) : area.Bounds;
        var display = area.Window ? areas.Where(a => !a.Window).MaxBy(a => Intersection(a.Bounds, bounds)) : area;
        if (display == null) throw new InvalidOperationException("找不到取点显示器。");
        var frame = bounds;
        if (anchor?.Scope == "display") frame = display.Bounds;
        if (anchor?.Scope == "window" && !area.Window) throw new InvalidOperationException("请在「开始工作」页选择此次取点使用的窗口。");
        if (anchor?.Scope == "region")
        {
            if (selection is not { } region) throw new InvalidOperationException("请先在「开始工作」页框选此次取点使用的选区。");
            frame = region;
            if (area.Window) { frame.X += bounds.X; frame.Y += bounds.Y; }
        }
        var result = await surface.Select(display.Id, point: true);
        if (result == null) return null;
        if (area.Window && anchor?.Scope is "window" or "region"
            && !WorkspaceSurface.Rect((await WindowInfoAsync(area)).GetProperty("client_rect")).Equals(bounds))
            throw new InvalidOperationException("窗口位置或尺寸已变化，请重新取点。");
        var point = result.Value.GetProperty("point");
        int x = point.GetProperty("x").GetInt32(), y = point.GetProperty("y").GetInt32();
        return anchor == null ? (x, y) : anchor.FromScreen(x, y, frame.X, frame.Y, frame.Width, frame.Height);
    }

    internal async Task<Dictionary<string, object?>> BuildContextAsync(bool? allowExitOverride = null, Area? customArea = null, bool? backgroundOverride = null, RectInt32? rectOverride = null, bool useSelection = true)
    {
        if (session == null) throw new InvalidOperationException("引擎尚未就绪。");
        var area = customArea ?? Scope.SelectedItem as Area ?? throw new InvalidOperationException("请选择操作区域。");
        var cfg = await session.Host!.GetConfigAsync();
        bool allowExit = allowExitOverride ?? cfg.Input.AllowExit;
        var bound = (await session.Call("get_bound_window", new { })).GetProperty("binding");
        string? binding = null;
        if (area.Window)
        {
            if (bound.ValueKind != JsonValueKind.Object || bound.GetProperty("window_id").GetString() != area.Id)
                bound = (await session.Call("bind_window", new { window_id = area.Id })).GetProperty("binding");
            binding = bound.GetProperty("binding_id").GetString();
        }
        else if (bound.ValueKind == JsonValueKind.Object) await session.Call("unbind_window", new { });
        var context = new Dictionary<string, object?> { ["allow_exit"] = allowExit };
        string key = area.Window ? "binding_id" : "display_id";
        context[key] = binding ?? area.Id;
        var rect = rectOverride ?? (useSelection ? selection : null);
        if (rect is { } r)
            context["region"] = new Dictionary<string, object?>
            {
                ["space"] = area.Window ? "window_client_physical" : "screen_physical",
                [key] = context[key], ["x"] = r.X, ["y"] = r.Y, ["width"] = r.Width, ["height"] = r.Height
            };
        bool background = backgroundOverride ?? (BackgroundMode.IsChecked == true);
        if (background && area.Window) context["window_mode"] = "background";
        return context;
    }

    internal async Task<Dictionary<string, object?>> BuildDebugContextAsync()
    {
        if (session == null) throw new InvalidOperationException("引擎尚未就绪。");
        if (areas.Count == 0 || Scope.SelectedItem == null) await LoadAreasAsync();
        if (Scope.SelectedItem != null) return await BuildContextAsync(allowExitOverride: null);
        var bound = (await session.Call("get_bound_window", new { })).GetProperty("binding");
        if (bound.ValueKind == JsonValueKind.Object)
            return new Dictionary<string, object?> { ["binding_id"] = bound.GetProperty("binding_id").GetString() };
        var displays = (await session.Call("get_display_list", new { })).GetProperty("displays").EnumerateArray().ToList();
        var primary = displays.FirstOrDefault(d => d.TryGetProperty("primary", out var p) && p.GetBoolean());
        string? displayId = (primary.ValueKind == JsonValueKind.Object ? primary : displays.FirstOrDefault()).GetProperty("id").GetString();
        return new Dictionary<string, object?> { ["display_id"] = displayId };
    }

    internal async Task<(Dictionary<string, object?> Context, Dictionary<string, object?>? IsolatedApp)?> PickRecordingAsync(XamlRoot root, Func<Task<RectInt32?>>? pickIsolatedDisplayRegion = null)
    {
        if (session == null || surface == null) return null;
        if (hub != null && hub.Active.Count > 0)
            throw new InvalidOperationException("请先停止活动中的脚本或监控，再开始录制。");
        await LoadAreasAsync();
        var displays = areas.Where(a => !a.Window).ToList();

        var modeBox = new ComboBox { Header = "录制环境", SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        modeBox.Items.Add(new ComboBoxItem { Content = "当前桌面录制", Tag = "current" });
        modeBox.Items.Add(new ComboBoxItem { Content = "在隔离桌面启动应用录制", Tag = "isolated" });

        var currentPanel = new StackPanel { Spacing = 8 };
        var picker = new ComboBox { Header = "录制范围", ItemsSource = areas, SelectedItem = Scope.SelectedItem, HorizontalAlignment = HorizontalAlignment.Stretch };
        var useRegion = new CheckBox { Content = "使用当前工作区选区", IsChecked = selection.HasValue, IsEnabled = selection.HasValue };
        picker.SelectionChanged += (_, _) =>
        {
            useRegion.IsEnabled = selection.HasValue && picker.SelectedItem == Scope.SelectedItem;
            useRegion.IsChecked = useRegion.IsEnabled;
        };
        currentPanel.Children.Add(picker);
        currentPanel.Children.Add(useRegion);

        var isolatedPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        var isolatedScope = new ComboBox { Header = "隔离录制范围", SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        isolatedScope.Items.Add(new ComboBoxItem { Content = "应用窗口", Tag = "window" });
        isolatedScope.Items.Add(new ComboBoxItem { Content = "整块显示器", Tag = "display" });
        isolatedScope.Items.Add(new ComboBoxItem { Content = "显示器矩形选区", Tag = "region" });
        var isolatedDisplay = new ComboBox { Header = "目标显示器", ItemsSource = displays, SelectedIndex = displays.Count > 0 ? 0 : -1,
            HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        var exeRow = new Grid { ColumnSpacing = 8 };
        exeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        exeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var exeBox = new TextBox { Header = "目标应用程序 (.exe)", PlaceholderText = "点击右侧浏览选择本机 .exe", IsReadOnly = true };
        var browseExe = new Button { Content = "选择程序…", VerticalAlignment = VerticalAlignment.Bottom };
        Grid.SetColumn(exeBox, 0); Grid.SetColumn(browseExe, 1);
        exeRow.Children.Add(exeBox); exeRow.Children.Add(browseExe);
        var dialogError = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] };

        var regionCheck = new CheckBox { Content = "使用当前工作区已选显示器矩形（若未选则自动覆盖显示器中心）", Visibility = Visibility.Collapsed, IsChecked = selection.HasValue && Scope.SelectedItem is Area { Window: false }, IsEnabled = selection.HasValue && Scope.SelectedItem is Area { Window: false } };
        isolatedPanel.Children.Add(isolatedScope);
        isolatedPanel.Children.Add(isolatedDisplay);
        isolatedPanel.Children.Add(regionCheck);
        isolatedPanel.Children.Add(exeRow);
        isolatedPanel.Children.Add(new TextBlock { Text = "宿主将临时切至安全隔离桌面并启动所选应用；停录或取消后自动返回原桌面并关闭该测试进程。",
            TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });

        string? chosenExe = null;
        browseExe.Click += async (_, _) =>
        {
            try
            {
                var fp = new FileOpenPicker(Win32Interop.GetWindowIdFromWindow(surface.OwnerHandle));
                fp.FileTypeFilter.Add(".exe");
                var file = await fp.PickSingleFileAsync();
                if (file != null && Path.IsPathFullyQualified(file.Path) &&
                    string.Equals(Path.GetExtension(file.Path), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    chosenExe = file.Path;
                    exeBox.Text = chosenExe;
                }
            }
            catch (Exception ex) { dialogError.Text = ex.Message; }
        };

        void RefreshIsolatedVisibility()
        {
            var tag = (isolatedScope.SelectedItem as ComboBoxItem)?.Tag as string;
            isolatedDisplay.Visibility = tag == "window" ? Visibility.Collapsed : Visibility.Visible;
            regionCheck.Visibility = tag == "region" ? Visibility.Visible : Visibility.Collapsed;
        }
        isolatedScope.SelectionChanged += (_, _) => RefreshIsolatedVisibility();
        modeBox.SelectionChanged += (_, _) =>
        {
            bool iso = (modeBox.SelectedItem as ComboBoxItem)?.Tag as string == "isolated";
            currentPanel.Visibility = iso ? Visibility.Collapsed : Visibility.Visible;
            isolatedPanel.Visibility = iso ? Visibility.Visible : Visibility.Collapsed;
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(modeBox);
        panel.Children.Add(currentPanel);
        panel.Children.Add(isolatedPanel);
        panel.Children.Add(new TextBlock { Text = "完成操作后返回此页，点击「结束并编辑」。", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(dialogError);

        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "录制脚本", Content = panel,
            PrimaryButtonText = "开始录制", CloseButtonText = "取消"
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            bool iso = (modeBox.SelectedItem as ComboBoxItem)?.Tag as string == "isolated";
            if (!iso && picker.SelectedItem is not Area)
            {
                args.Cancel = true; dialogError.Text = "请选择录制范围。";
            }
            else if (iso && string.IsNullOrWhiteSpace(chosenExe))
            {
                args.Cancel = true; dialogError.Text = "请先选择要启动的 .exe 应用程序。";
            }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        bool isIsolated = (modeBox.SelectedItem as ComboBoxItem)?.Tag as string == "isolated";
        if (!isIsolated)
        {
            var area = (Area)picker.SelectedItem!;
            bool useSelection = useRegion.IsChecked == true;
            Scope.SelectedItem = area;
            return (await BuildContextAsync(allowExitOverride: false, customArea: area, backgroundOverride: false, useSelection: useSelection), null);
        }

        var scopeTag = (string)((ComboBoxItem)isolatedScope.SelectedItem).Tag;
        var targetDisplay = isolatedDisplay.SelectedItem as Area ?? displays.FirstOrDefault()
            ?? throw new InvalidOperationException("找不到可用显示器。");
        RectInt32? isoRect = null;
        if (scopeTag == "region")
        {
            if (regionCheck.IsChecked == true && selection is { } r && Scope.SelectedItem is Area a && !a.Window)
            {
                targetDisplay = a;
                isoRect = r;
            }
            else
            {
                var picked = await surface.Select(targetDisplay.Id);
                if (picked == null) return null;
                try { isoRect = WorkspaceSurface.Rect(picked.Value.GetProperty("region")); }
                finally { await session.Call("release_image", new { image_id = picked.Value.GetProperty("image").GetProperty("image_id").GetString() }); }
            }
        }
        var cfg = await session.Host!.GetConfigAsync();
        var ctx = new Dictionary<string, object?>
        {
            ["display_id"] = scopeTag == "window" ? null : targetDisplay.Id,
            ["allow_exit"] = false,
            ["region"] = isoRect is { } rect ? new Dictionary<string, object?>
            {
                ["space"] = "screen_physical", ["display_id"] = targetDisplay.Id,
                ["x"] = rect.X, ["y"] = rect.Y, ["width"] = rect.Width, ["height"] = rect.Height
            } : null
        };
        if (cfg.Input.AllowExit) ctx["allow_exit"] = false;
        return (ctx, new Dictionary<string, object?> { ["executable"] = chosenExe, ["scope"] = scopeTag });
    }

    private async Task<JsonElement> WindowInfoAsync(Area area) =>
        (await session!.Call("get_window_info", new { window_id = area.Id })).GetProperty("window");

    private static long Intersection(RectInt32 a, RectInt32 b) =>
        Math.Max(0L, Math.Min((long)a.X + a.Width, (long)b.X + b.Width) - Math.Max(a.X, b.X)) *
        Math.Max(0L, Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height) - Math.Max(a.Y, b.Y));

    internal void Reset()
    {
        selectedId = null;
        ClearSelection();
        BackgroundMode.IsChecked = false;
        BackgroundStatus.Text = "";
        BackgroundStatus.Visibility = Visibility.Collapsed;
    }
}
