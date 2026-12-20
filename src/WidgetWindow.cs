using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using static AlbumArtWidget.NativeMethods;
using ShapePath = System.Windows.Shapes.Path;   // System.IO.Path is also in scope

namespace AlbumArtWidget;

/// <summary>
/// The widget on the taskbar. Collapsed: only the album art. Expanded (briefly on first play / track change,
/// or while hovered): title, artist, playback buttons and a progress bar slide out next to the art.
///
/// The WPF content lives in an <see cref="HwndSource"/> that is normally a transparent child window of the
/// taskbar itself, so it stays visible whenever the taskbar is (Windows 11 lifts the taskbar above ordinary
/// "always on top" windows while Start or Search is open). Vertical taskbars, or the user's choice, use a
/// floating always-on-top window instead. Either way the window is only as big as what is drawn, so it never
/// blocks clicks on taskbar buttons next to it.
/// </summary>
internal sealed class WidgetWindow
{
    // Sizes in device-independent pixels.
    const double MaxInfoWidth = 260;  // the part that slides out; longer titles scroll
    const double MinInfoWidth = 150;  // short titles still leave room for the buttons and a usable progress bar
    const double TextMarginLeft = 10, TextMarginRight = 4, ButtonsMarginRight = 4;
    const double ArtPadding = 4;      // gap between the art and the edge of the pill; the progress ring lives here
    const double ButtonSize = 26;
    const double TrayGap = 6;         // gap between the art and the system tray (automatic position)

    static readonly FontFamily TextFont = new("Segoe UI Variable Text, Segoe UI, Microsoft JhengHei UI");
    static readonly FontFamily MenuFont = new("Segoe UI, Microsoft JhengHei UI");
    static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    const string GlyphPlay = "\uE768", GlyphPause = "\uE769", GlyphPrevious = "\uE892", GlyphNext = "\uE893", GlyphMusic = "\uE8D6";

    readonly WidgetSettings _settings;
    readonly MediaWatcher _media;

    // ---- Visual tree ----
    readonly Grid _root = new();
    readonly Border _pill = new();
    readonly Border _pillBackground = new();
    readonly Grid _pillGrid = new();
    readonly Grid _artSlot = new();              // the art plus the progress ring around it
    readonly ShapePath _ringProgress = new();    // played part, clockwise from the top
    readonly Border _art = new();
    readonly ImageBrush _artBrush = new() { Stretch = Stretch.UniformToFill };
    readonly TextBlock _artPlaceholder = new();
    readonly Border _statusBadge = new();        // play / pause indicator in the corner of the art
    readonly StackPanel _equalizer = new();      // three bouncing bars while playing
    readonly Border[] _equalizerBars = { new(), new(), new() };
    readonly ScaleTransform[] _barScales = { new(1, 0.6), new(1, 1), new(1, 0.75) };
    readonly StackPanel _pauseIcon = new();      // two bars while paused
    readonly Border[] _pauseBars = { new(), new() };
    readonly Border _infoClip = new();
    readonly Grid _info = new();
    readonly Canvas _titleViewport = new();
    readonly TextBlock _title = new();
    readonly TranslateTransform _titleShift = new();
    readonly TextBlock _artist = new();
    readonly Border _prevButton, _playButton, _nextButton;
    readonly TextBlock _playGlyph;
    readonly Grid _progressHit = new();
    readonly Border _progressFill = new();

    // ---- Theme brushes (kept mutable so a light/dark switch recolors everything in place) ----
    readonly SolidColorBrush _panelBrush = new(), _outlineBrush = new(), _textBrush = new(), _subTextBrush = new(),
        _hoverBrush = new(), _trackBrush = new(), _fillBrush = new(), _placeholderBrush = new(), _ringBrush = new();

    // Progress ring geometry (DIP), rebuilt when the art size changes.
    double _ringPerimeter, _ringThickness = 2, _ringVisibleShown = -1;

    // ---- Timers ----
    readonly DispatcherTimer _tick;        // taskbar position / fullscreen / z-order / progress
    readonly DispatcherTimer _flashTimer;  // end of the "new track" expansion
    readonly DispatcherTimer _leaveTimer;  // small delay before collapsing after the mouse leaves
    readonly DispatcherTimer _hideGrace;   // players report "stopped" for a moment between tracks

    // ---- Host window ----
    Dispatcher Dispatcher { get; } = Dispatcher.CurrentDispatcher;
    HwndSource? _source;
    Border? _rootHolder;
    IntPtr _hwnd;
    IntPtr _hostParent;                       // the taskbar we are embedded in, or zero when floating
    bool _embedded;
    bool _embedFailed;                        // creating the child window failed once: stay floating
    bool _fixedSizeFailedEmbedded, _fixedSizeFailedFloating;   // see FixedSize / VerifyClickThrough
    bool _clickThroughChecked;                // VerifyClickThrough ran for the current window
    (int W, int H, bool Full, bool GrowLeft)? _appliedRegion;
    double _infoTarget;                       // width the info panel is animating toward (0 = collapsed)
    double _windowInfoWidth;                  // info width the window currently has room for (0 = just the art)
    (int X, int Y, int W, int H)? _appliedRect;
    int _themeCheckCounter;

    // ---- State ----
    TaskbarInfo? _taskbar;
    Placement? _placement;
    MediaSnapshot? _snapshot;
    bool _hasMedia, _shown, _expanded, _hover, _menuOpen, _dragging, _dragMoved;
    bool _growLeft = true;
    string? _trackKey;
    bool _announced;                          // the current track has had its expansion already
    DateTime _flashUntil = DateTime.MinValue; // UTC
    int _thumbVersionShown = -1;
    double _artSize = -1;
    ContextMenu? _menu;
    int _dragStartCursor;
    double _dragStartArtCenter;
    WinEventProc? _winEventProc;              // kept in a field so the GC can't collect the callback
    IntPtr _winEventHook;
    bool _equalizerRunning;
    DateTime? _pausedSince;                   // UTC; null while not paused
    IntPtr _shellCheckWindow;                 // last window checked by IsShellWindow, and its result
    bool _shellCheckResult;
    string? _lastLogged;

    /// <summary>
    /// Where the window goes, in physical screen pixels. Anchor is the window's fixed edge next to the art
    /// (its right edge when the panel grows to the left, else its left edge); the width follows the panel.
    /// ArtCenter is along the taskbar's long axis.
    /// </summary>
    readonly record struct Placement(int Anchor, int Y, int Height, double Scale, bool GrowLeft,
        double ArtSize, double PillHeight, double ArtCenter);

    public WidgetWindow(WidgetSettings settings)
    {
        _settings = settings;
        _media = new MediaWatcher(Dispatcher) { PreferredAppId = settings.PlayerAppId };
        _media.Changed += OnMediaChanged;

        _root.Language = XmlLanguage.GetLanguage("zh-TW");   // CJK titles use Traditional Chinese glyphs
        TextElement.SetFontFamily(_root, TextFont);
        TextOptions.SetTextFormattingMode(_root, TextFormattingMode.Display);
        RenderOptions.SetBitmapScalingMode(_root, BitmapScalingMode.HighQuality);

        _prevButton = MakeButton(GlyphPrevious, () => _media.SkipPrevious(), out _);
        _playButton = MakeButton(GlyphPlay, () => _media.TogglePlayPause(), out _playGlyph);
        _nextButton = MakeButton(GlyphNext, () => _media.SkipNext(), out _);

        BuildVisualTree();
        ApplyTheme();

        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _tick.Tick += (_, _) => SafeTick();

        _flashTimer = new DispatcherTimer(DispatcherPriority.Normal);
        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer.Stop();
            UpdateExpanded();
        };

