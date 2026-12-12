using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using ScreenTrigger.Contracts;
using ScreenTrigger.User.Import;
using Windows.Graphics;

namespace ScreenTrigger.User;

/// <summary>Manages one session-scoped image slot (import/capture/crop/restore/preview/release) shared by Targets and Recognition Lab.</summary>
internal sealed class SessionImageSlot(UserSession session, WorkspaceSurface surface)
{
    private ImageRef? current, original;
    private string? ownerSession;
    private (int X, int Y) origin;
    private BitmapImage? preview;
    private int version;

    internal ImageRef? Current => current;
    internal ImageRef? OriginalImported => original;
    internal BitmapImage? Preview => preview;
    internal (int X, int Y) Origin => origin;
    internal bool CanCrop => original != null && current != null && preview != null;
    internal bool CanRestoreOriginal => original != null && current != null && original.ImageId != current.ImageId;

    internal async Task<bool> PickFromScreenAsync(int previewMaxEdge = 600, string? displayId = null)
    {
        var active = session.Host!.Events.Session!;
        var picked = await surface.Select(displayId);
        if (picked == null) return false;
        var img = WireContracts.Read<ImageRef>(picked.Value.GetProperty("image"), "imageRef");
        var r = picked.Value.GetProperty("region");
        await SetImageAsync(img, active, r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32(), imported: false, keepOriginal: false, previewMaxEdge);
        return true;
    }

    internal async Task<bool> ImportLocalAsync(int previewMaxEdge = 600)
    {
        var host = session.Host!;
        var active = host.Events.Session!;
        var picked = await host.CallAsync(new { op = "pick_image", session_id = active });
        if (picked.GetProperty("import_token").GetString() is not string token) return false;
        var result = await host.RequestCheckedAsync(active, "import_image", new { import_token = token });
        var img = WireContracts.Read<ImageRef>(result.GetProperty("image"), "imageRef");
        await SetImageAsync(img, active, 0, 0, imported: true, keepOriginal: false, previewMaxEdge);
        return true;
    }

    internal async Task<bool> CaptureFullScreenAsync(string displayId, PointInt32 displayOrigin, int previewMaxEdge = 800)
    {
        var active = session.Host!.Events.Session!;
        var res = await session.Call("capture_full_screen", new { display_id = displayId });
        var img = WireContracts.Read<ImageRef>(res.GetProperty("image"), "imageRef");
        await SetImageAsync(img, active, displayOrigin.X, displayOrigin.Y, imported: false, keepOriginal: false, previewMaxEdge);
        return true;
    }

    internal async Task<bool> CaptureWindowAsync(string windowId, PointInt32 clientOrigin, bool background = false, int previewMaxEdge = 800)
    {
        var active = session.Host!.Events.Session!;
        var bound = (await session.Call("get_bound_window", new { })).GetProperty("binding");
        if (bound.ValueKind != JsonValueKind.Object || bound.GetProperty("window_id").GetString() != windowId)
            bound = (await session.Call("bind_window", new { window_id = windowId })).GetProperty("binding");
        var bindingId = bound.GetProperty("binding_id").GetString()!;
        var args = new Dictionary<string, object?> { ["binding_id"] = bindingId };
        if (background) args["window_mode"] = "background";
        var res = await session.Call("capture_window", args);
        var img = WireContracts.Read<ImageRef>(res.GetProperty("image"), "imageRef");
        await SetImageAsync(img, active, clientOrigin.X, clientOrigin.Y, imported: false, keepOriginal: false, previewMaxEdge);
        return true;
    }

    internal async Task<bool> CaptureScreenRegionAsync(string displayId, RectInt32 rect, int previewMaxEdge = 800)
    {
        var active = session.Host!.Events.Session!;
        var region = new { space = "screen_physical", display_id = displayId, x = rect.X, y = rect.Y, width = rect.Width, height = rect.Height };
        var res = await session.Call("capture_region", new { region });
        var img = WireContracts.Read<ImageRef>(res.GetProperty("image"), "imageRef");
        await SetImageAsync(img, active, rect.X, rect.Y, imported: false, keepOriginal: false, previewMaxEdge);
        return true;
    }

    internal async Task<bool> CropInteractiveAsync(XamlRoot xamlRoot, int previewMaxEdge = 600)
    {
        if (!CanCrop || current == null || preview == null) return false;
        var active = session.Host!.Events.Session!;
        var source = current;
        var dialog = new CropDialog(xamlRoot, source, preview);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        var result = await session.Call("crop_image", new {
            image_id = source.ImageId, x = dialog.X, y = dialog.Y, width = dialog.WidthPixels, height = dialog.HeightPixels
        });
        var next = WireContracts.Read<ImageRef>(result.GetProperty("image"), "imageRef");
        await SetImageAsync(next, active, 0, 0, imported: false, keepOriginal: true, previewMaxEdge);
        return true;
    }

    internal async Task<bool> RestoreOriginalAsync(int previewMaxEdge = 600)
    {
        if (!CanRestoreOriginal || original == null) return false;
        var active = session.Host!.Events.Session!;
        await SetImageAsync(original, active, 0, 0, imported: false, keepOriginal: true, previewMaxEdge);
        return true;
    }

    internal async Task SetImageAsync(ImageRef next, string activeSession, int x, int y, bool imported, bool keepOriginal, int previewMaxEdge = 600)
    {
        int ticket = ++version;
        async Task ReleaseUnused(ImageRef? item)
        {
            if (item != null && session.Host?.Events.Session == activeSession &&
                item.ImageId != current?.ImageId && item.ImageId != original?.ImageId)
            {
                try { await session.Host.RequestCheckedAsync(activeSession, "release_image", new { image_id = item.ImageId }); }
                catch { /* Ignore already expired/released handle. */ }
            }
        }
        try
        {
            var data = await session.Host!.RequestCheckedAsync(activeSession, "get_image_preview", new { image_id = next.ImageId, max_edge = previewMaxEdge });
            var bmp = await ImagePicker.DecodePreviewAsync(data.GetProperty("base64").GetString()!);
            if (session.Host.Events.Session != activeSession || ticket != version) return;
            var prev = current;
            var prevOrig = original;
            current = next;
            original = imported ? next : keepOriginal ? prevOrig : null;
            ownerSession = activeSession;
            origin = (x, y);
            preview = bmp;
            await ReleaseUnused(prev);
            if (prevOrig != null && prevOrig.ImageId != prev?.ImageId) await ReleaseUnused(prevOrig);
        }
        finally
        {
            await ReleaseUnused(next);
        }
    }

    internal async Task ReleaseAsync()
    {
        var oldCur = current;
        var oldOrig = original;
        var sid = ownerSession;
        current = original = null;
        ownerSession = null;
        preview = null;
        origin = (0, 0);
        if (sid != null && session.Host?.Events.Session == sid)
        {
            foreach (var img in new[] { oldCur, oldOrig }.Where(x => x != null).DistinctBy(x => x!.ImageId))
            {
                try { await session.Host.RequestCheckedAsync(sid, "release_image", new { image_id = img!.ImageId }); }
                catch { /* Already released on backend. */ }
            }
        }
    }

    internal void ResetLocalOnly()
    {
        current = original = null;
        ownerSession = null;
        preview = null;
        origin = (0, 0);
    }
}
