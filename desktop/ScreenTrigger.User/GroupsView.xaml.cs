using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using ScreenTrigger.User.Import;

namespace ScreenTrigger.User;

public sealed partial class GroupsView : UserControl
{
    private readonly UserSession session;
    private readonly SessionImageSlot imageSlot;
    private readonly Action<string, Dictionary<string, object?>> openDraftInLab;
    private readonly Action<string> openSavedTargetInLab;
    private List<CatalogItem> groups = [];
    private CatalogItem? editing, activeGroup;
    private string? originalGroup;
    private string originalName = "", originalStorageMode = "original";
    private JsonElement originalConditionsSnapshot;
    private bool fillingFilters;
    private readonly Dictionary<string, TreeViewNode> groupNodes = [], targetNodes = [];
    private const string Ungrouped = "";

    internal GroupsView(
        UserSession session,
        WorkspaceSurface surface,
        Action<string, Dictionary<string, object?>> openDraftInLab,
        Action<string> openSavedTargetInLab)
    {
        InitializeComponent();
        this.session = session;
        this.openDraftInLab = openDraftInLab;
        this.openSavedTargetInLab = openSavedTargetInLab;
        imageSlot = new(session, surface);
        ConditionsEditor.SetSampleProvider(() => (imageSlot.Current, Preview.Source));
        ConditionsEditor.ResetDefault();
        originalConditionsSnapshot = ConditionsEditor.SnapshotJson();
    }

    internal async Task Reload()
    {
        var items = (await session.Call("list_groups", new { })).GetProperty("groups");
        groups = [new(null, "未分组"), .. items.EnumerateArray().Select(g => new CatalogItem(g.GetProperty("id").GetString(),
            g.GetProperty("name").GetString()!, g))];

        var filterChoices = new List<CatalogItem> { new("*", "全部分组"), new(Ungrouped, "未分组") };
        filterChoices.AddRange(groups.Where(g => g.Id != null));
        var currentFilterId = (FilterGroupBox.SelectedItem as CatalogItem)?.Id ?? "*";
        fillingFilters = true;
        try
        {
            FilterGroupBox.ItemsSource = filterChoices;
            FilterGroupBox.SelectedItem = filterChoices.FirstOrDefault(f => f.Id == currentFilterId) ?? filterChoices[0];
        }
        finally { fillingFilters = false; }

        await ReloadOcrModelsAsync();
        await RebuildTreeAsync();

        var groupId = (TargetGroup.SelectedItem as CatalogItem)?.Id;
        TargetGroup.ItemsSource = groups;
        TargetGroup.SelectedItem = Group(groupId);
        SetActiveGroup(activeGroup?.Id);
        LibraryTree.SelectedNode = editing?.Id is string id && targetNodes.TryGetValue(id, out var tnode)
            ? tnode : groupNodes.GetValueOrDefault(activeGroup?.Id ?? Ungrouped);
    }

    private async Task ReloadOcrModelsAsync()
    {
        try
        {
            var models = (await session.Call("list_ocr_models", new { })).GetProperty("pipelines");
            var names = models.EnumerateArray().Select(m => m.GetProperty("model_id").GetString()!).ToList();
            ConditionsEditor.SetAvailableOcrModels(names);
        }
        catch { /* Fallback to editable default in ConditionTreeEditor. */ }
    }