        _leaveTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(350) };
        _leaveTimer.Tick += (_, _) =>
        {
            _leaveTimer.Stop();
            RecheckHover();
        };

        _hideGrace = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(3) };
        _hideGrace.Tick += (_, _) =>
        {
            _hideGrace.Stop();
            ForgetMedia();
        };
    }

    public void Start()
    {
        Log.Info($"Started AlbumArtWidget {typeof(WidgetWindow).Assembly.GetName().Version} on Windows {Environment.OSVersion.Version}.");

        _winEventProc = OnForegroundChanged;
        _winEventHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc,
            0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

        _tick.Start();
        _ = _media.StartAsync();
    }

    /// <summary>Remove the widget from the taskbar (on exit).</summary>
    public void Close()
    {
        _tick.Stop();
        if (_winEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }
        DestroyHost();
    }

    // =====================================================================================
    // Host window: a child of the taskbar (preferred) or a floating topmost window
    // =====================================================================================

    void EnsureHost(TaskbarInfo taskbar)
    {
        bool wantEmbedded = _settings.EmbedInTaskbar && !_embedFailed && taskbar.IsHorizontal;
        IntPtr wantParent = wantEmbedded ? taskbar.Handle : IntPtr.Zero;
        if (_source is { IsDisposed: false } && _embedded == wantEmbedded && _hostParent == wantParent) return;

        DestroyHost();
        try
        {
            CreateHost(wantEmbedded, wantParent);
        }
        catch (Exception ex) when (wantEmbedded)
        {
            Log.Error(ex);
            Log.Info("Could not embed in the taskbar; using a floating window instead.");
            _embedFailed = true;
            DestroyHost();
            CreateHost(false, IntPtr.Zero);
        }
    }

    void CreateHost(bool embedded, IntPtr parent)
    {
        const int WS_CHILD = 0x40000000, WS_CLIPSIBLINGS = 0x04000000;
        const int WS_POPUP = unchecked((int)0x80000000);
        const int WS_EX_TOPMOST = 0x00000008, WS_EX_NOPARENTNOTIFY = 0x00000004;

        var parameters = new HwndSourceParameters("AlbumArtWidget")
        {
            ParentWindow = parent,
            WindowStyle = embedded ? WS_CHILD | WS_CLIPSIBLINGS : WS_POPUP,   // created hidden
            // Never take focus from the app the user is working in, and stay out of Alt+Tab.
            // Embedded: don't send the taskbar notifications about our clicks.
            ExtendedWindowStyle = (int)(WS_EX_NOACTIVATE | (embedded ? WS_EX_NOPARENTNOTIFY : WS_EX_TOOLWINDOW | WS_EX_TOPMOST)),
            UsesPerPixelTransparency = true,   // transparent corners; also works for child windows on Windows 8+
            PositionX = 0,
            PositionY = 0,
            Width = 1,
            Height = 1,
        };

        var source = new HwndSource(parameters);
        source.AddHook(WndProc);
        source.DpiChanged += (_, _) =>
        {
            _appliedRect = null;
            _appliedRegion = null;
            Dispatcher.BeginInvoke(new Action(SafeTick));
        };
        // A fresh holder per window: the content can move to a new window even if the old one was destroyed
        // from outside (e.g. Explorer restarted) without letting go of its root.
        if (_rootHolder != null) _rootHolder.Child = null;
        _rootHolder = new Border { Child = _root };
        source.RootVisual = _rootHolder;

        _source = source;
        _hwnd = source.Handle;
        _embedded = embedded;
        _hostParent = parent;
        _appliedRect = null;
        _appliedRegion = null;
        _clickThroughChecked = false;
        _placement = null;
        Log.Info(embedded ? "Widget window: embedded in the taskbar." : "Widget window: floating, always on top.");
    }

    void DestroyHost()
    {
        if (_source != null)
        {
            try
            {
                if (!_source.IsDisposed)
                {
                    _source.RootVisual = null;
                    _source.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex);
            }
        }

        _source = null;
        _hwnd = IntPtr.Zero;
        _hostParent = IntPtr.Zero;
        _appliedRect = null;
        _appliedRegion = null;
        _placement = null;
        if (_shown)
        {
            // The window is gone; reset to the hidden state so the next tick shows the new one cleanly.
            _shown = false;
            _hover = false;
            if (_menu != null) _menu.IsOpen = false;
            EndDrag();
            CollapseImmediately();
            UpdateStatusBadge();
        }
    }

    /// <summary>Move/resize the window to fit the pill: art-sized while collapsed, wider while the panel is out.</summary>
    void ApplyWindowRect()
    {
        if (_placement is not { } p || _hwnd == IntPtr.Zero || _taskbar is null) return;

        // Fixed-size mode: always wide enough for the longest panel, so expanding never moves or resizes the
        // window (a transparent window that grows to the left shows a stale frame for an instant = flicker).
        // A window region keeps the unused part from catching clicks. Fallback: resize with the panel.
        double infoWidth = FixedSize ? MaxInfoWidth : _windowInfoWidth;
        int width = (int)Math.Ceiling((p.PillHeight + infoWidth) * p.Scale) + 2;
        int x = p.GrowLeft ? p.Anchor - width : p.Anchor;
        int y = p.Y;
        if (_embedded)
        {
            // Child windows are positioned in the taskbar's client coordinates.
            var origin = new POINT { X = x, Y = y };
            if (!ScreenToClient(_hostParent, ref origin)) return;
            x = origin.X;
            y = origin.Y;
        }

        var rect = (x, y, width, p.Height);
        if (_appliedRect != rect)
        {
            uint flags = SWP_NOACTIVATE | SWP_NOOWNERZORDER | (_menuOpen ? SWP_NOZORDER : 0);
            SetWindowPos(_hwnd, _embedded ? HWND_TOP : HWND_TOPMOST, x, y, width, p.Height, flags);
            _appliedRect = rect;
        }
        ApplyRegion(p, width);
    }

    /// <summary>True while the window keeps a fixed size and a window region marks the clickable part.</summary>
    bool FixedSize => !(_embedded ? _fixedSizeFailedEmbedded : _fixedSizeFailedFloating);

    /// <summary>Limit the window to the art while collapsed, the whole width while the panel is out (or moving).</summary>
    void ApplyRegion(Placement p, int width)
    {
        if (!FixedSize || _hwnd == IntPtr.Zero) return;

        bool full = _windowInfoWidth > 0;
        var key = (width, p.Height, full, p.GrowLeft);
        if (_appliedRegion == key) return;

        int artWidth = Math.Min(width, (int)Math.Ceiling(p.PillHeight * p.Scale) + 2);
        IntPtr region = full ? CreateRectRgn(0, 0, width, p.Height)
            : p.GrowLeft ? CreateRectRgn(width - artWidth, 0, width, p.Height)
            : CreateRectRgn(0, 0, artWidth, p.Height);
        if (region == IntPtr.Zero) return;

        if (SetWindowRgn(_hwnd, region, true) == 0)   // on success Windows owns the region
        {
            DeleteObject(region);
            UseResizingInstead("Window region was refused.");
            return;
        }
        _appliedRegion = key;
    }

    /// <summary>
    /// Once per window, while collapsed: check that a click on the empty part really reaches the taskbar.
    /// If not, fall back to resizing the window with the panel (slight flicker, but never blocks the taskbar).
    /// </summary>
    void VerifyClickThrough()
    {
        if (_clickThroughChecked || !FixedSize || !_shown || _expanded || _windowInfoWidth > 0) return;
        if (!GetWindowRect(_hwnd, out RECT window) || window.Width < 20) return;
        _clickThroughChecked = true;

        var probe = new POINT
        {
            X = _growLeft ? window.Left + 3 : window.Right - 4,   // inside the window, well away from the art
            Y = window.Top + window.Height / 2,
        };
        if (WindowFromPoint(probe) == _hwnd) UseResizingInstead("The empty part of the widget would catch clicks.");
        else Log.Info("Widget size stays fixed while expanding (empty part passes clicks to the taskbar).");
    }

    void UseResizingInstead(string reason)
    {
        Log.Info(reason + " Resizing the window with the panel instead.");
        if (_embedded) _fixedSizeFailedEmbedded = true;
        else _fixedSizeFailedFloating = true;
        if (_hwnd != IntPtr.Zero) _ = SetWindowRgn(_hwnd, IntPtr.Zero, true);
        _appliedRegion = null;
        _appliedRect = null;
        ApplyWindowRect();
    }

    // =====================================================================================
    // Visual tree
    // =====================================================================================

    void BuildVisualTree()
    {
        // Album art: rounded tile with the cover (or a music-note placeholder) and a status badge on top.
        _artPlaceholder.Text = GlyphMusic;
        _artPlaceholder.FontFamily = IconFont;
        _artPlaceholder.Foreground = _subTextBrush;
        _artPlaceholder.HorizontalAlignment = HorizontalAlignment.Center;
        _artPlaceholder.VerticalAlignment = VerticalAlignment.Center;

        // Status badge (bottom-right corner): three bouncing bars while playing, two bars while paused.
        for (int i = 0; i < _equalizerBars.Length; i++)
        {
            var bar = _equalizerBars[i];
            bar.Background = Brushes.White;
            bar.VerticalAlignment = VerticalAlignment.Bottom;
            bar.RenderTransformOrigin = new Point(0.5, 1);   // grow upward from the baseline
            bar.RenderTransform = _barScales[i];
            _equalizer.Children.Add(bar);
        }
        _equalizer.Orientation = Orientation.Horizontal;
        _equalizer.HorizontalAlignment = HorizontalAlignment.Center;
        _equalizer.VerticalAlignment = VerticalAlignment.Center;

        foreach (var bar in _pauseBars)
        {
            bar.Background = Brushes.White;
            _pauseIcon.Children.Add(bar);
        }
        _pauseIcon.Orientation = Orientation.Horizontal;
        _pauseIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _pauseIcon.VerticalAlignment = VerticalAlignment.Center;

        var badgeLayers = new Grid();
        badgeLayers.Children.Add(_equalizer);
        badgeLayers.Children.Add(_pauseIcon);
        _statusBadge.Child = badgeLayers;
        _statusBadge.Background = new SolidColorBrush(Color.FromArgb(0xA6, 0, 0, 0));
        _statusBadge.HorizontalAlignment = HorizontalAlignment.Right;
        _statusBadge.VerticalAlignment = VerticalAlignment.Bottom;
        _statusBadge.UseLayoutRounding = true;
        _statusBadge.IsHitTestVisible = false;
        _statusBadge.Visibility = Visibility.Collapsed;

        var artLayers = new Grid();
        artLayers.Children.Add(_artPlaceholder);
        artLayers.Children.Add(_statusBadge);
        _art.Child = artLayers;
        _art.Background = _placeholderBrush;
        RenderOptions.SetBitmapScalingMode(_art, BitmapScalingMode.HighQuality);
        _art.VerticalAlignment = VerticalAlignment.Center;
        _art.Cursor = Cursors.Hand;
        _art.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _media.TogglePlayPause();
        };

        // Title sits in a clipped canvas so a long title can scroll (marquee).
        _title.Foreground = _textBrush;
        _title.FontWeight = FontWeights.SemiBold;
        _title.RenderTransform = _titleShift;
        _titleViewport.ClipToBounds = true;
        _titleViewport.Children.Add(_title);

        _artist.Foreground = _subTextBrush;
        _artist.TextTrimming = TextTrimming.CharacterEllipsis;
        _artist.TextWrapping = TextWrapping.NoWrap;
        _artist.Margin = new Thickness(0, 1, 0, 0);

        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 4, 1),
        };
        textStack.Children.Add(_titleViewport);
        textStack.Children.Add(_artist);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        };
        buttons.Children.Add(_prevButton);
        buttons.Children.Add(_playButton);
        buttons.Children.Add(_nextButton);

        // Thin progress bar along the bottom edge; click it to seek (when the player allows).
        var progressTrack = new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Background = _trackBrush,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        _progressFill.Height = 2;
        _progressFill.Width = 0;
        _progressFill.CornerRadius = new CornerRadius(1);
        _progressFill.Background = _fillBrush;
        _progressFill.HorizontalAlignment = HorizontalAlignment.Left;
        _progressFill.VerticalAlignment = VerticalAlignment.Bottom;
        _progressHit.Height = 6;
        _progressHit.Margin = new Thickness(10, 0, 10, 1);
        _progressHit.VerticalAlignment = VerticalAlignment.Bottom;
        _progressHit.Background = Brushes.Transparent;
        _progressHit.Children.Add(progressTrack);
        _progressHit.Children.Add(_progressFill);
        _progressHit.MouseLeftButtonUp += OnProgressClicked;

        _info.Width = MaxInfoWidth;
        _info.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(textStack, 0);
        Grid.SetColumn(buttons, 1);
        Grid.SetColumnSpan(_progressHit, 2);
        _info.Children.Add(textStack);
        _info.Children.Add(buttons);
        _info.Children.Add(_progressHit);
        _info.Opacity = 0;
        _info.IsHitTestVisible = false;

        // The info panel lives in a clipping container whose width animates between 0 and the panel's width.
        _infoClip.ClipToBounds = true;
        _infoClip.Width = 0;
        _infoClip.Child = _info;

        _pillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _pillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // Progress ring around the art (drawn in the padding, so it costs no extra space).
        // Only the played part is drawn (no track underneath).
        _ringProgress.HorizontalAlignment = HorizontalAlignment.Left;
        _ringProgress.VerticalAlignment = VerticalAlignment.Top;
        _ringProgress.IsHitTestVisible = false;
        _ringProgress.Visibility = Visibility.Collapsed;
        _artSlot.Children.Add(_ringProgress);
        _ringProgress.Stroke = _ringBrush;
        _ringProgress.StrokeDashCap = PenLineCap.Round;
        _artSlot.Children.Add(_art);
        _artSlot.VerticalAlignment = VerticalAlignment.Center;

        _pillGrid.Children.Add(_infoClip);
        _pillGrid.Children.Add(_artSlot);

        // Rounded background behind art + info; invisible (and click-through) while collapsed.
        _pillBackground.Background = _panelBrush;
        _pillBackground.BorderBrush = _outlineBrush;
        _pillBackground.BorderThickness = new Thickness(1);
        _pillBackground.Opacity = 0;

        var pillLayers = new Grid();
        pillLayers.Children.Add(_pillBackground);
        pillLayers.Children.Add(_pillGrid);
        _pill.Child = pillLayers;
        _pill.VerticalAlignment = VerticalAlignment.Center;
        _pill.HorizontalAlignment = HorizontalAlignment.Right;

        _pill.MouseEnter += (_, _) =>
        {
            _leaveTimer.Stop();
            if (_dragging) return;
            _hover = true;
            UpdateExpanded();
        };
        _pill.MouseLeave += (_, _) =>
        {
            _leaveTimer.Stop();
            _leaveTimer.Start();
        };
        _pill.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            OpenMenu();
        };
        _pill.PreviewMouseLeftButtonDown += OnPillMouseDown;
        _pill.PreviewMouseMove += OnPillMouseMove;
        _pill.PreviewMouseLeftButtonUp += OnPillMouseUp;
        _pill.LostMouseCapture += (_, _) => EndDrag();

        // Root background stays null: everything outside the pill is fully transparent, so clicks reach the taskbar.
        _root.Children.Add(_pill);
    }

    Border MakeButton(string glyph, Action onClick, out TextBlock glyphText)
    {
        glyphText = new TextBlock
        {
            Text = glyph,
            FontFamily = IconFont,
            FontSize = 12,
            Foreground = _textBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var button = new Border
        {
            Width = ButtonSize,
            Height = ButtonSize,
            CornerRadius = new CornerRadius(5),
            Background = Brushes.Transparent,
            Child = glyphText,
            Cursor = Cursors.Hand,
        };
        button.MouseEnter += (_, _) => button.Background = _hoverBrush;
        button.MouseLeave += (_, _) => button.Background = Brushes.Transparent;
        button.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return button;
    }

    static void SetEnabled(Border button, bool enabled)
    {
        button.IsHitTestVisible = enabled;
        button.Opacity = enabled ? 1 : 0.35;
        if (!enabled) button.Background = Brushes.Transparent;
    }

    /// <summary>Which way the info panel slides out: toward the left when the art sits on the right half of the taskbar.</summary>
    void ApplyOrientation(bool growLeft)
    {
        _growLeft = growLeft;
        _pill.HorizontalAlignment = growLeft ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        Grid.SetColumn(_infoClip, growLeft ? 0 : 1);
        Grid.SetColumn(_artSlot, growLeft ? 1 : 0);
        // Pin the panel to its outer edge so it slides out from behind the art.
        _info.HorizontalAlignment = growLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    void ApplySizes(double art, double pillHeight)
    {
        _artSize = art;
        double radius = Math.Round(art * 0.16);
        _art.Width = art;
        _art.Height = art;
        _art.Margin = new Thickness(ArtPadding);
        _art.CornerRadius = new CornerRadius(radius);
        _pillBackground.CornerRadius = new CornerRadius(radius + ArtPadding);
        _artPlaceholder.FontSize = Math.Max(10, art * 0.42);

        // Ring: a 1 DIP gap outside the art, following its rounded corners.
        _ringThickness = art >= 28 ? 2 : 1.5;
        double ringInset = 1 + _ringThickness / 2;   // art edge → centre of the stroke
        double slot = art + ArtPadding * 2;
        _artSlot.Width = slot;
        _artSlot.Height = slot;
        var ringGeometry = BuildRingGeometry(ArtPadding - ringInset, ArtPadding - ringInset,
            art + ringInset * 2, art + ringInset * 2, radius + ringInset, out _ringPerimeter);
        _ringProgress.Data = ringGeometry;
        _ringProgress.StrokeThickness = _ringThickness;
        _ringVisibleShown = -1;

        double badge = Math.Max(12, Math.Round(art * 0.46));
        double inset = Math.Max(1, Math.Round(art * 0.06));
        _statusBadge.Width = badge;
        _statusBadge.Height = badge;
        _statusBadge.CornerRadius = new CornerRadius(Math.Max(3, Math.Round(badge * 0.28)));
        _statusBadge.Margin = new Thickness(0, 0, inset, inset);

        double barWidth = Math.Max(1.5, Math.Round(badge * 0.26) / 2);   // half-pixel steps
        double barGap = Math.Max(1, Math.Round(badge * 0.18) / 2);
        foreach (var bar in _equalizerBars)
        {
            bar.Width = barWidth;
            bar.Height = Math.Round(badge * 0.56);
            bar.CornerRadius = new CornerRadius(barWidth / 2);
            bar.Margin = new Thickness(barGap / 2, 0, barGap / 2, 0);
        }
        double pauseWidth = Math.Max(1.5, Math.Round(badge * 0.3) / 2);
        foreach (var bar in _pauseBars)
        {
            bar.Width = pauseWidth;
            bar.Height = Math.Round(badge * 0.5);
            bar.CornerRadius = new CornerRadius(pauseWidth / 3);
            bar.Margin = new Thickness(barGap * 0.75, 0, barGap * 0.75, 0);
        }

        double titleSize = Math.Clamp(pillHeight * 0.31, 10.5, 13.5);
        _title.FontSize = titleSize;
        _artist.FontSize = titleSize - 1.5;
        _titleViewport.Height = Math.Ceiling(titleSize * 1.34);
        _artist.Visibility = pillHeight >= 32 ? Visibility.Visible : Visibility.Collapsed;
    }

    void ApplyTheme()
    {
        bool light = IsLightTaskbar();
        Color text = light ? Color.FromRgb(0x1B, 0x1B, 0x1B) : Colors.White;
        _panelBrush.Color = light ? Color.FromArgb(0xF2, 0xF7, 0xF7, 0xF7) : Color.FromArgb(0xF2, 0x25, 0x25, 0x25);
        _outlineBrush.Color = light ? Color.FromArgb(0x1F, 0, 0, 0) : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF);
        _textBrush.Color = text;
        _subTextBrush.Color = Color.FromArgb(0xB3, text.R, text.G, text.B);
        _hoverBrush.Color = light ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);
        _trackBrush.Color = Color.FromArgb(0x33, text.R, text.G, text.B);
        _fillBrush.Color = Color.FromArgb(0xD9, text.R, text.G, text.B);
        _ringBrush.Color = Color.FromArgb(0xF0, text.R, text.G, text.B);
        _placeholderBrush.Color = light ? Color.FromArgb(0x1A, 0, 0, 0) : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);
    }

    static bool IsLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    // =====================================================================================
    // Media → visuals, and when to expand
    // =====================================================================================

    static bool IsUsable(MediaSnapshot s) =>
        s.State is not (PlayState.Closed or PlayState.Stopped) && (s.Title.Length > 0 || s.Thumbnail != null);

    void OnMediaChanged(MediaSnapshot? snapshot)
    {
        if (snapshot is null || !IsUsable(snapshot))
        {
            // Players often report "stopped" or empty metadata for a moment between tracks: wait before hiding.
            if (_hasMedia && !_hideGrace.IsEnabled) _hideGrace.Start();
            return;
        }

        _hideGrace.Stop();
        _hasMedia = true;
        _snapshot = snapshot;
        ApplyMediaToVisuals(snapshot);

        // Expand once per track, as soon as it is actually playing: covers both "first play" and "track changed".
        string key = snapshot.AppId + "\u001F" + snapshot.Title + "\u001F" + snapshot.Artist;
        bool trackChanged = key != _trackKey;
        if (trackChanged)
        {
            _trackKey = key;
            _announced = false;
        }

        // Start the "paused for too long" clock when playback pauses (or a different track sits paused).
        if (snapshot.State is PlayState.Paused or PlayState.Opened)
        {
            if (_pausedSince is null || trackChanged) _pausedSince = DateTime.UtcNow;
        }
        else
        {
            _pausedSince = null;
        }
        if (!_announced && snapshot.IsPlaying)
        {
            _announced = true;
            Flash();
        }

        SafeTick();
    }

    /// <summary>Nothing has been playing for a while: hide, and treat the next playback as a "first play" again.</summary>
    void ForgetMedia()
    {
        _hasMedia = false;
        _snapshot = null;
        _trackKey = null;
        _announced = false;
        _pausedSince = null;
        _flashUntil = DateTime.MinValue;
        UpdateStatusBadge();
        SafeTick();
    }

    /// <summary>Paused longer than the user's limit (checked on every tick, so it hides within a quarter second).</summary>
    bool PausedTooLong()
    {
        double limit = _settings.PausedHideSeconds;
        return limit >= 0 && _pausedSince is { } since && (DateTime.UtcNow - since).TotalSeconds >= limit;
    }

    void ApplyMediaToVisuals(MediaSnapshot s)
    {
        string appName = MediaWatcher.FriendlyName(s.AppId);
        string title = s.Title.Length > 0 ? s.Title : appName;
        string artist = s.Artist.Length > 0 ? s.Artist : s.Album.Length > 0 ? s.Album : appName;

        bool textChanged = _title.Text != title || _artist.Text != artist;
        _title.Text = title;
        _artist.Text = artist;
        if (textChanged && _expanded)
        {
            SlideInfoTo(MeasureInfoWidth());   // fit the panel to the new song's title
            Dispatcher.BeginInvoke(new Action(RestartMarquee), DispatcherPriority.Loaded);
        }

        _playGlyph.Text = s.IsPlaying ? GlyphPause : GlyphPlay;
        SetEnabled(_prevButton, s.CanPrevious);
        SetEnabled(_nextButton, s.CanNext);
        SetEnabled(_playButton, s.CanPlayPause);
        UpdateStatusBadge();
        _progressHit.Cursor = s.CanSeek ? Cursors.Hand : null;

        if (s.ThumbnailVersion != _thumbVersionShown) LoadArt(s.Thumbnail, s.ThumbnailVersion);
        UpdateProgress();
    }

    void LoadArt(byte[]? bytes, int version)
    {
        _thumbVersionShown = version;
        if (bytes == null)
        {
            ShowPlaceholderArt();
            return;
        }

        // Decode at about twice the on-screen size: sharp, but no 1000×1000 bitmaps kept around.
        double scale = _taskbar?.Scale ?? 1;
        double artSize = _artSize > 0 ? _artSize : 34;   // not laid out yet: assume the Windows 11 default
        int decodePixels = (int)Math.Clamp(Math.Ceiling(artSize * scale * 2), 64, 512);
        Task.Run(() => DecodeImage(bytes, decodePixels)).ContinueWith(t =>
        {
            if (version != _thumbVersionShown) return;   // a newer cover arrived meanwhile
            if (t.Status == TaskStatus.RanToCompletion && t.Result is { } image)
            {
                _artBrush.ImageSource = image;
                _art.Background = _artBrush;
                _artPlaceholder.Visibility = Visibility.Collapsed;
            }
            else
            {
                ShowPlaceholderArt();
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Equalizer bars while playing, pause bars while paused; the bars only animate while the widget is visible.</summary>
    void UpdateStatusBadge()
    {
        PlayState? state = _snapshot?.State;
        bool playing = state is PlayState.Playing or PlayState.Changing;
        bool paused = state is PlayState.Paused or PlayState.Opened;
        _statusBadge.Visibility = playing || paused ? Visibility.Visible : Visibility.Collapsed;
        _equalizer.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        _pauseIcon.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        if (playing && _shown) StartEqualizer();
        else StopEqualizer();
    }

    // Each bar loops through its own heights (fractions of full height) with its own period, so they look independent.
    static readonly double[][] BarLevels =
    {
        new[] { 0.35, 1.00, 0.55, 0.85, 0.40, 0.35 },
        new[] { 1.00, 0.45, 0.90, 0.30, 0.75, 1.00 },
        new[] { 0.60, 0.30, 1.00, 0.50, 0.80, 0.60 },
    };
    static readonly double[] BarPeriods = { 1.15, 0.95, 1.30 };
    static readonly double[] BarRestLevels = { 0.6, 1.0, 0.75 };

    void StartEqualizer()
    {
        if (_equalizerRunning) return;
        _equalizerRunning = true;
        for (int i = 0; i < _barScales.Length; i++)
        {
            double[] levels = BarLevels[i];
            var bounce = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            for (int k = 0; k < levels.Length; k++)
            {
                var time = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(BarPeriods[i] * k / (levels.Length - 1)));
                bounce.KeyFrames.Add(new EasingDoubleKeyFrame(levels[k], time, new SineEase { EasingMode = EasingMode.EaseInOut }));
            }
            Timeline.SetDesiredFrameRate(bounce, 30);   // plenty for small bars, and easier on the CPU
            _barScales[i].BeginAnimation(ScaleTransform.ScaleYProperty, bounce);
        }
    }

    void StopEqualizer()
    {
        if (!_equalizerRunning) return;
        _equalizerRunning = false;
        for (int i = 0; i < _barScales.Length; i++)
        {
            _barScales[i].BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _barScales[i].ScaleY = BarRestLevels[i];
        }
    }

    void ShowPlaceholderArt()
    {
        _artBrush.ImageSource = null;
        _art.Background = _placeholderBrush;
        _artPlaceholder.Visibility = Visibility.Visible;
    }

    static BitmapImage? DecodeImage(byte[] bytes, int targetPixels)
    {
        try
        {
            int width, height;
            using (var probe = new MemoryStream(bytes, writable: false))
            {
                var frame = BitmapFrame.Create(probe, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                width = frame.PixelWidth;
                height = frame.PixelHeight;
            }

            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (width > 0 && height > 0 && Math.Min(width, height) > targetPixels)
            {
                // Size the shorter side, since the art is cropped to a square.
                if (width <= height) image.DecodePixelWidth = targetPixels;
                else image.DecodePixelHeight = targetPixels;
            }
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    void Flash()
    {
        double seconds = _settings.ExpandSeconds;
        _flashUntil = DateTime.UtcNow.AddSeconds(seconds);
        _flashTimer.Stop();
        _flashTimer.Interval = TimeSpan.FromSeconds(seconds) + TimeSpan.FromMilliseconds(30);
        _flashTimer.Start();
        UpdateExpanded();
    }

    void UpdateExpanded()
    {
        bool want = _shown && !_dragging && (_hover || _menuOpen || DateTime.UtcNow < _flashUntil);
        if (want == _expanded) return;
        _expanded = want;

        SlideInfoTo(want ? MeasureInfoWidth() : 0);
        _pillBackground.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(want ? 1 : 0, TimeSpan.FromMilliseconds(want ? 150 : 260)));
        _info.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(want ? 1 : 0, TimeSpan.FromMilliseconds(want ? 240 : 140))
        {
            BeginTime = TimeSpan.FromMilliseconds(want ? 60 : 0),
        });
        _info.IsHitTestVisible = want;

        if (want)
        {
            UpdateProgress();
            Dispatcher.BeginInvoke(new Action(RestartMarquee), DispatcherPriority.Loaded);
        }
        else
        {
            StopMarquee();
        }
    }

    /// <summary>
    /// Animate the info panel to a width (0 = collapsed). The window grows right away to make room, and
    /// only shrinks once the animation has finished, so the pill is never cut off mid-animation.
    /// </summary>
    void SlideInfoTo(double target)
    {
        _infoTarget = target;
        if (target > 0) _info.Width = target;

        double current = _infoClip.Width;   // the animated value, if an animation is running
        if (double.IsNaN(current)) current = 0;
        _windowInfoWidth = Math.Max(current, target);
        ApplyWindowRect();

        bool opening = target > current;
        var slide = new DoubleAnimation(target, TimeSpan.FromMilliseconds(opening ? 300 : 220))
        {
            EasingFunction = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn },
        };
        slide.Completed += (_, _) =>
        {
            if (_infoTarget != target) return;   // superseded by a newer slide
            _windowInfoWidth = target;
            ApplyWindowRect();
        };
        _infoClip.BeginAnimation(FrameworkElement.WidthProperty, slide);
    }

    /// <summary>Panel width that fits the current title/artist, between MinInfoWidth and MaxInfoWidth (longer titles scroll).</summary>
    double MeasureInfoWidth()
    {
        double text = MeasureText(_title);
        if (_artist.Visibility == Visibility.Visible) text = Math.Max(text, MeasureText(_artist));
        double width = TextMarginLeft + text + TextMarginRight + ButtonSize * 3 + ButtonsMarginRight + 4;
        return Math.Clamp(Math.Ceiling(width), MinInfoWidth, MaxInfoWidth);
    }

    double MeasureText(TextBlock block)
    {
        if (string.IsNullOrEmpty(block.Text)) return 0;
        var typeface = new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch);
        // Same formatting mode as on screen (Display rounds glyph widths), so the measurement matches what is drawn.
        var text = new FormattedText(block.Text, CultureInfo.GetCultureInfo("zh-TW"), FlowDirection.LeftToRight,
            typeface, block.FontSize, Brushes.Black, null, TextFormattingMode.Display, _taskbar?.Scale ?? 1);
        return text.WidthIncludingTrailingWhitespace;
    }

    void CollapseImmediately()
    {
        _expanded = false;
        _infoTarget = 0;
        _windowInfoWidth = 0;
        _infoClip.BeginAnimation(FrameworkElement.WidthProperty, null);
        _infoClip.Width = 0;
        _pillBackground.BeginAnimation(UIElement.OpacityProperty, null);
        _pillBackground.Opacity = 0;
        _info.BeginAnimation(UIElement.OpacityProperty, null);
        _info.Opacity = 0;
        _info.IsHitTestVisible = false;
        StopMarquee();
        ApplyWindowRect();
    }

    void RecheckHover()
    {
        if (_menuOpen || _dragging) return;
        _hover = _shown && IsCursorOverPill();
        UpdateExpanded();
    }

    bool IsCursorOverPill()
    {
        if (!GetCursorPos(out POINT cursor) || PresentationSource.FromVisual(_pill) == null) return false;
        Point topLeft = _pill.PointToScreen(new Point(0, 0));
        Point bottomRight = _pill.PointToScreen(new Point(_pill.ActualWidth, _pill.ActualHeight));
        return cursor.X >= topLeft.X && cursor.X < bottomRight.X && cursor.Y >= topLeft.Y && cursor.Y < bottomRight.Y;
    }

    /// <summary>Updates both progress displays: the ring around the art and the bar in the expanded panel.</summary>
    void UpdateProgress()
    {
        double fraction = -1;   // -1 = the player doesn't report a duration
        if (_snapshot is { HasTimeline: true } s)
        {
            TimeSpan position = s.EstimatePosition(DateTimeOffset.Now);
            fraction = Math.Clamp((position - s.Start).TotalMilliseconds / (s.End - s.Start).TotalMilliseconds, 0, 1);
        }

        // Bar along the bottom of the expanded panel.
        _progressHit.Visibility = fraction < 0 ? Visibility.Hidden : Visibility.Visible;
        double width = _progressHit.ActualWidth;
        _progressFill.Width = fraction >= 0 && width > 0 ? fraction * width : 0;

        // Ring around the album art.
        bool ring = _settings.ShowProgressRing && fraction >= 0 && _ringPerimeter > 0;
        double visible = ring ? Math.Round(fraction * _ringPerimeter, 1) : 0;
        _ringProgress.Visibility = visible >= 0.3 ? Visibility.Visible : Visibility.Collapsed;
        if (visible >= 0.3 && visible != _ringVisibleShown)
        {
            // Dash lengths are in units of the stroke thickness: one dash as long as the played part, then a gap
            // longer than the whole ring, so exactly that much is drawn starting at the top.
            _ringVisibleShown = visible;
            var dashes = new DoubleCollection { visible / _ringThickness, (_ringPerimeter + _ringThickness) / _ringThickness };
            dashes.Freeze();
            _ringProgress.StrokeDashArray = dashes;
        }
    }

    /// <summary>
    /// A rounded rectangle traced clockwise starting at the middle of the top edge, so a dash pattern on it
    /// fills like a clock. Returns its length in <paramref name="perimeter"/>.
    /// </summary>
    static StreamGeometry BuildRingGeometry(double x, double y, double width, double height, double radius, out double perimeter)
    {
        radius = Math.Clamp(radius, 0, Math.Min(width, height) / 2);
        var corner = new Size(radius, radius);
        var geometry = new StreamGeometry();
        using (StreamGeometryContext path = geometry.Open())
        {
            path.BeginFigure(new Point(x + width / 2, y), isFilled: false, isClosed: false);
            path.LineTo(new Point(x + width - radius, y), true, true);
            path.ArcTo(new Point(x + width, y + radius), corner, 0, false, SweepDirection.Clockwise, true, true);
            path.LineTo(new Point(x + width, y + height - radius), true, true);
            path.ArcTo(new Point(x + width - radius, y + height), corner, 0, false, SweepDirection.Clockwise, true, true);
            path.LineTo(new Point(x + radius, y + height), true, true);
            path.ArcTo(new Point(x, y + height - radius), corner, 0, false, SweepDirection.Clockwise, true, true);
            path.LineTo(new Point(x, y + radius), true, true);
            path.ArcTo(new Point(x + radius, y), corner, 0, false, SweepDirection.Clockwise, true, true);
            path.LineTo(new Point(x + width / 2, y), true, true);
        }
        geometry.Freeze();
        perimeter = 2 * (width - 2 * radius) + 2 * (height - 2 * radius) + 2 * Math.PI * radius;
        return geometry;
    }

    void OnProgressClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_snapshot is not { CanSeek: true, HasTimeline: true } s || _progressHit.ActualWidth <= 0) return;
        double fraction = Math.Clamp(e.GetPosition(_progressHit).X / _progressHit.ActualWidth, 0, 1);
        _media.Seek(s.Start + TimeSpan.FromTicks((long)((s.End - s.Start).Ticks * fraction)));
    }

    void RestartMarquee()
    {
        StopMarquee();
        if (!_expanded) return;

        double viewport = _titleViewport.ActualWidth;
        double overflow = _title.ActualWidth - viewport;
        if (viewport <= 0 || overflow <= 3) return;   // fits (or off by a rounding pixel or two)

        double distance = overflow + 12;
        var hold = TimeSpan.FromSeconds(1.2);
        var travel = TimeSpan.FromSeconds(distance / 35.0);
        var marquee = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        marquee.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        marquee.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(hold)));
        marquee.KeyFrames.Add(new LinearDoubleKeyFrame(-distance, KeyTime.FromTimeSpan(hold + travel)));
        marquee.KeyFrames.Add(new DiscreteDoubleKeyFrame(-distance, KeyTime.FromTimeSpan(hold + travel + hold)));
        _titleShift.BeginAnimation(TranslateTransform.XProperty, marquee);
    }

    void StopMarquee()
    {
        _titleShift.BeginAnimation(TranslateTransform.XProperty, null);
        _titleShift.X = 0;
    }

    // =====================================================================================
    // Position, visibility, z-order
    // =====================================================================================

    void SafeTick()
    {
        try
        {
            Tick();
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    void Tick()
    {
        if (!_hasMedia)
        {
            if (_shown) HideWidget();
            return;   // nothing to show: skip the taskbar queries entirely
        }
        if (PausedTooLong())
        {
            if (_shown)
            {
                HideWidget();
                _announced = false;   // when playback resumes, show the title again like a first play
            }
            return;
        }

        var taskbar = _taskbar = TaskbarInfo.Query();
        if (taskbar is null || taskbar.IsHidden || IsFullscreenAppOn(taskbar))
        {
            if (_shown)
            {
                LogOnce(taskbar is null ? "Hidden: taskbar not found."
                    : taskbar.IsHidden ? "Hidden: taskbar is auto-hidden."
                    : "Hidden: fullscreen window. " + DescribeWindow(GetForegroundWindow()));
                HideWidget();
            }
            return;
        }

        EnsureHost(taskbar);   // (re)creates the window, e.g. after Explorer restarts
        if (_source is null) return;

        // Child windows don't get theme broadcasts, so look at the setting every couple of seconds.
        if (++_themeCheckCounter % 8 == 0) ApplyTheme();

        ApplyPlacement(ComputePlacement(taskbar));
        if (!_shown) ShowWidget();
        if (!_menuOpen) KeepOnTop(taskbar);
        VerifyClickThrough();
        UpdateProgress();   // the ring is visible even while collapsed
    }

    Placement ComputePlacement(TaskbarInfo taskbar)
    {
        double scale = taskbar.Scale;
        double art = Math.Clamp(Math.Round(taskbar.Thickness / scale * 0.70), 20, 64);
        double pillHeight = art + ArtPadding * 2;
        double artPx = art * scale, padPx = ArtPadding * scale, gapPx = TrayGap * scale;
        int height = (int)Math.Ceiling(pillHeight * scale) + 2;
        RECT bar = taskbar.Bounds;

        // Position of the art's center along the taskbar.
        double start = taskbar.IsHorizontal ? bar.Left : bar.Top;
        double end = taskbar.IsHorizontal ? bar.Right : bar.Bottom;
        double center;
        if (_settings.ManualPosition)
        {
            double offset = _settings.ManualOffset * scale;
            center = _settings.ManualFromEnd ? end - offset - artPx / 2 : start + offset + artPx / 2;
        }
        else
        {
            // Just before the system tray; if Windows doesn't tell us where it is, assume a typical width.
            double trayStart = taskbar.IsHorizontal
                ? taskbar.Tray?.Left ?? end - 360 * scale
                : taskbar.Tray?.Top ?? end - 300 * scale;
            center = trayStart - gapPx - artPx / 2;
        }
        double min = start + padPx + artPx / 2, max = end - padPx - artPx / 2;
        center = Math.Clamp(center, min, Math.Max(min, max));

        if (taskbar.IsHorizontal)
        {
            bool growLeft = !_settings.ManualPosition || center > (start + end) / 2;
            int anchor = growLeft
                ? (int)Math.Round(center + artPx / 2 + padPx)    // window's right edge
                : (int)Math.Round(center - artPx / 2 - padPx);   // window's left edge
            int y = bar.Top + (bar.Height - height) / 2;
            return new Placement(anchor, y, height, scale, growLeft, art, pillHeight, center);
        }
        else
        {
            // Vertical taskbar: the art sits across the bar and the panel opens toward the desktop.
            bool growLeft = taskbar.Edge == TaskbarEdge.Right;
            double barCenter = bar.Left + bar.Width / 2.0;
            int anchor = growLeft
                ? (int)Math.Round(barCenter + artPx / 2 + padPx)
                : (int)Math.Round(barCenter - artPx / 2 - padPx);
            int y = (int)Math.Round(center - height / 2.0);
            return new Placement(anchor, y, height, scale, growLeft, art, pillHeight, center);
        }
    }

    void ApplyPlacement(Placement p)
    {
        if (_placement is null || p.GrowLeft != _growLeft) ApplyOrientation(p.GrowLeft);
        if (Math.Abs(p.ArtSize - _artSize) > 0.01) ApplySizes(p.ArtSize, p.PillHeight);
        _placement = p;
        ApplyWindowRect();
    }

    void ShowWidget()
    {
        _shown = true;
        _root.BeginAnimation(UIElement.OpacityProperty, null);
        _root.Opacity = 0;
        ShowWindow(_hwnd, SW_SHOWNA);
        _root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
        UpdateStatusBadge();
        UpdateExpanded();
    }

    void HideWidget()
    {
        _shown = false;
        UpdateStatusBadge();   // stops the equalizer animation while hidden
        _hover = false;
        _leaveTimer.Stop();
        if (_menu != null) _menu.IsOpen = false;
        EndDrag();
        CollapseImmediately();
        _root.BeginAnimation(UIElement.OpacityProperty, null);
        if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
    }

    /// <summary>
    /// Embedded: stay above the taskbar's own content (its other child windows).
    /// Floating: clicking the taskbar raises it above other topmost windows, so climb back on top.
    /// </summary>
    void KeepOnTop(TaskbarInfo taskbar)
    {
        if (_embedded)
        {
            if (NativeMethods.GetWindow(taskbar.Handle, GW_CHILD) != _hwnd)
                SetWindowPos(_hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            return;
        }

        if (!IsWindowAbove(taskbar.Handle, _hwnd)) return;
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        if (IsWindowAbove(taskbar.Handle, _hwnd))
            LogOnce("Taskbar stays above the widget. Foreground: " + DescribeWindow(GetForegroundWindow()));
    }

    // Shell surfaces (Start, Search, Alt+Tab, Task View, quick settings…) can be screen-sized,
    // but the taskbar stays visible with them, so they must not count as fullscreen apps.
    static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI",
        "ShellExperienceHost", "ShellHost", "TextInputHost",
    };

    bool IsShellWindow(IntPtr window)
    {
        if (window != _shellCheckWindow)
        {
            _shellCheckWindow = window;
            _shellCheckResult = ShellProcesses.Contains(ProcessNameOf(window));
        }
        return _shellCheckResult;
    }

    static string DescribeWindow(IntPtr window) =>
        window == IntPtr.Zero ? "(none)" : $"class={ClassNameOf(window)}, process={ProcessNameOf(window)}";

    /// <summary>Diagnostics for widget.log, written once per distinct message so nothing floods the file.</summary>
    void LogOnce(string message)
    {
        if (message == _lastLogged) return;
        _lastLogged = message;
        Log.Info(message);
    }

    static bool IsWindowAbove(IntPtr candidate, IntPtr window)
    {
        IntPtr h = window;
        for (int i = 0; i < 4096; i++)
        {
            h = NativeMethods.GetWindow(h, GW_HWNDPREV);   // qualified: Window.GetWindow would win otherwise
            if (h == IntPtr.Zero) return false;
            if (h == candidate) return true;
        }
        return false;
    }

    /// <summary>A game or video covering the taskbar's whole monitor: the taskbar is hidden, so are we.</summary>
    bool IsFullscreenAppOn(TaskbarInfo taskbar)
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == _hwnd || foreground == GetShellWindow()) return false;

        string className = ClassNameOf(foreground);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        if (MonitorFromWindow(foreground, MONITOR_DEFAULTTONULL) != taskbar.Monitor) return false;
        if (!GetWindowRect(foreground, out RECT r)) return false;

        RECT screen = taskbar.MonitorBounds;
        if (r.Left > screen.Left || r.Top > screen.Top || r.Right < screen.Right || r.Bottom < screen.Bottom) return false;
        if (taskbar.AutoHide && IsZoomed(foreground)) return false;   // maximized under an auto-hide taskbar isn't fullscreen
        if (DwmGetWindowAttribute(foreground, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        if (IsShellWindow(foreground)) return false;   // e.g. the Start menu after pressing the Windows key
        return true;
    }

    void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // The user clicked somewhere else: close our menu, then re-check fullscreen / z-order right away.
        if (_menu is { IsOpen: true } menu) menu.IsOpen = false;
        SafeTick();
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            case WM_SETTINGCHANGE:   // includes light/dark theme switches
                ApplyTheme();
                Dispatcher.BeginInvoke(new Action(SafeTick));
                break;
            case WM_DISPLAYCHANGE:
                _placement = null;
                Dispatcher.BeginInvoke(new Action(SafeTick));
                break;
        }
        return IntPtr.Zero;
    }

    // =====================================================================================
    // Ctrl + drag to move along the taskbar
    // =====================================================================================

    void OnPillMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsCtrlDown() || _placement is not { } p || _taskbar is not { } taskbar) return;
        if (!GetCursorPos(out POINT cursor)) return;
        e.Handled = true;

        _dragging = true;
        _dragMoved = false;
        _dragStartCursor = taskbar.IsHorizontal ? cursor.X : cursor.Y;
        _dragStartArtCenter = p.ArtCenter;
        _hover = false;
        UpdateExpanded();   // collapse while dragging so only the art moves
        _pill.CaptureMouse();
        _pill.Cursor = taskbar.IsHorizontal ? Cursors.SizeWE : Cursors.SizeNS;
    }

    void OnPillMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || _taskbar is not { } taskbar || _placement is not { } p) return;
        if (!GetCursorPos(out POINT cursor)) return;

        int now = taskbar.IsHorizontal ? cursor.X : cursor.Y;
        if (Math.Abs(now - _dragStartCursor) >= 2) _dragMoved = true;
        if (!_dragMoved) return;

        double scale = taskbar.Scale;
        double artHalf = p.ArtSize * scale / 2;
        double edge = artHalf + ArtPadding * scale;
        RECT bar = taskbar.Bounds;
        double start = taskbar.IsHorizontal ? bar.Left : bar.Top;
        double end = taskbar.IsHorizontal ? bar.Right : bar.Bottom;
        double center = Math.Clamp(_dragStartArtCenter + (now - _dragStartCursor), start + edge, Math.Max(start + edge, end - edge));

        // Remember the distance from the nearer end, so the spot survives resolution and taskbar changes.
        bool fromEnd = center > (start + end) / 2;
        _settings.ManualPosition = true;
        _settings.ManualFromEnd = fromEnd;
        _settings.ManualOffset = (fromEnd ? end - (center + artHalf) : center - artHalf - start) / scale;
        SafeTick();
    }

    void OnPillMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        e.Handled = true;   // don't treat the end of a drag as a click on the art
        EndDrag();
    }

    void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        _pill.Cursor = null;
        if (_pill.IsMouseCaptured) _pill.ReleaseMouseCapture();
        if (_dragMoved) _settings.Save();
        _dragMoved = false;
        _leaveTimer.Stop();
        _leaveTimer.Start();
    }

    // =====================================================================================
    // Right-click menu
    // =====================================================================================

    async void OpenMenu()
    {
        if (_menu != null) _menu.IsOpen = false;

        // Asking the players for their state happens off the UI thread: a hung player must never freeze the taskbar.
        var sessions = await _media.ListSessionsAsync();
        if (!_shown) return;

        var menu = new ContextMenu
        {
            FontFamily = MenuFont,
            Language = XmlLanguage.GetLanguage("zh-TW"),
            PlacementTarget = _pill,
            Placement = _taskbar?.Edge switch
            {
                TaskbarEdge.Top => PlacementMode.Bottom,
                TaskbarEdge.Left => PlacementMode.Right,
                TaskbarEdge.Right => PlacementMode.Left,
                _ => PlacementMode.Top,
            },
        };

        // Which player to show.
        var players = new MenuItem { Header = "顯示哪個播放器" };
        players.Items.Add(MenuEntry("自動（優先顯示正在播放的）", _settings.PlayerAppId == null, () => SetPlayer(null)));
        if (sessions.Count > 0) players.Items.Add(new Separator());
        foreach (var (appId, playing) in sessions)
        {
            string label = MediaWatcher.FriendlyName(appId) + (playing ? "（播放中）" : "");
            var entry = MenuEntry(label, string.Equals(appId, _settings.PlayerAppId, StringComparison.OrdinalIgnoreCase), () => SetPlayer(appId));
            entry.ToolTip = appId;
            players.Items.Add(entry);
        }
        if (_settings.PlayerAppId is { } pinned && !sessions.Any(x => string.Equals(x.AppId, pinned, StringComparison.OrdinalIgnoreCase)))
            players.Items.Add(MenuEntry(MediaWatcher.FriendlyName(pinned) + "（未執行）", true, () => SetPlayer(null)));
        menu.Items.Add(players);

        // How long to stay expanded on a new track.
        var seconds = new MenuItem { Header = "換歌時展開幾秒" };
        foreach (double value in new[] { 2.0, 3, 4, 6, 8, 10 })
        {
            seconds.Items.Add(MenuEntry($"{value:0} 秒", Math.Abs(_settings.ExpandSeconds - value) < 0.01, () =>
            {
                _settings.ExpandSeconds = value;
                _settings.Save();
            }));
        }
        menu.Items.Add(seconds);

        // How long a paused player stays on the taskbar.
        var pausedHide = new MenuItem { Header = "暫停多久後隱藏" };
        var pausedChoices = new (double Seconds, string Label)[]
        {
            (0, "立即"), (30, "30 秒"), (60, "1 分鐘"), (180, "3 分鐘"), (300, "5 分鐘"), (600, "10 分鐘"), (-1, "不隱藏"),
        };
        foreach (var (value, label) in pausedChoices)
        {
            bool selected = value < 0 ? _settings.PausedHideSeconds < 0 : Math.Abs(_settings.PausedHideSeconds - value) < 0.01;
            pausedHide.Items.Add(MenuEntry(label, selected, () =>
            {
                _settings.PausedHideSeconds = value;
                _settings.Save();
                SafeTick();
            }));
        }
        menu.Items.Add(pausedHide);

        menu.Items.Add(MenuEntry("封面外圈顯示播放進度", _settings.ShowProgressRing, () =>
        {
            _settings.ShowProgressRing = !_settings.ShowProgressRing;
            _settings.Save();
            UpdateProgress();
        }));

        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("自動定位（系統匣左側）", !_settings.ManualPosition, () =>
        {
            _settings.ManualPosition = false;
            _settings.Save();
            _placement = null;
            SafeTick();
        }));
        menu.Items.Add(MenuEntry("按住 Ctrl 拖曳可移動位置", false, () => { }, enabled: false));
        menu.Items.Add(MenuEntry("嵌入工作列（開始功能表打開時也看得到）", _settings.EmbedInTaskbar, () =>
        {
            _settings.EmbedInTaskbar = !_settings.EmbedInTaskbar;
            _settings.Save();
            _embedFailed = false;
            // The host window is rebuilt on the next tick; close the menu first since it belongs to the old window.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                DestroyHost();
                SafeTick();
            }), DispatcherPriority.Background);
        }));

        menu.Items.Add(new Separator());
        bool autostart = Autostart.IsEnabled();
        menu.Items.Add(MenuEntry("開機時自動啟動", autostart, () => Autostart.SetEnabled(!autostart)));

        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("結束", false, () =>
        {
            Close();
            Application.Current.Shutdown();
        }));

        menu.Opened += (_, _) =>
        {
            _menuOpen = true;
            UpdateExpanded();
            if (PresentationSource.FromVisual(menu) is HwndSource source)
            {
                // Our window is topmost; make sure the menu isn't drawn underneath it or the taskbar.
                SetWindowPos(source.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                // The widget never takes focus, so give it to the menu: then clicking anywhere else
                // (even back into the app you were using) closes it, and Esc / arrow keys work.
                SetForegroundWindow(source.Handle);
            }
        };
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            if (ReferenceEquals(_menu, menu)) _menu = null;
            _leaveTimer.Stop();
            _leaveTimer.Start();
        };

        _menu = menu;
        menu.IsOpen = true;
    }

    static MenuItem MenuEntry(string header, bool isChecked, Action onClick, bool enabled = true)
    {
        // "_" marks an access key in WPF menus; double it so player names show as-is.
        var item = new MenuItem { Header = header.Replace("_", "__"), IsChecked = isChecked, IsEnabled = enabled };
        item.Click += (_, _) => onClick();
        return item;
    }

    void SetPlayer(string? appId)
    {
        _settings.PlayerAppId = appId;
        _settings.Save();
        _media.PreferredAppId = appId;
        _media.RequestRefresh();
    }
}
