using LUMOS.Sdk;
using LUMOS.UI;
using LUMOS.Core;

namespace LUMOS.App.Browser;

public static class AppModule
{
    public static readonly LumosAppManifest Manifest = new(
        Id: "browser",
        DisplayName: "Browser",
        Version: "1.0.0",
        Category: "Internet",
        BrandHex: "#1A6B8A",
        IconGlyph: LumuiDesignTokens.Glyphs.Globe,
        RequiredPermissions: [LumosPermission.HardwareNetwork]);

    public static void Register() =>
        LumosAppRegistry.Register(Manifest, static (ctx, subArg) => new BrowserLumosApp(ctx, subArg));

    private sealed class BrowserLumosApp(ILumosAppContext ctx, String? subArg) : ILumosApp
    {
        private readonly LumosBrowserApp _inner = new LumosBrowserApp(ctx, subArg);

        public String AppId => Manifest.Id;
        public LumosAppManifest Manifest => AppModule.Manifest;
        public Boolean IsCapturingDrag => false;
        public Boolean PreferDarkStatusBar => false;
        public Boolean NeedsPeriodicTick => _inner.NeedsPeriodicTick;
        public Boolean ConsumeAsyncDirty() => _inner.ConsumeDirty();
        public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH) => _inner.Render(fb, hits, th, barH, navH);
        public Boolean HandleAction(HitBox hit, Int32 tapX = 0, Int32 tapY = 0) => _inner.HandleAction(hit, tapX, tapY);
        public Boolean OnHardwareBack() => _inner.OnHardwareBack();
        public void OnVerticalScroll(Int32 deltaY) { _inner.OnVerticalScroll(deltaY); }
        public void OnHorizontalScroll(Int32 deltaX) { _inner.OnHorizontalScroll(deltaX); }
        public Boolean OnHorizontalSwipe(Int32 dx) { _inner.OnHorizontalScroll(dx); return true; }
        public Boolean TryBeginPointerDown(Int32 x, Int32 y) { _inner.NotePointerDown(x, y); return false; }
        public Boolean TryDragMove(Int32 x, Int32 y, Int32 dx, Int32 dy) => false;
        public Boolean TryDragEnd(Int32 x, Int32 y) => false;
        public Boolean TryHandleLongPress(Int32 x, Int32 y) => _inner.TryHandleLongPress(x, y);
        public Boolean TryCopySelection() => _inner.TryCopySelection();
        public Boolean TryCutSelection() => _inner.TryCutSelection();
        public Boolean TryPasteClipboard() => _inner.TryPasteClipboard();
        public void OnHardwareCameraFocus() {  }
        public void OnHardwareCameraShutter() {  }
        public String? DumpDiagnosticSummary() => _inner.DumpActiveTabSummary();
        public void Tick() {  }
        public void Dispose() { _inner.Dispose(); }
    }
}
