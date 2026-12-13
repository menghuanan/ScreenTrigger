using System.Text.Json;
using ScreenTrigger.Contracts;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;

namespace ScreenTrigger.User;

public sealed partial class RecognitionLabView : UserControl
{
    private readonly UserSession session;
    private readonly WorkspaceSurface surface;
    private readonly SessionImageSlot sceneSlot;
    private readonly SessionImageSlot patchSlot;
    private string? activeJob;
    private bool runningJob, cancelRequested;
    private int jobTicket, sceneGeneration;
    private string? renderedSceneImageId;
    private (int X, int Y) renderedSceneOrigin;
    private (string Label, Dictionary<string, object?> Draft)? attachedDraft;
    private string? pendingTargetId, lastOcrText, lastOcrModelId;
    private string? lastOcrPreview;
    private Func<string, object, string?, Task>? onPushCondition;

    internal RecognitionLabView(UserSession session, WorkspaceSurface surface)
    {
        this.session = session;
        this.surface = surface;
        sceneSlot = new(session, surface);
        patchSlot = new(session, surface);
        InitializeComponent();
    }

    internal void SetConditionReceiver(Func<string, object, string?, Task> callback) => onPushCondition = callback;

    internal async Task ReloadAsync()
    {
        var oldId = (TargetPicker.SelectedItem as CatalogItem)?.Id;
        var rows = new List<CatalogItem>();
        if (attachedDraft is { } draft)
            rows.Add(new(null, $"草稿：{draft.Label}"));
        var targets = await session.List("list_targets");
        rows.AddRange(targets.Select(t => new CatalogItem(t.GetProperty("id").GetString(),
            $"#{t.GetProperty("sample_no")}　{t.GetProperty("name")}", t)));
        TargetPicker.ItemsSource = rows;
        var preferredId = pendingTargetId ?? oldId;
        pendingTargetId = null;
        TargetPicker.SelectedItem = attachedDraft != null ? rows[0] : (rows.FirstOrDefault(r => r.Id == preferredId) ?? rows.FirstOrDefault());

        try
        {
            var models = (await session.Call("list_ocr_models", new { })).GetProperty("pipelines");
            var available = models.EnumerateArray()
                .Where(r => r.GetProperty("state").GetString() is "installed" or "loading" or "ready")
                .Select(r => new CatalogItem(r.GetProperty("model_id").GetString(),
                    $"{string.Join(" / ", r.GetProperty("languages").EnumerateArray())} · {r.GetProperty("model_id").GetString()}"))
                .ToList();
            var prevModel = (OcrModelPicker.SelectedItem as CatalogItem)?.Id;
            OcrModelPicker.ItemsSource = available;
            OcrModelPicker.SelectedItem = available.FirstOrDefault(m => m.Id == prevModel) ?? available.FirstOrDefault();
        }
        catch { /* OCR models may be absent on minimal builds. */ }
        RefreshSceneUi();
    }

    internal void AttachTargetDraft(string label, Dictionary<string, object?> draftPayload)
    {
        attachedDraft = (label, draftPayload);
        pendingTargetId = null;
        LabModeSwitch.IsOn = false;
    }

    internal void SelectSavedTarget(string targetId)
    {
        attachedDraft = null;
        pendingTargetId = targetId;
        LabModeSwitch.IsOn = false;
    }

