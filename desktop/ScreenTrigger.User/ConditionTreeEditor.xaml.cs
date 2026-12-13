using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ScreenTrigger.Contracts;
using ScreenTrigger.User.Import;
using Windows.Globalization.NumberFormatting;

namespace ScreenTrigger.User;

public sealed partial class ConditionTreeEditor : UserControl
{
    private sealed class ExactNumberFormatter : INumberFormatter2, INumberParser
    {
        public string FormatDouble(double value) => double.IsFinite(value) ? value.ToString("G15", CultureInfo.InvariantCulture) : "";
        public string FormatInt(long value) => value.ToString(CultureInfo.InvariantCulture);
        public string FormatUInt(ulong value) => value.ToString(CultureInfo.InvariantCulture);
        public double? ParseDouble(string text) =>
            double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;
        public long? ParseInt(string text) =>
            long.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : null;
        public ulong? ParseUInt(string text) =>
            ulong.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong v) ? v : null;
    }

    private abstract class CNode
    {
        public CBranch? Parent { get; set; }
    }
    private sealed class CBranch : CNode
    {
        public string Op { get; set; } = "all";
        public List<CNode> Children { get; } = [];
    }
    private sealed class CLeaf : CNode
    {
        public string Id { get; set; } = "c1";
        public string Type { get; set; } = "template";
        public JsonObject Params { get; set; } = new() { ["threshold"] = 0.85 };
        public JsonObject? Roi { get; set; }
        public string? Preview { get; init; }
        public string? ValidationError { get; set; }
    }
    private sealed record RowItem(CNode Node, int Depth, string Text);

    private static readonly ExactNumberFormatter TemplateFormatter = new();
    private CBranch root = DefaultTree();
    private string anchorId = "c1";
    private readonly List<RowItem> flattened = [];
    private CNode? selected;
    private bool updatingUi;
    private IReadOnlyList<string> availableOcrModels = [];
    private Func<(ImageRef? Image, ImageSource? Preview)>? sampleProvider;

    internal event Action? Changed;

    public ConditionTreeEditor()
    {
        InitializeComponent();
        TplThreshold.NumberFormatter = TemplateFormatter;
        TplScaleMin.NumberFormatter = TemplateFormatter;
        TplScaleMax.NumberFormatter = TemplateFormatter;
        TplStep.NumberFormatter = TemplateFormatter;
        RefreshAll();
    }

    internal void SetSampleProvider(Func<(ImageRef? Image, ImageSource? Preview)> provider) => sampleProvider = provider;

    internal void SetAvailableOcrModels(IEnumerable<string> modelIds)
    {
        availableOcrModels = modelIds.Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        var current = OcrModel.Text;
        OcrModel.ItemsSource = availableOcrModels;
        if (!string.IsNullOrEmpty(current)) OcrModel.Text = current;
    }

    private static CBranch DefaultTree()
    {
        var branch = new CBranch { Op = "all" };
        branch.Children.Add(new CLeaf { Parent = branch });
        return branch;
    }

    internal void ResetDefault()
    {
        root = DefaultTree();
        anchorId = "c1";
        selected = root.Children[0];
        RefreshAll(notify: false);
    }

    internal void LoadFromTarget(JsonElement target)
    {
        anchorId = target.GetProperty("anchor_condition_id").GetString() ?? "c1";
        LoadConditionElement(target.GetProperty("conditions"), notify: false);
    }

    internal void LoadConditionElement(JsonElement conditions, bool notify = false)
    {
        var parsed = ParseNode(conditions, null);
        if (parsed is CBranch branch) root = branch;
        else
        {
            root = new CBranch { Op = "all" };
            parsed.Parent = root;
            root.Children.Add(parsed);
        }
        var leaves = AllLeaves();
        if (leaves.Count == 0) { root = DefaultTree(); leaves = AllLeaves(); }
        if (!leaves.Any(l => l.Id == anchorId)) anchorId = leaves[0].Id;
        selected = leaves[0];
        RefreshAll(notify);
    }

    internal void AppendLeaf(string type, object paramsObj, string? preview = null)
    {
        var leaves = AllLeaves();
        if (leaves.Count >= 10) throw new InvalidOperationException("每个目标最多支持 10 个条件叶子。");
        string nextId = NextLeafId(leaves);
        var node = JsonNode.Parse(JsonSerializer.Serialize(paramsObj))!.AsObject();
        var leaf = new CLeaf { Id = nextId, Type = type, Params = node, Parent = root, Preview = preview };
        root.Children.Add(leaf);
        selected = leaf;
        RefreshAll();
    }

    internal string AnchorConditionId => anchorId;

    internal void ValidateForSave()
    {
        foreach (var leaf in AllLeaves())
        {
            if (!string.IsNullOrEmpty(leaf.ValidationError))
                throw new InvalidOperationException($"条件 {leaf.Id}：{leaf.ValidationError}");
            if (leaf.Type == "template")
            {
                if (ValidateTemplateParamsObject(leaf.Params) is string tplError)
                    throw new InvalidOperationException($"条件 {leaf.Id}：{tplError}");
            }
            if (leaf.Type != "ocr") continue;
            var text = leaf.Params["text"]?.GetValue<string>();
            if (string.IsNullOrEmpty(text))
                throw new InvalidOperationException($"条件 {leaf.Id}（文字识别）的匹配文字不能为空。");
            var modelId = leaf.Params["model_id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(modelId))
                throw new InvalidOperationException($"条件 {leaf.Id}（文字识别）必须填写 OCR 模型 ID。");
        }
    }

    private static string? ValidateTemplateParamsObject(JsonObject p)
    {
        if (p["threshold"] is not JsonValue tv || !tv.TryGetValue(out double thr) || !double.IsFinite(thr) || thr < 0 || thr > 1)
            return "相似度阈值必须在 0 到 1 之间。";
        if (p.TryGetPropertyValue("scale_range", out var srNode) && srNode != null)
        {
            if (srNode is not JsonArray arr || arr.Count != 2 ||
                arr[0] is not JsonValue v0 || !v0.TryGetValue(out double lo) ||
                arr[1] is not JsonValue v1 || !v1.TryGetValue(out double hi) ||
                !double.IsFinite(lo) || !double.IsFinite(hi))
                return "缩放区间必须包含两个有效数值。";
            if (lo < 0 || lo > 1 || hi < 0 || hi > 1)
                return "缩放区间上下界必须在 0 到 1 之间。";
            if (lo > hi)
                return "最小缩放不能大于最大缩放。";
        }
        if (p.TryGetPropertyValue("step", out var stepNode) && stepNode != null)
        {
            if (stepNode is not JsonValue sv || !sv.TryGetValue(out double st) || !double.IsFinite(st) || st <= 0)
                return "缩放步长必须大于 0。";
        }
        return null;
    }

    internal JsonElement BuildConditionsJson()
    {
        var serialized = SerializeNode(root).ToJsonString();
        using var doc = JsonDocument.Parse(serialized);
        return doc.RootElement.Clone();
    }

    internal JsonElement SnapshotJson() => JsonSerializer.SerializeToElement(new
    {
        anchor = anchorId,
        conditions = BuildConditionsJson(),
        invalid = AllLeaves().Where(l => l.ValidationError != null).Select(l => l.Id)
    });

    private static CNode ParseNode(JsonElement el, CBranch? parent)
    {
        if (el.TryGetProperty("children", out var children))
        {
            var branch = new CBranch { Op = el.GetProperty("op").GetString() ?? "all", Parent = parent };
            foreach (var c in children.EnumerateArray()) branch.Children.Add(ParseNode(c, branch));
            return branch;
        }
        var leaf = new CLeaf
        {
            Parent = parent,
            Id = el.GetProperty("id").GetString() ?? "c1",
            Type = el.GetProperty("type").GetString() ?? "template",
            Params = JsonNode.Parse(el.GetProperty("params").GetRawText())!.AsObject()
        };
        if (el.TryGetProperty("roi", out var roi) && roi.ValueKind == JsonValueKind.Object)
            leaf.Roi = JsonNode.Parse(roi.GetRawText())!.AsObject();
        return leaf;
    }

    private static JsonObject SerializeNode(CNode node)
    {
        if (node is CBranch b)
        {
            var arr = new JsonArray();
            foreach (var child in b.Children) arr.Add(SerializeNode(child));
            return new JsonObject { ["op"] = b.Op, ["children"] = arr };
        }
        var l = (CLeaf)node;
        var obj = new JsonObject
        {
            ["id"] = l.Id,
            ["type"] = l.Type,
            ["params"] = JsonNode.Parse(l.Params.ToJsonString())
        };
        if (l.Roi != null) obj["roi"] = JsonNode.Parse(l.Roi.ToJsonString());
        return obj;
    }

    private List<CLeaf> AllLeaves()
    {
        var list = new List<CLeaf>();
        void Visit(CNode n)
        {
            if (n is CLeaf l) list.Add(l);
            else if (n is CBranch b) foreach (var c in b.Children) Visit(c);
        }
        Visit(root);
        return list;
    }

    private static int BranchDepth(CNode node)
    {
        int d = 0;
        var cur = node.Parent;
        while (cur != null) { d++; cur = cur.Parent; }
        return d + 1;
    }

    private static string NextLeafId(IReadOnlyList<CLeaf> leaves)
    {
        var used = leaves.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        for (int i = 1; i <= 99; i++) if (!used.Contains($"c{i}")) return $"c{i}";
        return "c_" + Guid.NewGuid().ToString("N")[..4];
    }

    private void RefreshAll(bool notify = true, bool repopulateForm = true)
    {
        updatingUi = true;
        try
        {
            flattened.Clear();
            void Collect(CNode n, int depth)
            {
                string indent = new('　', depth);
                if (n is CBranch b)
                {
                    flattened.Add(new(b, depth, $"{indent}▾ {(b.Op == "all" ? "全部满足 (all)" : "任一满足 (any)")}"));
                    foreach (var child in b.Children) Collect(child, depth + 1);
                }
                else if (n is CLeaf l)
                {
                    string mark = l.Id == anchorId ? " [锚点]" : "";
                    string roi = l.Roi != null ? $" [ROI {l.Roi["width"]}×{l.Roi["height"]}]" : "";
                    flattened.Add(new(l, depth, $"{indent}• {l.Id}{mark} · {DescribeLeaf(l)}{roi}"));
                }
            }
            Collect(root, 0);

            int selIndex = flattened.FindIndex(r => ReferenceEquals(r.Node, selected));
            if (selIndex < 0 && flattened.Count > 0) { selIndex = Math.Min(1, flattened.Count - 1); selected = flattened[selIndex].Node; }
            NodesList.ItemsSource = flattened.Select(r => r.Text).ToList();
            NodesList.SelectedIndex = selIndex;

            var leaves = AllLeaves();
            var leafIds = leaves.Select(l => l.Id).ToList();
            AnchorPicker.ItemsSource = leafIds;
            if (!leafIds.Contains(anchorId) && leafIds.Count > 0) anchorId = leafIds[0];
            AnchorPicker.SelectedItem = anchorId;

            if (repopulateForm) PopulateLeafForm();
            else if (selected is CLeaf curLeaf && curLeaf.Type == "template")
            {
                string? tplErr = curLeaf.ValidationError ?? ValidateTemplateParamsObject(curLeaf.Params);
                TemplateError.Text = tplErr ?? "";
                TemplateError.Visibility = string.IsNullOrEmpty(tplErr) ? Visibility.Collapsed : Visibility.Visible;
            }
            UpdateActionButtons();
            RawJsonBox.Text = BuildConditionsJson().GetRawText();
            JsonError.Text = "";
        }
        finally { updatingUi = false; }
        if (notify) Changed?.Invoke();
    }

    private static string DescribeLeaf(CLeaf leaf) => leaf.Type switch
    {
        "template" => $"模板({leaf.Params["threshold"]?.GetValue<double>() ?? 0.85:0.##}" +
            (leaf.Params["allow_scale"]?.GetValue<bool>() == true ? ", 多尺度" : "") + ")",
        "contour" => $"轮廓({leaf.Params["threshold"]?.GetValue<double>() ?? 0.85:0.##})",
        "feature_match" => $"ORB(≥{leaf.Params["min_inliers"]?.GetValue<int>() ?? 8} 点)",
        "ocr" => $"文字「{leaf.Params["text"]?.GetValue<string>() ?? ""}」",
        "color" => $"{leaf.Params["color_space"]?.GetValue<string>()?.ToUpperInvariant() ?? "RGB"} 颜色",
        _ => leaf.Type
    };

    private void UpdateActionButtons()
    {
        ToggleOpButton.IsEnabled = selected is CBranch;
        SetAnchorButton.IsEnabled = selected is CLeaf l && l.Id != anchorId;
        bool canMove = selected?.Parent != null;
        int idx = canMove ? selected!.Parent!.Children.IndexOf(selected) : -1;
        MoveUpButton.IsEnabled = canMove && idx > 0;
        MoveDownButton.IsEnabled = canMove && idx >= 0 && idx + 1 < selected!.Parent!.Children.Count;
        DeleteNodeButton.IsEnabled = selected != null && !ReferenceEquals(selected, root) &&
            (selected is CBranch b ? AllLeaves().Count - CountLeaves(b) >= 1 : AllLeaves().Count > 1);
    }

    private static int CountLeaves(CNode n) => n is CLeaf ? 1 : ((CBranch)n).Children.Sum(CountLeaves);

    private void PopulateLeafForm()
    {
        if (selected is not CLeaf leaf) { LeafFormCard.Visibility = Visibility.Collapsed; return; }
        LeafFormCard.Visibility = Visibility.Visible;
        LeafIdBox.Text = leaf.Id;
        foreach (ComboBoxItem item in LeafTypeBox.Items)
            if ((string)item.Tag == leaf.Type) { LeafTypeBox.SelectedItem = item; break; }

        TemplateForm.Visibility = leaf.Type == "template" ? Visibility.Visible : Visibility.Collapsed;
        ContourForm.Visibility = leaf.Type == "contour" ? Visibility.Visible : Visibility.Collapsed;
        OrbForm.Visibility = leaf.Type == "feature_match" ? Visibility.Visible : Visibility.Collapsed;
        OcrForm.Visibility = leaf.Type == "ocr" ? Visibility.Visible : Visibility.Collapsed;
        ColorForm.Visibility = leaf.Type == "color" ? Visibility.Visible : Visibility.Collapsed;

        switch (leaf.Type)
        {
            case "template":
                TplThreshold.Value = leaf.Params["threshold"]?.GetValue<double>() ?? 0.85;
                bool allowScale = leaf.Params["allow_scale"]?.GetValue<bool>() == true;
                TplAllowScale.IsChecked = allowScale;
                TplScaleFields.Visibility = allowScale ? Visibility.Visible : Visibility.Collapsed;
                var scaleArr = leaf.Params["scale_range"] as JsonArray;
                bool hasRange = scaleArr != null && scaleArr.Count == 2;
                TplCustomRange.IsChecked = hasRange;
                TplScaleMin.IsEnabled = TplScaleMax.IsEnabled = hasRange;
                TplScaleMin.Value = hasRange ? scaleArr![0]!.GetValue<double>() : 0.85;
                TplScaleMax.Value = hasRange ? scaleArr![1]!.GetValue<double>() : 1.0;
                bool hasStep = leaf.Params.TryGetPropertyValue("step", out var stepVal) && stepVal != null;
                TplCustomStep.IsChecked = hasStep;
                TplStep.IsEnabled = hasStep;
                TplStep.Value = hasStep ? stepVal!.GetValue<double>() : 0.01;
                string? tplErr = leaf.ValidationError ?? ValidateTemplateParamsObject(leaf.Params);
                TemplateError.Text = tplErr ?? "";
                TemplateError.Visibility = string.IsNullOrEmpty(tplErr) ? Visibility.Collapsed : Visibility.Visible;
                break;
            case "contour":
                CntThreshold.Value = leaf.Params["threshold"]?.GetValue<double>() ?? 0.85;
                CntMinArea.Value = leaf.Params["min_area"]?.GetValue<int>() ?? 16;
                CntLow.Value = leaf.Params["canny_low"]?.GetValue<int>() ?? 50;
                CntHigh.Value = leaf.Params["canny_high"]?.GetValue<int>() ?? 150;
                break;
            case "feature_match":
                OrbMinInliers.Value = leaf.Params["min_inliers"]?.GetValue<int>() ?? 8;
                OrbMinRatio.Value = leaf.Params["min_inlier_ratio"]?.GetValue<double>() ?? 0.45;
                OrbMaxError.Value = leaf.Params["max_reprojection_error"]?.GetValue<double>() ?? 3.0;
                break;
            case "ocr":
                OcrPreview.Text = leaf.Preview ?? "";
                OcrPreview.Visibility = leaf.Preview == null ? Visibility.Collapsed : Visibility.Visible;
                OcrText.Text = leaf.Params["text"]?.GetValue<string>() ?? "";
                OcrModel.Text = leaf.Params["model_id"]?.GetValue<string>() ?? "";
                var mode = leaf.Params["match_mode"]?.GetValue<string>() ?? "exact";
                foreach (ComboBoxItem item in OcrMode.Items) if ((string)item.Tag == mode) { OcrMode.SelectedItem = item; break; }
                OcrMinConf.Value = leaf.Params["min_confidence"]?.GetValue<double>() ?? 0.7;
                OcrFuzzy.Value = leaf.Params["fuzzy_threshold"]?.GetValue<double>() ?? 0.8;
                OcrCaseSensitive.IsChecked = leaf.Params["case_sensitive"]?.GetValue<bool>() ?? true;
                break;
            case "color":
                bool hsv = leaf.Params["color_space"]?.GetValue<string>() == "hsv";
                ClrSpace.SelectedIndex = hsv ? 1 : 0;
                UpdateColorHeaders(hsv);
                var c = leaf.Params["color"] as JsonObject;
                var tol = leaf.Params["tolerance"] as JsonObject;
                if (hsv)
                {
                    ClrC1.Value = c?["h"]?.GetValue<int>() ?? 0; ClrC2.Value = c?["s"]?.GetValue<int>() ?? 100; ClrC3.Value = c?["v"]?.GetValue<int>() ?? 100;
                    ClrTol1.Value = tol?["h"]?.GetValue<int>() ?? 10; ClrTol2.Value = tol?["s"]?.GetValue<int>() ?? 20; ClrTol3.Value = tol?["v"]?.GetValue<int>() ?? 20;
                }
                else
                {
                    ClrC1.Value = c?["r"]?.GetValue<int>() ?? 255; ClrC2.Value = c?["g"]?.GetValue<int>() ?? 0; ClrC3.Value = c?["b"]?.GetValue<int>() ?? 0;
                    ClrTol1.Value = tol?["r"]?.GetValue<int>() ?? 15; ClrTol2.Value = tol?["g"]?.GetValue<int>() ?? 15; ClrTol3.Value = tol?["b"]?.GetValue<int>() ?? 15;
                }
                ClrMinPixels.Value = leaf.Params["min_pixel_count"]?.GetValue<int>() ?? 1;
                ClrMinPct.Value = leaf.Params["min_percentage"]?.GetValue<double>() ?? 0;
                break;
        }

        bool hasRoi = leaf.Roi != null;
        EnableRoiBox.IsChecked = hasRoi;
        PickRoiButton.Visibility = RoiFields.Visibility = hasRoi ? Visibility.Visible : Visibility.Collapsed;
        PickRoiButton.IsEnabled = sampleProvider?.Invoke().Image != null && sampleProvider?.Invoke().Preview != null;
        RoiX.Value = leaf.Roi?["x"]?.GetValue<int>() ?? 0;
        RoiY.Value = leaf.Roi?["y"]?.GetValue<int>() ?? 0;
        RoiW.Value = leaf.Roi?["width"]?.GetValue<int>() ?? 20;
        RoiH.Value = leaf.Roi?["height"]?.GetValue<int>() ?? 20;
    }

    private void UpdateColorHeaders(bool hsv)
    {
        ClrC1.Maximum = hsv ? 359 : 255; ClrC2.Maximum = hsv ? 100 : 255; ClrC3.Maximum = hsv ? 100 : 255;
        ClrTol1.Maximum = hsv ? 180 : 255; ClrTol2.Maximum = hsv ? 100 : 255; ClrTol3.Maximum = hsv ? 100 : 255;
        ClrC1.Header = hsv ? "H (0–359)" : "R (0–255)";
        ClrC2.Header = hsv ? "S (0–100)" : "G (0–255)";
        ClrC3.Header = hsv ? "V (0–100)" : "B (0–255)";
    }

    private void CommitLeafFromForm(bool repopulateForm = true)
    {
        if (updatingUi || selected is not CLeaf leaf) return;
        var newId = LeafIdBox.Text.Trim();
        if (newId.Length > 0 && newId != leaf.Id && !AllLeaves().Any(l => l.Id == newId))
        {
            if (anchorId == leaf.Id) anchorId = newId;
            leaf.Id = newId;
        }
        leaf.ValidationError = null;
        leaf.Params = leaf.Type switch
        {
            "template" => BuildTemplateParams(leaf),
            "contour" => BuildContourParams(),
            "feature_match" => new JsonObject
            {
                ["min_inliers"] = Math.Clamp((int)OrbMinInliers.Value, 4, 1500),
                ["min_inlier_ratio"] = Math.Clamp(OrbMinRatio.Value, 0, 1),
                ["max_reprojection_error"] = Math.Clamp(OrbMaxError.Value, 0.1, 20)
            },
            "ocr" => new JsonObject
            {
                ["text"] = OcrText.Text,
                ["model_id"] = OcrModel.Text.Trim(),
                ["match_mode"] = (OcrMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "exact",
                ["min_confidence"] = Math.Clamp(OcrMinConf.Value, 0, 1),
                ["fuzzy_threshold"] = Math.Clamp(OcrFuzzy.Value, 0, 1),
                ["case_sensitive"] = OcrCaseSensitive.IsChecked == true
            },
            "color" => BuildColorParams(),
            _ => leaf.Params
        };
        leaf.Roi = EnableRoiBox.IsChecked == true
            ? new JsonObject
            {
                ["x"] = (int)RoiX.Value, ["y"] = (int)RoiY.Value,
                ["width"] = Math.Max(1, (int)RoiW.Value), ["height"] = Math.Max(1, (int)RoiH.Value)
            }
            : null;
        RefreshAll(repopulateForm: repopulateForm);
    }

    private JsonObject BuildTemplateParams(CLeaf leaf)
    {
        double thr = TplThreshold.Value;
        var p = new JsonObject();
        if (!double.IsFinite(thr) || thr < 0 || thr > 1)
        {
            leaf.ValidationError = "相似度阈值必须在 0 到 1 之间。";
            p["threshold"] = leaf.Params["threshold"] is { } prevThr ? JsonNode.Parse(prevThr.ToJsonString()) : 0.85;
        }
        else if (leaf.Params["threshold"] is JsonValue pt && pt.TryGetValue(out double ptVal) && ptVal == thr)
        {
            p["threshold"] = JsonNode.Parse(pt.ToJsonString());
        }
        else
        {
            p["threshold"] = thr;
        }

        if (TplAllowScale.IsChecked == true)
            p["allow_scale"] = true;
        else if (leaf.Params.ContainsKey("allow_scale"))
            p["allow_scale"] = false;

        // Preserve scale_range and step independently of allow_scale (backend allows allow_scale=false with saved range/step).
        if (TplCustomRange.IsChecked == true)
        {
            double lo = TplScaleMin.Value, hi = TplScaleMax.Value;
            if (!double.IsFinite(lo) || !double.IsFinite(hi))
            {
                leaf.ValidationError ??= "缩放区间上下界必须为 0 到 1 之间的有效数值。";
                if (leaf.Params["scale_range"] is JsonArray prev && prev.Count == 2)
                    p["scale_range"] = JsonNode.Parse(prev.ToJsonString());
            }
            else
            {
                if (leaf.Params["scale_range"] is JsonArray prevArr && prevArr.Count == 2 &&
                    prevArr[0] is JsonValue v0 && v0.TryGetValue(out double p0) && p0 == lo &&
                    prevArr[1] is JsonValue v1 && v1.TryGetValue(out double p1) && p1 == hi)
                {
                    p["scale_range"] = JsonNode.Parse(prevArr.ToJsonString());
                }
                else
                {
                    p["scale_range"] = new JsonArray(lo, hi);
                }
                if (lo < 0 || lo > 1 || hi < 0 || hi > 1)
                    leaf.ValidationError ??= "缩放区间上下界必须在 0 到 1 之间。";
                else if (lo > hi)
                    leaf.ValidationError ??= "最小缩放不能大于最大缩放。";
            }
        }
        if (TplCustomStep.IsChecked == true)
        {
            double step = TplStep.Value;
            if (!double.IsFinite(step))
            {
                leaf.ValidationError ??= "缩放步长必须为大于 0 的有效数值。";
                if (leaf.Params["step"] != null)
                    p["step"] = JsonNode.Parse(leaf.Params["step"]!.ToJsonString());
            }
            else
            {
                if (leaf.Params["step"] is JsonValue prevStep && prevStep.TryGetValue(out double ps) && ps == step)
                    p["step"] = JsonNode.Parse(prevStep.ToJsonString());
                else
                    p["step"] = step;
                if (step <= 0) leaf.ValidationError ??= "缩放步长必须大于 0。";
            }
        }
        return p;
    }

    private JsonObject BuildContourParams()
    {
        int low = Math.Clamp((int)CntLow.Value, 0, 254);
        int high = Math.Clamp((int)CntHigh.Value, low + 1, 255);
        return new JsonObject
        {
            ["threshold"] = Math.Clamp(CntThreshold.Value, 0, 1),
            ["min_area"] = Math.Max(1, (int)CntMinArea.Value),
            ["canny_low"] = low,
            ["canny_high"] = high
        };
    }

    private JsonObject BuildColorParams()
    {
        bool hsv = ClrSpace.SelectedIndex == 1;
        return new JsonObject
        {
            ["color_space"] = hsv ? "hsv" : "rgb",
            ["color"] = hsv
                ? new JsonObject { ["h"] = Math.Clamp((int)ClrC1.Value, 0, 359), ["s"] = Math.Clamp((int)ClrC2.Value, 0, 100), ["v"] = Math.Clamp((int)ClrC3.Value, 0, 100) }
                : new JsonObject { ["r"] = Math.Clamp((int)ClrC1.Value, 0, 255), ["g"] = Math.Clamp((int)ClrC2.Value, 0, 255), ["b"] = Math.Clamp((int)ClrC3.Value, 0, 255) },
            ["tolerance"] = hsv
                ? new JsonObject { ["h"] = Math.Clamp((int)ClrTol1.Value, 0, 180), ["s"] = Math.Clamp((int)ClrTol2.Value, 0, 100), ["v"] = Math.Clamp((int)ClrTol3.Value, 0, 100) }
                : new JsonObject { ["r"] = Math.Clamp((int)ClrTol1.Value, 0, 255), ["g"] = Math.Clamp((int)ClrTol2.Value, 0, 255), ["b"] = Math.Clamp((int)ClrTol3.Value, 0, 255) },
            ["min_pixel_count"] = Math.Max(1, (int)ClrMinPixels.Value),
            ["min_percentage"] = Math.Clamp(ClrMinPct.Value, 0, 100)
        };
    }

    private JsonObject DefaultParamsFor(string type) => type switch
    {
        "contour" => new JsonObject { ["threshold"] = 0.85, ["min_area"] = 16, ["canny_low"] = 50, ["canny_high"] = 150 },
        "feature_match" => new JsonObject { ["min_inliers"] = 8, ["min_inlier_ratio"] = 0.45, ["max_reprojection_error"] = 3.0 },
        "ocr" => new JsonObject
        {
            ["text"] = "",
            ["model_id"] = availableOcrModels.FirstOrDefault() ?? "PP-OCRv6_medium_rec",
            ["match_mode"] = "exact",
            ["min_confidence"] = 0.7,
            ["case_sensitive"] = true,
            ["fuzzy_threshold"] = 0.8
        },
        "color" => new JsonObject
        {
            ["color_space"] = "rgb",
            ["color"] = new JsonObject { ["r"] = 255, ["g"] = 0, ["b"] = 0 },
            ["tolerance"] = new JsonObject { ["r"] = 15, ["g"] = 15, ["b"] = 15 },
            ["min_pixel_count"] = 1,
            ["min_percentage"] = 0
        },
        _ => new JsonObject { ["threshold"] = 0.85 }
    };

    private void NodeSelected(object s, SelectionChangedEventArgs e)
    {
        if (updatingUi) return;
        updatingUi = true;
        try
        {
            selected = NodesList.SelectedIndex >= 0 && NodesList.SelectedIndex < flattened.Count ? flattened[NodesList.SelectedIndex].Node : null;
            PopulateLeafForm();
            UpdateActionButtons();
        }
        finally { updatingUi = false; }
    }

    private void AnchorChanged(object s, SelectionChangedEventArgs e)
    {
        if (updatingUi || AnchorPicker.SelectedItem is not string id) return;
        anchorId = id;
        RefreshAll();
    }

    private void AddLeafClicked(object s, RoutedEventArgs e)
    {
        if (AllLeaves().Count >= 10) { JsonError.Text = "最多支持 10 个条件叶子。"; return; }
        string type = (string)((MenuFlyoutItem)s).Tag;
        var parent = selected as CBranch ?? selected?.Parent ?? root;
        var leaf = new CLeaf { Id = NextLeafId(AllLeaves()), Type = type, Params = DefaultParamsFor(type), Parent = parent };
        parent.Children.Add(leaf);
        selected = leaf;
        RefreshAll();
    }

    private void AddBranchClicked(object s, RoutedEventArgs e)
    {
        if (AllLeaves().Count >= 10) { JsonError.Text = "已达 10 个条件上限。"; return; }
        var parent = selected as CBranch ?? selected?.Parent ?? root;
        if (BranchDepth(parent) >= 4) { JsonError.Text = "条件树嵌套最多 4 层。"; return; }
        var branch = new CBranch { Op = parent.Op == "all" ? "any" : "all", Parent = parent };
        var leaf = new CLeaf { Id = NextLeafId(AllLeaves()), Type = "template", Params = DefaultParamsFor("template"), Parent = branch };
        branch.Children.Add(leaf);
        parent.Children.Add(branch);
        selected = leaf;
        RefreshAll();
    }

    private void ToggleBranchOp(object s, RoutedEventArgs e)
    {
        if (selected is not CBranch b) return;
        b.Op = b.Op == "all" ? "any" : "all";
        RefreshAll();
    }

    private void SetAsAnchor(object s, RoutedEventArgs e)
    {
        if (selected is not CLeaf l) return;
        anchorId = l.Id;
        RefreshAll();
    }

    private void MoveNodeUp(object s, RoutedEventArgs e) => SwapNode(-1);
    private void MoveNodeDown(object s, RoutedEventArgs e) => SwapNode(1);
    private void SwapNode(int delta)
    {
        if (selected?.Parent is not { } parent) return;
        int idx = parent.Children.IndexOf(selected);
        int next = idx + delta;
        if (idx < 0 || next < 0 || next >= parent.Children.Count) return;
        (parent.Children[idx], parent.Children[next]) = (parent.Children[next], parent.Children[idx]);
        RefreshAll();
    }

    private void DeleteNode(object s, RoutedEventArgs e)
    {
        if (selected?.Parent is not { } parent) return;
        parent.Children.Remove(selected);
        while (parent.Children.Count == 0 && parent.Parent != null)
        {
            var upper = parent.Parent;
            upper.Children.Remove(parent);
            parent = upper;
        }
        var leaves = AllLeaves();
        if (!leaves.Any(l => l.Id == anchorId) && leaves.Count > 0) anchorId = leaves[0].Id;
        selected = leaves.FirstOrDefault();
        RefreshAll();
    }

    private void LeafCommonChanged(object s, TextChangedEventArgs e)
    {
        // TextChanged can arrive after PopulateLeafForm has left its updatingUi guard.
        if (selected is CLeaf leaf && LeafIdBox.Text != leaf.Id) CommitLeafFromForm();
    }
    private void LeafTypeChanged(object s, SelectionChangedEventArgs e)
    {
        if (updatingUi || selected is not CLeaf leaf || LeafTypeBox.SelectedItem is not ComboBoxItem item) return;
        string nextType = (string)item.Tag;
        if (nextType == leaf.Type) return;
        leaf.Type = nextType;
        leaf.Params = DefaultParamsFor(nextType);
        RefreshAll();
    }
    private void ParamChanged(NumberBox s, NumberBoxValueChangedEventArgs e) => CommitLeafFromForm(repopulateForm: false);
    private void TemplateScaleToggled(object s, RoutedEventArgs e) => CommitLeafFromForm();
    private void TemplateCustomRangeToggled(object s, RoutedEventArgs e) => CommitLeafFromForm();
    private void TemplateCustomStepToggled(object s, RoutedEventArgs e) => CommitLeafFromForm();
    private void OcrTextChanged(object s, TextChangedEventArgs e)
    {
        if (selected is CLeaf { Type: "ocr" } leaf && OcrText.Text != (leaf.Params["text"]?.GetValue<string>() ?? ""))
            CommitLeafFromForm();
    }
    private void OcrComboChanged(object s, SelectionChangedEventArgs e) => CommitLeafFromForm();
    private void OcrModelSubmitted(ComboBox s, ComboBoxTextSubmittedEventArgs args) => CommitLeafFromForm();
    private void CheckParamClicked(object s, RoutedEventArgs e) => CommitLeafFromForm();
    private void ColorSpaceChanged(object s, SelectionChangedEventArgs e)
    {
        if (updatingUi || selected is not CLeaf leaf) return;
        bool hsv = ClrSpace.SelectedIndex == 1;
        UpdateColorHeaders(hsv);
        ClrC1.Value = hsv ? 0 : 255; ClrC2.Value = hsv ? 100 : 0; ClrC3.Value = hsv ? 100 : 0;
        ClrTol1.Value = hsv ? 10 : 15; ClrTol2.Value = hsv ? 20 : 15; ClrTol3.Value = hsv ? 20 : 15;
        CommitLeafFromForm();
    }
    private void RoiToggled(object s, RoutedEventArgs e) => CommitLeafFromForm();

    private async void PickRoiFromSample(object s, RoutedEventArgs e)
    {
        if (sampleProvider?.Invoke() is not { Image: { } img, Preview: { } bmp }) return;
        var dlg = new CropDialog(XamlRoot, img, bmp) { Title = "选择条件局部 ROI（相对于目标图）", PrimaryButtonText = "应用局部 ROI" };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || selected is not CLeaf leaf) return;
        leaf.Roi = new JsonObject
        {
            ["x"] = dlg.X, ["y"] = dlg.Y, ["width"] = Math.Max(1, dlg.WidthPixels), ["height"] = Math.Max(1, dlg.HeightPixels)
        };
        RefreshAll();
    }

    private void ApplyRawJson(object s, RoutedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(RawJsonBox.Text);
            LoadConditionElement(doc.RootElement.Clone(), notify: true);
        }
        catch (Exception ex) { JsonError.Text = $"JSON 无效：{ex.Message}"; }
    }

    internal void FocusPrimaryInput()
    {
        if (LeafFormCard.Visibility == Visibility.Visible) LeafIdBox.Focus(FocusState.Programmatic);
        else NodesList.Focus(FocusState.Programmatic);
    }
}
