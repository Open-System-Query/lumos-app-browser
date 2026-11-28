using System.Globalization;
using System.Text;
using LUMOS.UI;
using LUMOS.Core;

using LUMOS.Sdk;
namespace LUMOS.App.Browser;

public sealed record BrowserHistoryEntry(String Title, String Url, String TimeLabel);

/// <summary>
/// Full-featured Chromium-powered LUMOS Mobile Web Browser (LUMUI 1.0).
/// Composites live uncompressed pixels directly from ARMv7 Chromium 150 + Xvfb
/// with pointer-accurate coalesced scrolling, Omnibox autocomplete, visual Tab Switcher
/// thumbnails, Bookmarks + History pivot library, Find in Page, Site Security &amp; Zoom sheet,
/// Desktop Site &amp; Dark Web modes, JavaScript dialog modals, Downloads, Pin Website to Start,
/// Clear Browsing Data, and automatic crash recovery.
/// </summary>
public sealed class LumosBrowserApp : IDisposable
{
    public const String DefaultHomeUrl = "https://www.google.nl";
    private const String BookmarksPath = "/data/lumos/bookmarks.cfg";
    private const String HistoryPath = "/data/lumos/browser_history.cfg";
    private const String ClipboardPath = "/run/lumos-clipboard.txt";
    private const Int32 MaxHistoryEntries = 150;

    private readonly ILumosAppContext _rt;
    private readonly ILumosWebEngine _chromium;
    private readonly List<(String Title, String Url)> _bookmarks = [];
    private readonly List<BrowserHistoryEntry> _history = [];
    private readonly Dictionary<String, RgbaImage> _tabThumbs = new(StringComparer.Ordinal);
    private readonly Object _historyLock = new();

    private Int32 _zoomPct = 100;
    private Int32 _overlayMode; // 0=Viewport, 1=Library (Bookmarks/History), 2=Tabs
    private Int32 _libraryTab;  // 0=Bookmarks, 1=History
    private Int32 _overlayScrollPx;
    private Int32 _overlayContentH;

    private Boolean _overflowOpen;
    private Boolean _siteInfoOpen;
    private Boolean _urlEditOpen;
    private Boolean _urlAllSelected;
    private String _urlDraft = String.Empty;

    private Boolean _findOpen;
    private Boolean _findEditing;
    private String _findQuery = String.Empty;
    private String _jsPromptDraft = String.Empty;
    private Boolean _jsPromptEditing;

    private Int32 _viewportTopY = 66;
    private Int32 _viewportW = 1080;
    private Int32 _viewportH = 1732;
    private Int32 _lastTouchX = 540;
    private Int32 _lastTouchY = 900;
    private Boolean _started;
    private readonly String _initialUrl;
    private String _lastAutoThumbKey = String.Empty;
    private Int64 _autoThumbPendingSinceMs;

    // Zero-latency 60 FPS visual scroll prediction + LRU scroll-back snapshot cache
    private Int32 _visualScrollOffsetY;
    private Int32 _visualScrollOffsetX;
    private UInt32 _lastRenderedFrameSeq;
    private Int64 _lastVisualScrollMs;
    private Int32 _estScrollY;
    private String _scrollCacheContextKey = String.Empty;
    private readonly Dictionary<Int32, RgbaImage> _scrollCache = [];
    private readonly LinkedList<Int32> _scrollCacheLru = [];
    private const Int32 MaxScrollCacheBuckets = 6;

    public LumosBrowserApp(ILumosAppContext rt, String? initialTarget)
    {
        _rt = rt;
        _chromium = _rt.WebView.CreateEngine();
        _chromium.OnPageVisited = RecordHistoryVisit;
        _chromium.OnDownloadCompleted = msg =>
        {
            String? lumosPkg = TryFindRecentLumosDownload();
            if (lumosPkg is not null)
            {
                LumosInstallResult res = LumosPackageInstaller.InstallPackage(lumosPkg, sourceId: "browser");
                LumosToastBridge.Emit("browser", "Browser", res.Message);
                _rt.Display.ShowToast("browser", "Browser", res.Message);
                if (res.SideloadBlocked)
                {
                    _rt.System.RequestLaunchApp("settings:sideload");
                }
                return;
            }

            LumosToastBridge.Emit("browser", "Browser", msg);
            _rt.Display.ShowToast("browser", "Browser", msg);
        };
        LoadBookmarks();
        LoadHistory();
        _initialUrl = ResolveInitialUrl(initialTarget);
    }