    private void RefreshSceneUi()
    {
        var curImg = sceneSlot.Current;
        var curOrigin = sceneSlot.Origin;
        bool sceneChanged = !string.Equals(curImg?.ImageId, renderedSceneImageId, StringComparison.Ordinal) ||
            curOrigin != renderedSceneOrigin;
        if (sceneChanged)
        {
            sceneGeneration++;
            renderedSceneImageId = curImg?.ImageId;
            renderedSceneOrigin = curOrigin;
            lastOcrText = lastOcrPreview = null;
            lastOcrModelId = null;
            SendOcrToTarget.Visibility = Visibility.Collapsed;
            ResultEntries.ItemsSource = null;
            ResultSummary.Text = curImg == null ? "等待识别" : "已更新测试画面，等待识别";
            ClearOverlays();
            if (runningJob)
            {
                jobTicket++;
                activeJob = null;
                runningJob = false;
                cancelRequested = false;
                UpdateJobControls();
            }
        }
        FrameImage.Source = sceneSlot.Preview;
        SceneHint.Visibility = sceneSlot.Preview == null ? Visibility.Visible : Visibility.Collapsed;
        if (curImg is { } img)
        {
            FrameCanvas.Width = FrameImage.Width = img.Width;
            FrameCanvas.Height = FrameImage.Height = img.Height;
            FrameInfo.Text = $"{img.Width} × {img.Height} px · 原点 ({curOrigin.X}, {curOrigin.Y}) · {img.Format.ToUpperInvariant()}";
        }
        else
        {
            FrameCanvas.Width = FrameImage.Width = 0;
            FrameCanvas.Height = FrameImage.Height = 0;
            FrameInfo.Text = "尚未加载画面";
        }
        CropButton.IsEnabled = sceneSlot.CanCrop;
        RestoreButton.Visibility = sceneSlot.CanRestoreOriginal ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearOverlays()
    {
        while (FrameCanvas.Children.Count > 1) FrameCanvas.Children.RemoveAt(1);
    }

    private async void SelectScreenRegion(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (await sceneSlot.PickFromScreenAsync(800)) RefreshSceneUi();
    });