    private async Task RebuildTreeAsync()
    {
        var query = QueryBox.Text.Trim();
        var filterGroupId = (FilterGroupBox.SelectedItem as CatalogItem)?.Id ?? "*";
        List<JsonElement> targets = [];
        int offset = 0;
        while (true)
        {
            var req = new Dictionary<string, object?> { ["offset"] = offset, ["limit"] = 100 };
            if (!string.IsNullOrEmpty(query)) req["query"] = query;
            if (filterGroupId != "*") req["group_id"] = filterGroupId == Ungrouped ? null : filterGroupId;
            var page = await session.Call("list_targets", req);
            var batch = page.GetProperty("items");
            targets.AddRange(batch.EnumerateArray());
            if (batch.GetArrayLength() == 0 || targets.Count >= page.GetProperty("total").GetInt32()) break;
            offset += batch.GetArrayLength();
        }

        var collapsed = groupNodes.Where(p => !p.Value.IsExpanded).Select(p => p.Key).ToHashSet();
        LibraryTree.RootNodes.Clear(); groupNodes.Clear(); targetNodes.Clear();
        bool filtered = !string.IsNullOrEmpty(query) || filterGroupId != "*";
        var matchedGroupKeys = filtered ? targets.Select(t => t.GetProperty("group_id").GetString() ?? Ungrouped).ToHashSet() : null;

        foreach (var g in groups)
            groupNodes[g.Id ?? Ungrouped] = new TreeViewNode { Content = g.Label, IsExpanded = filtered || !collapsed.Contains(g.Id ?? Ungrouped) };

        foreach (var g in groups)
        {
            var key = g.Id ?? Ungrouped;
            if (filtered && !matchedGroupKeys!.Contains(key) && key != filterGroupId) continue;
            var node = groupNodes[key];
            string? parent = g.Id == null ? null : g.Document.GetProperty("parent_group_id").GetString();
            if (parent != null && groupNodes.TryGetValue(parent, out var upper) && (!filtered || matchedGroupKeys!.Contains(parent) || parent == filterGroupId))
                upper.Children.Add(node);
            else LibraryTree.RootNodes.Add(node);
        }

        foreach (var t in targets)
        {
            var node = new TreeViewNode { Content = $"#{t.GetProperty("sample_no")}　{t.GetProperty("name")}" };
            targetNodes[t.GetProperty("id").GetString()!] = node;
            var gKey = t.GetProperty("group_id").GetString() ?? Ungrouped;
            if (!groupNodes.TryGetValue(gKey, out var owner))
            {
                owner = new TreeViewNode { Content = gKey, IsExpanded = true };
                LibraryTree.RootNodes.Add(owner);
            }
            owner.Children.Add(node);
        }
    }

    private void FilterChanged(object s, TextChangedEventArgs e)
    {
        if (session.Ready && !fillingFilters) _ = session.Run(RebuildTreeAsync);
    }

