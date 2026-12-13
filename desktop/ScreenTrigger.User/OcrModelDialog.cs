using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

internal static class OcrModelDialog
{
    internal static async Task<bool> EnsureAsync(UserSession session, XamlRoot xamlRoot, string? source = null)
    {
        if (source != null && ScriptAssembly.UsesResults(source) && (await session.Host!.HelloAsync()).ResultVersion != 2)
            throw new InvalidOperationException(ScreenTrigger.Contracts.RecognitionView.Upgrade);
        if (source != null && !ScriptAssembly.OcrUsage(source).NeedsModel) return true;
        var cfg = await session.Host!.GetConfigAsync();
        if (cfg.Recognition.OcrModelId != null) return true;
        var models = (await session.Call("list_ocr_models", new { })).GetProperty("pipelines");
        var choices = models.EnumerateArray()
            .Where(row => row.GetProperty("state").GetString() is "installed" or "loading" or "ready")
            .Select(row => new CatalogItem(row.GetProperty("model_id").GetString(),
                $"{string.Join(" / ", row.GetProperty("languages").EnumerateArray())}　·　{row.GetProperty("model_id").GetString()}")).ToList();
        if (choices.Count == 0) throw new InvalidOperationException("请先在「设置」的离线 OCR 模型库中导入模型。");
        var picker = new ComboBox { Header = "默认识别模型", ItemsSource = choices, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var dialog = new ContentDialog { XamlRoot = xamlRoot, Title = "选择 OCR 模型", Content = picker,
            PrimaryButtonText = "保存并继续", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || picker.SelectedItem is not CatalogItem model) return false;
        await session.Host!.UpdateConfigAsync(cfg.Revision, JsonSerializer.SerializeToElement(new { recognition = new { ocr_model_id = model.Id } }));
        return true;
    }
}