    private async void ImportImage(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (await sceneSlot.ImportLocalAsync(800)) RefreshSceneUi();
    });

    private async void CropImage(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (await sceneSlot.CropInteractiveAsync(XamlRoot, 800)) RefreshSceneUi();
    });

    private async void RestoreImage(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (await sceneSlot.RestoreOriginalAsync(800)) RefreshSceneUi();
    });

    private void PopulateDisplays(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        menu.Items.Clear();
        _ = LoadDisplayMenuAsync(menu);
    }

    private async Task LoadDisplayMenuAsync(MenuFlyout menu)
    {
        try
        {
            var displays = (await session.Call("get_display_list", new { })).GetProperty("displays");
            menu.Items.Clear();
            int idx = 1;
            foreach (var d in displays.EnumerateArray())
            {
                string id = d.GetProperty("id").GetString()!;
                var r = WorkspaceSurface.Rect(d.GetProperty("rect"));
                var item = new MenuFlyoutItem { Text = $"显示器 {idx++}　{r.Width} × {r.Height}" };
                item.Click += async (_, _) => await session.Run(async () =>
                {
                    if (await sceneSlot.CaptureFullScreenAsync(id, new PointInt32(r.X, r.Y))) RefreshSceneUi();
                });
                menu.Items.Add(item);
            }
        }
        catch (Exception ex) { menu.Items.Add(new MenuFlyoutItem { Text = ex.Message, IsEnabled = false }); }
    }

    private void PopulateWindows(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        menu.Items.Clear();
        _ = LoadWindowMenuAsync(menu);
    }

    private async Task LoadWindowMenuAsync(MenuFlyout menu)
    {
        try
        {
            var windows = (await session.Call("list_windows", new { })).GetProperty("windows");
            menu.Items.Clear();
            foreach (var w in windows.EnumerateArray())
            {
                string wid = w.GetProperty("window_id").GetString()!;
                string title = $"{w.GetProperty("title")} · {w.GetProperty("process_name")}";
                var client = WorkspaceSurface.Rect(w.GetProperty("client_rect"));
                var item = new MenuFlyoutItem { Text = title };
                item.Click += async (_, _) => await session.Run(async () =>
                {
                    if (await sceneSlot.CaptureWindowAsync(wid, new PointInt32(client.X, client.Y))) RefreshSceneUi();
                });
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = "暂无可用窗口", IsEnabled = false });
        }
        catch (Exception ex) { menu.Items.Add(new MenuFlyoutItem { Text = ex.Message, IsEnabled = false }); }
    }

    private async void CaptureByCoords(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        var displays = (await session.Call("get_display_list", new { })).GetProperty("displays").EnumerateArray()
            .Select(d => new CatalogItem(d.GetProperty("id").GetString(),
                $"{d.GetProperty("id")} ({d.GetProperty("rect").GetProperty("width")} × {d.GetProperty("rect").GetProperty("height")})", d))
            .ToList();
        var picker = new ComboBox { Header = "显示器", ItemsSource = displays, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var r0 = displays[0].Document.GetProperty("rect");
        var xBox = new NumberBox { Header = "X", Value = r0.GetProperty("x").GetInt32() };
        var yBox = new NumberBox { Header = "Y", Value = r0.GetProperty("y").GetInt32() };
        var wBox = new NumberBox { Header = "宽 (>=10)", Minimum = 10, Value = Math.Min(640, r0.GetProperty("width").GetInt32()) };
        var hBox = new NumberBox { Header = "高 (>=10)", Minimum = 10, Value = Math.Min(480, r0.GetProperty("height").GetInt32()) };
        var coords = new Grid { ColumnSpacing = 8 };
        NumberBox[] boxes = [xBox, yBox, wBox, hBox];
        for (int i = 0; i < 4; i++) { coords.ColumnDefinitions.Add(new ColumnDefinition()); Grid.SetColumn(boxes[i], i); coords.Children.Add(boxes[i]); }
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(picker);
        panel.Children.Add(coords);
        var dlg = new ContentDialog { XamlRoot = XamlRoot, Title = "按物理坐标截取区域", Content = panel, PrimaryButtonText = "截取", CloseButtonText = "取消" };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || picker.SelectedItem is not CatalogItem disp) return;
        var rect = new RectInt32((int)xBox.Value, (int)yBox.Value, Math.Max(10, (int)wBox.Value), Math.Max(10, (int)hBox.Value));
        if (await sceneSlot.CaptureScreenRegionAsync(disp.Id!, rect)) RefreshSceneUi();
    });

    private void CanvasPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sceneSlot.Current == null) return;
        var pos = e.GetCurrentPoint(FrameCanvas).Position;
        int px = Math.Clamp((int)Math.Floor(pos.X), 0, sceneSlot.Current.Width - 1);
        int py = Math.Clamp((int)Math.Floor(pos.Y), 0, sceneSlot.Current.Height - 1);
        FrameInfo.Text = $"{sceneSlot.Current.Width} × {sceneSlot.Current.Height} px · 点击像素 ({px}, {py}) · 屏幕物理 ({px + sceneSlot.Origin.X}, {py + sceneSlot.Origin.Y})";
    }

    private void SwitchLabMode(object sender, RoutedEventArgs e)
    {
        if (TargetTestPanel == null || AtomicToolPanel == null) return;
        bool atomic = LabModeSwitch.IsOn;
        TargetTestPanel.Visibility = atomic ? Visibility.Collapsed : Visibility.Visible;
        AtomicToolPanel.Visibility = atomic ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AtomicToolChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OcrOptions == null || PatchMatchOptions == null || ColorOptions == null || AtomicToolPicker == null) return;
        int idx = AtomicToolPicker.SelectedIndex;
        OcrOptions.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PatchMatchOptions.Visibility = idx is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
        ColorOptions.Visibility = idx == 3 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ColorSpaceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ColorSpacePicker == null || ColorC1 == null || ColorC2 == null || ColorC3 == null ||
            TolC1 == null || TolC2 == null || TolC3 == null) return;
        bool hsv = ColorSpacePicker.SelectedIndex == 1;
        ColorC1.Maximum = hsv ? 359 : 255;
        ColorC2.Maximum = hsv ? 100 : 255;
        ColorC3.Maximum = hsv ? 100 : 255;
        TolC1.Maximum = hsv ? 180 : 255;
        TolC2.Maximum = hsv ? 100 : 255;
        TolC3.Maximum = hsv ? 100 : 255;
        ColorC1.Header = hsv ? "H (0–359)" : "R (0–255)";
        ColorC2.Header = hsv ? "S (0–100)" : "G (0–255)";
        ColorC3.Header = hsv ? "V (0–100)" : "B (0–255)";
        TolC1.Value = hsv ? 10 : 15;
        TolC2.Value = hsv ? 20 : 15;
        TolC3.Value = hsv ? 20 : 15;
    }

    private void UpdateJobControls()
    {
        if (CancelJobButton == null) return;
        CancelJobButton.IsEnabled = runningJob && !cancelRequested;
        RunTargetButton.IsEnabled = !runningJob;
        if (RunOcrButton != null) RunOcrButton.IsEnabled = !runningJob;
        if (RunPatchMatchButton != null) RunPatchMatchButton.IsEnabled = !runningJob;
        if (RunColorButton != null) RunColorButton.IsEnabled = !runningJob;
    }

    private static string DescribeJobStatus(string? status) => status switch
    {
        "pending" => "排队中 (pending)",
        "running" => "运行中 (running)",
        "completed" => "已完成 (completed)",
        "cancelled" => "已取消 (cancelled)",
        "error" => "已出错 (error)",
        _ => status ?? "未知"
    };

    private async Task<JsonElement?> ExecuteVisionJobAsync(
        string command,
        object parameters,
        string startImageId,
        (int X, int Y) startOrigin,
        int startSceneGen,
        string? expectedPatchId = null)
    {
        if (runningJob || session.Busy) return null;
        string? startSession = session.Host?.Events.Session;
        if (startSession == null) throw new InvalidOperationException("引擎尚未就绪。");
        if (sceneGeneration != startSceneGen || sceneSlot.Current?.ImageId != startImageId || sceneSlot.Origin != startOrigin)
            return null;

        int ticket = ++jobTicket;
        runningJob = true;
        cancelRequested = false;
        activeJob = null;
        lastOcrText = lastOcrPreview = null;
        lastOcrModelId = null;
        SendOcrToTarget.Visibility = Visibility.Collapsed;
        ResultEntries.ItemsSource = null;
        ClearOverlays();
        UpdateJobControls();

        bool StillCurrent() =>
            ticket == jobTicket &&
            sceneGeneration == startSceneGen &&
            session.Host?.Events.Session == startSession &&
            sceneSlot.Current?.ImageId == startImageId &&
            sceneSlot.Origin == startOrigin &&
            (expectedPatchId == null || patchSlot.Current?.ImageId == expectedPatchId);

        try
        {
            ResultSummary.Text = "正在提交识别任务…";
            var host = session.Host!;
            bool structured = (await host.HelloAsync()).ResultVersion == 2;
            if (!StillCurrent()) return null;
            var request = JsonSerializer.SerializeToNode(parameters)!.AsObject();
            if (structured) request["result_version"] = 2;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var accepted = await host.RequestCheckedAsync(startSession, command, request);
            string jobId = accepted.GetProperty("job_id").GetString()!;
            if (!StillCurrent())
            {
                if (host.Events.Session == startSession)
                    await host.RequestCheckedAsync(startSession, "cancel_job", new { job_id = jobId });
                return null;
            }
            activeJob = jobId;
            if (cancelRequested)
            {
                await TryCancelJobAsync(ticket, jobId, startSession, startSceneGen, startImageId, startOrigin);
            }
            else if (StillCurrent())
            {
                ResultSummary.Text = "正在识别…";
            }
            if (!StillCurrent()) return null;

            while (StillCurrent())
            {
                var state = await host.RequestCheckedAsync(startSession, "get_job", new { job_id = jobId });
                if (!StillCurrent()) return null;
                switch (state.GetProperty("status").GetString())
                {
                    case "completed": return RecognitionView.Read(state.GetProperty("result"), structured, jobId, command);
                    case "cancelled":
                    case "error":
                        var terminal = RecognitionView.Terminal(state, command, jobId, timer.ElapsedMilliseconds);
                        ResultSummary.Text = terminal.TryGetProperty("error", out var err)
                            ? $"{err.GetProperty("code")} · {err.GetProperty("message")} · {err.GetProperty("details")}" + RecognitionView.Detail(terminal)
                            : "已取消识别。";
                        return null;
                }
                await Task.Delay(80);
            }
            return null;
        }
        finally
        {
            if (ticket == jobTicket)
            {
                activeJob = null;
                runningJob = false;
                cancelRequested = false;
                UpdateJobControls();
            }
        }
    }

    private async Task TryCancelJobAsync(
        int ticket,
        string jobId,
        string startSession,
        int startSceneGen,
        string startImageId,
        (int X, int Y) startOrigin)
    {
        bool IsSameJob() =>
            ticket == jobTicket &&
            activeJob == jobId &&
            sceneGeneration == startSceneGen &&
            session.Host?.Events.Session == startSession &&
            sceneSlot.Current?.ImageId == startImageId &&
            sceneSlot.Origin == startOrigin;

        Exception? cancelEx = null;
        bool accepted = false;
        try
        {
            var res = await session.Host!.RequestCheckedAsync(startSession, "cancel_job", new { job_id = jobId });
            accepted = res.TryGetProperty("cancelled", out var c) && c.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex)
        {
            cancelEx = ex;
        }

        if (!IsSameJob()) return;
        if (accepted)
        {
            ResultSummary.Text = "正在取消识别…";
            return;
        }

        try
        {
            var state = await session.Host!.RequestCheckedAsync(startSession, "get_job", new { job_id = jobId });
            if (!IsSameJob()) return;
            string? status = state.TryGetProperty("status", out var st) ? st.GetString() : null;
            if (status is "completed" or "cancelled" or "error")
            {
                return;
            }
            string detail = cancelEx != null ? cancelEx.Message : "当前状态下取消请求未生效";
            cancelRequested = false;
            ResultSummary.Text = $"取消失败 · 引擎实际状态：{DescribeJobStatus(status)} · {detail}";
            UpdateJobControls();
        }
        catch (Exception queryEx)
        {
            if (!IsSameJob()) return;
            cancelRequested = false;
            string firstErr = cancelEx?.Message ?? "cancel_job 未生效";
            ResultSummary.Text = $"取消失败（无法确认状态：{queryEx.Message}）：{firstErr}";
            UpdateJobControls();
        }
    }

    private async void CancelActiveJob(object s, RoutedEventArgs e)
    {
        if (!runningJob || cancelRequested) return;
        int ticket = jobTicket;
        int startSceneGen = sceneGeneration;
        string? startSession = session.Host?.Events.Session;
        string? startImageId = sceneSlot.Current?.ImageId;
        var startOrigin = sceneSlot.Origin;
        string? jobId = activeJob;
        if (startSession == null || startImageId == null) return;

        cancelRequested = true;
        UpdateJobControls();
        if (jobId == null)
        {
            ResultSummary.Text = "已请求取消，等待任务受理…";
            return;
        }
        await TryCancelJobAsync(ticket, jobId, startSession, startSceneGen, startImageId, startOrigin);
    }

    private async void RunTargetEvaluation(object s, RoutedEventArgs e)
    {
        int startSceneGen = sceneGeneration;
        string? startImageId = null;
        (int X, int Y) startOrigin = default;
        try
        {
            var scene = sceneSlot.Current ?? throw new InvalidOperationException("请先获取或导入测试画面。");
            startImageId = scene.ImageId;
            startOrigin = sceneSlot.Origin;
            var chosen = TargetPicker.SelectedItem as CatalogItem ?? throw new InvalidOperationException("请先在目标库创建或打开目标。");
            var result = chosen.Id == null && attachedDraft != null
                ? await ExecuteVisionJobAsync("test_recognition", new { image_id = scene.ImageId, draft = attachedDraft.Value.Draft }, startImageId, startOrigin, startSceneGen)
                : await ExecuteVisionJobAsync("evaluate_target_conditions", new { image_id = scene.ImageId, target_id = chosen.Id }, startImageId, startOrigin, startSceneGen);
            if (result is not { } res) return;
            if (sceneGeneration != startSceneGen || sceneSlot.Current?.ImageId != startImageId || sceneSlot.Origin != startOrigin) return;
            DrawMatchResult(res, chosen.Id == null);
        }
        catch (Exception ex)
        {
            session.Error(ex);
            if (sceneGeneration == startSceneGen && (startImageId == null || sceneSlot.Current?.ImageId == startImageId))
                ResultSummary.Text = ex.Message;
        }
    }

    private async void RunOcr(object s, RoutedEventArgs e)
    {
        int startSceneGen = sceneGeneration;
        string? startImageId = null;
        (int X, int Y) startOrigin = default;
        try
        {
            var scene = sceneSlot.Current ?? throw new InvalidOperationException("请先获取或导入测试画面。");
            startImageId = scene.ImageId;
            startOrigin = sceneSlot.Origin;
            var model = OcrModelPicker.SelectedItem as CatalogItem ?? throw new InvalidOperationException("未找到可用的 OCR 模型，请先在「设置」中导入。");
            var res = await ExecuteVisionJobAsync("recognize_text", new { image_id = scene.ImageId, model_id = model.Id }, startImageId, startOrigin, startSceneGen);
            if (res is not { } data) return;
            if (sceneGeneration != startSceneGen || sceneSlot.Current?.ImageId != startImageId || sceneSlot.Origin != startOrigin) return;
            var rows = new List<string>();
            var blocks = data.TryGetProperty("blocks", out var legacy) ? legacy : data.GetProperty("matches");
            var texts = new List<string>();
            foreach (var b in blocks.EnumerateArray())
            {
                var text = b.GetProperty("text").GetString() ?? "";
                texts.Add(text);
                double conf = b.GetProperty("confidence").GetDouble();
                string lang = b.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : "";
                rows.Add($"「{text}」 · 置信度 {conf:0.###}" + (lang.Length > 0 ? $" · {lang}" : ""));
                if (b.TryGetProperty("bbox", out var box))
                    rows[^1] += $" · 框 ({box.GetProperty("x")}, {box.GetProperty("y")}) {box.GetProperty("width")}×{box.GetProperty("height")}";
                DrawPolygon(b.GetProperty("polygon"), b.GetProperty("space").GetString() == "screen_physical");
            }
            lastOcrPreview = string.Join("\n", rows);
            lastOcrText = string.Join(" ", texts).Trim();
            lastOcrModelId = model.Id;
            SendOcrToTarget.Visibility = !string.IsNullOrEmpty(lastOcrText) && onPushCondition != null ? Visibility.Visible : Visibility.Collapsed;
            ResultSummary.Text = $"OCR 完成 · 共 {blocks.GetArrayLength()} 段文字" + RecognitionView.Detail(data);
            ResultEntries.ItemsSource = rows;
        }
        catch (Exception ex)
        {
            session.Error(ex);
            if (sceneGeneration == startSceneGen && (startImageId == null || sceneSlot.Current?.ImageId == startImageId))
                ResultSummary.Text = ex.Message;
        }
    }

    private async void ImportTemplatePatch(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (!await patchSlot.ImportLocalAsync(240)) return;
        await patchSlot.CropInteractiveAsync(XamlRoot, 240);
        if (patchSlot.Current is { } p) PatchLabel.Text = $"已选模板样本：{p.Width} × {p.Height} px";
    });

    private async void SelectTemplatePatch(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (!await patchSlot.PickFromScreenAsync(240)) return;
        if (patchSlot.Current is { } p) PatchLabel.Text = $"已选模板样本：{p.Width} × {p.Height} px";
    });

    private async void RunPatchMatch(object s, RoutedEventArgs e)
    {
        int startSceneGen = sceneGeneration;
        string? startImageId = null;
        (int X, int Y) startOrigin = default;
        try
        {
            var scene = sceneSlot.Current ?? throw new InvalidOperationException("请先获取或导入测试画面。");
            startImageId = scene.ImageId;
            startOrigin = sceneSlot.Origin;
            var patch = patchSlot.Current ?? throw new InvalidOperationException("请先导入或框选一张模板样本图。");
            string cmd = AtomicToolPicker.SelectedIndex == 2 ? "match_contour" : "match_template";
            double threshold = Math.Clamp(AtomicThreshold.Value, 0, 1);
            var res = await ExecuteVisionJobAsync(cmd, new { image_id = scene.ImageId, template_image_id = patch.ImageId, threshold }, startImageId, startOrigin, startSceneGen, expectedPatchId: patch.ImageId);
            if (res is not { } data) return;
            if (sceneGeneration != startSceneGen || sceneSlot.Current?.ImageId != startImageId || sceneSlot.Origin != startOrigin || patchSlot.Current?.ImageId != patch.ImageId) return;
            DrawMatchResult(data, isDraft: true, simple: true);
        }
        catch (Exception ex)
        {
            session.Error(ex);
            if (sceneGeneration == startSceneGen && (startImageId == null || sceneSlot.Current?.ImageId == startImageId))
                ResultSummary.Text = ex.Message;
        }
    }

    private object BuildColorParams()
    {
        bool hsv = ColorSpacePicker.SelectedIndex == 1;
        return new Dictionary<string, object>
        {
            ["color_space"] = hsv ? "hsv" : "rgb",
            ["color"] = hsv
                ? new Dictionary<string, int> { ["h"] = Math.Clamp((int)ColorC1.Value, 0, 359), ["s"] = Math.Clamp((int)ColorC2.Value, 0, 100), ["v"] = Math.Clamp((int)ColorC3.Value, 0, 100) }
                : new Dictionary<string, int> { ["r"] = Math.Clamp((int)ColorC1.Value, 0, 255), ["g"] = Math.Clamp((int)ColorC2.Value, 0, 255), ["b"] = Math.Clamp((int)ColorC3.Value, 0, 255) },
            ["tolerance"] = hsv
                ? new Dictionary<string, int> { ["h"] = Math.Clamp((int)TolC1.Value, 0, 180), ["s"] = Math.Clamp((int)TolC2.Value, 0, 100), ["v"] = Math.Clamp((int)TolC3.Value, 0, 100) }
                : new Dictionary<string, int> { ["r"] = Math.Clamp((int)TolC1.Value, 0, 255), ["g"] = Math.Clamp((int)TolC2.Value, 0, 255), ["b"] = Math.Clamp((int)TolC3.Value, 0, 255) },
        };
    }

    private async void RunColorDetect(object s, RoutedEventArgs e)
    {
        int startSceneGen = sceneGeneration;
        string? startImageId = null;
        (int X, int Y) startOrigin = default;
        try
        {
            var scene = sceneSlot.Current ?? throw new InvalidOperationException("请先获取或导入测试画面。");
            startImageId = scene.ImageId;
            startOrigin = sceneSlot.Origin;
            var res = await ExecuteVisionJobAsync("detect_color", new { image_id = scene.ImageId, @params = BuildColorParams() }, startImageId, startOrigin, startSceneGen);
            if (res is not { } data) return;
            if (sceneGeneration != startSceneGen || sceneSlot.Current?.ImageId != startImageId || sceneSlot.Origin != startOrigin) return;
            DrawMatchResult(data, isDraft: true, simple: true);
        }
        catch (Exception ex)
        {
            session.Error(ex);
            if (sceneGeneration == startSceneGen && (startImageId == null || sceneSlot.Current?.ImageId == startImageId))
                ResultSummary.Text = ex.Message;
        }
    }

    private async void PushOcrCondition(object s, RoutedEventArgs e)
    {
        if (onPushCondition == null || runningJob || string.IsNullOrEmpty(lastOcrText) || string.IsNullOrEmpty(lastOcrModelId)) return;
        try { await onPushCondition("ocr", new { text = lastOcrText, model_id = lastOcrModelId, match_mode = "contains", min_confidence = 0.7, case_sensitive = false }, lastOcrPreview); }
        catch (Exception ex) { session.Error(ex); }
    }

    private async void PushColorCondition(object s, RoutedEventArgs e)
    {
        if (onPushCondition == null) return;
        try { await onPushCondition("color", BuildColorParams(), null); }
        catch (Exception ex) { session.Error(ex); }
    }

    private void DrawMatchResult(JsonElement res, bool isDraft, bool simple = false)
    {
        var matches = res.GetProperty("matches");
        int count = matches.GetArrayLength();
        string elapsed = RecognitionView.Detail(res);
        ResultSummary.Text = count == 0 ? $"本次未命中{elapsed}" : $"命中 {count} 处{elapsed}";
        var rows = new List<string>();
        int idx = 1;
        foreach (var match in matches.EnumerateArray())
        {
            var box = match.GetProperty("bbox");
            var center = match.GetProperty("center");
            bool physical = match.GetProperty("space").GetString() == "screen_physical";
            double left = box.GetProperty("x").GetInt32() - (physical ? sceneSlot.Origin.X : 0);
            double top = box.GetProperty("y").GetInt32() - (physical ? sceneSlot.Origin.Y : 0);
            double width = box.GetProperty("width").GetDouble();
            double height = box.GetProperty("height").GetDouble();

            var rect = new Rectangle
            {
                Width = width, Height = height,
                Stroke = new SolidColorBrush(Colors.DeepPink),
                StrokeThickness = Math.Max(2, FrameCanvas.Width / 320),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rect, left);
            Canvas.SetTop(rect, top);
            FrameCanvas.Children.Add(rect);

            double cx = center.GetProperty("x").GetInt32() - (physical ? sceneSlot.Origin.X : 0);
            double cy = center.GetProperty("y").GetInt32() - (physical ? sceneSlot.Origin.Y : 0);
            var dot = new Ellipse
            {
                Width = Math.Max(6, FrameCanvas.Width / 120), Height = Math.Max(6, FrameCanvas.Width / 120),
                Fill = new SolidColorBrush(Colors.DeepSkyBlue), IsHitTestVisible = false
            };
            Canvas.SetLeft(dot, cx - dot.Width / 2);
            Canvas.SetTop(dot, cy - dot.Height / 2);
            FrameCanvas.Children.Add(dot);

            string sampleText = isDraft || !match.TryGetProperty("sample_no", out var sno) || sno.ValueKind != JsonValueKind.Number
                ? $"#{idx}" : $"样本 #{sno.GetInt64()}";
            rows.Add($"{sampleText} · 得分 {match.GetProperty("confidence").GetDouble():0.###} · 框 ({box.GetProperty("x")}, {box.GetProperty("y")}) {box.GetProperty("width")}×{box.GetProperty("height")} · 中心 ({center.GetProperty("x")}, {center.GetProperty("y")})");
            if (!simple && match.TryGetProperty("evidence", out var evidence))
            {
                foreach (var ev in evidence.EnumerateArray())
                {
                    var cid = ev.GetProperty("condition_id").GetString();
                    var skipped = ev.TryGetProperty("skipped", out var sk) && sk.GetBoolean();
                    var matched = ev.GetProperty("matched").ValueKind == JsonValueKind.True;
                    var score = ev.GetProperty("confidence").ValueKind == JsonValueKind.Number ? $" 得分 {ev.GetProperty("confidence").GetDouble():0.###}" : "";
                    var txt = ev.TryGetProperty("text", out var tv) && tv.ValueKind == JsonValueKind.String ? $" 「{tv.GetString()}」" : "";
                    rows.Add($"   └ 条件 {cid}：{(skipped ? "已短路跳过" : matched ? "通过" : "未通过")}{score}{txt}");
                }
            }
            idx++;
        }
        ResultEntries.ItemsSource = rows;
    }

    private void DrawPolygon(JsonElement polygon, bool physical)
    {
        var poly = new Polygon
        {
            Stroke = new SolidColorBrush(Colors.DeepSkyBlue),
            StrokeThickness = Math.Max(2, FrameCanvas.Width / 340),
            IsHitTestVisible = false
        };
        foreach (var pt in polygon.EnumerateArray())
        {
            poly.Points.Add(new Point(
                pt.GetProperty("x").GetInt32() - (physical ? sceneSlot.Origin.X : 0),
                pt.GetProperty("y").GetInt32() - (physical ? sceneSlot.Origin.Y : 0)));
        }
        FrameCanvas.Children.Add(poly);
    }

    internal async Task LeaveAsync()
    {
        jobTicket++;
        var job = activeJob;
        activeJob = null;
        runningJob = cancelRequested = false;
        if (job != null && session.Ready)
        {
            try { await session.Call("cancel_job", new { job_id = job }); }
            catch (Exception ex) { session.Error(ex); }
        }
        await sceneSlot.ReleaseAsync();
        await patchSlot.ReleaseAsync();
        RefreshSceneUi();
        PatchLabel.Text = "尚未选择模板样本";
        UpdateJobControls();
    }

    internal async void EndEngineSession()
    {
        jobTicket++;
        activeJob = null;
        runningJob = false;
        cancelRequested = false;
        UpdateJobControls();
        sceneSlot.ResetLocalOnly();
        patchSlot.ResetLocalOnly();
        RefreshSceneUi();
        PatchLabel.Text = "尚未选择模板样本";
        ResultSummary.Text = "引擎会话已结束";
        ResultEntries.ItemsSource = null;
        await Task.CompletedTask;
    }
}