    private void FilterSelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (session.Ready && !fillingFilters) _ = session.Run(RebuildTreeAsync);
    }

    private CatalogItem Group(string? id) => groups.Find(g => g.Id == id) ?? groups[0];
    private void SetActiveGroup(string? id)
    {
        activeGroup = Group(id);
        RenameButton.IsEnabled = DeleteButton.IsEnabled = activeGroup.Id != null;
    }

    private async void OpenNode(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        var node = args.InvokedItem as TreeViewNode ?? sender.SelectedNode;
        if (node == null) return;
        string? group = groupNodes.FirstOrDefault(p => p.Value == node).Key;
        string? target = targetNodes.FirstOrDefault(p => p.Value == node).Key;
        if (group == null && target == null) return;
        await session.Run(async () =>
        {
            if (!await Leave())
            {
                LibraryTree.SelectedNode = editing?.Id is string id ? targetNodes.GetValueOrDefault(id) : groupNodes[activeGroup?.Id ?? Ungrouped];
                return;
            }
            if (target != null) await OpenTarget(target);
            else { SetActiveGroup(group == Ungrouped ? null : group); await ResetDraft(activeGroup?.Id); }
        });
    }

    private string SelectedStorageMode => (StorageModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "original";

    private void SetDraft(CatalogItem? target, string? group)
    {
        editing = target;
        TargetTitle.Text = target == null ? "新建目标" : "编辑目标";
        NewTargetButton.Visibility = DeleteTargetButton.Visibility = target == null ? Visibility.Collapsed : Visibility.Visible;
        TargetName.Text = originalName = target?.Label ?? "";
        originalGroup = group;
        TargetGroup.SelectedItem = Group(group);
        originalStorageMode = target != null
            ? target.Document.GetProperty("image").GetProperty("storage_mode").GetString() ?? "original"
            : "original";
        StorageModeBox.SelectedIndex = originalStorageMode == "png_lossless" ? 1 : 0;
        if (target != null) ConditionsEditor.LoadFromTarget(target.Document);
        else ConditionsEditor.ResetDefault();
        originalConditionsSnapshot = ConditionsEditor.SnapshotJson();
        UpdateImageButtons();
    }

    private async Task ResetDraft(string? group)
    {
        await imageSlot.ReleaseAsync();
        SetDraft(null, group);
        Preview.Source = null; PreviewHint.Visibility = Visibility.Visible; Details.Text = "";
        UpdateImageButtons();
    }

    private async Task OpenTarget(string id)
    {
        var result = await session.Call("get_target", new { target_id = id, preview_max_edge = 480 });
        var t = result.GetProperty("target");
        var bitmap = await ImagePicker.DecodePreviewAsync(result.GetProperty("preview").GetProperty("base64").GetString()!);
        await imageSlot.ReleaseAsync();
        SetActiveGroup(t.GetProperty("group_id").GetString());
        SetDraft(new(id, t.GetProperty("name").GetString()!, t), activeGroup?.Id);
        ShowPreview(bitmap, t.GetProperty("image"));
        LibraryTree.SelectedNode = targetNodes.GetValueOrDefault(id);
    }

    private void ShowPreview(BitmapImage? bitmap, int width, int height)
    {
        Preview.Source = bitmap;
        PreviewHint.Visibility = bitmap == null ? Visibility.Visible : Visibility.Collapsed;
        Details.Text = $"{width} × {height} px";
        UpdateImageButtons();
    }

    private void ShowPreview(BitmapImage bitmap, JsonElement image) =>
        ShowPreview(bitmap, image.GetProperty("width").GetInt32(), image.GetProperty("height").GetInt32());

    private void UpdateImageButtons()
    {
        if (CropButton == null) return;
        CropButton.IsEnabled = imageSlot.CanCrop;
        RestoreOriginalButton.Visibility = imageSlot.CanRestoreOriginal ? Visibility.Visible : Visibility.Collapsed;
        if (StorageModeBox != null) StorageModeBox.IsEnabled = editing == null || imageSlot.Current != null;
    }

    private async void SelectImage(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (await imageSlot.PickFromScreenAsync(480) && imageSlot.Current is { } img)
            ShowPreview(imageSlot.Preview!, img.Width, img.Height);
    });

    private async void ImportImage(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (await imageSlot.ImportLocalAsync(480) && imageSlot.Current is { } img)
            ShowPreview(imageSlot.Preview!, img.Width, img.Height);
    });

    private async void CropImage(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (await imageSlot.CropInteractiveAsync(XamlRoot, 480) && imageSlot.Current is { } img)
            ShowPreview(imageSlot.Preview!, img.Width, img.Height);
    });

    private async void RestoreOriginal(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (await imageSlot.RestoreOriginalAsync(480) && imageSlot.Current is { } img)
            ShowPreview(imageSlot.Preview!, img.Width, img.Height);
    });

    private Dictionary<string, object?> BuildDraftFields(bool requireImage)
    {
        string name = TargetName.Text.Trim();
        if (name.Length == 0) throw new InvalidOperationException("请填写目标名称。");
        if (requireImage && imageSlot.Current == null) throw new InvalidOperationException("请先框选屏幕或导入图片。");
        ConditionsEditor.ValidateForSave();
        var fields = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["group_id"] = (TargetGroup.SelectedItem as CatalogItem)?.Id,
            ["anchor_condition_id"] = ConditionsEditor.AnchorConditionId,
            ["conditions"] = ConditionsEditor.BuildConditionsJson()
        };
        if (imageSlot.Current is { } img)
        {
            fields["image_id"] = img.ImageId;
            fields["storage_mode"] = SelectedStorageMode;
        }
        return fields;
    }

    private async Task SaveDraft()
    {
        var fields = BuildDraftFields(requireImage: editing == null);
        JsonElement saved = editing == null
            ? await session.Call("create_target", new { draft = fields })
            : await session.Call("update_target", new { target_id = editing.Id, expected_revision = editing.Revision, patch = fields });
        var doc = saved.GetProperty("target");
        var id = doc.GetProperty("id").GetString()!;
        SetDraft(new(id, TargetName.Text.Trim(), doc), doc.GetProperty("group_id").GetString());
        SetActiveGroup(originalGroup);
        await imageSlot.ReleaseAsync();
        await Reload();
        Details.Text = $"已保存目标 #{doc.GetProperty("sample_no")}　·　{doc.GetProperty("image").GetProperty("width")} × {doc.GetProperty("image").GetProperty("height")} px";
        session.Log($"已保存目标「{TargetName.Text.Trim()}」");
    }

    private async void Save(object s, RoutedEventArgs e) => await session.Run(SaveDraft);

    private bool HasUnsavedChanges()
    {
        bool storageChanged = imageSlot.Current != null && SelectedStorageMode != originalStorageMode;
        return imageSlot.Current != null || storageChanged ||
            originalName != TargetName.Text ||
            originalGroup != (TargetGroup.SelectedItem as CatalogItem)?.Id ||
            !JsonElement.DeepEquals(originalConditionsSnapshot, ConditionsEditor.SnapshotJson());
    }

    private async void TestTarget(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        ConditionsEditor.ValidateForSave();
        if (imageSlot.Current is { } img)
        {
            string name = string.IsNullOrWhiteSpace(TargetName.Text) ? (editing?.Label ?? "目标草稿") : TargetName.Text.Trim();
            var payload = new Dictionary<string, object?>
            {
                ["name"] = name,
                ["group_id"] = (TargetGroup.SelectedItem as CatalogItem)?.Id,
                ["image_id"] = img.ImageId,
                ["anchor_condition_id"] = ConditionsEditor.AnchorConditionId,
                ["conditions"] = ConditionsEditor.BuildConditionsJson(),
                ["storage_mode"] = SelectedStorageMode
            };
            openDraftInLab(name, payload);
            return;
        }
        if (editing != null)
        {
            if (HasUnsavedChanges())
            {
                var dlg = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "先保存修改再测试？",
                    Content = "已保存目标仅修改了属性或条件树；保存后即可在识别测试页中直接运行评估。",
                    PrimaryButtonText = "保存并测试",
                    CloseButtonText = "取消"
                };
                if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
                await SaveDraft();
            }
            openSavedTargetInLab(editing.Id!);
            return;
        }
        throw new InvalidOperationException("请先框选屏幕、导入图片或打开一个已保存的目标。");
    });

    internal Task ApplyExternalConditionAsync(string type, object paramsObj, string? preview)
    {
        ConditionsEditor.AppendLeaf(type, paramsObj, preview);
        RestoreFocus(toConditions: true);
        return Task.CompletedTask;
    }

    internal void RestoreFocus(bool toConditions = false)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!IsLoaded) return;
            if (toConditions) ConditionsEditor.FocusPrimaryInput();
            else TargetName.Focus(FocusState.Programmatic);
        });
    }

    private async void NewTarget(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (await Leave())
        {
            await ResetDraft(activeGroup?.Id);
            LibraryTree.SelectedNode = groupNodes.GetValueOrDefault(activeGroup?.Id ?? Ungrouped);
        }
    });

    private async void DeleteTarget(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (editing == null) return;
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"删除目标「{editing.Label}」？",
            Content = "如果该目标被正在运行的脚本或监控引用，将无法删除。",
            PrimaryButtonText = "删除", CloseButtonText = "取消"
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await session.Call("delete_target", new { target_id = editing.Id, expected_revision = editing.Revision });
        session.Log($"已删除目标「{editing.Label}」");
        await ResetDraft(activeGroup?.Id);
        await Reload();
    });

    internal async Task<bool> Leave()
    {
        if (!HasUnsavedChanges()) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "保存目标的修改？", PrimaryButtonText = "保存",
            SecondaryButtonText = "放弃修改", CloseButtonText = "继续编辑"
        };
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.None) { RestoreFocus(); return false; }
        if (choice == ContentDialogResult.Primary) await SaveDraft(); else await ResetDraft(activeGroup?.Id);
        return true;
    }

    private bool IsDescendantOrSelf(CatalogItem candidate, string groupId)
    {
        if (candidate.Id == groupId) return true;
        string? cur = candidate.Document.GetProperty("parent_group_id").GetString();
        while (cur != null)
        {
            if (cur == groupId) return true;
            cur = groups.Find(g => g.Id == cur)?.Document.GetProperty("parent_group_id").GetString();
        }
        return false;
    }

    private async Task EditGroup(bool create)
    {
        if (!await Leave()) return;
        var current = activeGroup;
        if (!create && current?.Id == null) return;
        var name = new TextBox { Header = "分组名称", MaxLength = 100, Text = create ? "" : current!.Label };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(name, "GroupName");

        var choices = new List<CatalogItem> { new(null, "顶层") };
        choices.AddRange(groups.Where(g => g.Id != null && g.Document.GetProperty("depth").GetInt32() < 2
            && (create || !IsDescendantOrSelf(g, current!.Id!))));
        string? initialParentId = create ? current?.Id : current!.Document.GetProperty("parent_group_id").GetString();
        var parent = new ComboBox
        {
            Header = "上级分组", ItemsSource = choices,
            SelectedItem = choices.Find(g => g.Id == initialParentId) ?? choices[0],
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(name);
        panel.Children.Add(parent);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = create ? "新建分组" : "编辑分组", Content = panel,
            PrimaryButtonText = "保存", CloseButtonText = "取消", IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text)
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var result = create
            ? await session.Call("create_group", new { name = name.Text.Trim(), parent_group_id = (parent.SelectedItem as CatalogItem)?.Id })
            : await session.Call("update_group", new { group_id = current!.Id, expected_revision = current.Revision, name = name.Text.Trim(), parent_group_id = (parent.SelectedItem as CatalogItem)?.Id });
        await Reload();
        SetActiveGroup(result.GetProperty("group").GetProperty("id").GetString());
        await ResetDraft(activeGroup?.Id);
        if (groupNodes.TryGetValue(activeGroup!.Id!, out var gnode)) LibraryTree.SelectedNode = gnode;
    }

    private async void NewGroup(object s, RoutedEventArgs e) => await session.Run(() => EditGroup(true));
    private async void RenameGroup(object s, RoutedEventArgs e) => await session.Run(() => EditGroup(false));

    private async void DeleteGroup(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (activeGroup is not { Id: not null } group || !await Leave()) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"删除分组「{group.Label}」？", Content = "该组中的目标将移入未分组。",
            PrimaryButtonText = "删除", CloseButtonText = "取消"
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await session.Call("delete_group", new { group_id = group.Id, expected_revision = group.Revision });
        await Reload(); SetActiveGroup(null); await ResetDraft(null);
        LibraryTree.SelectedNode = groupNodes.GetValueOrDefault(Ungrouped);
    });

    internal void EndEngineSession()
    {
        bool expired = imageSlot.Current != null;
        imageSlot.ResetLocalOnly();
        UpdateImageButtons();
        if (expired) { Preview.Source = null; PreviewHint.Visibility = Visibility.Visible; Details.Text = "引擎会话已结束，请重新选择图片。"; }
    }
}