    private static String? TryFindRecentLumosDownload()
    {
        try
        {
            const String dlDir = "/data/lumos/Downloads";
            if (!Directory.Exists(dlDir)) return null;
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-10);
            String? newest = null;
            DateTime newestTime = DateTime.MinValue;
            foreach (String f in Directory.GetFiles(dlDir, "*.lumos"))
            {
                DateTime m = File.GetLastWriteTimeUtc(f);
                if (m >= cutoff && m > newestTime)
                {
                    newestTime = m;
                    newest = f;
                }
            }

            return newest;
        }
        catch
        {
            return null;
        }
    }

    // Only request periodic redraws while waiting for the first frame or settling elastic scroll prediction;
    // never busy-spin at 100% CPU while WPE is rasterizing (ConsumeDirty wakes immediately on every new frame!).
    public Boolean NeedsPeriodicTick =>
        _chromium.IsStarting ||
        (_chromium.IsLoading && _chromium.GetLatestFrame() is null) ||
        _visualScrollOffsetY != 0 ||
        _visualScrollOffsetX != 0;

    public Boolean ConsumeDirty() =>
        _chromium.ConsumeDirty() ||
        File.Exists("/tmp/lumos-browser-cmd") ||
        File.Exists("/tmp/lumos-browser-nav") ||
        File.Exists("/tmp/lumos-capture-browser");

    public void NotePointerDown(Int32 x, Int32 y)
    {
        _lastTouchX = x;
        _lastTouchY = y;
    }

    public String DumpActiveTabSummary()
    {
        try
        {
            String diag = _chromium.DumpDiagnosticsAsync().GetAwaiter().GetResult();
            if (_chromium.ActiveSelection is { } sel)
            {
                diag += $"\nSELECTION: text=\"{sel.SelectedText}\" link=\"{sel.LinkUrl}\" editable={sel.IsEditable}";
            }

            return diag;
        }
        catch (Exception ex)
        {
            return $"DIAG_ERR: {ex.Message}";
        }
    }

    internal static String ResolveInitialUrl(String? arg)
    {
        if (String.IsNullOrWhiteSpace(arg))
        {
            return DefaultHomeUrl;
        }

        String trimmed = arg.Trim();
        if (trimmed.Equals("weekend", StringComparison.OrdinalIgnoreCase))
        {
            return File.Exists("/opt/lumos/weekend.html") ? "file:///opt/lumos/weekend.html" : DefaultHomeUrl;
        }

        if (trimmed.StartsWith("search:", StringComparison.OrdinalIgnoreCase))
        {
            String q = trimmed["search:".Length..].Trim();
            return BuildGoogleSearchUrl(q);
        }

        return NormalizeUserInputToUrl(trimmed);
    }

    internal static String BuildGoogleSearchUrl(String query)
    {
        String q = query.Trim();
        return String.IsNullOrEmpty(q)
            ? DefaultHomeUrl
            : $"https://www.google.nl/search?q={Uri.EscapeDataString(q)}";
    }

    internal static String NormalizeUserInputToUrl(String input)
    {
        String s = input.Trim();
        if (String.IsNullOrEmpty(s))
        {
            return DefaultHomeUrl;
        }

        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return s;
        }

        if (!s.Contains(' ') && s.Contains('.') && !s.StartsWith('.') && !s.EndsWith('.'))
        {
            return "https://" + s;
        }

        return BuildGoogleSearchUrl(s);
    }

    private Single ComputeEffectiveDpr()
    {
        // Scales cleanly across Lumia 520 (480px), 720p, Lumia 1520 Portrait (1080px), Landscape (1920px), and Split Screen!
        Single baseDpr = _viewportW >= 1400 ? 2.40f
            : (_viewportW >= 900 ? 2.70f
            : (_viewportW >= 640 ? 1.95f
            : (_viewportW >= 500 ? 1.50f : 1.35f)));
        return Math.Clamp(baseDpr * (_zoomPct / 100.0f), 1.0f, 4.2f);
    }

    public Boolean TryHandleLongPress(Int32 x, Int32 y)
    {
        if (_overlayMode != 0 || _urlEditOpen || _overflowOpen || _siteInfoOpen ||
            _chromium.PendingDialog is not null || !_chromium.IsReady)
        {
            return false;
        }

        if (y < _viewportTopY || y >= _viewportTopY + _viewportH)
        {
            return false;
        }

        Int32 relX = Math.Clamp(x, 0, Math.Max(0, _viewportW - 1));
        Int32 relY = Math.Clamp(y - _viewportTopY, 0, Math.Max(0, _viewportH - 1));
        _chromium.TriggerLongPressSelection(relX, relY);
        return true;
    }

    public Boolean TryCopySelection()
    {
        String? text = !String.IsNullOrWhiteSpace(_chromium.ActiveSelection?.SelectedText)
            ? _chromium.ActiveSelection.SelectedText
            : (_urlEditOpen && !String.IsNullOrEmpty(_urlDraft) ? _urlDraft : _chromium.CurrentUrl);
        if (String.IsNullOrWhiteSpace(text)) return false;
        LumosClipboardStore.SetText(text);
        return true;
    }

    public Boolean TryCutSelection()
    {
        if (!_urlEditOpen || String.IsNullOrEmpty(_urlDraft)) return false;
        LumosClipboardStore.SetText(_urlDraft);
        _urlDraft = String.Empty;
        _urlAllSelected = false;
        return true;
    }

    public Boolean TryPasteClipboard()
    {
        LumosClipboardData clip = LumosClipboardStore.Current;
        if (clip.Kind != LumosClipboardKind.Text || String.IsNullOrEmpty(clip.Text)) return false;
        String clean = clip.Text.Replace("\r", String.Empty).Replace("\n", " ");
        if (_urlEditOpen)
        {
            _urlDraft = _urlAllSelected ? clean : (_urlDraft + clean);
            _urlAllSelected = false;
            return true;
        }

        if (_findOpen && _findEditing)
        {
            _findQuery += clean;
            _chromium.FindInPage(_findQuery);
            return true;
        }

        if (_chromium.EditableFocused)
        {
            _chromium.SendInsertText(clean);
            return true;
        }

        return false;
    }

    public Boolean OnHardwareBack()
    {
        if (_chromium.PendingDialog is not null)
        {
            _jsPromptEditing = false;
            _chromium.ResolveJsDialog(accept: false);
            return true;
        }

        if (_chromium.ActiveSelection is not null)
        {
            _chromium.ClearSelection();
            return true;
        }

        if (_siteInfoOpen)
        {
            _siteInfoOpen = false;
            return true;
        }

        if (_overflowOpen)
        {
            _overflowOpen = false;
            return true;
        }

        if (_urlEditOpen)
        {
            _urlEditOpen = false;
            _urlAllSelected = false;
            return true;
        }

        if (_findOpen)
        {
            CloseFindBar();
            return true;
        }

        if (_chromium.EditableFocused)
        {
            _chromium.BlurActiveElement();
            return true;
        }

        if (_overlayMode != 0)
        {
            _overlayMode = 0;
            _overlayScrollPx = 0;
            return true;
        }

        if (_chromium.CanGoBack)
        {
            _chromium.GoBack();
            return true;
        }

        return false;
    }

    public void OnVerticalScroll(Int32 deltaY)
    {
        if (_overflowOpen || _siteInfoOpen || _chromium.PendingDialog is not null)
        {
            return;
        }

        if (_urlEditOpen || _overlayMode != 0)
        {
            Int32 maxO = Math.Max(0, _overlayContentH - Math.Max(180, _viewportH));
            _overlayScrollPx = Math.Clamp(_overlayScrollPx - deltaY, 0, maxO);
            _chromium.Dirty = true;
            return;
        }

        if (_chromium.IsReady)
        {
            if (_chromium.ActiveSelection is not null)
            {
                _chromium.ClearSelection();
            }

            Int32 relX = Math.Clamp(_lastTouchX, 8, Math.Max(8, _viewportW - 8));
            Int32 relY = Math.Clamp(_lastTouchY - _viewportTopY, 8, Math.Max(8, _viewportH - 8));
            Int32 maxShiftY = _chromium.IsLoading ? Math.Max(240, _viewportH * 2) : Math.Max(180, _viewportH);
            _visualScrollOffsetY = Math.Clamp(_visualScrollOffsetY + deltaY, -maxShiftY, maxShiftY);
            _estScrollY = Math.Max(0, _estScrollY - deltaY);
            _lastVisualScrollMs = Environment.TickCount64;
            _chromium.Dirty = true;
            _chromium.SendScroll(relX, relY, 0, -deltaY);
        }
    }

    public void OnHorizontalScroll(Int32 deltaX)
    {
        if (_overlayMode != 0 || _urlEditOpen || _overflowOpen || _siteInfoOpen || _chromium.PendingDialog is not null || !_chromium.IsReady)
        {
            return;
        }

        Int32 relX = Math.Clamp(_lastTouchX, 8, Math.Max(8, _viewportW - 8));
        Int32 relY = Math.Clamp(_lastTouchY - _viewportTopY, 8, Math.Max(8, _viewportH - 8));
        Int32 maxShiftX = Math.Max(80, _viewportW / 3);
        _visualScrollOffsetX = Math.Clamp(_visualScrollOffsetX + deltaX, -maxShiftX, maxShiftX);
        _lastVisualScrollMs = Environment.TickCount64;
        _chromium.Dirty = true;
        _chromium.SendScroll(relX, relY, -deltaX, 0);
    }

    public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH)
    {
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);

        BrowserJsDialog? jsDlg = _chromium.PendingDialog;
        Boolean jsPromptOpen = jsDlg is not null && jsDlg.Type.Equals("prompt", StringComparison.OrdinalIgnoreCase) && _jsPromptEditing;
        Boolean keyboardVisible = _urlEditOpen ||
                                  (_findOpen && _findEditing) ||
                                  jsPromptOpen ||
                                  (_overlayMode == 0 && jsDlg is null && !_overflowOpen && !_siteInfoOpen && _chromium.EditableFocused);
        Int32 kbH = keyboardVisible ? LiteUiPrimitives.KeyboardHeight(fb, showSuggestions: false) : 0;
        Int32 bottomChromeH = fb.Sc(52);
        Int32 findBarH = (_findOpen && _overlayMode == 0 && !_urlEditOpen) ? fb.Sc(46) : 0;
        Int32 chromeTopY = fb.Height - navH - kbH - bottomChromeH;
        Int32 contentBotY = chromeTopY - findBarH;

        _viewportTopY = barH;
        _viewportW = fb.Width;
        _viewportH = Math.Max(fb.Sc(120), contentBotY - barH);

        if (!_started)
        {
            _started = true;
            if (_rt.System.Permissions.IsGranted("browser", LumosPermission.HardwareNetwork))
            {
                _chromium.Start(_initialUrl, _viewportW, _viewportH, ComputeEffectiveDpr());
            }
        }
        else if (_chromium.IsReady && _overlayMode == 0 && !_urlEditOpen)
        {
            _chromium.ResizeViewport(_viewportW, _viewportH, ComputeEffectiveDpr());
            if (!_chromium.IsLoading && !String.IsNullOrEmpty(_chromium.ActiveTargetId))
            {
                String thumbKey = $"{_chromium.ActiveTargetId}|{_chromium.CurrentUrl}";
                if (!String.Equals(_lastAutoThumbKey, thumbKey, StringComparison.Ordinal))
                {
                    Int64 nowMs = Environment.TickCount64;
                    if (_autoThumbPendingSinceMs == 0)
                    {
                        _autoThumbPendingSinceMs = nowMs;
                    }
                    else if (nowMs - _autoThumbPendingSinceMs >= 650)
                    {
                        CaptureActiveTabThumb(persistStartTile: true);
                        _lastAutoThumbKey = thumbKey;
                        _autoThumbPendingSinceMs = 0;
                    }
                }
            }
            else
            {
                _autoThumbPendingSinceMs = 0;
            }
        }

        if (_urlEditOpen)
        {
            RenderOmniboxOverlay(fb, hits, th, pad, fw, barH, chromeTopY);
        }
        else if (_overlayMode == 1)
        {
            RenderLibraryOverlay(fb, hits, th, pad, fw, barH, chromeTopY);
        }
        else if (_overlayMode == 2)
        {
            RenderTabsOverlay(fb, hits, th, pad, fw, barH, chromeTopY);
        }
        else
        {
            RenderChromiumViewport(fb, hits, th, pad, fw, barH, contentBotY);
            if (_findOpen)
            {
                RenderFindBar(fb, hits, th, pad, fw, contentBotY, findBarH);
            }
        }

        RenderBottomChrome(fb, hits, th, pad, fw, chromeTopY, bottomChromeH);

        if (keyboardVisible)
        {
            Int32 kbY = fb.Height - navH - kbH;
            LiteUiPrimitives.DrawWp75Keyboard(
                fb, hits, th, kbY, _rt.Display.KeyboardLayer, "EN",
                suggestions: null, kbState: _rt.Display.KeyboardInteraction);
        }

        if (_siteInfoOpen)
        {
            RenderSiteInfoSheet(fb, hits, th, barH, fb.Height - navH);
        }
        else if (_overflowOpen)
        {
            RenderOverflowSheet(fb, hits, th, barH, fb.Height - navH);
        }
        else if (jsDlg is not null)
        {
            RenderJsDialogSheet(fb, hits, th, jsDlg, barH, fb.Height - navH - kbH);
        }
        else if (_overlayMode == 0 && !_urlEditOpen && _chromium.ActiveSelection is { } sel)
        {
            RenderSelectionFloatingBar(fb, hits, th, sel, barH, contentBotY);
        }

        ProcessVerificationHooks(fb);
    }

    private void ProcessVerificationHooks(FramebufferCanvas fb)
    {
        if (_chromium.IsReady && File.Exists("/tmp/lumos-browser-nav"))
        {
            try
            {
                String navTarget = File.ReadAllText("/tmp/lumos-browser-nav").Trim();
                File.Delete("/tmp/lumos-browser-nav");
                if (!String.IsNullOrEmpty(navTarget))
                {
                    _overlayMode = 0;
                    _urlEditOpen = false;
                    _overflowOpen = false;
                    _siteInfoOpen = false;
                    _chromium.Navigate(NormalizeUserInputToUrl(navTarget));
                }
            }
            catch { }
        }

        if (File.Exists("/tmp/lumos-browser-cmd"))
        {
            try
            {
                String raw = File.ReadAllText("/tmp/lumos-browser-cmd").Trim();
                File.Delete("/tmp/lumos-browser-cmd");
                String[] p = raw.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                String c = p.Length > 0 ? p[0].ToLowerInvariant() : String.Empty;
                String arg = p.Length > 1 ? p[1].Trim() : String.Empty;
                switch (c)
                {
                    case "tabs": CaptureActiveTabThumb(); _overlayMode = 2; _overflowOpen = false; _siteInfoOpen = false; _urlEditOpen = false; break;
                    case "bookmarks": _overlayMode = 1; _libraryTab = 0; _overflowOpen = false; _siteInfoOpen = false; _urlEditOpen = false; break;
                    case "history": _overlayMode = 1; _libraryTab = 1; _overflowOpen = false; _siteInfoOpen = false; _urlEditOpen = false; break;
                    case "menu": _overlayMode = 0; _overflowOpen = true; _siteInfoOpen = false; _urlEditOpen = false; break;
                    case "siteinfo": _overlayMode = 0; _siteInfoOpen = true; _overflowOpen = false; _urlEditOpen = false; break;
                    case "omnibox": _overlayMode = 0; _urlEditOpen = true; _urlAllSelected = true; _urlDraft = _chromium.CurrentUrl; _overflowOpen = false; _siteInfoOpen = false; break;
                    case "viewport": _overlayMode = 0; _overflowOpen = false; _siteInfoOpen = false; _urlEditOpen = false; CloseFindBar(); break;
                    case "find": _overlayMode = 0; _findOpen = true; _findEditing = false; _findQuery = arg; _chromium.FindInPage(arg); break;
                    case "newtab": CaptureActiveTabThumb(); _overlayMode = 0; _chromium.CreateNewTab(String.IsNullOrEmpty(arg) ? DefaultHomeUrl : NormalizeUserInputToUrl(arg)); break;
                    case "desktop": _chromium.SetDesktopMode(arg is "1" or "on" or "true"); break;
                    case "darkweb": _chromium.SetDarkWebMode(arg is "1" or "on" or "true"); break;
                    case "pin": PinCurrentSiteToStart(); break;
                    case "longpress":
                    {
                        String[] xy = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        Int32 lx = xy.Length >= 1 && Int32.TryParse(xy[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out Int32 px) ? px : (_viewportW / 2);
                        Int32 ly = xy.Length >= 2 && Int32.TryParse(xy[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out Int32 py) ? py : (_viewportTopY + (_viewportH / 3));
                        _ = TryHandleLongPress(lx, ly);
                        break;
                    }
                    case "selcopy": _ = HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserSelectionCopy)); break;
                    case "selexpand": _ = HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserSelectionExpand)); break;
                    case "selall": _ = HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserSelectionSelectAll)); break;
                    case "selclear": _chromium.ClearSelection(); break;
                    case "zoom":
                        if (Int32.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out Int32 zp))
                        {
                            _zoomPct = Math.Clamp(zp, 70, 160);
                            _chromium.ResizeViewport(_viewportW, _viewportH, ComputeEffectiveDpr());
                        }

                        break;
                }
            }
            catch { }
        }

        if (File.Exists("/tmp/lumos-capture-browser"))
        {
            try
            {
                File.Delete("/tmp/lumos-capture-browser");
                _ = fb.SaveBackbufferPng("/tmp/lumos-browser-last.png");
                File.WriteAllText("/tmp/lumos-browser-status.txt", DumpActiveTabSummary());
            }
            catch { }
        }
    }

    private void RenderChromiumViewport(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 fw, Int32 topY, Int32 botY)
    {
        Int32 vpH = Math.Max(1, botY - topY);
        fb.SetClip(0, topY, fb.Width, botY);

        if (!_rt.System.Permissions.IsGranted("browser", LumosPermission.HardwareNetwork))
        {
            fb.FillRect(0, topY, fb.Width, vpH, th.Bg);
            Int32 cardY = topY + fb.Sc(28);
            Int32 cardH = fb.Sc(118);
            fb.FillRect(pad, cardY, fw, cardH, th.Surface);
            fb.FillRect(pad, cardY, fb.Sc(4), cardH, th.Danger);
            fb.DrawText(pad + fb.Sc(16), cardY + fb.Sc(34), "Network permission required", fb.Sc(17), 2, th.Ink, fw - fb.Sc(32));
            fb.DrawWrappedText(pad + fb.Sc(16), cardY + fb.Sc(62), "Enable Network access for Browser in Settings → Permissions.", fb.Sc(13), 0, th.Ink2, fw - fb.Sc(32), fb.Sc(19), 3);
            fb.ResetClip();
            return;
        }

        RgbaImage? frame = _chromium.GetLatestFrame();
        if (frame is not null)
        {
            String ctxKey = $"{_chromium.ActiveTargetId}|{_chromium.CurrentUrl}|{_viewportW}x{_viewportH}|{_zoomPct}";
            if (!String.Equals(_scrollCacheContextKey, ctxKey, StringComparison.Ordinal))
            {
                _scrollCacheContextKey = ctxKey;
                _scrollCache.Clear();
                _scrollCacheLru.Clear();
                _estScrollY = 0;
            }

            Int32 bucketH = Math.Max(120, vpH);
            Int32 curBucket = _estScrollY / bucketH;
            UInt32 seq = _chromium.FrameSequence;
            if (seq != _lastRenderedFrameSeq)
            {
                _lastRenderedFrameSeq = seq;
                _visualScrollOffsetY = 0;
                _visualScrollOffsetX = 0;
                SaveScrollCacheSnapshot(curBucket, frame);
            }
            else if ((_visualScrollOffsetY != 0 || _visualScrollOffsetX != 0) &&
                     (Environment.TickCount64 - _lastVisualScrollMs) >= (_chromium.IsLoading ? 1200 : 350))
            {
                // Elastic settle back only after generous loading grace or true boundary stop
                _visualScrollOffsetY = Math.Abs(_visualScrollOffsetY) <= 3 ? 0 : (_visualScrollOffsetY * 3) / 5;
                _visualScrollOffsetX = Math.Abs(_visualScrollOffsetX) <= 3 ? 0 : (_visualScrollOffsetX * 3) / 5;
            }

            Int32 offX = _visualScrollOffsetX;
            Int32 offY = _visualScrollOffsetY;
            if (offY > 0)
            {
                UInt32 topEdgeCol = frame.Pixels.Length > 0 ? (frame.Pixels[frame.Width / 2] | 0xFF000000U) : th.Bg;
                fb.FillRect(0, topY, fb.Width, Math.Min(vpH, offY), topEdgeCol);
                if (_scrollCache.TryGetValue(curBucket - 1, out RgbaImage? prevImg) && prevImg is not null)
                {
                    fb.BlitScaledOpaqueFast(prevImg, offX, topY + offY - vpH, fb.Width, vpH);
                }
            }
            else if (offY < 0)
            {
                Int32 botIdx = Math.Max(0, ((frame.Height - 1) * frame.Width) + (frame.Width / 2));
                UInt32 botEdgeCol = botIdx < frame.Pixels.Length ? (frame.Pixels[botIdx] | 0xFF000000U) : th.Bg;
                Int32 stripH = Math.Min(vpH, -offY);
                fb.FillRect(0, topY + vpH - stripH, fb.Width, stripH, botEdgeCol);
                if (_scrollCache.TryGetValue(curBucket + 1, out RgbaImage? nextImg) && nextImg is not null)
                {
                    fb.BlitScaledOpaqueFast(nextImg, offX, topY + offY + vpH, fb.Width, vpH);
                }
            }

            if (offX != 0)
            {
                UInt32 sideCol = frame.Pixels.Length > 0 ? (frame.Pixels[0] | 0xFF000000U) : th.Bg;
                if (offX > 0) fb.FillRect(0, topY, Math.Min(fb.Width, offX), vpH, sideCol);
                else fb.FillRect(fb.Width + offX, topY, Math.Min(fb.Width, -offX), vpH, sideCol);
            }

            fb.BlitScaledOpaqueFast(frame, offX, topY + offY, fb.Width, vpH);
            LiteUiPrimitives.AddHit(fb, hits, 0, topY, fb.Width, vpH, LiteAction.BrowserOpenLink, 0, String.Empty);
        }
        else if (!String.IsNullOrEmpty(_chromium.ErrorMessage))
        {
            fb.FillRect(0, topY, fb.Width, vpH, th.Bg);
            Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, topY, "BROWSER", "Web", navAction: LiteAction.None);
            Int32 cardH = fb.Sc(128);
            fb.FillRect(pad, y, fw, cardH, th.Surface);
            fb.FillRect(pad, y, fb.Sc(4), cardH, th.Danger);
            fb.DrawText(pad + fb.Sc(16), y + fb.Sc(32), "Unable to load page", fb.Sc(17), 2, th.Ink, fw - fb.Sc(32));
            fb.DrawWrappedText(pad + fb.Sc(16), y + fb.Sc(58), _chromium.ErrorMessage, fb.Sc(12.5f), 0, th.Ink2, fw - fb.Sc(32), fb.Sc(18), 3);
            LumuiChrome.DrawIconLabelButton(fb, hits, pad, y + cardH + fb.Sc(14), fb.Sc(148), fb.Sc(44), th.Accent, 0, FramebufferCanvas.Hex(0xFFFFFF), LumuiDesignTokens.Glyphs.Refresh, 3, "Retry", LiteAction.BrowserReload);
        }
        else
        {
            // Clean silent canvas while the first page frame paints (no verbose engine plumbing text!)
            fb.FillRect(0, topY, fb.Width, vpH, th.Bg);
            Int32 barH = Math.Max(3, fb.Sc(2.5f));
            Int32 segW = fb.Width / 3;
            Int32 segX = (Int32)((Environment.TickCount64 / 4) % Math.Max(1, fb.Width + segW)) - segW;
            fb.FillRect(segX, topY, segW, barH, th.Accent);
        }

        fb.ResetClip();
    }

    private void SaveScrollCacheSnapshot(Int32 bucket, RgbaImage frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length == 0) return;
        UInt32[] copy = (UInt32[])frame.Pixels.Clone();
        _scrollCache[bucket] = new RgbaImage(frame.Width, frame.Height, copy);
        _scrollCacheLru.Remove(bucket);
        _scrollCacheLru.AddLast(bucket);
        while (_scrollCacheLru.Count > MaxScrollCacheBuckets && _scrollCacheLru.First is { } oldest)
        {
            _scrollCacheLru.RemoveFirst();
            _scrollCache.Remove(oldest.Value);
        }
    }

    private void RenderFindBar(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 fw, Int32 barY, Int32 barH)
    {
        fb.FillRect(0, barY, fb.Width, barH, th.Surface2);
        fb.FillRect(0, barY, fb.Width, 1, th.Hairline);

        Int32 btnW = fb.Sc(36);
        Int32 btnH = fb.Sc(34);
        Int32 by = barY + ((barH - btnH) / 2);

        Int32 closeX = fb.Width - pad - btnW;
        Int32 nextX = closeX - btnW - fb.Sc(2);
        Int32 prevX = nextX - btnW - fb.Sc(2);
        Int32 boxW = Math.Max(fb.Sc(90), prevX - pad - fb.Sc(8));

        fb.FillRect(pad, by, boxW, btnH, th.Bg);
        fb.StrokeRect(pad, by, boxW, btnH, Math.Max(1, fb.Sc(1.2f)), _findEditing ? th.Accent : th.Hairline);
        fb.DrawGlyphCentered(pad + fb.Sc(14), by + (btnH / 2), LumuiDesignTokens.Glyphs.Search, fb.Sc(11), 3, th.Ink2);

        String countText = _findQuery.Length > 0 ? $"{_chromium.FindActiveIndex}/{_chromium.FindMatchCount}" : String.Empty;
        Int32 cw = String.IsNullOrEmpty(countText) ? 0 : fb.MeasureText(countText, fb.Sc(11), 1) + fb.Sc(10);
        String qText = _findQuery.Length > 0 ? (_findEditing ? _findQuery + "|" : _findQuery) : "Find in page...";
        fb.DrawText(pad + fb.Sc(28), by + fb.Sc(22), qText, fb.Sc(13), 0, _findQuery.Length > 0 ? th.Ink : th.Ink2, Math.Max(fb.Sc(40), boxW - fb.Sc(34) - cw));
        if (!String.IsNullOrEmpty(countText))
        {
            fb.DrawText(pad + boxW - cw + fb.Sc(4), by + fb.Sc(22), countText, fb.Sc(11), 1, _chromium.FindMatchCount > 0 ? th.InkAccent : th.Ink2, cw);
        }

        LiteUiPrimitives.AddHit(fb, hits, pad, by, boxW, btnH, LiteAction.BrowserToggleFind, 1);
        UInt32 stepCol = _chromium.FindMatchCount > 0 ? th.Ink : th.Hairline;
        LiteUiPrimitives.DrawIconButton(fb, hits, prevX, by, btnW, btnH, 0, 0, stepCol, LumuiDesignTokens.Glyphs.ChevronUp, fb.Sc(13), 3, LiteAction.BrowserFindPrev);
        LiteUiPrimitives.DrawIconButton(fb, hits, nextX, by, btnW, btnH, 0, 0, stepCol, LumuiDesignTokens.Glyphs.ChevronDown, fb.Sc(13), 3, LiteAction.BrowserFindNext);
        LiteUiPrimitives.DrawIconButton(fb, hits, closeX, by, btnW, btnH, 0, 0, th.Ink, LumuiDesignTokens.Glyphs.Close, fb.Sc(13), 3, LiteAction.BrowserFindClose);
    }

    private void RenderBottomChrome(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 fw, Int32 chromeY, Int32 chromeH)
    {
        fb.FillRect(0, chromeY, fb.Width, chromeH, th.Surface);
        fb.FillRect(0, chromeY, fb.Width, 1, th.Hairline);

        // Live loading progress accent rail along top edge of bottom chrome
        if (_chromium.IsLoading || _chromium.IsStarting)
        {
            Int32 pct = Math.Clamp(_chromium.LoadProgressPct, 12, 95);
            Int32 progW = (fb.Width * pct) / 100;
            fb.FillRect(0, chromeY, progW, Math.Max(3, fb.Sc(2.5f)), th.Accent);
        }

        Int32 btnSize = fb.Sc(38);
        Int32 btnY = chromeY + ((chromeH - btnSize) / 2);

        if (_urlEditOpen)
        {
            // Clean full-width address bar while typing: keyboard Enter submits and Back dismisses keyboard (no redundant bar Enter/Close buttons!)
            Int32 boxW = Math.Max(fb.Sc(140), fw);
            fb.FillRect(pad, btnY, boxW, btnSize, th.Bg);
            fb.StrokeRect(pad, btnY, boxW, btnSize, Math.Max(2, fb.Sc(1.5f)), th.Accent);

            if (_urlAllSelected && _urlDraft.Length > 0)
            {
                Int32 selW = Math.Min(boxW - fb.Sc(44), fb.MeasureText(_urlDraft, fb.Sc(13.5f), 0) + fb.Sc(8));
                fb.FillRect(pad + fb.Sc(8), btnY + fb.Sc(6), selW, btnSize - fb.Sc(12), FramebufferCanvas.Rgba((Byte)((th.Accent >> 16) & 0xFF), (Byte)((th.Accent >> 8) & 0xFF), (Byte)(th.Accent & 0xFF), 48));
            }

            String shown = _urlDraft.Length > 0
                ? (_urlAllSelected ? _urlDraft : _urlDraft + "|")
                : "Search Google or enter URL...";
            UInt32 txtCol = _urlDraft.Length > 0 ? th.Ink : th.Ink2;
            fb.DrawText(pad + fb.Sc(12), btnY + fb.Sc(24), shown, fb.Sc(13.5f), 0, txtCol, boxW - fb.Sc(44));
            LiteUiPrimitives.AddHit(fb, hits, pad, btnY, boxW - fb.Sc(34), btnSize, LiteAction.BrowserFocusUrl, 2);

            if (_urlDraft.Length > 0)
            {
                LiteUiPrimitives.DrawIconButton(fb, hits, pad + boxW - fb.Sc(34), btnY, fb.Sc(34), btnSize, 0, 0, th.Ink2, LumuiDesignTokens.Glyphs.Close, fb.Sc(12), 3, LiteAction.BrowserClearUrl);
            }

            return;
        }

        Boolean wide = fb.Width >= fb.Sc(580);
        Int32 x = fb.Sc(6);

        UInt32 backCol = (_chromium.CanGoBack || _overlayMode != 0) ? th.Ink : th.Hairline;
        LiteUiPrimitives.DrawIconButton(fb, hits, x, btnY, btnSize, btnSize, 0, 0, backCol, LumuiDesignTokens.Glyphs.ArrowLeft, fb.Sc(15), 3, LiteAction.BrowserBack);
        x += btnSize;

        if (wide)
        {
            UInt32 fwdCol = _chromium.CanGoForward ? th.Ink : th.Hairline;
            LiteUiPrimitives.DrawIconButton(fb, hits, x, btnY, btnSize, btnSize, 0, 0, fwdCol, LumuiDesignTokens.Glyphs.ArrowRight, fb.Sc(15), 3, LiteAction.BrowserForward);
            x += btnSize;
            LiteUiPrimitives.DrawIconButton(fb, hits, x, btnY, btnSize, btnSize, 0, 0, th.Ink, LumuiDesignTokens.Glyphs.House, fb.Sc(14), 3, LiteAction.BrowserHome);
            x += btnSize;
        }

        Int32 moreX = fb.Width - fb.Sc(6) - btnSize;
        Int32 tabsX = moreX - btnSize - fb.Sc(2);
        Int32 urlX = x + fb.Sc(4);
        Int32 urlW = Math.Max(fb.Sc(96), tabsX - urlX - fb.Sc(6));

        fb.FillRect(urlX, btnY, urlW, btnSize, th.Bg);
        fb.StrokeRect(urlX, btnY, urlW, btnSize, Math.Max(1, fb.Sc(1.0f)), _siteInfoOpen ? th.Accent : th.Hairline);

        Boolean isHttps = _chromium.CurrentUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        Int32 lockG = isHttps ? LumuiDesignTokens.Glyphs.Lock : LumuiDesignTokens.Glyphs.Globe;
        UInt32 lockCol = isHttps ? th.Ok : th.Ink2;
        Int32 lockHitW = fb.Sc(30);
        fb.DrawGlyphCentered(urlX + (lockHitW / 2), btnY + (btnSize / 2), lockG, fb.Sc(11), 3, lockCol);
        LiteUiPrimitives.AddHit(fb, hits, urlX, btnY, lockHitW, btnSize, LiteAction.BrowserToggleSiteInfo);

        String displayAddr = FormatDisplayAddress(_chromium.CurrentUrl, _chromium.CurrentTitle);
        if (_zoomPct != 100 && urlW > fb.Sc(150))
        {
            displayAddr = $"{displayAddr}  ({_zoomPct}%)";
        }

        Int32 reloadW = fb.Sc(32);
        fb.DrawText(urlX + lockHitW, btnY + fb.Sc(24), displayAddr, fb.Sc(13.5f), 0, th.Ink, Math.Max(fb.Sc(30), urlW - lockHitW - reloadW - fb.Sc(4)));
        LiteUiPrimitives.AddHit(fb, hits, urlX + lockHitW, btnY, Math.Max(10, urlW - lockHitW - reloadW), btnSize, LiteAction.BrowserFocusUrl, 1);

        // Stop (×) while loading, Reload (↻) when idle
        Boolean loading = _chromium.IsLoading;
        LiteUiPrimitives.DrawIconButton(
            fb, hits, urlX + urlW - reloadW, btnY, reloadW, btnSize, 0, 0, loading ? th.Accent : th.Ink,
            loading ? LumuiDesignTokens.Glyphs.Close : LumuiDesignTokens.Glyphs.Refresh,
            fb.Sc(12.5f), 3, loading ? LiteAction.BrowserStop : LiteAction.BrowserReload);

        // Real Chromium Tabs counter square (LUMUI crisp outline)
        Int32 tabCount;
        lock (_chromium.Tabs) { tabCount = Math.Max(1, _chromium.Tabs.Count); }
        Int32 boxSq = fb.Sc(19);
        Int32 bSqX = tabsX + ((btnSize - boxSq) / 2);
        Int32 bSqY = btnY + ((btnSize - boxSq) / 2);
        UInt32 tabCol = _overlayMode == 2 ? th.Accent : th.Ink;
        fb.StrokeRect(bSqX, bSqY, boxSq, boxSq, Math.Max(2, fb.Sc(1.5f)), tabCol);
        String tc = tabCount > 9 ? "9+" : tabCount.ToString(CultureInfo.InvariantCulture);
        Int32 tcw = fb.MeasureText(tc, fb.Sc(10), 2);
        fb.DrawText(bSqX + ((boxSq - tcw) / 2), bSqY + fb.Sc(13.5f), tc, fb.Sc(10), 2, tabCol, boxSq);
        LiteUiPrimitives.AddHit(fb, hits, tabsX, btnY, btnSize, btnSize, LiteAction.BrowserToggleTabs);

        LiteUiPrimitives.DrawIconButton(fb, hits, moreX, btnY, btnSize, btnSize, 0, 0, _overflowOpen ? th.Accent : th.Ink, LumuiDesignTokens.Glyphs.EllipsisVertical, fb.Sc(15), 3, LiteAction.BrowserToggleOverflow);
    }

    private void RenderOmniboxOverlay(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 fw, Int32 barH, Int32 botY)
    {
        fb.FillRect(0, barH, fb.Width, botY - barH, th.Bg);
        fb.SetClip(0, barH, fb.Width, botY);

        Int32 startY = barH - _overlayScrollPx;
        Int32 y = startY + fb.Sc(14);
        String query = _urlAllSelected ? String.Empty : _urlDraft.Trim();

        // Favorites & Recently Visited directly (no weird "Copy URL" button inside content!)
        if (String.IsNullOrEmpty(query))
        {
            // Speed Dial Bookmarks Grid (2 columns portrait, 3 columns landscape)
            if (y + fb.Sc(20) >= barH && y <= botY)
            {
                fb.DrawText(pad, y + fb.Sc(12), "FAVORITES", fb.Sc(10), 1, th.InkAccent, fw);
            }

            y += fb.Sc(22);
            Int32 cols = fb.Width >= fb.Sc(580) ? 3 : 2;
            Int32 gap = fb.Sc(8);
            Int32 cw = (fw - (gap * (cols - 1))) / cols;
            Int32 ch = fb.Sc(54);
            Int32 bmShow = Math.Min(8, _bookmarks.Count);
            for (Int32 i = 0; i < bmShow; i++)
            {
                Int32 col = i % cols;
                Int32 row = i / cols;
                Int32 bx = pad + (col * (cw + gap));
                Int32 by = y + (row * (ch + gap));
                if (by + ch >= barH && by <= botY)
                {
                    Int32 before = hits.Count;
                    (String title, String url) = _bookmarks[i];
                    fb.FillRect(bx, by, cw, ch, th.Surface);
                    fb.FillRect(bx, by, fb.Sc(3), ch, th.Accent);
                    fb.DrawText(bx + fb.Sc(12), by + fb.Sc(23), title, fb.Sc(13.5f), 1, th.Ink, cw - fb.Sc(20));
                    fb.DrawText(bx + fb.Sc(12), by + fb.Sc(41), FormatDisplayAddress(url, String.Empty), fb.Sc(10.5f), 0, th.Ink2, cw - fb.Sc(20));
                    LiteUiPrimitives.AddHit(fb, hits, bx, by, cw, ch, LiteAction.BrowserPickSuggestion, i, url);
                    LumuiChrome.ClampRecentHits(hits, before, barH, botY);
                }
            }

            Int32 bmRows = (bmShow + cols - 1) / cols;
            y += (bmRows * (ch + gap)) + fb.Sc(14);

            // Recent History
            List<BrowserHistoryEntry> recents = SnapshotHistory(5);
            if (recents.Count > 0)
            {
                if (y + fb.Sc(20) >= barH && y <= botY)
                {
                    fb.DrawText(pad, y + fb.Sc(12), "RECENTLY VISITED", fb.Sc(10), 1, th.InkAccent, fw);
                }

                y += fb.Sc(22);
                Int32 rh = fb.Sc(46);
                for (Int32 i = 0; i < recents.Count; i++)
                {
                    if (y + rh >= barH && y <= botY)
                    {
                        Int32 before = hits.Count;
                        fb.FillRect(pad, y, fw, rh, th.Surface);
                        fb.DrawGlyphCentered(pad + fb.Sc(18), y + (rh / 2), LumuiDesignTokens.Glyphs.History, fb.Sc(12), 3, th.Ink2);
                        fb.DrawText(pad + fb.Sc(36), y + fb.Sc(20), recents[i].Title, fb.Sc(13), 1, th.Ink, fw - fb.Sc(48));
                        fb.DrawText(pad + fb.Sc(36), y + fb.Sc(37), FormatDisplayAddress(recents[i].Url, String.Empty), fb.Sc(10.5f), 0, th.Ink2, fw - fb.Sc(48));
                        LiteUiPrimitives.AddHit(fb, hits, pad, y, fw, rh, LiteAction.BrowserPickSuggestion, i, recents[i].Url);
                        LumuiChrome.ClampRecentHits(hits, before, barH, botY);
                    }

                    y += rh + fb.Sc(6);
                }
            }
        }
        else
        {
            // Live Omnibox suggestions matching typed draft
            List<(Int32 Glyph, String Title, String Sub, String TargetUrl)> sug = BuildOmniboxSuggestions(query);
            Int32 rh = fb.Sc(50);
            for (Int32 i = 0; i < sug.Count; i++)
            {
                if (y + rh >= barH && y <= botY)
                {
                    Int32 before = hits.Count;
                    fb.FillRect(pad, y, fw, rh, th.Surface);
                    if (i == 0) fb.FillRect(pad, y, fb.Sc(3), rh, th.Accent);
                    fb.DrawGlyphCentered(pad + fb.Sc(18), y + (rh / 2), sug[i].Glyph, fb.Sc(13), 3, i == 0 ? th.Accent : th.Ink2);
                    fb.DrawText(pad + fb.Sc(38), y + fb.Sc(22), sug[i].Title, fb.Sc(14), 1, th.Ink, fw - fb.Sc(48));
                    fb.DrawText(pad + fb.Sc(38), y + fb.Sc(40), sug[i].Sub, fb.Sc(11), 0, th.Ink2, fw - fb.Sc(48));
                    LiteUiPrimitives.AddHit(fb, hits, pad, y, fw, rh, LiteAction.BrowserPickSuggestion, i, sug[i].TargetUrl);
                    LumuiChrome.ClampRecentHits(hits, before, barH, botY);
                }

                y += rh + fb.Sc(6);
            }
        }

        _overlayContentH = Math.Max(0, (y - startY) + fb.Sc(14));
        LumuiChrome.DrawScrollbar(fb, th, barH, botY, _overlayContentH, _overlayScrollPx);
        fb.ResetClip();
    }

    private List<(Int32 Glyph, String Title, String Sub, String TargetUrl)> BuildOmniboxSuggestions(String query)
    {
        List<(Int32, String, String, String)> list = [];
        Boolean looksLikeDomain = !query.Contains(' ') && query.Contains('.') && !query.StartsWith('.') && !query.EndsWith('.');
        if (looksLikeDomain)
        {
            String url = NormalizeUserInputToUrl(query);
            list.Add((LumuiDesignTokens.Glyphs.Globe, $"Go to {query}", url, url));
        }

        list.Add((LumuiDesignTokens.Glyphs.Search, $"Search Google for \"{query}\"", "google.nl", BuildGoogleSearchUrl(query)));

        for (Int32 i = 0; i < _bookmarks.Count && list.Count < 8; i++)
        {
            if (_bookmarks[i].Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                _bookmarks[i].Url.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                list.Add((LumuiDesignTokens.Glyphs.Star, _bookmarks[i].Title, FormatDisplayAddress(_bookmarks[i].Url, String.Empty), _bookmarks[i].Url));
            }
        }

        List<BrowserHistoryEntry> hist = SnapshotHistory(40);
        for (Int32 i = 0; i < hist.Count && list.Count < 10; i++)
        {
            if (hist[i].Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                hist[i].Url.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                if (!list.Exists(x => x.Item4.Equals(hist[i].Url, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add((LumuiDesignTokens.Glyphs.History, hist[i].Title, FormatDisplayAddress(hist[i].Url, String.Empty), hist[i].Url));
                }
            }
        }

        return list;
    }

    private void RenderOverflowSheet(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 availBot)
    {
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);

        // Dim scrim backdrop
        fb.FillRect(0, barH, fb.Width, availBot - barH, FramebufferCanvas.Rgba(8, 10, 16, 155));
        LiteUiPrimitives.AddHit(fb, hits, 0, barH, fb.Width, availBot - barH, LiteAction.BrowserToggleOverflow);

        Int32 quickRowH = fb.Sc(64);
        Int32 itemH = fb.Sc(42);
        Int32 rowCount = 9;
        Int32 sheetH = Math.Min(availBot - barH - fb.Sc(24), fb.Sc(22) + quickRowH + (rowCount * itemH) + fb.Sc(12));
        Int32 sheetY = availBot - sheetH;

        fb.FillRect(0, sheetY, fb.Width, sheetH, th.Bg);
        fb.FillRect(0, sheetY, fb.Width, fb.Sc(3), th.Accent);

        // Top 5 monochrome LUMUI quick-action circles (Forward, New Tab, Bookmark, Pin to Start, Copy URL)
        Boolean bookmarked = IsBookmarked(_chromium.CurrentUrl);
        (Int32 Glyph, String Label, String Id, Boolean Disabled, Boolean Filled)[] quickStrip =
        [
            (LumuiDesignTokens.Glyphs.ArrowRight, "Forward",  "forward",   !_chromium.CanGoForward, false),
            (LumuiDesignTokens.Glyphs.Plus,       "New tab",  "new_tab",   false, false),
            (LumuiDesignTokens.Glyphs.Star,       bookmarked ? "Saved" : "Bookmark", "toggle_bm", false, bookmarked),
            (LumuiDesignTokens.Glyphs.Thumbtack,  "Pin",      "pin_start", false, false),
            (LumuiDesignTokens.Glyphs.Copy,       "Copy URL", "copy_url",  false, false)
        ];

        Int32 slotW = fw / quickStrip.Length;
        Int32 qy = sheetY + fb.Sc(10);
        Int32 cr = fb.Sc(17);
        for (Int32 i = 0; i < quickStrip.Length; i++)
        {
            (Int32 Glyph, String Label, String Id, Boolean Disabled, Boolean Filled) q = quickStrip[i];
            Int32 sx = pad + (i * slotW);
            Int32 cx = sx + (slotW / 2);
            Int32 cy = qy + fb.Sc(22);
            UInt32 col = q.Disabled ? th.Hairline : (q.Filled ? th.Accent : th.Ink);
            if (q.Filled)
            {
                fb.FillCircle(cx, cy, cr, th.Accent);
                fb.DrawGlyphCentered(cx, cy, q.Glyph, fb.Sc(13), 4, FramebufferCanvas.Hex(0xFFFFFF));
            }
            else
            {
                fb.CircleOutline(cx, cy, cr, fb.Sc(1.5f), col);
                fb.DrawGlyphCentered(cx, cy, q.Glyph, fb.Sc(13), 3, col);
            }

            Int32 lw = fb.MeasureText(q.Label, fb.Sc(9.5f), 1);
            fb.DrawText(cx - (lw / 2), qy + fb.Sc(53), q.Label, fb.Sc(9.5f), 1, q.Disabled ? th.Hairline : th.Ink2, slotW - fb.Sc(4));
            if (!q.Disabled)
            {
                LiteUiPrimitives.AddHit(fb, hits, sx, qy, slotW, quickRowH, LiteAction.BrowserMenuAction, i, q.Id);
            }
        }

        Int32 y = qy + quickRowH;
        fb.FillRect(pad, y, fw, 1, th.Hairline);
        y += fb.Sc(4);

        Int32 histCount;
        lock (_historyLock) { histCount = _history.Count; }

        // Menu rows in clean editorial LUMUI list style
        (String Id, String Label, String RightText, Int32 Glyph)[] rows =
        [
            ("bookmarks",  "Bookmarks",           _bookmarks.Count.ToString(CultureInfo.InvariantCulture), LumuiDesignTokens.Glyphs.Bookmark),
            ("history",    "History",             histCount.ToString(CultureInfo.InvariantCulture),        LumuiDesignTokens.Glyphs.History),
            ("find",       "Find in page",        String.Empty,                                            LumuiDesignTokens.Glyphs.Search),
            ("desktop",    "Desktop site",        _chromium.DesktopMode ? "On" : "Off",                    LumuiDesignTokens.Glyphs.Display),
            ("dark_web",   "Dark web pages",      _chromium.DarkWebMode ? "On" : "Off",                    LumuiDesignTokens.Glyphs.Moon),
            ("home",       "Home (google.nl)",    String.Empty,                                            LumuiDesignTokens.Glyphs.House),
            ("clear_data", "Clear browsing data", String.Empty,                                            LumuiDesignTokens.Glyphs.Trash),
            ("close_app",  "Close browser",       String.Empty,                                            LumuiDesignTokens.Glyphs.Close)
        ];

        // Zoom inline control row first
        if (y + itemH <= availBot - fb.Sc(4))
        {
            fb.DrawGlyphCentered(pad + fb.Sc(14), y + (itemH / 2), LumuiDesignTokens.Glyphs.MagnifyingPlus, fb.Sc(13), 3, th.Ink2);
            fb.DrawText(pad + fb.Sc(38), y + fb.Sc(26), "Page zoom", fb.Sc(14), 0, th.Ink, fw - fb.Sc(164));

            Int32 zbW = fb.Sc(34);
            Int32 zbH = fb.Sc(28);
            Int32 zby = y + ((itemH - zbH) / 2);
            Int32 plusX = pad + fw - zbW;
            Int32 pctW = fb.Sc(52);
            Int32 pctX = plusX - pctW - fb.Sc(4);
            Int32 minusX = pctX - zbW - fb.Sc(4);

            LiteUiPrimitives.DrawIconButton(fb, hits, minusX, zby, zbW, zbH, th.Surface, th.Hairline, th.Ink, LumuiDesignTokens.Glyphs.Minus, fb.Sc(11), 3, LiteAction.BrowserZoom, -15);
            String zpStr = $"{_zoomPct}%";
            LiteUiPrimitives.DrawButton(fb, hits, pctX, zby, pctW, zbH, th.Surface, th.Hairline, th.InkAccent, zpStr, fb.Sc(12), 1, LiteAction.BrowserZoomReset);
            LiteUiPrimitives.DrawIconButton(fb, hits, plusX, zby, zbW, zbH, th.Surface, th.Hairline, th.Ink, LumuiDesignTokens.Glyphs.Plus, fb.Sc(11), 3, LiteAction.BrowserZoom, +15);

            fb.FillRect(pad, y + itemH - 1, fw, 1, th.Hairline);
            y += itemH;
        }

        for (Int32 i = 0; i < rows.Length && y + itemH <= availBot - fb.Sc(2); i++)
        {
            (String Id, String Label, String RightText, Int32 Glyph) r = rows[i];
            Boolean isToggleOn = r.RightText == "On";
            UInt32 glyphCol = r.Id == "close_app" ? th.Danger : (isToggleOn ? th.Accent : th.Ink2);
            fb.DrawGlyphCentered(pad + fb.Sc(14), y + (itemH / 2), r.Glyph, fb.Sc(13), 3, glyphCol);
            fb.DrawText(pad + fb.Sc(38), y + fb.Sc(26), r.Label, fb.Sc(14), 0, r.Id == "close_app" ? th.Danger : th.Ink, fw - fb.Sc(96));
            if (!String.IsNullOrEmpty(r.RightText))
            {
                Int32 rw = fb.MeasureText(r.RightText, fb.Sc(12), 1);
                fb.DrawText(pad + fw - rw, y + fb.Sc(26), r.RightText, fb.Sc(12), 1, isToggleOn ? th.InkAccent : th.Ink2, rw + 4);
            }

            LiteUiPrimitives.AddHit(fb, hits, pad, y, fw, itemH, LiteAction.BrowserMenuAction, i + 10, r.Id);
            if (i + 1 < rows.Length) fb.FillRect(pad, y + itemH - 1, fw, 1, th.Hairline);
            y += itemH;
        }
    }

    private void RenderSiteInfoSheet(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 availBot)
    {
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);

        fb.FillRect(0, barH, fb.Width, availBot - barH, FramebufferCanvas.Rgba(8, 10, 16, 155));
        LiteUiPrimitives.AddHit(fb, hits, 0, barH, fb.Width, availBot - barH, LiteAction.BrowserToggleSiteInfo);

        Int32 sheetH = fb.Sc(248);
        Int32 sy = availBot - sheetH;
        fb.FillRect(0, sy, fb.Width, sheetH, th.Bg);
        fb.FillRect(0, sy, fb.Width, fb.Sc(3), th.Accent);

        Boolean isHttps = _chromium.CurrentUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        Boolean isFile = _chromium.CurrentUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
        String secTitle = isHttps ? "Connection is secure" : (isFile ? "Local LUMOS document" : "Connection is not secure");
        UInt32 secCol = isHttps ? th.Ok : (isFile ? th.Accent : th.Warn);

        fb.DrawText(pad, sy + fb.Sc(24), "SITE INFORMATION", fb.Sc(10), 1, th.InkAccent, fw - fb.Sc(44));
        LiteUiPrimitives.DrawIconButton(fb, hits, fb.Width - pad - fb.Sc(34), sy + fb.Sc(8), fb.Sc(34), fb.Sc(34), 0, 0, th.Ink2, LumuiDesignTokens.Glyphs.Close, fb.Sc(14), 3, LiteAction.BrowserToggleSiteInfo);

        fb.DrawGlyphCentered(pad + fb.Sc(10), sy + fb.Sc(50), isHttps ? LumuiDesignTokens.Glyphs.Lock : LumuiDesignTokens.Glyphs.Globe, fb.Sc(14), 3, secCol);
        fb.DrawText(pad + fb.Sc(28), sy + fb.Sc(55), secTitle, fb.Sc(16), 2, th.Ink, fw - fb.Sc(34));

        fb.DrawText(pad, sy + fb.Sc(80), _chromium.CurrentTitle, fb.Sc(13), 1, th.Ink, fw);
        fb.DrawText(pad, sy + fb.Sc(98), _chromium.CurrentUrl, fb.Sc(11), 0, th.Ink2, fw);
        fb.DrawText(pad, sy + fb.Sc(113), $"Engine: {_chromium.EngineLabel}", fb.Sc(10), 1, th.InkAccent, fw);
        fb.FillRect(pad, sy + fb.Sc(121), fw, 1, th.Hairline);

        // Quick site action buttons
        Int32 by = sy + fb.Sc(128);
        Int32 bh = fb.Sc(44);
        Int32 gap = fb.Sc(8);
        Int32 halfW = (fw - gap) / 2;
        LumuiChrome.DrawIconLabelButton(fb, hits, pad, by, halfW, bh, th.Surface, th.Hairline, th.Ink, LumuiDesignTokens.Glyphs.Copy, 3, "Copy URL", LiteAction.BrowserCopyUrl);
        LumuiChrome.DrawIconLabelButton(fb, hits, pad + halfW + gap, by, fw - halfW - gap, bh, th.Surface, th.Hairline, th.Ink, LumuiDesignTokens.Glyphs.Thumbtack, 3, "Pin to Start", LiteAction.BrowserPinToStart);

        Int32 by2 = by + bh + fb.Sc(10);
        LumuiChrome.DrawIconLabelButton(fb, hits, pad, by2, halfW, bh, _chromium.DesktopMode ? th.Accent : th.Surface, _chromium.DesktopMode ? 0 : th.Hairline, _chromium.DesktopMode ? FramebufferCanvas.Hex(0xFFFFFF) : th.Ink, LumuiDesignTokens.Glyphs.Display, 3, _chromium.DesktopMode ? "Desktop: On" : "Desktop site", LiteAction.BrowserMenuAction, 0, "desktop");
        LumuiChrome.DrawIconLabelButton(fb, hits, pad + halfW + gap, by2, fw - halfW - gap, bh, _chromium.DarkWebMode ? th.Accent : th.Surface, _chromium.DarkWebMode ? 0 : th.Hairline, _chromium.DarkWebMode ? FramebufferCanvas.Hex(0xFFFFFF) : th.Ink, LumuiDesignTokens.Glyphs.Moon, 3, _chromium.DarkWebMode ? "Dark web: On" : "Dark web", LiteAction.BrowserMenuAction, 0, "dark_web");
    }

    private void RenderJsDialogSheet(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, BrowserJsDialog dlg, Int32 barH, Int32 availBot)
    {
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);

        fb.FillRect(0, barH, fb.Width, availBot - barH, FramebufferCanvas.Rgba(8, 10, 16, 165));

        Boolean isPrompt = dlg.Type.Equals("prompt", StringComparison.OrdinalIgnoreCase);
        Boolean hasCancel = !dlg.Type.Equals("alert", StringComparison.OrdinalIgnoreCase);
        Int32 sheetH = fb.Sc(isPrompt ? 228 : 176);
        Int32 sy = availBot - sheetH;

        fb.FillRect(0, sy, fb.Width, sheetH, th.Bg);
        fb.FillRect(0, sy, fb.Width, fb.Sc(3), th.Accent);

        String host = FormatDisplayAddress(_chromium.CurrentUrl, "Website");
        fb.DrawText(pad, sy + fb.Sc(24), $"{host.ToUpperInvariant()} SAYS", fb.Sc(10), 1, th.InkAccent, fw);
        fb.DrawWrappedText(pad, sy + fb.Sc(46), dlg.Message, fb.Sc(14), 0, th.Ink, fw, fb.Sc(20), 3);

        Int32 btnY = sy + sheetH - fb.Sc(56);
        if (isPrompt)
        {
            Int32 inY = sy + fb.Sc(112);
            Int32 inH = fb.Sc(40);
            fb.FillRect(pad, inY, fw, inH, th.Surface);
            fb.StrokeRect(pad, inY, fw, inH, fb.Sc(1.5f), _jsPromptEditing ? th.Accent : th.Hairline);
            String txt = _jsPromptDraft.Length > 0 ? (_jsPromptEditing ? _jsPromptDraft + "|" : _jsPromptDraft) : "Enter text...";
            fb.DrawText(pad + fb.Sc(12), inY + fb.Sc(25), txt, fb.Sc(14), 0, _jsPromptDraft.Length > 0 ? th.Ink : th.Ink2, fw - fb.Sc(24));
            LiteUiPrimitives.AddHit(fb, hits, pad, inY, fw, inH, LiteAction.BrowserJsDialogAction, 2);
        }

        Int32 bh = fb.Sc(42);
        if (hasCancel)
        {
            Int32 gap = fb.Sc(10);
            Int32 hw = (fw - gap) / 2;
            LiteUiPrimitives.DrawButton(fb, hits, pad, btnY, hw, bh, th.Surface, th.Hairline, th.Ink, "Cancel", fb.Sc(13.5f), 1, LiteAction.BrowserJsDialogAction, 0);
            LiteUiPrimitives.DrawButton(fb, hits, pad + hw + gap, btnY, fw - hw - gap, bh, th.Accent, 0, FramebufferCanvas.Hex(0xFFFFFF), "OK", fb.Sc(13.5f), 1, LiteAction.BrowserJsDialogAction, 1);
        }
        else
        {
            LiteUiPrimitives.DrawButton(fb, hits, pad, btnY, fw, bh, th.Accent, 0, FramebufferCanvas.Hex(0xFFFFFF), "OK", fb.Sc(13.5f), 1, LiteAction.BrowserJsDialogAction, 1);
        }
    }

    private void RenderSelectionFloatingBar(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, BrowserSelectionInfo sel, Int32 barH, Int32 contentBotY)
    {
        Boolean hasText = !String.IsNullOrEmpty(sel.SelectedText);
        Boolean hasLink = !String.IsNullOrEmpty(sel.LinkUrl);
        Boolean hasClipboard = sel.IsEditable && !String.IsNullOrEmpty(ReadClipboardText());

        List<(String Label, LiteAction Action, Boolean Primary)> primaryRow = [];
        if (hasText)
        {
            primaryRow.Add(("Copy", LiteAction.BrowserSelectionCopy, true));
            primaryRow.Add(("Expand", LiteAction.BrowserSelectionExpand, false));
            primaryRow.Add(("All", LiteAction.BrowserSelectionSelectAll, false));
            primaryRow.Add(("Search", LiteAction.BrowserSelectionSearch, false));
        }
        else if (hasLink)
        {
            primaryRow.Add(("Open tab", LiteAction.BrowserSelectionOpenLink, true));
            primaryRow.Add(("Copy link", LiteAction.BrowserSelectionCopyLink, false));
        }

        if (sel.IsEditable)
        {
            if (hasClipboard && primaryRow.Count < 4)
            {
                primaryRow.Add(("Paste", LiteAction.BrowserSelectionPaste, primaryRow.Count == 0));
            }

            if (!hasText && primaryRow.Count < 4)
            {
                primaryRow.Add(("Select all", LiteAction.BrowserSelectionSelectAll, false));
            }
        }

        if (primaryRow.Count == 0)
        {
            return;
        }

        Boolean showLinkRow = hasText && hasLink;
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 maxW = fb.Width - (pad * 2);
        Int32 cardW = Math.Min(maxW, fb.Sc(332));
        Int32 headerH = fb.Sc(28);
        Int32 rowH = fb.Sc(40);
        Int32 linkRowH = showLinkRow ? fb.Sc(36) : 0;
        Int32 cardH = fb.Sc(3) + headerH + rowH + linkRowH;

        Int32 anchorX = sel.AnchorPhysX;
        Int32 cardX = Math.Clamp(anchorX - (cardW / 2), pad, Math.Max(pad, fb.Width - pad - cardW));

        Int32 selTopScreen = barH + sel.RectTopPhys;
        Int32 selBotScreen = barH + sel.RectBottomPhys;
        Int32 gap = fb.Sc(12);
        Int32 cardY = selTopScreen - cardH - gap;
        if (cardY < barH + fb.Sc(8))
        {
            cardY = selBotScreen + gap;
        }

        cardY = Math.Clamp(cardY, barH + fb.Sc(8), Math.Max(barH + fb.Sc(8), contentBotY - cardH - fb.Sc(8)));

        // Subtle LUMUI elevation shadow + crisp surface container + accent rail
        fb.FillRect(cardX + fb.Sc(3), cardY + fb.Sc(4), cardW, cardH, FramebufferCanvas.Rgba(0, 0, 0, 72));
        fb.FillRect(cardX, cardY, cardW, cardH, th.Surface);
        fb.StrokeRect(cardX, cardY, cardW, cardH, Math.Max(1, fb.Sc(1.0f)), th.Hairline);
        fb.FillRect(cardX, cardY, cardW, fb.Sc(3), th.Accent);

        // Preview header + close button
        Int32 hy = cardY + fb.Sc(3);
        String preview = hasText
            ? $"\"{sel.SelectedText.Replace('\n', ' ').Replace('\r', ' ').Trim()}\""
            : (hasLink ? FormatDisplayAddress(sel.LinkUrl, sel.LinkText) : "Text input");
        Int32 closeW = fb.Sc(32);
        fb.DrawText(cardX + fb.Sc(10), hy + fb.Sc(19), preview, fb.Sc(11), 0, th.Ink2, cardW - closeW - fb.Sc(14));
        LiteUiPrimitives.DrawIconButton(fb, hits, cardX + cardW - closeW, hy, closeW, headerH, 0, 0, th.Ink2, LumuiDesignTokens.Glyphs.Close, fb.Sc(11), 3, LiteAction.BrowserSelectionDismiss);
        fb.FillRect(cardX + 1, hy + headerH - 1, cardW - 2, 1, th.Hairline);

        // Primary action strip (Copy | Expand | All | Search)
        Int32 ry = hy + headerH;
        Int32 count = primaryRow.Count;
        Int32 cellW = cardW / count;
        for (Int32 i = 0; i < count; i++)
        {
            (String lbl, LiteAction act, Boolean primary) = primaryRow[i];
            Int32 bx = cardX + (i * cellW);
            Int32 bw = (i == count - 1) ? (cardX + cardW - bx) : cellW;
            if (primary)
            {
                fb.FillRect(bx + 1, ry, bw - (i == count - 1 ? 2 : 1), rowH, th.Accent);
            }

            UInt32 fg = primary ? FramebufferCanvas.Hex(0xFFFFFF) : th.Ink;
            Int32 tw = fb.MeasureText(lbl, fb.Sc(12.5f), primary ? 2 : 1);
            fb.DrawText(bx + Math.Max(fb.Sc(4), (bw - tw) / 2), ry + fb.Sc(25), lbl, fb.Sc(12.5f), primary ? 2 : 1, fg, bw - fb.Sc(6));
            LiteUiPrimitives.AddHit(fb, hits, bx, ry, bw, rowH, act);
            if (i + 1 < count)
            {
                fb.FillRect(bx + bw, ry + fb.Sc(7), 1, rowH - fb.Sc(14), th.Hairline);
            }
        }

        // Secondary link strip when long-pressing text inside a hyperlink
        if (showLinkRow)
        {
            Int32 ly = ry + rowH;
            fb.FillRect(cardX + 1, ly, cardW - 2, 1, th.Hairline);
            Int32 halfW = cardW / 2;
            String openLbl = "Open in new tab";
            Int32 ow = fb.MeasureText(openLbl, fb.Sc(11.5f), 1);
            fb.DrawText(cardX + Math.Max(fb.Sc(6), (halfW - ow) / 2), ly + fb.Sc(23), openLbl, fb.Sc(11.5f), 1, th.InkAccent, halfW - fb.Sc(10));
            LiteUiPrimitives.AddHit(fb, hits, cardX, ly, halfW, linkRowH, LiteAction.BrowserSelectionOpenLink);

            fb.FillRect(cardX + halfW, ly + fb.Sc(6), 1, linkRowH - fb.Sc(12), th.Hairline);

            String copyLinkLbl = "Copy link";
            Int32 cw = fb.MeasureText(copyLinkLbl, fb.Sc(11.5f), 1);
            Int32 rightW = cardW - halfW;
            fb.DrawText(cardX + halfW + Math.Max(fb.Sc(6), (rightW - cw) / 2), ly + fb.Sc(23), copyLinkLbl, fb.Sc(11.5f), 1, th.Ink, rightW - fb.Sc(10));
            LiteUiPrimitives.AddHit(fb, hits, cardX + halfW, ly, rightW, linkRowH, LiteAction.BrowserSelectionCopyLink);
        }
    }

    private static String ReadClipboardText()
    {
        try
        {
            return File.Exists(ClipboardPath) ? File.ReadAllText(ClipboardPath, Encoding.UTF8) : String.Empty;
        }
        catch
        {
            return String.Empty;
        }
    }

    private void RenderLibraryOverlay(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 fw, Int32 barH, Int32 botY)
    {
        fb.FillRect(0, barH, fb.Width, botY - barH, th.Bg);
        fb.SetClip(0, barH, fb.Width, botY);

        Int32 startY = barH - _overlayScrollPx;
        Int32 histCount;
        lock (_historyLock) { histCount = _history.Count; }

        LiteAction extraAct = _libraryTab == 1 && histCount > 0 ? LiteAction.BrowserClearHistory : LiteAction.None;
        Int32 extraGlyph = _libraryTab == 1 && histCount > 0 ? LumuiDesignTokens.Glyphs.Trash : 0;

        Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, startY, "BROWSER", "Library", LiteAction.BrowserToggleBookmarks, LumuiDesignTokens.Glyphs.ArrowLeft, 0, extraAct, extraGlyph, clipTopMinY: barH);
        y = LumuiChrome.DrawPivotHeader(fb, hits, th, y, ["Bookmarks", "History"], _libraryTab, LiteAction.BrowserToggleHistory, clipTopMinY: barH, clipBotMaxY: botY);

        if (_libraryTab == 0)
        {
            if (!IsBookmarked(_chromium.CurrentUrl) && !String.IsNullOrWhiteSpace(_chromium.CurrentUrl))
            {
                Int32 addH = fb.Sc(44);
                if (y + addH >= barH && y <= botY)
                {
                    Int32 before = hits.Count;
                    LumuiChrome.DrawIconLabelButton(fb, hits, pad, y, fw, addH, th.Surface, th.Hairline, th.InkAccent, LumuiDesignTokens.Glyphs.Star, 3, $"Bookmark \"{FormatDisplayAddress(_chromium.CurrentUrl, "current page")}\"", LiteAction.BrowserToggleBookmark);
                    LumuiChrome.ClampRecentHits(hits, before, barH, botY);
                }

                y += addH + fb.Sc(10);
            }

            if (_bookmarks.Count == 0)
            {
                _overlayContentH = 0;
                fb.ResetClip();
                LumuiChrome.DrawEmptyState(fb, hits, th, Math.Max(barH, y), botY, LumuiDesignTokens.Glyphs.Bookmark, "No bookmarks yet");
                return;
            }

            Int32 rh = fb.Sc(58);
            for (Int32 i = 0; i < _bookmarks.Count; i++)
            {
                if (y + rh >= barH && y <= botY)
                {
                    (String title, String url) = _bookmarks[i];
                    Int32 before = hits.Count;
                    fb.FillRect(pad, y, fw, rh, th.Surface);
                    fb.FillRect(pad, y, fb.Sc(3), rh, th.Accent);
                    fb.DrawText(pad + fb.Sc(14), y + fb.Sc(24), title, fb.Sc(14), 1, th.Ink, fw - fb.Sc(58));
                    fb.DrawText(pad + fb.Sc(14), y + fb.Sc(44), FormatDisplayAddress(url, String.Empty), fb.Sc(11), 0, th.Ink2, fw - fb.Sc(58));
                    LiteUiPrimitives.AddHit(fb, hits, pad, y, fw - fb.Sc(46), rh, LiteAction.BrowserOpenBookmark, i, url);
                    LiteUiPrimitives.DrawIconButton(fb, hits, pad + fw - fb.Sc(42), y + fb.Sc(9), fb.Sc(36), fb.Sc(40), 0, 0, th.Ink2, LumuiDesignTokens.Glyphs.Trash, fb.Sc(13), 3, LiteAction.BrowserRemoveBookmark, i);
                    LumuiChrome.ClampRecentHits(hits, before, barH, botY);
                }

                y += rh + fb.Sc(7);
            }
        }
        else
        {
            List<BrowserHistoryEntry> items = SnapshotHistory(MaxHistoryEntries);
            if (items.Count == 0)
            {
                _overlayContentH = 0;
                fb.ResetClip();
                LumuiChrome.DrawEmptyState(fb, hits, th, Math.Max(barH, y), botY, LumuiDesignTokens.Glyphs.History, "No browsing history");
                return;
            }

            Int32 rh = fb.Sc(58);
            for (Int32 i = 0; i < items.Count; i++)
            {
                if (y + rh >= barH && y <= botY)
                {
                    BrowserHistoryEntry he = items[i];
                    Int32 before = hits.Count;
                    fb.FillRect(pad, y, fw, rh, th.Surface);
                    fb.DrawGlyphCentered(pad + fb.Sc(18), y + (rh / 2), LumuiDesignTokens.Glyphs.Globe, fb.Sc(12), 3, th.Ink2);
                    Int32 tw = fb.MeasureText(he.TimeLabel, fb.Sc(10.5f), 0);
                    fb.DrawText(pad + fw - tw - fb.Sc(12), y + fb.Sc(24), he.TimeLabel, fb.Sc(10.5f), 0, th.Ink2, tw + 6);
                    fb.DrawText(pad + fb.Sc(38), y + fb.Sc(24), he.Title, fb.Sc(14), 1, th.Ink, fw - tw - fb.Sc(60));
                    fb.DrawText(pad + fb.Sc(38), y + fb.Sc(44), FormatDisplayAddress(he.Url, String.Empty), fb.Sc(11), 0, th.Ink2, fw - fb.Sc(52));
                    LiteUiPrimitives.AddHit(fb, hits, pad, y, fw, rh, LiteAction.BrowserOpenHistory, i, he.Url);
                    LumuiChrome.ClampRecentHits(hits, before, barH, botY);
                }

                y += rh + fb.Sc(7);
            }
        }

        _overlayContentH = Math.Max(0, (y - startY) + fb.Sc(16));
        LumuiChrome.DrawScrollbar(fb, th, barH, botY, _overlayContentH, _overlayScrollPx);
        fb.ResetClip();
    }

    private void RenderTabsOverlay(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 pad, Int32 fw, Int32 barH, Int32 botY)
    {
        fb.FillRect(0, barH, fb.Width, botY - barH, th.Bg);
        fb.SetClip(0, barH, fb.Width, botY);

        List<ChromiumTabInfo> tabCopy;
        lock (_chromium.Tabs) { tabCopy = [.. _chromium.Tabs]; }

        Int32 startY = barH - _overlayScrollPx;
        Int32 y = LumuiChrome.DrawPageHeader(
            fb, hits, th, startY, "BROWSER",
            tabCopy.Count == 1 ? "1 tab" : $"{tabCopy.Count} tabs",
            LiteAction.BrowserToggleTabs, LumuiDesignTokens.Glyphs.ArrowLeft, 0,
            LiteAction.BrowserNewTab, LumuiDesignTokens.Glyphs.Plus, clipTopMinY: barH);

        // 2-column portrait / 3-column landscape visual tab card grid (matching Open Apps aesthetic!)
        Int32 cols = fb.Width >= fb.Sc(580) ? 3 : 2;
        Int32 gap = fb.Sc(10);
        Int32 cardW = (fw - (gap * (cols - 1))) / cols;
        Int32 hdrH = fb.Sc(42);
        Int32 previewH = fb.Sc(138);
        Int32 cardH = hdrH + previewH;

        for (Int32 i = 0; i < tabCopy.Count; i++)
        {
            Int32 col = i % cols;
            Int32 row = i / cols;
            Int32 cx = pad + (col * (cardW + gap));
            Int32 cy = y + (row * (cardH + gap));
            if (cy + cardH < barH || cy > botY) continue;

            ChromiumTabInfo t = tabCopy[i];
            Boolean active = t.Id == _chromium.ActiveTargetId;
            Int32 before = hits.Count;

            fb.FillRect(cx, cy, cardW, cardH, th.Surface);
            fb.StrokeRect(cx, cy, cardW, cardH, active ? fb.Sc(2.0f) : Math.Max(1, fb.Sc(1.0f)), active ? th.Accent : th.Hairline);
            fb.FillRect(cx, cy, cardW, fb.Sc(3), active ? th.Accent : th.Hairline);

            Int32 closeW = tabCopy.Count > 1 ? fb.Sc(32) : fb.Sc(8);
            fb.DrawText(cx + fb.Sc(10), cy + fb.Sc(21), t.Title, fb.Sc(12.5f), 1, th.Ink, cardW - closeW - fb.Sc(12));
            fb.DrawText(cx + fb.Sc(10), cy + fb.Sc(36), FormatDisplayAddress(t.Url, String.Empty), fb.Sc(10), 0, th.Ink2, cardW - closeW - fb.Sc(12));

            if (tabCopy.Count > 1)
            {
                LiteUiPrimitives.DrawIconButton(fb, hits, cx + cardW - fb.Sc(30), cy + fb.Sc(4), fb.Sc(28), fb.Sc(34), 0, 0, th.Ink2, LumuiDesignTokens.Glyphs.Close, fb.Sc(11.5f), 3, LiteAction.BrowserCloseTab, i, t.Id);
            }

            Int32 py = cy + hdrH;
            fb.FillRect(cx + 1, py, cardW - 2, 1, th.Hairline);

            if (_tabThumbs.TryGetValue(t.Id, out RgbaImage? thumb) && thumb.Width > 0 && thumb.Height > 0)
            {
                Int32 bw = Math.Min(cardW - 2, thumb.Width);
                Int32 bh = Math.Min(previewH - 1, thumb.Height);
                fb.BlitOpaqueClipped(thumb, cx + 1, py + 1, bw, bh);
            }
            else
            {
                fb.FillRect(cx + 1, py + 1, cardW - 2, previewH - 2, th.Surface2);
                fb.DrawGlyphCentered(cx + (cardW / 2), py + (previewH / 2), LumuiDesignTokens.Glyphs.Globe, fb.Sc(26), 3, th.Ink2);
            }

            LiteUiPrimitives.AddHit(fb, hits, cx, cy, cardW - (tabCopy.Count > 1 ? fb.Sc(32) : 0), hdrH, LiteAction.BrowserSelectTab, i, t.Id);
            LiteUiPrimitives.AddHit(fb, hits, cx, py, cardW, previewH, LiteAction.BrowserSelectTab, i, t.Id);
            LumuiChrome.ClampRecentHits(hits, before, barH, botY);
        }

        Int32 totalRows = Math.Max(1, (tabCopy.Count + cols - 1) / cols);
        y += (totalRows * (cardH + gap)) + fb.Sc(10);

        if (tabCopy.Count > 1 && y + fb.Sc(42) >= barH && y <= botY)
        {
            Int32 before = hits.Count;
            LumuiChrome.DrawIconLabelButton(fb, hits, pad, y, fw, fb.Sc(42), th.Surface, th.Hairline, th.Ink, LumuiDesignTokens.Glyphs.Trash, 3, "Close all tabs", LiteAction.BrowserCloseAllTabs);
            LumuiChrome.ClampRecentHits(hits, before, barH, botY);
            y += fb.Sc(50);
        }

        _overlayContentH = Math.Max(0, (y - startY) + fb.Sc(16));
        LumuiChrome.DrawScrollbar(fb, th, barH, botY, _overlayContentH, _overlayScrollPx);
        fb.ResetClip();
    }

    private void CaptureActiveTabThumb(Boolean persistStartTile = false)
    {
        if (String.IsNullOrEmpty(_chromium.ActiveTargetId)) return;
        Int32 cardW = Math.Max(120, (_viewportW - _rt.Display.Canvas.Sc(46)) / 2);
        Int32 thumbH = Math.Max(100, _rt.Display.Canvas.Sc(138));
        RgbaImage? thumb = _chromium.CaptureTabThumbnail(cardW, thumbH);
        if (thumb is not null)
        {
            _tabThumbs[_chromium.ActiveTargetId] = thumb;
            if (persistStartTile && OperatingSystem.IsLinux())
            {
                // If user configured a dedicated monitored URL on the Browser live tile, never clobber it!
                StartTilePrefs? brPrefs = LumosTilePrefsStore.Get("browser");
                if (brPrefs is not null && !String.IsNullOrWhiteSpace(brPrefs.WebUrl))
                {
                    return;
                }

                try
                {
                    Directory.CreateDirectory("/data/lumos");
                    RgbaImage? tilePreview = _chromium.CaptureTabThumbnail(420, 420);
                    if (tilePreview is not null)
                    {
                        String tmpPng = "/data/lumos/browser_tile_preview.tmp.png";
                        if (FramebufferCanvas.SavePng(tmpPng, tilePreview))
                        {
                            File.Move(tmpPng, "/data/lumos/browser_tile_preview.png", overwrite: true);
                        }
                    }

                    String cleanTitle = (_chromium.CurrentTitle ?? String.Empty).Replace('|', ' ').Replace('\n', ' ').Replace('\r', ' ').Trim();
                    String cleanUrl = (_chromium.CurrentUrl ?? DefaultHomeUrl).Replace('|', ' ').Trim();
                    Int32 tabCnt;
                    lock (_chromium.Tabs) { tabCnt = Math.Max(1, _chromium.Tabs.Count); }
                    File.WriteAllText("/data/lumos/browser_tile_meta.cfg", $"{cleanTitle}|{cleanUrl}|{tabCnt}\n");
                }
                catch { }
            }
        }
    }

    private void CloseFindBar()
    {
        _findOpen = false;
        _findEditing = false;
        _findQuery = String.Empty;
        _chromium.ClearFindInPage();
    }

    public Boolean HandleAction(HitBox hit, Int32 tapX = 0, Int32 tapY = 0)
    {
        switch (hit.Action)
        {
            case LiteAction.BrowserFocusUrl:
            {
                _overflowOpen = false;
                _siteInfoOpen = false;
                if (hit.Param == 0)
                {
                    _urlEditOpen = false;
                    _urlAllSelected = false;
                }
                else if (hit.Param == 2)
                {
                    // Second tap inside URL box deselects so user can append/edit end
                    _urlAllSelected = false;
                }
                else
                {
                    _overlayMode = 0;
                    _overlayScrollPx = 0;
                    _findEditing = false;
                    _urlEditOpen = true;
                    _urlAllSelected = true;
                    _urlDraft = _chromium.CurrentUrl;
                }

                return true;
            }
            case LiteAction.BrowserClearUrl:
                _urlDraft = String.Empty;
                _urlAllSelected = false;
                return true;
            case LiteAction.BrowserGoUrl:
            {
                _urlEditOpen = false;
                _urlAllSelected = false;
                String target = NormalizeUserInputToUrl(_urlDraft);
                _chromium.Navigate(target);
                return true;
            }
            case LiteAction.BrowserPickSuggestion:
            {
                _urlEditOpen = false;
                _urlAllSelected = false;
                _overlayMode = 0;
                if (!String.IsNullOrEmpty(hit.StrParam))
                {
                    _chromium.Navigate(hit.StrParam);
                }

                return true;
            }
            case LiteAction.BrowserOpenLink:
            {
                _overflowOpen = false;
                _siteInfoOpen = false;
                if (_chromium.ActiveSelection is not null)
                {
                    _chromium.ClearSelection();
                    return true;
                }

                if (_urlEditOpen)
                {
                    _urlEditOpen = false;
                    _urlAllSelected = false;
                    return true;
                }

                if (_findEditing)
                {
                    _findEditing = false;
                }

                Int32 relX = Math.Clamp(tapX, 0, Math.Max(0, _viewportW - 1));
                Int32 relY = Math.Clamp(tapY - _viewportTopY, 0, Math.Max(0, _viewportH - 1));
                _chromium.SendTap(relX, relY);
                return true;
            }
            case LiteAction.BrowserSelectionCopy:
            {
                BrowserSelectionInfo? sel = _chromium.ActiveSelection;
                String text = sel?.SelectedText ?? String.Empty;
                if (!String.IsNullOrEmpty(text))
                {
                    try { File.WriteAllText(ClipboardPath, text, Encoding.UTF8); } catch { }
                    _rt.Display.ShowToast("browser", "Browser", "Copied to clipboard");
                }

                _chromium.ClearSelection();
                return true;
            }
            case LiteAction.BrowserSelectionExpand:
                _chromium.ExpandSelection();
                return true;
            case LiteAction.BrowserSelectionSelectAll:
                _chromium.SelectAllText();
                return true;
            case LiteAction.BrowserSelectionSearch:
            {
                String q = _chromium.ActiveSelection?.SelectedText ?? String.Empty;
                _chromium.ClearSelection();
                if (!String.IsNullOrWhiteSpace(q))
                {
                    CaptureActiveTabThumb();
                    _chromium.CreateNewTab(BuildGoogleSearchUrl(q.Length > 160 ? q[..160] : q));
                }

                return true;
            }
            case LiteAction.BrowserSelectionOpenLink:
            {
                String link = _chromium.ActiveSelection?.LinkUrl ?? String.Empty;
                _chromium.ClearSelection();
                if (!String.IsNullOrWhiteSpace(link))
                {
                    CaptureActiveTabThumb();
                    _chromium.CreateNewTab(link);
                }

                return true;
            }
            case LiteAction.BrowserSelectionCopyLink:
            {
                String link = _chromium.ActiveSelection?.LinkUrl ?? String.Empty;
                _chromium.ClearSelection();
                if (!String.IsNullOrWhiteSpace(link))
                {
                    try { File.WriteAllText(ClipboardPath, link, Encoding.UTF8); } catch { }
                    _rt.Display.ShowToast("browser", "Browser", "Link copied");
                }

                return true;
            }
            case LiteAction.BrowserSelectionPaste:
            {
                String clip = ReadClipboardText();
                _chromium.ClearSelection();
                if (!String.IsNullOrEmpty(clip))
                {
                    _chromium.SendInsertText(clip);
                }

                return true;
            }
            case LiteAction.BrowserSelectionDismiss:
                _chromium.ClearSelection();
                return true;
            case LiteAction.BrowserBack:
                _overflowOpen = false;
                _siteInfoOpen = false;
                if (_overlayMode != 0)
                {
                    _overlayMode = 0;
                    _overlayScrollPx = 0;
                }
                else if (_chromium.CanGoBack)
                {
                    _chromium.GoBack();
                }

                return true;
            case LiteAction.BrowserForward:
                _overflowOpen = false;
                _siteInfoOpen = false;
                if (_chromium.CanGoForward) _chromium.GoForward();
                return true;
            case LiteAction.BrowserReload:
                _overflowOpen = false;
                _siteInfoOpen = false;
                if (!_chromium.IsReady && !_chromium.IsStarting)
                {
                    _chromium.Start(_chromium.CurrentUrl, _viewportW, _viewportH, ComputeEffectiveDpr());
                }
                else
                {
                    _chromium.Reload();
                }

                return true;
            case LiteAction.BrowserStop:
                _chromium.StopLoading();
                return true;
            case LiteAction.BrowserHome:
                _overflowOpen = false;
                _siteInfoOpen = false;
                _overlayMode = 0;
                _urlEditOpen = false;
                _urlAllSelected = false;
                _chromium.Navigate(DefaultHomeUrl);
                return true;
            case LiteAction.BrowserToggleOverflow:
                _siteInfoOpen = false;
                _overflowOpen = !_overflowOpen;
                return true;
            case LiteAction.BrowserToggleSiteInfo:
                _overflowOpen = false;
                _siteInfoOpen = !_siteInfoOpen;
                return true;
            case LiteAction.BrowserMenuAction:
                return HandleOverflowMenuAction(hit.StrParam ?? String.Empty);
            case LiteAction.BrowserToggleBookmarks:
                _overflowOpen = false;
                _siteInfoOpen = false;
                _urlEditOpen = false;
                _urlAllSelected = false;
                _overlayScrollPx = 0;
                _libraryTab = 0;
                _overlayMode = _overlayMode == 1 ? 0 : 1;
                return true;
            case LiteAction.BrowserToggleHistory:
                _overlayScrollPx = 0;
                _libraryTab = Math.Clamp(hit.Param, 0, 1);
                return true;
            case LiteAction.BrowserToggleBookmark:
                _overflowOpen = false;
                ToggleBookmark(_chromium.CurrentTitle, _chromium.CurrentUrl);
                return true;
            case LiteAction.BrowserOpenBookmark:
            case LiteAction.BrowserOpenHistory:
                _overlayMode = 0;
                _overlayScrollPx = 0;
                if (!String.IsNullOrEmpty(hit.StrParam)) _chromium.Navigate(hit.StrParam);
                return true;
            case LiteAction.BrowserRemoveBookmark:
                if (hit.Param >= 0 && hit.Param < _bookmarks.Count)
                {
                    _bookmarks.RemoveAt(hit.Param);
                    SaveBookmarks();
                }

                return true;
            case LiteAction.BrowserClearHistory:
                ClearHistory();
                _rt.Display.ShowToast("browser", "Browser", "History cleared");
                return true;
            case LiteAction.BrowserToggleTabs:
                _overflowOpen = false;
                _siteInfoOpen = false;
                _urlEditOpen = false;
                _urlAllSelected = false;
                _overlayScrollPx = 0;
                if (_overlayMode != 2) CaptureActiveTabThumb();
                _overlayMode = _overlayMode == 2 ? 0 : 2;
                return true;
            case LiteAction.BrowserNewTab:
                _overflowOpen = false;
                _siteInfoOpen = false;
                CaptureActiveTabThumb();
                _overlayMode = 0;
                _chromium.CreateNewTab(DefaultHomeUrl);
                return true;
            case LiteAction.BrowserSelectTab:
                CaptureActiveTabThumb();
                _overlayMode = 0;
                _overlayScrollPx = 0;
                if (!String.IsNullOrEmpty(hit.StrParam)) _chromium.SwitchTab(hit.StrParam);
                return true;
            case LiteAction.BrowserCloseTab:
                if (!String.IsNullOrEmpty(hit.StrParam))
                {
                    _tabThumbs.Remove(hit.StrParam);
                    _chromium.CloseTab(hit.StrParam);
                }

                return true;
            case LiteAction.BrowserCloseAllTabs:
                _tabThumbs.Clear();
                _overlayMode = 0;
                _overlayScrollPx = 0;
                _chromium.CloseAllTabsExceptNew(DefaultHomeUrl);
                return true;
            case LiteAction.BrowserZoom:
                _zoomPct = Math.Clamp(_zoomPct + hit.Param, 70, 160);
                _chromium.ResizeViewport(_viewportW, _viewportH, ComputeEffectiveDpr());
                return true;
            case LiteAction.BrowserZoomReset:
                _zoomPct = 100;
                _chromium.ResizeViewport(_viewportW, _viewportH, ComputeEffectiveDpr());
                return true;
            case LiteAction.BrowserToggleFind:
                _overflowOpen = false;
                _siteInfoOpen = false;
                _overlayMode = 0;
                _urlEditOpen = false;
                _findOpen = true;
                _findEditing = true;
                return true;
            case LiteAction.BrowserFindNext:
                _findEditing = false;
                _chromium.FindStep(+1);
                return true;
            case LiteAction.BrowserFindPrev:
                _findEditing = false;
                _chromium.FindStep(-1);
                return true;
            case LiteAction.BrowserFindClose:
                CloseFindBar();
                return true;
            case LiteAction.BrowserToggleDarkWeb:
                _chromium.SetDarkWebMode(!_chromium.DarkWebMode);
                return true;
            case LiteAction.BrowserCopyUrl:
                _overflowOpen = false;
                _siteInfoOpen = false;
                try { File.WriteAllText(ClipboardPath, _chromium.CurrentUrl); } catch { }
                _rt.Display.ShowToast("browser", "Browser", "URL copied");
                return true;
            case LiteAction.BrowserPinToStart:
                _overflowOpen = false;
                _siteInfoOpen = false;
                PinCurrentSiteToStart();
                return true;
            case LiteAction.BrowserClearData:
                _overflowOpen = false;
                _chromium.ClearBrowsingData();
                ClearHistory();
                _rt.Display.ShowToast("browser", "Browser", "Browsing data cleared");
                return true;
            case LiteAction.BrowserJsDialogAction:
                if (hit.Param == 2)
                {
                    _jsPromptEditing = true;
                    if (String.IsNullOrEmpty(_jsPromptDraft) && _chromium.PendingDialog is { } pd)
                    {
                        _jsPromptDraft = pd.DefaultPrompt;
                    }
                }
                else
                {
                    _jsPromptEditing = false;
                    _chromium.ResolveJsDialog(accept: hit.Param == 1, promptText: _jsPromptDraft);
                    _jsPromptDraft = String.Empty;
                }

                return true;
            case LiteAction.KeyChar:
            {
                String ch = hit.Param > 0 ? ((Char)hit.Param).ToString() : (hit.StrParam ?? String.Empty);
                if (String.IsNullOrEmpty(ch)) return true;
                if (_chromium.PendingDialog is not null && _jsPromptEditing)
                {
                    _jsPromptDraft += ch;
                    return true;
                }

                if (_urlEditOpen)
                {
                    if (_urlAllSelected)
                    {
                        _urlDraft = ch;
                        _urlAllSelected = false;
                    }
                    else
                    {
                        _urlDraft += ch;
                    }

                    _overlayScrollPx = 0;
                    return true;
                }

                if (_findOpen && _findEditing)
                {
                    _findQuery += ch;
                    _chromium.FindInPage(_findQuery);
                    return true;
                }

                if (_chromium.EditableFocused)
                {
                    _chromium.SendInsertText(ch);
                    return true;
                }

                return false;
            }
            case LiteAction.KeyBackspace:
                if (_chromium.PendingDialog is not null && _jsPromptEditing)
                {
                    if (_jsPromptDraft.Length > 0) _jsPromptDraft = _jsPromptDraft[..^1];
                    return true;
                }

                if (_urlEditOpen)
                {
                    if (_urlAllSelected)
                    {
                        _urlDraft = String.Empty;
                        _urlAllSelected = false;
                    }
                    else if (_urlDraft.Length > 0)
                    {
                        _urlDraft = _urlDraft[..^1];
                    }

                    _overlayScrollPx = 0;
                    return true;
                }

                if (_findOpen && _findEditing)
                {
                    if (_findQuery.Length > 0)
                    {
                        _findQuery = _findQuery[..^1];
                        _chromium.FindInPage(_findQuery);
                    }

                    return true;
                }

                if (_chromium.EditableFocused)
                {
                    _chromium.SendSpecialKey("Backspace", "Backspace", 8);
                    return true;
                }

                return false;
            case LiteAction.KeyEnter:
                if (_chromium.PendingDialog is not null && _jsPromptEditing)
                {
                    _jsPromptEditing = false;
                    _chromium.ResolveJsDialog(accept: true, promptText: _jsPromptDraft);
                    _jsPromptDraft = String.Empty;
                    return true;
                }

                if (_urlEditOpen)
                {
                    _urlEditOpen = false;
                    _urlAllSelected = false;
                    String target = NormalizeUserInputToUrl(_urlDraft);
                    _chromium.Navigate(target);
                    return true;
                }

                if (_findOpen && _findEditing)
                {
                    _findEditing = false;
                    _chromium.FindInPage(_findQuery);
                    return true;
                }

                if (_chromium.EditableFocused)
                {
                    _chromium.SendSpecialKey("Enter", "Enter", 13, "\r");
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    private Boolean HandleOverflowMenuAction(String id)
    {
        _overflowOpen = false;
        switch (id)
        {
            case "forward": return HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserForward));
            case "new_tab": return HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserNewTab));
            case "bookmarks":
                _overlayMode = 1;
                _libraryTab = 0;
                _overlayScrollPx = 0;
                return true;
            case "history":
                _overlayMode = 1;
                _libraryTab = 1;
                _overlayScrollPx = 0;
                return true;
            case "toggle_bm": return HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserToggleBookmark));
            case "find": return HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserToggleFind));
            case "desktop":
                _siteInfoOpen = false;
                _chromium.SetDesktopMode(!_chromium.DesktopMode);
                return true;
            case "dark_web":
                _siteInfoOpen = false;
                _chromium.SetDarkWebMode(!_chromium.DarkWebMode);
                return true;
            case "pin_start": return HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserPinToStart));
            case "copy_url": return HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserCopyUrl));
            case "home": return HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserHome));
            case "clear_data": return HandleAction(new HitBox(0, 0, 0, 0, LiteAction.BrowserClearData));
            case "close_app":
                _chromium.StopDaemon();
                _rt.System.RequestCloseApp();
                return true;
            default:
                return true;
        }
    }

    private void PinCurrentSiteToStart()
    {
        String url = _chromium.CurrentUrl;
        if (String.IsNullOrWhiteSpace(url)) return;
        String title = String.IsNullOrWhiteSpace(_chromium.CurrentTitle) ? FormatDisplayAddress(url, "Website") : _chromium.CurrentTitle;
        if (title.Length > 22) title = title[..22].Trim();

        String siteAppId = LumosPinnedSitesStore.PinSite(title, url);
        _rt.Storage.StartLayout.Load();
        if (_rt.Storage.StartLayout.TryPinApp(siteAppId, out _, out Int32 placedPage))
        {
            String msg = placedPage == 0 ? $"Pinned {title} to Start" : $"Pinned {title} to Page {placedPage + 1}";
            LumosToastBridge.Emit("browser", "Browser", msg);
            _rt.Display.ShowToast("browser", "Browser", msg);
        }
        else if (_rt.Storage.StartLayout.IsPinned(siteAppId))
        {
            _rt.Display.ShowToast("browser", "Browser", "Already pinned to Start");
        }
        else
        {
            _rt.Display.ShowToast("browser", "Browser", "Start screen is full");
        }
    }

    internal static String FormatDisplayAddress(String url, String fallbackTitle)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && !String.IsNullOrEmpty(u.Host))
        {
            String host = u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..] : u.Host;
            String path = u.AbsolutePath.TrimEnd('/');
            return String.IsNullOrEmpty(path) ? host : host + path;
        }

        return String.IsNullOrEmpty(fallbackTitle) ? url : fallbackTitle;
    }

    private void LoadBookmarks()
    {
        _bookmarks.Clear();
        try
        {
            if (File.Exists(BookmarksPath))
            {
                String[] lines = File.ReadAllLines(BookmarksPath, Encoding.UTF8);
                for (Int32 i = 0; i < lines.Length; i++)
                {
                    Int32 sep = lines[i].IndexOf('|');
                    if (sep > 0 && sep + 1 < lines[i].Length)
                    {
                        _bookmarks.Add((lines[i][..sep].Trim(), lines[i][(sep + 1)..].Trim()));
                    }
                }
            }
        }
        catch { }

        if (_bookmarks.Count == 0)
        {
            _bookmarks.Add(("Google", "https://www.google.nl"));
            _bookmarks.Add(("Wikipedia", "https://en.m.wikipedia.org"));
            _bookmarks.Add(("NOS Nieuws", "https://nos.nl"));
            _bookmarks.Add(("NU.nl", "https://www.nu.nl"));
            _bookmarks.Add(("Tweakers", "https://tweakers.net"));
            _bookmarks.Add(("BBC News", "https://www.bbc.com/news"));
            _bookmarks.Add(("GitHub", "https://github.com"));
            _bookmarks.Add(("GSMArena", "https://m.gsmarena.com"));
        }
    }

    private Boolean IsBookmarked(String url)
    {
        for (Int32 i = 0; i < _bookmarks.Count; i++)
        {
            if (_bookmarks[i].Url.Equals(url, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private void ToggleBookmark(String title, String url)
    {
        Int32 idx = _bookmarks.FindIndex(b => b.Url.Equals(url, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            _bookmarks.RemoveAt(idx);
            _rt.Display.ShowToast("browser", "Browser", "Bookmark removed");
        }
        else
        {
            _bookmarks.Insert(0, (String.IsNullOrWhiteSpace(title) ? FormatDisplayAddress(url, "Bookmark") : title, url));
            _rt.Display.ShowToast("browser", "Browser", "Bookmark saved");
        }

        SaveBookmarks();
    }

    private void SaveBookmarks()
    {
        try
        {
            Directory.CreateDirectory("/data/lumos");
            StringBuilder sb = new();
            for (Int32 i = 0; i < _bookmarks.Count; i++)
            {
                sb.Append(_bookmarks[i].Title.Replace('|', ' '))
                  .Append('|')
                  .Append(_bookmarks[i].Url)
                  .Append('\n');
            }

            File.WriteAllText(BookmarksPath, sb.ToString());
        }
        catch { }
    }

    private void LoadHistory()
    {
        lock (_historyLock)
        {
            _history.Clear();
            try
            {
                if (File.Exists(HistoryPath))
                {
                    String[] lines = File.ReadAllLines(HistoryPath, Encoding.UTF8);
                    for (Int32 i = 0; i < lines.Length && _history.Count < MaxHistoryEntries; i++)
                    {
                        String[] p = lines[i].Split('|');
                        if (p.Length >= 3)
                        {
                            _history.Add(new BrowserHistoryEntry(p[0].Trim(), p[1].Trim(), p[2].Trim()));
                        }
                    }
                }
            }
            catch { }
        }
    }

    private void RecordHistoryVisit(String title, String url)
    {
        String cleanTitle = (String.IsNullOrWhiteSpace(title) ? FormatDisplayAddress(url, url) : title).Replace('|', ' ').Replace('\n', ' ').Replace('\r', ' ');
        String timeLbl = LumosClockSettings.FormatTime(LumosClockSettings.GetLocalNow());
        lock (_historyLock)
        {
            Int32 dup = _history.FindIndex(h => h.Url.Equals(url, StringComparison.OrdinalIgnoreCase));
            if (dup >= 0) _history.RemoveAt(dup);
            _history.Insert(0, new BrowserHistoryEntry(cleanTitle, url, timeLbl));
            if (_history.Count > MaxHistoryEntries) _history.RemoveRange(MaxHistoryEntries, _history.Count - MaxHistoryEntries);
            SaveHistoryLocked();
        }
    }

    private void ClearHistory()
    {
        lock (_historyLock)
        {
            _history.Clear();
            SaveHistoryLocked();
        }
    }

    private List<BrowserHistoryEntry> SnapshotHistory(Int32 max)
    {
        lock (_historyLock)
        {
            Int32 n = Math.Min(max, _history.Count);
            List<BrowserHistoryEntry> copy = new(n);
            for (Int32 i = 0; i < n; i++) copy.Add(_history[i]);
            return copy;
        }
    }

    private void SaveHistoryLocked()
    {
        try
        {
            Directory.CreateDirectory("/data/lumos");
            StringBuilder sb = new();
            for (Int32 i = 0; i < _history.Count; i++)
            {
                sb.Append(_history[i].Title)
                  .Append('|')
                  .Append(_history[i].Url)
                  .Append('|')
                  .Append(_history[i].TimeLabel)
                  .Append('\n');
            }

            File.WriteAllText(HistoryPath, sb.ToString());
        }
        catch { }
    }

    public void Dispose()
    {
        _chromium.Dispose();
    }
}
