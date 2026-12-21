using System.Diagnostics;
using System.Globalization;
using System.Numerics;
// Deliberately no CefSharp usings here: CefSharp.Core is absent from macOS/
// Linux app output, so any CefSharp type token in this always-loaded class
// would fail JIT compilation of the enclosing method on those platforms
// (input handling included) before the webview branch could be skipped.
// WebViewHost owns every CefSharp reference behind int/Silk parameters.
using Donkeh.Data;
using Donkeh.Data.Dom;
using Donkeh.Hosting;
using Donkeh.Inspector;
using Donkeh.LayoutLab;
using Donkeh.Parser;
using Donkeh.UILab;
using Silk.NET.Core;
using Silk.NET.Input;
using Silk.NET.Maths;
using StbImageSharp;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;

namespace Donkeh.Windowing;

/// <summary>
/// Owns the native window, the CSS table, layout, input routing and the OpenGL
/// display-list renderer. A UI tree is mounted once and patched by UILab; frames
/// only relayout when the tree, stylesheet, viewport or scroll state changed.
/// </summary>
/// <remarks>
/// <para>
/// An instance moves through three phases: construction (settings, text
/// measurer and an initial stylesheet build), <see cref="Mount"/> (the UILab
/// tree plus the optional inspector tree), and <see cref="Run(Donkeh.UILab.Node, string)"/> (native window,
/// OpenGL context and the frame loop). Everything before <see cref="Run(Donkeh.UILab.Node, string)"/> runs
/// on the caller's thread; <see cref="Run(Donkeh.UILab.Node, string)"/> blocks until the window closes and
/// disposes the window before returning.
/// </para>
/// <para>
/// Frames are demand driven. A layout rebuild is requested through
/// <see cref="Invalidate"/> or the internal <c>_needsLayout</c> flag, a display
/// list rebuild through <c>_needsPaint</c> (scroll offsets never move boxes),
/// and paint-only animation styles through <c>_needsAnimatedPaint</c>. The UILab
/// version counter plus the last viewport, dock and DPI values are compared each
/// frame, so an idle window does no work beyond presenting the previous frame.
/// </para>
/// <para>
/// The inspector is a second, independent renderer composited over the app (or
/// docked beside it); it never participates in the app's box tree. Docking
/// shrinks the app viewport instead of overlapping it, so the page reflows
/// exactly as it would in a smaller window.
/// </para>
/// <para>
/// All mutable interaction state (hover, press, pointer capture, focus, caret,
/// open select and text selection) is owned by this object and is pruned when
/// the referenced node leaves the tree; see <see cref="PruneInteractionNodes"/>.
/// </para>
/// </remarks>
/// <seealso cref="WindowSettings"/>
/// <seealso cref="Donkeh.LayoutLab.LayoutEngine"/>
/// <seealso cref="GLRenderer"/>
public sealed partial class DonkehWindow : IDisposable, IDonkehHostWindow
{
    // Attribute names are probed for almost every control operation, so they
    // are interned once instead of being allocated per lookup.
    /// <summary>Interned id of the <c>value</c> attribute written by text edits.</summary>
    private static readonly int ValueAttribute = InternTable.Intern("value");
    /// <summary>Interned id of the boolean <c>checked</c> attribute.</summary>
    private static readonly int CheckedAttribute = InternTable.Intern("checked");
    /// <summary>Interned id of the boolean <c>selected</c> option attribute.</summary>
    private static readonly int SelectedAttribute = InternTable.Intern("selected");

    /// <summary>The creation options this instance was built with, copied by value.</summary>
    private readonly WindowSettings _settings;

    /// <summary>Active device-to-CSS-pixel override; zero means automatic.</summary>
    private float _dpiScale;

    /// <summary>Last corner radii applied to the native window region.</summary>
    private CornerRadius _windowRegionCorners;

    /// <summary>Last client width used for the native window region.</summary>
    private int _windowRegionWidth;

    /// <summary>Last client height used for the native window region.</summary>
    private int _windowRegionHeight;

    /// <summary>Last device-to-CSS ratio used for the native window region.</summary>
    private float _windowRegionDpi;

    /// <summary>Whether a rounded native window region is currently assigned.</summary>
    private bool _windowRegionSet;

    /// <summary>Reentrancy guard for min/max size clamping in <see cref="OnResize"/>.</summary>
    private bool _clampingSize;

    /// <summary>Shared audio engine and per-element players, created on demand.</summary>
    private AudioHost? _audioHost;

    /// <summary>Previous playing state per audio element, used to raise play/pause events.</summary>
    private readonly Dictionary<ElementNode, bool> _audioWasPlaying = [];

    /// <summary>Scratch set of audio elements present in the current layout.</summary>
    private readonly HashSet<ElementNode> _audioLive = [];

    /// <summary>Shared LibVLC host and per-element video players, created on demand.</summary>
    private VideoHost? _videoHost;

    /// <summary>Previous playing state per video element, used to raise play/pause events.</summary>
    private readonly Dictionary<ElementNode, bool> _videoWasPlaying = [];

    /// <summary>Scratch set of video elements present in the current layout.</summary>
    private readonly HashSet<ElementNode> _videoLive = [];

    /// <summary>Shared offscreen CEF host and per-element webview browsers.</summary>
    private WebViewHost? _webViewHost;

    /// <summary>Scratch set of webview elements present in the current layout.</summary>
    private readonly HashSet<ElementNode> _webViewLive = [];

    /// <summary>Webview element that currently owns browser focus.</summary>
    private ElementNode? _webViewFocused;

    /// <summary>Webview element whose browser is holding a pointer press.</summary>
    private ElementNode? _webViewPressed;

    /// <summary>Author stylesheets in cascade order; the last one wins on ties.</summary>
    private readonly List<string> _stylesheets = [];

    /// <summary>
    /// Process-wide font cache; initialized with the OpenGL context in
    /// <see cref="OnLoad"/>.
    /// </summary>
    private readonly FontManager _fonts = new();

    /// <summary>Decoded image cache backing <c>img</c> replaced content.</summary>
    private readonly ImageCache _images = new();

    /// <summary>UILab renderer for the application tree. Flushed once per frame.</summary>
    private readonly Renderer _ui = new();

    /// <summary>Measures text runs for layout, caret placement and hit testing.</summary>
    private readonly TrueTypeTextMeasurer _measurer;

    /// <summary>
    /// The Silk.NET view; <see langword="null"/> until <see cref="Run(Donkeh.UILab.Node, string)"/>
    /// creates a window or <see cref="Run(Silk.NET.Windowing.IView, Donkeh.UILab.Node, string)"/>
    /// attaches an existing one.
    /// </summary>
    /// <remarks>
    /// The field is typed as <see cref="IView"/> rather than <see cref="IWindow"/>
    /// so the same host can drive a plain surface on platforms that have no
    /// desktop window, such as Android. Desktop-only members are reached through
    /// <see cref="NativeWindow"/>, which is <see langword="null"/> on mobile.
    /// </remarks>
    private IView? _window;

    /// <summary>
    /// Gets the current view as a desktop window, or <see langword="null"/> when
    /// the host was attached to a plain <see cref="IView"/>.
    /// </summary>
    private IWindow? NativeWindow => _window as IWindow;

    /// <summary>
    /// The Silk.NET input context; created in <see cref="OnLoad"/> and released in
    /// <see cref="OnClosing"/>.
    /// </summary>
    private IInputContext? _input;

    /// <summary>The OpenGL context, valid only while the frame loop is running.</summary>
    private GL? _gl;

    /// <summary>The display-list renderer; disposed with the GPU resources.</summary>
    private GLRenderer? _renderer;

    /// <summary>Reused recorder for <see cref="CanvasProps.OnDraw"/> batches.</summary>
    private readonly CanvasContext _canvasContext = new();

    /// <summary>
    /// Reusable layout engine for the app tree. Replaced by
    /// <see cref="RebuildStyles"/>.
    /// </summary>
    private LayoutEngine? _layoutEngine;

    /// <summary>The compiled HTML defaults plus author and inspector sheets.</summary>
    private DataTable? _table;

    /// <summary>The app's most recent layout result; drives hit testing and painting.</summary>
    private LayoutResult? _layoutResult;

    /// <summary>Audio boxes collected from the current layout result.</summary>
    private readonly List<LayoutBox> _audioBoxes = [];

    /// <summary>Video boxes collected from the current layout result.</summary>
    private readonly List<LayoutBox> _videoBoxes = [];

    /// <summary>Webview boxes collected from the current layout result.</summary>
    private readonly List<LayoutBox> _webViewBoxes = [];

    /// <summary>Canvas boxes collected from the current layout result.</summary>
    private readonly List<LayoutBox> _canvasBoxes = [];

    /// <summary>The layout result the media box lists were built from.</summary>
    private LayoutResult? _mediaBoxesResult;

    /// <summary>
    /// The layout result currently being submitted, used by
    /// <see cref="DrawCanvasAt"/> so the canvas callback can be a cached delegate
    /// instead of a closure allocated on every frame.
    /// </summary>
    private LayoutResult? _submittingLayout;

    /// <summary>Cached canvas callback passed to <see cref="GLRenderer.Submit(LayoutResult, Action{int, Rect})"/>.</summary>
    private Action<int, Rect>? _drawCanvasCallback;

    /// <summary>The live app root as returned by <see cref="Renderer.Mount"/>.</summary>
    private Node? _root;

    /// <summary>The caller's root node, i.e. the tree without any inspector wrapper.</summary>
    private Node? _appRoot;

    /// <summary>Root length context for the app tree (font-relative and viewport units).</summary>
    private readonly RendererContext _context = new();

    /// <summary>Root length context for the inspector tree, kept separate from the app's.</summary>
    private readonly RendererContext _devToolsContext = new();

    /// <summary>Live inspector model shared with <see cref="InspectorPanel"/>.</summary>
    private readonly DevToolsState _devTools = new();

    /// <summary>
    /// The standalone inspector window host, created on demand for
    /// <see cref="DevToolsDock.Window"/>.
    /// </summary>
    private DevToolsWindowHost? _devToolsWindow;

    /// <summary>The mounted inspector panel component, if devtools are enabled.</summary>
    private InspectorPanel? _devToolsPanel;

    /// <summary>
    /// UILab renderer for the inspector tree; <see langword="null"/> when devtools
    /// are disabled.
    /// </summary>
    private Renderer? _devToolsUi;

    /// <summary>The inspector tree's live root, separate from the app root.</summary>
    private Node? _devToolsRoot;

    /// <summary>
    /// Layout engine for the inspector tree; <see langword="null"/> when devtools
    /// are disabled.
    /// </summary>
    private LayoutEngine? _devToolsLayoutEngine;

    /// <summary>The inspector's most recent layout result.</summary>
    private LayoutResult? _devToolsLayout;

    /// <summary>
    /// UILab version the inspector was last laid out against; <c>-1</c> forces a
    /// rebuild.
    /// </summary>
    private int _lastDevToolsVersion = -1;

    /// <summary>
    /// Window width the inspector was last laid out at; <c>-1</c> forces a rebuild.
    /// </summary>
    private int _lastDevToolsWidth = -1;

    /// <summary>
    /// Window height the inspector was last laid out at; <c>-1</c> forces a rebuild.
    /// </summary>
    private int _lastDevToolsHeight = -1;

    /// <summary>
    /// Dock position the inspector was last laid out for; <c>-1</c> forces a rebuild.
    /// </summary>
    private int _lastDevToolsDock = -1;

    /// <summary>
    /// Whether the inspector was visible at the last layout; drives the show/hide
    /// relayout.
    /// </summary>
    private bool _lastDevToolsVisible;

    /// <summary>
    /// DPI scale the inspector was last laid out at; compared with a small epsilon.
    /// </summary>
    private float _lastDevToolsDpi;

    /// <summary>Seconds accumulated since the inspector's last model refresh.</summary>
    private double _lastDevToolsRefresh;

    /// <summary>
    /// Seconds accumulated since the performance tab last sampled counters
    /// (0.25 s cadence).
    /// </summary>
    private double _performanceSampleTimer;

    /// <summary>Timestamp the window was constructed at; the base for all animation time.</summary>
    private readonly long _animationStartTicks = Stopwatch.GetTimestamp();

    /// <summary>Monotonic animation clock in seconds, sampled once per frame.</summary>
    private double _animationTimeSeconds;

    /// <summary>
    /// Bumped when :hover, :active or :focus state changes. Style caches include
    /// it because a state change on one node can restyle a sibling or descendant.
    /// </summary>
    private long _interactionVersion;

    /// <summary>Animation clock value at the last app layout driven by an animation.</summary>
    private double _lastAnimationLayoutTime;

    /// <summary>
    /// Animation clock value at the last inspector layout driven by an animation.
    /// </summary>
    private double _lastDevToolsAnimationLayoutTime;

    /// <summary>
    /// Minimum spacing between animation-driven layouts. Animations still
    /// present at the display refresh rate, but the box tree is only rebuilt at
    /// 60 Hz, which bounds CPU cost on high-refresh displays.
    /// </summary>
    private const double AnimationLayoutInterval = 1.0 / 60.0;

    /// <summary>
    /// Set when the box tree must be rebuilt. Cleared by a full
    /// <see cref="Donkeh.LayoutLab.LayoutEngine.Layout(IgniteSupportedDomNode, LayoutOptions)"/>
    /// pass, which also clears
    /// the two lighter paint flags.
    /// </summary>
    private bool _needsLayout = true;

    /// <summary>
    /// Set when only the display list must be rebuilt (scroll offset change).
    /// Cleared by <see cref="Donkeh.LayoutLab.LayoutEngine.Repaint"/> and by any
    /// full layout.
    /// </summary>
    private bool _needsPaint;

    /// <summary>
    /// Set when transform/opacity animations need new computed styles but the
    /// geometry is unchanged. Cleared by
    /// <see cref="Donkeh.LayoutLab.LayoutEngine.RepaintAnimated"/>.
    /// </summary>
    private bool _needsAnimatedPaint;

    /// <summary>
    /// Set when the inspector's display list must be rebuilt; cleared by its
    /// repaint.
    /// </summary>
    private bool _needsDevToolsPaint;

    /// <summary>Scratch display list for inspector overlays (caret); rebuilt every frame.</summary>
    private readonly InstructionBuffer _devToolsOverlay = new(16);

    /// <summary>Constants referenced by <see cref="_devToolsOverlay"/>.</summary>
    private readonly ConstantPool _devToolsOverlayConstants = new();

    /// <summary>Reusable display list for app overlays (select menu, caret, hover box).</summary>
    private readonly InstructionBuffer _overlay = new(64);

    /// <summary>Constants referenced by <see cref="_overlay"/>.</summary>
    private readonly ConstantPool _overlayConstants = new();

    /// <summary>Layout options reused by the app tree; mutated in place each layout.</summary>
    private readonly LayoutOptions _appOptions = new();

    /// <summary>Layout options reused by the inspector tree; never shared with the app.</summary>
    private readonly LayoutOptions _devToolsOptions = new();

    /// <summary>Supplies display text for form controls and replaced elements.</summary>
    private readonly Func<IgniteSupportedDomNode, string?> _textProvider;

    /// <summary>Overrides the text colour for placeholder runs.</summary>
    private readonly Func<IgniteSupportedDomNode, string, uint?> _textColorProvider;

    /// <summary>Supplies intrinsic sizes for images and embedded content.</summary>
    private readonly Func<IgniteSupportedDomNode, Size?> _intrinsicSizeProvider;

    /// <summary>Supplies the image to draw for a resolved box.</summary>
    private readonly Func<LayoutBox, ImageSpec?> _imageProvider;

    /// <summary>
    /// Custom painter that draws app controls after the box background and border.
    /// </summary>
    private readonly Action<LayoutBox, InstructionBuffer, ConstantPool> _appPainter;

    /// <summary>Custom painter for inspector chrome (colour wheel, swatches).</summary>
    private readonly Action<LayoutBox, InstructionBuffer, ConstantPool> _devToolsPainter;

    /// <summary>True once <see cref="Dispose"/> has run; makes disposal idempotent.</summary>
    private bool _disposed;

    /// <summary>True once GL objects were released; guards against double GPU teardown.</summary>
    private bool _gpuDisposed;

    /// <summary>
    /// UILab version the app was last laid out against; <c>-1</c> forces a rebuild.
    /// </summary>
    private int _lastUiVersion = -1;

    /// <summary>UILab version the inspector model was last refreshed against.</summary>
    private int _lastInspectorAppVersion = -1;

    /// <summary>Window width of the last layout, in CSS pixels.</summary>
    private int _lastWidth;

    /// <summary>Window height of the last layout, in CSS pixels.</summary>
    private int _lastHeight;

    /// <summary>
    /// App viewport width of the last layout, after docked inspector space is
    /// removed.
    /// </summary>
    private int _lastAppWidth;

    /// <summary>
    /// App viewport height of the last layout, after docked inspector space is
    /// removed.
    /// </summary>
    private int _lastAppHeight;

    /// <summary>DPI scale of the last layout; changes above 0.001 force a relayout.</summary>
    private float _lastDpi;

    /// <summary>Box count of the last layout, reported to the performance tab.</summary>
    private int _cachedLayoutBoxCount;

    /// <summary>DOM node count of the last layout, reported to the performance tab.</summary>
    private int _cachedNodeCount;

    /// <summary>
    /// The shared inspector state when this window hosts a standalone panel.
    /// </summary>
    /// <value>
    /// A state object owned by another window's inspector; <see langword="null"/>
    /// when the inspector is docked or disabled.
    /// </value>
    /// <remarks>
    /// The frame loop honours <see cref="DevToolsState.ScrollSelectedIntoView"/>
    /// from this state as well as its own, which lets the app window scroll a
    /// selection made in a separate inspector window.
    /// </remarks>
    public DevToolsState? SharedDevToolsState { get; set; }

    /// <summary>
    /// Target path for the next completed frame. When set, the frame is saved and
    /// the window closes; see <see cref="RequestScreenshot"/>.
    /// </summary>
    private string? _screenshotPath;

    /// <summary>Scratch list of <c>position: fixed</c> boxes, rebuilt when layout changes.</summary>
    private readonly List<LayoutBox> _hitFixedBoxes = [];

    /// <summary>The app layout result the fixed-box list was built from.</summary>
    private LayoutResult? _hitFixedBoxesResult;

    /// <summary>
    /// The hovered element and all of its ancestors, used to clear <c>:hover</c>.
    /// </summary>
    private readonly List<ElementNode> _hoverChain = [];

    /// <summary>
    /// The pressed element and all of its ancestors, used to clear <c>:active</c>.
    /// </summary>
    private readonly List<ElementNode> _activeChain = [];

    /// <summary>The element under the pointer, or <see langword="null"/>.</summary>
    private ElementNode? _hovered;

    /// <summary>The element the last press landed on; drives the click on release.</summary>
    private ElementNode? _pressed;

    /// <summary>Pointer position where the current press started.</summary>
    private float _pressX;

    /// <summary>Pointer position where the current press started.</summary>
    private float _pressY;

    /// <summary>
    /// The element that captured the pointer (a <c>pointerdown</c> handler target).
    /// </summary>
    private ElementNode? _pointerTarget;

    /// <summary>The nearest <c>draggable</c> element under the current press.</summary>
    private ElementNode? _dragSource;

    /// <summary>Payload shared by every event in the active drag.</summary>
    private DataTransfer? _dragData;

    /// <summary>Pointer X where the current press started, for the drag threshold.</summary>
    private float _dragStartX;

    /// <summary>Pointer Y where the current press started, for the drag threshold.</summary>
    private float _dragStartY;

    /// <summary>True when a press is on a draggable element but has not moved yet.</summary>
    private bool _dragPending;

    /// <summary>True once <c>dragstart</c> has run and the drag is live.</summary>
    private bool _dragActive;

    /// <summary>The element currently receiving <c>dragover</c> and <c>drop</c>.</summary>
    private ElementNode? _dragOver;

    /// <summary>True while a drag image should follow the pointer.</summary>
    private bool _dragGhostActive;

    /// <summary>The short label painted into the drag image.</summary>
    private string _dragGhostText = "";

    /// <summary>Background colour of the drag image, taken from the source element.</summary>
    private uint _dragGhostBackground = 0xFFF3F4F6;

    /// <summary>Border colour of the drag image.</summary>
    private uint _dragGhostBorder = 0x33000000;

    /// <summary>Text colour of the drag image.</summary>
    private uint _dragGhostTextColor = 0xFF202124;

    /// <summary>Font family used by the drag image.</summary>
    private string _dragGhostFontFamily = "Segoe UI";

    /// <summary>Drag image width in window CSS pixels.</summary>
    private float _dragGhostWidth = 160;

    /// <summary>Drag image height in window CSS pixels.</summary>
    private float _dragGhostHeight = 34;

    /// <summary>Horizontal grab offset inside the source box.</summary>
    private float _dragGhostOffsetX = 16;

    /// <summary>Vertical grab offset inside the source box.</summary>
    private float _dragGhostOffsetY = 16;

    /// <summary>True while an inspect-mode press is pending, awaiting its release.</summary>
    private bool _inspectPressed;

    /// <summary>The last cursor requested, cached to avoid redundant native cursor sets.</summary>
    private StandardCursor _cursorKind = StandardCursor.Arrow;

    /// <summary>The focused element; text input, caret and key handling target it.</summary>
    private ElementNode? _focused;

    /// <summary>Working copy of the focused control's text, committed back on blur.</summary>
    private string? _editText;

    /// <summary>Caret offset into <see cref="_editText"/>, in UTF-16 code units.</summary>
    private int _caretIndex;

    /// <summary>Persistent custom colours shown by the native colour chooser.</summary>
    private readonly uint[] _colorDialogCustomColors = new uint[16];

    /// <summary>Textarea currently being resized by a pointer drag, or null.</summary>
    private ElementNode? _resizeTarget;

    private float _resizeStartX;
    private float _resizeStartY;
    private float _resizeStartWidth;
    private float _resizeStartHeight;
    private float _resizeEdgeWidth;
    private float _resizeEdgeHeight;
    private bool _resizeBorderBox;
    private string _resizeStylePrefix = string.Empty;

    /// <summary>
    /// Horizontal caret position to preserve while moving between visual lines
    /// with Up and Down, or <see langword="null"/> when the next vertical move
    /// should start from the current caret.
    /// </summary>
    private float? _caretDesiredX;

    /// <summary>Cached caret target element.</summary>
    private ElementNode? _caretCacheElement;

    /// <summary>Edit text the cached caret was computed from.</summary>
    private string? _caretCacheText;

    /// <summary>Caret index the cached rectangle was computed for.</summary>
    private int _caretCacheIndex;

    /// <summary>Layout result the cached caret was computed from.</summary>
    private LayoutResult? _caretCacheLayout;

    /// <summary>Element revision the cached caret was computed at.</summary>
    private int _caretCacheRevision;

    /// <summary>Cached caret rectangle in window CSS pixels.</summary>
    private Rect _caretCacheRect;

    /// <summary>Horizontal control scroll the cached caret was projected with.</summary>
    private float _caretCacheScrollX;

    /// <summary>Vertical control scroll the cached caret was projected with.</summary>
    private float _caretCacheScrollY;

    /// <summary>Whether the caret cache fields hold a usable rectangle.</summary>
    private bool _caretCacheValid;

    /// <summary>Timestamp the caret blink cycle was last restarted.</summary>
    private long _caretBlinkStart;

    /// <summary>
    /// Keys whose key-down has been seen without a matching key-up, used to tell
    /// a native auto-repeat from a fresh press on hosts that deliver both.
    /// </summary>
    private readonly HashSet<Key> _heldKeys = [];

    /// <summary>Key currently driven by the host's synthetic auto-repeat, or null.</summary>
    private Key? _repeatKey;

    /// <summary>Keyboard that produced the key being auto-repeated.</summary>
    private IKeyboard? _repeatKeyboard;

    /// <summary>Element focused when the repeat began; a focus change ends it.</summary>
    private ElementNode? _repeatTarget;

    /// <summary>Stopwatch timestamp at which the next auto-repeat step is due.</summary>
    private long _repeatNextTicks;

    /// <summary>Delay before a held editing key starts repeating, matching common OS defaults.</summary>
    private const double KeyRepeatDelaySeconds = 0.5;

    /// <summary>Interval between auto-repeat steps, roughly thirty per second.</summary>
    private const double KeyRepeatIntervalSeconds = 0.031;

    /// <summary>Committed option index per <c>select</c> element, overriding markup.</summary>
    private readonly Dictionary<ElementNode, int> _selectIndices = [];

    /// <summary>Scratch list of select entries whose element left the tree.</summary>
    private readonly List<ElementNode> _staleSelects = [];

    /// <summary>The <c>select</c> whose dropdown is open, or <see langword="null"/>.</summary>
    private ElementNode? _openSelect;

    /// <summary>Highlighted row in the open dropdown; <c>-1</c> when no row is hovered.</summary>
    private int _openSelectHover = -1;

    /// <summary>Characters typed into a focused select for incremental matching.</summary>
    private string _selectTypeAhead = string.Empty;

    /// <summary>Timestamp of the last type-ahead character, in stopwatch ticks.</summary>
    private long _selectTypeAheadTicks;

    /// <summary>How long a select type-ahead prefix stays alive.</summary>
    private const double SelectTypeAheadSeconds = 1.0;

    /// <summary>
    /// Root length context of the most recent app layout, used to resolve lengths.
    /// </summary>
    private LengthContext _lengthContext;

    /// <summary>Last known pointer X in window CSS pixels.</summary>
    private float _mouseX;

    /// <summary>Last known pointer Y in window CSS pixels.</summary>
    private float _mouseY;

    /// <summary>Whether a pointer move is waiting for the next frame.</summary>
    private bool _mouseMovePending;

    /// <summary>Latest coalesced pointer X.</summary>
    private float _pendingMouseX;

    /// <summary>Latest coalesced pointer Y.</summary>
    private float _pendingMouseY;

    /// <summary>Smooth-scroll animations keyed by the scrolling node.</summary>
    private readonly Dictionary<IgniteSupportedDomNode, ScrollAnimation> _scrollAnimations = [];

    /// <summary>Scratch list of scroll animations whose node left the tree.</summary>
    private readonly List<IgniteSupportedDomNode> _staleScrollAnimations = [];

    /// <summary>Active thumb drag on a native scrollbar, if any.</summary>
    private ScrollbarDrag? _scrollDrag;

    /// <summary>CSS pixels a touch must travel before the press becomes a pan.</summary>
    private const float TouchPanThreshold = 8;

    /// <summary>Extra CSS pixels added inward to scrollbar hit targets for touch.</summary>
    private const float TouchScrollbarHitSlop = 12;

    /// <summary>Whether a touch-like press is waiting to see whether it becomes a pan.</summary>
    private bool _touchPanPending;

    /// <summary>Whether the current touch-like press is panning a scroll container.</summary>
    private bool _touchPanning;

    /// <summary>Node of the scroll container captured by the current gesture.</summary>
    private IgniteSupportedDomNode? _touchPanNode;

    /// <summary>Element that received the touch-like press, used to validate a tap.</summary>
    private ElementNode? _touchPanStartTarget;

    /// <summary>Press position that starts a pan once the touch threshold is crossed.</summary>
    private float _touchPanStartX;

    /// <summary>Press position that starts a pan once the touch threshold is crossed.</summary>
    private float _touchPanStartY;

    /// <summary>Last position already applied to the active pan.</summary>
    private float _touchPanLastX;

    /// <summary>Last position already applied to the active pan.</summary>
    private float _touchPanLastY;

    /// <summary>Whether the locked pan axis is vertical; otherwise horizontal.</summary>
    private bool _touchPanVertical;

    /// <summary>How long a finger must stay still before it becomes a context menu.</summary>
    private const int LongPressMilliseconds = 500;

    /// <summary>CSS pixels the finger may drift during a long press.</summary>
    private const float LongPressMoveTolerance = 10;

    /// <summary>Whether a touch press is waiting to become a context menu.</summary>
    private bool _longPressPending;

    /// <summary>Whether a long press already dispatched its context menu.</summary>
    private bool _longPressFired;

    /// <summary>Timestamp when the long-press candidate started.</summary>
    private long _longPressStartTicks;

    /// <summary>Press X for the long-press candidate.</summary>
    private float _longPressX;

    /// <summary>Press Y for the long-press candidate.</summary>
    private float _longPressY;

    /// <summary>The element hit when the long-press candidate started.</summary>
    private ElementNode? _longPressHit;

    /// <summary>Audio or video element whose progress thumb is being dragged, if any.</summary>
    private ElementNode? _mediaSeekElement;

    /// <summary>Range input whose track is being scrubbed, if any.</summary>
    private ElementNode? _rangeDragElement;

    /// <summary>Width in CSS pixels of the invisible frameless resize handle.</summary>
    private const int FramelessResizeBorder = 6;

    /// <summary>Whether the native window is being moved by an <c>app-region: drag</c> element.</summary>
    private bool _windowDragging;

    /// <summary>Screen-space pointer position when the window drag started.</summary>
    private Vector2D<int> _windowDragStartScreen;

    /// <summary>Native window position when the window drag started.</summary>
    private Vector2D<int> _windowDragStartPosition;

    /// <summary>Whether a frameless window edge is currently being dragged.</summary>
    private bool _windowResizing;

    /// <summary>Edges held by the active frameless resize interaction.</summary>
    private WindowResizeEdges _resizeEdges;

    /// <summary>Screen-space pointer position when the resize started.</summary>
    private Vector2D<int> _resizeStartScreen;

    /// <summary>Native window position when the resize started.</summary>
    private Vector2D<int> _resizeStartPosition;

    /// <summary>Client size when the resize started.</summary>
    private Vector2D<int> _resizeStartSize;

    /// <summary>
    /// Creates the window controller, its text measurer and the initial CSS
    /// table. The native window is not created until <see cref="Run(Donkeh.UILab.Node, string)"/> is called.
    /// </summary>
    /// <param name="settings">
    /// Creation options. The value is copied, so later changes to the caller's
    /// copy have no effect.
    /// </param>
    /// <remarks>
    /// The constructor compiles the built-in HTML stylesheet, the inspector
    /// stylesheet when <see cref="WindowSettings.EnableDevTools"/> is set, and
    /// wires the inspector's <c>StylesChanged</c> notifications. It allocates no
    /// GPU resources, so it is safe to call before a graphics context exists.
    /// </remarks>
    /// <seealso cref="WindowSettings"/>
    public DonkehWindow(WindowSettings settings)
    {
        _settings = settings;
        _dpiScale = settings.DpiScale;
        _measurer = new TrueTypeTextMeasurer(_fonts);
        _devTools.Dock = settings.DevToolsPosition;
        _devTools.StylesChanged += OnDevToolsStylesChanged;
        _textProvider = GetDisplayText;
        _textColorProvider = GetTextColorOverride;
        _intrinsicSizeProvider = GetIntrinsicSize;
        _imageProvider = GetImage;
        _appPainter = PaintElementContent;
        _devToolsPainter = PaintDevToolsContent;
        RebuildStyles();
    }

    /// <summary>Raised after the OpenGL context and input devices are ready.</summary>
    /// <remarks>
    /// Fires from the frame thread inside the Silk.NET load callback, before the
    /// first frame. <see cref="Gl"/>, <see cref="SilkWindow"/> and
    /// <see cref="Input"/> are already non-null here, so handlers may upload
    /// textures or register extra input callbacks. The handler receives the
    /// window that finished initializing.
    /// </remarks>
    public event Action<DonkehWindow>? Loaded;

    /// <summary>Raised once per frame before pending UI work is flushed.</summary>
    /// <remarks>
    /// This is the earliest hook in the frame and the only one guaranteed to run
    /// before UILab flushes queued state updates. The handler receives the window
    /// about to render and the seconds elapsed since the previous frame. Handlers
    /// run on the frame thread; blocking here stalls the window.
    /// </remarks>
    public event Action<DonkehWindow, double>? BeforeFrame;

    /// <summary>Raised when the native window closes.</summary>
    /// <remarks>
    /// Fires from <see cref="OnClosing"/> while the GL context is still alive but
    /// after input devices and GPU resources have been released. The handler
    /// receives the window being closed. Use it for non-GPU cleanup; do not issue
    /// draw calls.
    /// </remarks>
    public event Action<DonkehWindow>? Closed;

    /// <summary>Gets the underlying Silk.NET window, when the host is a desktop window.</summary>
    /// <value>
    /// The native window after <see cref="Run(Donkeh.UILab.Node, string)"/> has created it,
    /// or <see langword="null"/> when the host was attached to a plain view (for
    /// example on Android) or before <c>Run</c> has created anything.
    /// </value>
    public IWindow? SilkWindow => NativeWindow;

    /// <summary>Gets the underlying Silk.NET view for either host style.</summary>
    /// <value>
    /// The window or attached view while the host is running, otherwise
    /// <see langword="null"/>.
    /// </value>
    /// <remarks>
    /// Prefer this over <see cref="SilkWindow"/> for platform-neutral code; a
    /// mobile host creates an <see cref="IView"/> that is not a desktop window.
    /// </remarks>
    public IView? SilkView => _window;

    /// <summary>Gets the OpenGL API surface bound to the window.</summary>
    /// <value>
    /// The GL context while the frame loop is running, otherwise
    /// <see langword="null"/>.
    /// </value>
    /// <remarks>
    /// Usable from <see cref="Loaded"/> onwards; <see cref="DisposeGpu"/> releases it.
    /// </remarks>
    public GL? Gl => _gl;

    /// <summary>
    /// Gets the font pipeline used by layout and painting.
    /// </summary>
    /// <remarks>
    /// Call <see cref="Donkeh.Windowing.FontManager.RegisterFont"/> before
    /// <see cref="Run(Node, string)"/> to add a TTF, OTF, WOFF or WOFF2 family
    /// without installing it system-wide. The manager is created with the window
    /// and is disposed with it.
    /// </remarks>
    public FontManager Fonts => _fonts;

    /// <summary>
    /// Gets or sets the device-to-CSS-pixel ratio used by layout and pointer input.
    /// </summary>
    /// <value>
    /// Zero for automatic detection, or a positive density supplied by a platform
    /// host. Assigning a value before the first frame takes effect on that frame.
    /// </value>
    /// <remarks>
    /// Mobile hosts can assign this from <see cref="Loaded"/> once the view reports
    /// its size. See <see cref="WindowSettings.DpiScale"/> for the semantics.
    /// </remarks>
    public float DpiScale
    {
        get => _dpiScale;
        set => _dpiScale = value;
    }

    /// <summary>Gets the Silk.NET input context that feeds pointer and keyboard events.</summary>
    /// <value>
    /// The input context between <see cref="Loaded"/> and window close, otherwise
    /// <see langword="null"/>.
    /// </value>
    public IInputContext? Input => _input;

    /// <summary>
    /// Gets or sets the submission strategy used by the live renderer.
    /// </summary>
    /// <value>
    /// <see cref="RenderPath.Auto"/> before the context exists, otherwise the
    /// path requested by <see cref="WindowSettings.RenderPath"/> or the last
    /// value assigned here.
    /// </value>
    /// <remarks>
    /// A change takes effect on the next frame. Forcing
    /// <see cref="RenderPath.Indirect"/> on a driver without indirect-draw
    /// support degrades to <see cref="RenderPath.Direct"/> for that frame.
    /// </remarks>
    public RenderPath RenderPath
    {
        get => _renderer?.Path ?? _settings.RenderPath;
        set
        {
            if (_renderer is not null)
            {
                _renderer.Path = value;
            }
        }
    }

    /// <summary>Gets the UILab renderer that owns the application tree.</summary>
    /// <value>A renderer that is mounted at most once, by <see cref="Mount"/>.</value>
    /// <remarks>
    /// Its <see cref="Renderer.Version"/> is the change signal the frame loop uses
    /// to decide whether the box tree must be rebuilt.
    /// </remarks>
    public Renderer UI => _ui;

    /// <summary>Gets the live application root node returned by UILab.</summary>
    /// <value>
    /// The mounted root, including any wrapper nodes UILab introduced, or
    /// <see langword="null"/> before <see cref="Mount"/>.
    /// </value>
    public Node? Root => _root;

    /// <summary>The application root, without the inspector wrapper.</summary>
    /// <value>
    /// The node passed to <see cref="Mount"/>, or <see langword="null"/> before
    /// the first mount.
    /// </value>
    /// <remarks>
    /// The inspector tree is never reachable through this node; it lives in a
    /// separate UILab renderer and is composited over the app.
    /// </remarks>
    public Node? AppRoot => _appRoot;

    /// <summary>Live inspector state. Read or change it to open, close or move devtools.</summary>
    /// <remarks>
    /// Changes that affect layout, such as <see cref="DevToolsState.Visible"/> or
    /// <see cref="DevToolsState.Dock"/>, are picked up on the next frame; the
    /// convenience methods <see cref="ShowDevTools"/>, <see cref="HideDevTools"/>
    /// and <see cref="ToggleDevTools"/> additionally force the relayout.
    /// </remarks>
    public DevToolsState DevTools => _devTools;

    /// <summary>Gets the layout result painted by the most recent frame.</summary>
    /// <value>
    /// The app's box tree, display list and per-node box map, or
    /// <see langword="null"/> before the first layout.
    /// </value>
    /// <remarks>
    /// Unless the inspector runs in its own window, the boxes in this result are
    /// reused and mutated by the next layout; read it only between frames.
    /// </remarks>
    public LayoutResult? FrameResult => _layoutResult;

    /// <summary>Gets the number of frames presented since the window opened.</summary>
    public int FrameCount { get; private set; }

    /// <summary>
    /// Gets the duration of the last frame, in milliseconds, as reported by the
    /// window loop.
    /// </summary>
    /// <remarks>This is the loop delta, not the CPU time spent producing the frame.</remarks>
    public double LastFrameMilliseconds { get; private set; }

    /// <summary>
    /// Gets the time spent in the last layout, repaint or animated repaint, in
    /// milliseconds.
    /// </summary>
    /// <remarks>Zero on frames that reused the previous geometry entirely.</remarks>
    public double LastLayoutMilliseconds { get; private set; }

    /// <summary>
    /// Gets the time spent submitting the last frame to the renderer, in
    /// milliseconds.
    /// </summary>
    public double LastRenderMilliseconds { get; private set; }

    /// <summary>
    /// Gets the number of display-list instructions produced by the last layout.
    /// </summary>
    /// <value>
    /// The app instructions plus the inspector instructions, measured in
    /// <c>Instruction</c> entries.
    /// </value>
    public int LastInstructionCount =>
        (_layoutResult?.Opcodes.Length ?? 0) + (_devToolsLayout?.Opcodes.Length ?? 0);

    /// <summary>Milliseconds spent flushing pending UI updates on the last frame.</summary>
    /// <remarks>Measures <see cref="Renderer.Flush"/> for both the app and the inspector.</remarks>
    public double LastUpdateMilliseconds { get; private set; }

    /// <summary>Shows or hides the built-in inspector.</summary>
    /// <remarks>
    /// <para>
    /// Does nothing when <see cref="WindowSettings.EnableDevTools"/> is
    /// <see langword="false"/>. Hiding also leaves inspect mode, clears the
    /// inspected hover target and resets the pointer to an arrow so a hidden
    /// inspector cannot keep intercepting picks.
    /// </para>
    /// <para>
    /// The inspector model is refreshed immediately and the tree is marked for
    /// layout, so the first frame after the call is already consistent.
    /// </para>
    /// </remarks>
    /// <seealso cref="ShowDevTools"/>
    /// <seealso cref="HideDevTools"/>
    public void ToggleDevTools()
    {
        if (!_settings.EnableDevTools)
        {
            return;
        }

        _devTools.Visible = !_devTools.Visible;

        if (!_devTools.Visible)
        {
            _devTools.InspectMode = false;
            _devTools.Hovered = null;
            _devTools.ColorPickerRuleIndex = -1;
            SetCursor(StandardCursor.Arrow);
        }

        _devTools.Refresh();
        _devToolsPanel?.Tick();
        _needsLayout = true;
    }

    /// <summary>Shows the built-in inspector.</summary>
    /// <remarks>
    /// No-op when devtools are disabled by <see cref="WindowSettings.EnableDevTools"/>.
    /// Showing is idempotent; it refreshes the inspector model and schedules a
    /// layout so docked panels take their space immediately.
    /// </remarks>
    public void ShowDevTools()
    {
        if (!_settings.EnableDevTools)
        {
            return;
        }

        _devTools.Visible = true;
        _devTools.Refresh();
        _devToolsPanel?.Tick();
        _needsLayout = true;
    }

    /// <summary>Hides the built-in inspector.</summary>
    /// <remarks>
    /// Always safe to call, even when devtools are disabled. Hiding clears
    /// inspect mode, the hovered element, the colour-picker target and the
    /// pointer cursor, and restores the full app viewport.
    /// </remarks>
    public void HideDevTools()
    {
        _devTools.Visible = false;
        _devTools.InspectMode = false;
        _devTools.Hovered = null;
        _devTools.ColorPickerRuleIndex = -1;
        SetCursor(StandardCursor.Arrow);
        _devTools.Refresh();
        _devToolsPanel?.Tick();
        _needsLayout = true;
    }

    /// <summary>The mount point of the live tree. Call <see cref="Mount"/> first.</summary>
    /// <param name="root">The UILab tree to mount; must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="root"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A tree is already mounted. A window owns exactly one tree; create another
    /// instance for a second document.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Mounts the app tree into <see cref="UI"/> and, when devtools are enabled,
    /// builds the inspector tree in a second renderer. The inspector is
    /// composited separately and never wraps or alters the app's nodes.
    /// </para>
    /// <para>
    /// The method only records and mounts; no layout runs until the next frame.
    /// It must be called on the thread that owns the window.
    /// </para>
    /// </remarks>
    /// <seealso cref="Run(Node, string)"/>
    public void Mount(Node root)
    {
        ArgumentNullException.ThrowIfNull(root);

        if (_root is not null)
        {
            throw new InvalidOperationException("A tree is already mounted.");
        }

        _appRoot = root;
        _devTools.AppRoot = root;

        // The application root is mounted exactly as it would be without
        // devtools. The inspector lives in its own renderer and is composited
        // as a fixed overlay, so it never changes the app's box tree.
        _root = _ui.Mount(root);

        if (_settings.EnableDevTools)
        {
            var devToolsUi = new Renderer();
            var panel = _.C<InspectorPanel, InspectorPanelProps>(
                new InspectorPanelProps { State = _devTools });

            _devToolsRoot = devToolsUi.Mount(
                _.H("div", new Props { ClassName = "dt-host" }, panel));
            _devToolsUi = devToolsUi;
            _devToolsPanel = devToolsUi.FindComponent<InspectorPanel>();
        }

        _needsLayout = true;
    }

    /// <summary>Replaces all author stylesheets. The built-in HTML sheet always applies first.</summary>
    /// <param name="css">
    /// A single CSS document, or <see langword="null"/> or whitespace to keep only
    /// the user-agent sheet.
    /// </param>
    /// <remarks>
    /// <para>
    /// The previous author sheets are dropped and the whole
    /// <see cref="DataTable"/> is rebuilt: user-agent rules first, then this
    /// sheet, then the inspector sheet when devtools are enabled. Existing style
    /// caches and layout engines are discarded, so the next frame performs a
    /// full restyle and relayout.
    /// </para>
    /// <para>
    /// Call this before or after <see cref="Mount"/>; a mounted tree is
    /// re-matched against the new table without being remounted.
    /// </para>
    /// </remarks>
    public void SetStylesheet(string? css)
    {
        _stylesheets.Clear();

        if (!string.IsNullOrWhiteSpace(css))
        {
            _stylesheets.Add(css);
        }

        RebuildStyles();
    }

    /// <summary>Appends an author stylesheet after the existing sheets.</summary>
    /// <param name="css">The CSS document to append; must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="css"/> is <see langword="null"/>.
    /// </exception>
    /// <remarks>
    /// Appended sheets cascade after earlier author sheets and therefore win on
    /// equal specificity. The table is rebuilt and the tree relaid out on the
    /// next frame, exactly like <see cref="SetStylesheet"/>.
    /// </remarks>
    public void AddStylesheet(string css)
    {
        ArgumentNullException.ThrowIfNull(css);
        _stylesheets.Add(css);
        RebuildStyles();
    }

    /// <summary>
    /// Marks every mounted component dirty so the next frame re-runs its
    /// <see cref="Donkeh.UILab.Component.Render"/> method.
    /// </summary>
    /// <remarks>
    /// Development tooling calls this after a .NET hot reload patch has replaced
    /// component method bodies. The tree is not remounted: component instances and
    /// hook state survive, and the normal diff updates only the output that changed.
    /// Call on the frame thread.
    /// </remarks>
    public void RefreshComponents()
    {
        _ui.RefreshAll();
    }

    /// <summary>Marks the current tree as needing a new layout pass.</summary>
    /// <remarks>
    /// Use after mutating DOM state or CSS variables outside a UILab render, where
    /// no <see cref="Renderer.Version"/> bump signal exists. This is a full box
    /// rebuild, not just a repaint: prefer scroll offsets or animation state when
    /// geometry is unchanged. Call on the frame thread.
    /// </remarks>
    public void Invalidate() => _needsLayout = true;

    /// <summary>
    /// Requests a repaint without re-running layout. Use this after changing a
    /// node's scroll offsets: geometry is unchanged and the painter already
    /// applies the new offsets.
    /// </summary>
    /// <remarks>
    /// Prefer this over <see cref="Invalidate"/> for scrolling and other
    /// paint-only changes. A full layout rebuild on every pointer move makes a
    /// drag stutter.
    /// </remarks>
    public void RequestRepaint() => _needsPaint = true;

    /// <summary>
    /// Saves the next finished frame to a 24-bit BMP and closes the window. This
    /// is useful for headless smoke tests and visual regression fixtures.
    /// </summary>
    /// <param name="path">Destination file path; missing directories are created.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="path"/> is <see langword="null"/>, empty or whitespace.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Capture happens after the frame has been rendered and before the next one
    /// starts: the framebuffer is read back bottom-up, converted from RGB to BGR
    /// and written with 4-byte aligned rows. The window then closes, so
    /// <see cref="Run(Donkeh.UILab.Node, string)"/> returns and the instance is disposed.
    /// </para>
    /// <para>
    /// The file is 24-bit uncompressed BMP; alpha and multisample resolve are
    /// whatever OpenGL produced for the default framebuffer.
    /// </para>
    /// </remarks>
    public void RequestScreenshot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _screenshotPath = path;
    }

    /// <summary>Creates the native window and enters the frame loop.</summary>
    /// <exception cref="InvalidOperationException">
    /// No tree has been mounted through <see cref="Mount"/>.
    /// </exception>
    /// <remarks>
    /// Equivalent to <see cref="Run(Node, string)"/> with no tree and no
    /// stylesheet, for hosts that mount and configure the window themselves.
    /// </remarks>
    public void Run() => Run(root: null, stylesheet: null);

    /// <summary>Mounts a tree, optionally sets a stylesheet and enters the frame loop.</summary>
    /// <param name="root">
    /// The tree to mount when <see cref="Mount"/> has not been called yet;
    /// <see langword="null"/> keeps the existing tree.
    /// </param>
    /// <param name="stylesheet">
    /// An author stylesheet to install. When <see langword="null"/>, the sheets
    /// declared through <c>[Stylesheet(...)]</c> are loaded and merged instead.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// No tree is mounted after the optional <paramref name="root"/> has been
    /// applied.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Window options are derived from <see cref="WindowSettings"/>: logical size,
    /// title, vsync and frame cap, MSAA samples, border and fullscreen state, an
    /// OpenGL 3.3 forward-compatible core context, no depth buffer and an 8-bit
    /// stencil buffer.
    /// </para>
    /// <para>
    /// The call blocks on the Silk.NET loop. When the loop exits, the native
    /// window cannot be torn down from inside its closing callback without
    /// resetting the active GL context, so resources are released in
    /// <see cref="OnClosing"/> and the window itself is disposed here before the
    /// method returns.
    /// </para>
    /// </remarks>
    /// <seealso cref="RequestScreenshot"/>
    public void Run(Node? root, string? stylesheet = null)
    {
        Prepare(root, stylesheet);

        var width = _settings.Width > 0 ? _settings.Width : 1280;
        var height = _settings.Height > 0 ? _settings.Height : 800;

        // Honour the configured minimum/maximum size, if any.
        if (_settings.MinWidth > 0) width = Math.Max(width, _settings.MinWidth);
        if (_settings.MinHeight > 0) height = Math.Max(height, _settings.MinHeight);
        if (_settings.MaxWidth > 0) width = Math.Min(width, _settings.MaxWidth);
        if (_settings.MaxHeight > 0) height = Math.Min(height, _settings.MaxHeight);

        var windowState = WindowState.Normal;
        if (_settings.FullScreen) windowState = WindowState.Fullscreen;
        else if (_settings.Maximized) windowState = WindowState.Maximized;

        // Rounded windows need the compositor to read the framebuffer alpha, or
        // the cleared corners would be drawn as an opaque colour. Frameless
        // windows opt in automatically because their shape is entirely managed
        // by the app and CSS border-radius is the natural way to express it.
        var transparentFramebuffer =
            _settings.Transparent
            || _settings.Frameless
            || (_settings.CornerRadius.HasValue && !_settings.CornerRadius.Value.IsZero);

        var options = WindowOptions.Default with
        {
            Size = new Vector2D<int>(width, height),
            Title = string.IsNullOrWhiteSpace(_settings.Title) ? "Ignite" : _settings.Title,
            VSync = _settings.VSync,
            FramesPerSecond = _settings.TargetFramesPerSecond > 0
                ? _settings.TargetFramesPerSecond
                : 0,
            Samples = _settings.Samples > 0 ? _settings.Samples : null,
            WindowBorder = _settings.Frameless
                ? WindowBorder.Hidden
                : _settings.Resizable ? WindowBorder.Resizable : WindowBorder.Fixed,
            WindowState = windowState,
            TopMost = _settings.TopMost,
            TransparentFramebuffer = transparentFramebuffer,
            API = new GraphicsAPI(
                ContextAPI.OpenGL,
                ContextProfile.Core,
                ContextFlags.ForwardCompatible,
                new APIVersion(3, 3)),
            PreferredDepthBufferBits = 24,
            PreferredStencilBufferBits = 8
        };

        _window = Window.Create(options);
        RunView();
    }

    /// <summary>
    /// Mounts a tree against an existing Silk.NET view and enters the frame loop.
    /// </summary>
    /// <param name="view">
    /// The view to drive. It must already be created by the platform host and must
    /// not be running yet. The host keeps ownership of the activity or window that
    /// created it.
    /// </param>
    /// <param name="root">
    /// The tree to mount when <see cref="Mount"/> has not been called yet;
    /// <see langword="null"/> keeps the existing tree.
    /// </param>
    /// <param name="stylesheet">
    /// An author stylesheet to install. When <see langword="null"/>, the sheets
    /// declared through <c>[Stylesheet(...)]</c> are loaded and merged instead.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="view"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// No tree is mounted after the optional <paramref name="root"/> has been
    /// applied.
    /// </exception>
    /// <remarks>
    /// <para>
    /// This is the mobile/embedded entry point. Desktop callers should use
    /// <see cref="Run(Node, string)"/>, which creates its own window with a desktop
    /// OpenGL context. A platform host creates the view (for example
    /// <c>Window.GetView</c> inside a Silk.NET Android activity), configures its
    /// graphics API, and then hands it to this method with the GL context already
    /// current.
    /// </para>
    /// <para>
    /// Window chrome settings are ignored because a plain <see cref="IView"/> has
    /// no border, title, position or monitor. VSync and the frame cap are applied
    /// when set. The call blocks on the view's loop; on return the GPU resources
    /// have been released and the view is disposed.
    /// </para>
    /// </remarks>
    public void Run(IView view, Node? root = null, string? stylesheet = null)
    {
        ArgumentNullException.ThrowIfNull(view);

        Prepare(root, stylesheet);
        _window = view;

        // The view was created by the platform host, so only the properties that
        // can change after creation are applied here.
        if (_settings.VSync)
        {
            view.VSync = true;
        }

        if (_settings.TargetFramesPerSecond > 0)
        {
            view.FramesPerSecond = _settings.TargetFramesPerSecond;
        }

        RunView();
    }

    /// <summary>
    /// Applies the optional tree and stylesheet and validates that a root exists.
    /// </summary>
    /// <param name="root">The optional tree to mount.</param>
    /// <param name="stylesheet">The optional author stylesheet.</param>
    /// <exception cref="InvalidOperationException">
    /// No tree is mounted after <paramref name="root"/> has been applied.
    /// </exception>
    private void Prepare(Node? root, string? stylesheet)
    {
        // When no stylesheet is supplied explicitly, pick up every stylesheet
        // declared through [Stylesheet(...)] and merge them into one sheet, so
        // a developer only has to annotate the source files.
        if (stylesheet is null)
        {
            stylesheet = Donkeh.UILab.Stylesheet.Load();
        }

        if (!string.IsNullOrWhiteSpace(stylesheet))
        {
            SetStylesheet(stylesheet);
        }

        if (root is not null)
        {
            Mount(root);
        }

        if (_root is null)
        {
            throw new InvalidOperationException("Mount a tree before calling Run().");
        }
    }

    /// <summary>Wires the Silk event handlers, runs the loop and disposes the host.</summary>
    private void RunView()
    {
        var view = _window ?? throw new InvalidOperationException("No view was created.");

        WindowChrome.Attach(this);
        view.Load += OnLoad;
        view.Render += OnRender;
        view.Resize += OnResize;
        view.FocusChanged += OnFocusChanged;
        view.Closing += OnClosing;
        view.Run();

        // Silk owns the native window until the loop exits; tearing it down from
        // inside Closing resets an active context. Dispose after Run returns.
        WindowChrome.Detach(this);
        Dispose();
    }

    /// <summary>
    /// Creates the GL API, font atlas, image cache, renderer and input context,
    /// then raises <see cref="Loaded"/>.
    /// </summary>
    /// <remarks>
    /// Runs once from the Silk.NET load callback, on the frame thread, with the
    /// OpenGL context current. The forced relayout makes the first frame paint a
    /// full tree rather than a cleared window.
    /// </remarks>
    private void OnLoad()
    {
        _gl = GL.GetApi(_window);
        _fonts.Initialize(_gl);
        _images.Initialize(_gl);
        _renderer = new GLRenderer(_gl, _fonts, _images) { Path = _settings.RenderPath };

        try
        {
            _input = _window!.CreateInput();
            ConfigureInput();
        }
        catch (Exception ex)
        {
            // A host can run without an input backend (for example a kiosk or a
            // device whose SDL input platform failed to load). Rendering should
            // still work, so keep the failure visible instead of crashing.
            _input = null;
            Console.WriteLine($"[Donkeh] Input initialization failed: {ex.Message}");
        }

        // Silk's GLFW backend rejects SetWindowIcon until the native window has
        // been initialized, which happens at the start of Run(). Applying it in
        // Run() therefore threw and the catch block silently kept the default
        // icon. OnLoad runs after initialization.
        ApplyWindowIcon();

        Loaded?.Invoke(this);
        _needsLayout = true;
    }

    /// <summary>
    /// Handles a native resize by forcing a full relayout on the next frame.
    /// </summary>
    /// <param name="size">
    /// The new logical client size in CSS pixels; it is not read here because the
    /// frame loop samples the native window <c>Size</c> and the framebuffer size
    /// itself, which also covers DPI changes and multi-monitor moves.
    /// </param>
    /// <remarks>
    /// The event is not debounced: a live resize marks the tree once per resize
    /// event, but the flags collapse into a single layout per rendered frame.
    /// </remarks>
    private void OnResize(Vector2D<int> size)
    {
        // Enforce configured minimum/maximum client size by nudging the native
        // window back into range. The guard prevents the synthetic resize that
        // follows from re-entering this handler.
        if (!_clampingSize && NativeWindow is { } window)
        {
            var clampedX = size.X;
            var clampedY = size.Y;
            if (_settings.MinWidth > 0) clampedX = Math.Max(clampedX, _settings.MinWidth);
            if (_settings.MinHeight > 0) clampedY = Math.Max(clampedY, _settings.MinHeight);
            if (_settings.MaxWidth > 0) clampedX = Math.Min(clampedX, _settings.MaxWidth);
            if (_settings.MaxHeight > 0) clampedY = Math.Min(clampedY, _settings.MaxHeight);

            if (clampedX != size.X || clampedY != size.Y)
            {
                _clampingSize = true;
                try { window.Size = new Vector2D<int>(clampedX, clampedY); }
                finally { _clampingSize = false; }
            }
        }

        _needsLayout = true;
    }

    /// <summary>
    /// Drops held-key and auto-repeat state when the native window loses focus, so
    /// a key released in another application cannot keep moving the caret.
    /// </summary>
    /// <param name="focused">Whether the view now owns keyboard focus.</param>
    private void OnFocusChanged(bool focused)
    {
        if (focused)
        {
            return;
        }

        _heldKeys.Clear();
        StopKeyRepeat();
    }

    /// <summary>
    /// Decodes <see cref="WindowSettings.Icon"/> and applies it to the native window,
    /// if a source was supplied. Failures are ignored so a bad icon never prevents
    /// the window from opening.
    /// </summary>
    /// <remarks>
    /// The source uses the same resolution order as other images: an on-disk file
    /// first, then an embedded resource declared through
    /// <see cref="ImageAttribute"/>. A <c>packed:</c> prefix forces the embedded
    /// lookup. This must run after the native window has been initialized, because
    /// Silk.NET's GLFW backend throws when the icon is set on an uninitialized
    /// window.
    /// </remarks>
    private void ApplyWindowIcon()
    {
        if (string.IsNullOrWhiteSpace(_settings.Icon) || NativeWindow is not { } window)
        {
            return;
        }

        try
        {
            if (!_images.TryGetEncodedBytes(_settings.Icon!, out var data))
            {
                return;
            }

            byte[] pixels;
            int width;
            int height;

            if (SvgRasterizer.TryRender(data, out var svgPixels, out var svgWidth, out var svgHeight))
            {
                pixels = svgPixels;
                width = svgWidth;
                height = svgHeight;
            }
            else
            {
                var image = StbImageSharp.ImageResult.FromMemory(data, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                pixels = image.Data ?? [];
                width = image.Width;
                height = image.Height;
            }

            if (width <= 0 || height <= 0 || pixels.Length == 0)
            {
                return;
            }

            var raw = new Silk.NET.Core.RawImage(width, height, new Memory<byte>(pixels));
            window.SetWindowIcon(new[] { raw });
        }
        catch
        {
            // Ignore icon loading failures.
        }
    }

    /// <summary>
    /// Rebuilds the audio, video and canvas box lists when the layout result
    /// changes, so the frame loop walks the box tree once instead of four times.
    /// </summary>
    private void EnsureMediaBoxCache()
    {
        if (ReferenceEquals(_mediaBoxesResult, _layoutResult))
        {
            return;
        }

        _mediaBoxesResult = _layoutResult;
        _audioBoxes.Clear();
        _videoBoxes.Clear();
        _webViewBoxes.Clear();
        _canvasBoxes.Clear();

        if (_layoutResult?.Root is null)
        {
            return;
        }

        foreach (var box in EnumerateLayoutBoxes(_layoutResult.Root))
        {
            if (box.Node is not ElementNode element)
            {
                continue;
            }

            var tag = element.Tag;

            if (string.Equals(tag, "audio", StringComparison.OrdinalIgnoreCase))
            {
                _audioBoxes.Add(box);
            }
            else if (string.Equals(tag, "video", StringComparison.OrdinalIgnoreCase))
            {
                _videoBoxes.Add(box);
            }
            else if (string.Equals(tag, "webview", StringComparison.OrdinalIgnoreCase))
            {
                _webViewBoxes.Add(box);
            }
            else if (string.Equals(tag, "canvas", StringComparison.OrdinalIgnoreCase))
            {
                _canvasBoxes.Add(box);
            }
        }
    }

    /// <summary>
    /// Creates or updates one audio player per <c>audio</c> element, dispatches
    /// its media events and keeps the controls repainting while it plays.
    /// </summary>
    private void SyncAudioElements()
    {
        EnsureMediaBoxCache();

        if (_layoutResult?.Root is null)
        {
            return;
        }

        _audioLive.Clear();

        for (var boxIndex = 0; boxIndex < _audioBoxes.Count; boxIndex++)
        {
            var box = _audioBoxes[boxIndex];

            if (box.Node is not ElementNode element)
            {
                continue;
            }

            var source = GetAttribute(element, "src");

            if (string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            _audioLive.Add(element);

            var options = new AudioElementOptions(
                source,
                element.TryGetAttribute("autoplay", out var ignoredAutoplay),
                element.TryGetAttribute("loop", out var ignoredLoop),
                element.TryGetAttribute("muted", out var ignoredMuted),
                ReadFloatAttribute(element, "volume", 1f),
                ReadFloatAttribute(element, "playbackrate", 1f));

            _audioHost ??= new AudioHost();
            var player = _audioHost.Ensure(element, options);

            if (player is null)
            {
                continue;
            }

            if (_audioHost.MarkReady(element) && element.AudioReadyHandler is { } ready)
            {
                try { ready.DynamicInvoke(player); }
                catch { }
            }

            var ended = _audioHost.ConsumeEnded(element);

            if (ended)
            {
                Invoke(element, "ended");
                _audioWasPlaying[element] = false;
            }

            var playing = player.IsPlaying;

            if (!ended
                && _audioWasPlaying.TryGetValue(element, out var wasPlaying)
                && wasPlaying != playing)
            {
                Invoke(element, playing ? "play" : "pause");
            }

            _audioWasPlaying[element] = playing;

            if (playing)
            {
                _needsPaint = true;

                InvokeTimeUpdate(element, player.Time);
            }
        }

        _audioHost?.Prune(_audioLive);

        if (_mediaSeekElement is not null && !_audioLive.Contains(_mediaSeekElement))
        {
            _mediaSeekElement = null;
        }

        if (_audioWasPlaying.Count > 0)
        {
            List<ElementNode>? stale = null;

            foreach (var element in _audioWasPlaying.Keys)
            {
                if (!_audioLive.Contains(element))
                {
                    (stale ??= []).Add(element);
                }
            }

            if (stale is not null)
            {
                foreach (var element in stale)
                {
                    _audioWasPlaying.Remove(element);
                }
            }
        }
    }

    /// <summary>
    /// Creates or updates one LibVLC player per <c>video</c> element, uploads
    /// decoded frames and dispatches the media events.
    /// </summary>
    private void SyncVideoElements()
    {
        EnsureMediaBoxCache();

        if (_layoutResult?.Root is null)
        {
            return;
        }

        _videoLive.Clear();

        for (var boxIndex = 0; boxIndex < _videoBoxes.Count; boxIndex++)
        {
            var box = _videoBoxes[boxIndex];

            if (box.Node is not ElementNode element)
            {
                continue;
            }

            var source = GetAttribute(element, "src");

            if (string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            _videoLive.Add(element);

            var options = new VideoElementOptions(
                source,
                element.TryGetAttribute("autoplay", out var ignoredAutoplay),
                element.TryGetAttribute("loop", out var ignoredLoop),
                element.TryGetAttribute("muted", out var ignoredMuted),
                ReadFloatAttribute(element, "volume", 1f),
                ReadFloatAttribute(element, "playbackrate", 1f));

            _videoHost ??= new VideoHost();
            var textureKey = "videoframe:" + element.GetHashCode().ToString(CultureInfo.InvariantCulture);
            var player = _videoHost.Ensure(element, options, textureKey);

            if (player is null)
            {
                continue;
            }

            if (_videoHost.MarkReady(element) && element.VideoReadyHandler is { } ready)
            {
                try { ready.DynamicInvoke(player); }
                catch { }
            }

            var ended = _videoHost.ConsumeEnded(element);

            if (ended)
            {
                Invoke(element, "ended");
                _videoWasPlaying[element] = false;
            }

            var playing = player.IsPlaying;

            if (!ended
                && _videoWasPlaying.TryGetValue(element, out var wasPlaying)
                && wasPlaying != playing)
            {
                Invoke(element, playing ? "play" : "pause");
            }

            _videoWasPlaying[element] = playing;

            if (playing)
            {
                _needsPaint = true;

                InvokeTimeUpdate(element, player.Time);
            }
        }

        _videoHost?.UpdateFrames(_images);
        _videoHost?.Prune(_videoLive);

        if (_mediaSeekElement is not null && !_videoLive.Contains(_mediaSeekElement))
        {
            if (!_audioLive.Contains(_mediaSeekElement))
            {
                _mediaSeekElement = null;
            }
        }

        if (_videoWasPlaying.Count > 0)
        {
            List<ElementNode>? stale = null;

            foreach (var element in _videoWasPlaying.Keys)
            {
                if (!_videoLive.Contains(element))
                {
                    (stale ??= []).Add(element);
                }
            }

            if (stale is not null)
            {
                foreach (var element in stale)
                {
                    _videoWasPlaying.Remove(element);
                }
            }
        }
    }

    /// <summary>
    /// Creates or updates one offscreen browser per <c>webview</c> element,
    /// uploads its latest frame and prunes browsers that left the tree.
    /// </summary>
    private void SyncWebViewElements()
    {
        EnsureMediaBoxCache();

        if (_layoutResult?.Root is null || !WebViewHost.IsSupported)
        {
            return;
        }

        _webViewLive.Clear();
        var dpi = GetViewDpi();

        foreach (var box in _webViewBoxes)
        {
            if (box.Node is not ElementNode element)
            {
                continue;
            }

            var source = GetAttribute(element, "src");

            if (string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            var loadingPage = GetAttribute(element, "loading-page");

            var rect = PaintedBorderBox(box);
            var width = Math.Max(1, (int)MathF.Round(rect.Width * dpi));
            var height = Math.Max(1, (int)MathF.Round(rect.Height * dpi));

            _webViewLive.Add(element);
            _webViewHost ??= new WebViewHost();

            var textureKey = "webviewframe:"
                + element.GetHashCode().ToString(CultureInfo.InvariantCulture);
            var controller = _webViewHost.Ensure(
                element,
                new WebViewElementOptions(source, loadingPage ?? "", width, height),
                textureKey);

            _webViewHost.SyncSize(element, width, height);

            if (controller is not null
                && _webViewHost.MarkReady(element)
                && element.WebViewReadyHandler is Action<WebView> ready)
            {
                try { ready(controller); }
                catch { }
            }
        }

        _webViewHost?.UpdateFrames(_images);
        _webViewHost?.Prune(_webViewLive);
    }

    /// <summary>
    /// Finds the webview under a window point and returns browser-local
    /// coordinates in CSS pixels.
    /// </summary>
    private bool TryGetWebViewAt(float x, float y, out ElementNode element, out float localX, out float localY)
    {
        element = null!;
        localX = 0;
        localY = 0;

        if (_webViewHost is null || _layoutResult?.Root is null)
        {
            return false;
        }

        foreach (var box in _webViewBoxes)
        {
            if (box.Node is not ElementNode candidate)
            {
                continue;
            }

            var rect = PaintedBorderBox(box);

            if (!rect.Contains(x, y))
            {
                continue;
            }

            element = candidate;
            localX = x - rect.X;
            localY = y - rect.Y;
            return true;
        }

        return false;
    }

    /// <summary>Translates Donkeh input state into webview event modifier bits.</summary>
    /// <remarks>
    /// Bits match CefSharp's event flags numerically but are plain ints here:
    /// this class must never reference CefSharp types (see the usings note).
    /// </remarks>
    private static int GetWebViewModifiers()
    {
        var flags = 0;

        if (InputState.Control) flags |= WebViewHost.ModifiersControl;
        if (InputState.Shift) flags |= WebViewHost.ModifiersShift;
        if (InputState.Alt) flags |= WebViewHost.ModifiersAlt;
        if (InputState.Left) flags |= WebViewHost.ModifiersLeftButton;
        if (InputState.Middle) flags |= WebViewHost.ModifiersMiddleButton;
        if (InputState.Right) flags |= WebViewHost.ModifiersRightButton;

        return flags;
    }

    /// <summary>Translates keyboard modifier state into webview event modifier bits.</summary>
    private static int GetWebViewKeyModifiers(bool control, bool shift, bool alt)
    {
        var flags = 0;

        if (control) flags |= WebViewHost.ModifiersControl;
        if (shift) flags |= WebViewHost.ModifiersShift;
        if (alt) flags |= WebViewHost.ModifiersAlt;
        if (InputState.Left) flags |= WebViewHost.ModifiersLeftButton;
        if (InputState.Middle) flags |= WebViewHost.ModifiersMiddleButton;
        if (InputState.Right) flags |= WebViewHost.ModifiersRightButton;

        return flags;
    }

    /// <summary>Reads a float attribute with an invariant fallback.</summary>
    private static float ReadFloatAttribute(ElementNode element, string name, float fallback)
    {
        return element.TryGetAttribute(name, out var value)
            && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    /// <summary>
    /// Submits a display list and records each canvas's
    /// <see cref="CanvasProps.OnDraw"/> callback where its marker appears.
    /// </summary>
    /// <param name="result">Layout result whose instruction stream is submitted.</param>
    /// <remarks>
    /// Interleaving the canvas with the stream is what makes <c>z-index</c> and
    /// stacking contexts apply to canvas content: the callback runs with the
    /// clip, opacity and transform that the ancestors pushed up to the marker.
    /// Faulty handlers are swallowed so one canvas cannot tear down the frame;
    /// <see cref="CanvasContext.End"/> still balances any open scopes.
    /// </remarks>
    private void SubmitDisplayList(LayoutResult result)
    {
        if (_renderer is null)
        {
            return;
        }

        // The callback reads the result being submitted from a field, so the
        // delegate is allocated once instead of capturing a closure per frame.
        var previous = _submittingLayout;
        _submittingLayout = result;

        try
        {
            _renderer.Submit(result, _drawCanvasCallback ??= DrawCanvasAt);
        }
        finally
        {
            _submittingLayout = previous;
        }
    }

    /// <summary>
    /// Paints one canvas while the display list is being processed.
    /// </summary>
    /// <param name="index">Index into the submitted frame's canvas list.</param>
    /// <param name="rect">The canvas border box in absolute CSS pixels.</param>
    /// <remarks>
    /// The renderer invokes this at the <see cref="InstructionOpCode.DrawCanvas"/>
    /// marker, so the canvas joins the clip, opacity and transform scopes of its
    /// ancestors. Faulty handlers are swallowed so one canvas cannot tear down
    /// the frame; <see cref="CanvasContext.End"/> still balances any open scopes.
    /// </remarks>
    private void DrawCanvasAt(int index, Rect rect)
    {
        var result = _submittingLayout;

        if (result is null || _renderer is null || (uint)index >= (uint)result.Canvases.Count)
        {
            return;
        }

        var box = result.Canvases[index];

        if (box.Node is not ElementNode element
            || element.CanvasDrawHandler is not Action<CanvasContext> handler
            || rect.IsEmpty)
        {
            return;
        }

        _canvasContext.Begin(_renderer, rect);

        try
        {
            handler(_canvasContext);
        }
        catch
        {
            // A faulty canvas must not tear down the frame.
        }
        finally
        {
            _canvasContext.End();
        }
    }

    /// <summary>
    /// Walks the current layout tree and lets every raw
    /// <see cref="CanvasProps.OnContext"/> callback draw into its own bounds.
    /// </summary>
    /// <remarks>
    /// Raw GL runs after the indirect batch has been flushed, so it paints on
    /// top of batched content and can use any GL feature. The cached window
    /// context is reused instead of creating a new wrapper per canvas per frame.
    /// </remarks>
    private void DrawCanvasContexts()
    {
        EnsureMediaBoxCache();

        if (_layoutResult is null || _gl is null || _window is null)
        {
            return;
        }

        var framebuffer = _window.FramebufferSize;
        var size = _window.Size;
        var width = GetViewCssLength(size.X);
        var height = GetViewCssLength(size.Y);
        var dpi = GetViewDpi();

        for (var boxIndex = 0; boxIndex < _canvasBoxes.Count; boxIndex++)
        {
            var box = _canvasBoxes[boxIndex];

            if (box.Node is not ElementNode element)
            {
                continue;
            }

            var handler = element.CanvasContextHandler as Action<GL>;
            if (handler is null)
            {
                continue;
            }

            var rect = box.BorderBox;
            var px = (int)(rect.X * dpi);
            var py = (int)(framebuffer.Y - (rect.Y + rect.Height) * dpi);
            var pw = (int)(rect.Width * dpi);
            var ph = (int)(rect.Height * dpi);

            if (pw <= 0 || ph <= 0)
            {
                continue;
            }

            _gl.Viewport(px, py, (uint)pw, (uint)ph);
            _gl.Enable(EnableCap.ScissorTest);
            _gl.Scissor(px, py, (uint)pw, (uint)ph);
            _gl.Enable(EnableCap.DepthTest);

            try
            {
                handler(_gl);
            }
            catch
            {
            }

            _gl.Disable(EnableCap.ScissorTest);
            _gl.Disable(EnableCap.DepthTest);
        }

        _gl.Viewport(0, 0, (uint)Math.Max(1, framebuffer.X), (uint)Math.Max(1, framebuffer.Y));
    }

    /// <summary>Depth-first enumeration of every box in a layout tree.</summary>
    private static IEnumerable<LayoutBox> EnumerateLayoutBoxes(LayoutBox? root)
    {
        if (root is null)
        {
            yield break;
        }

        var stack = new Stack<LayoutBox>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var box = stack.Pop();
            yield return box;

            for (var i = box.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(box.Children[i]);
            }
        }
    }

    /// <summary>
    /// Resolves the device-to-CSS-pixel ratio for the current view.
    /// </summary>
    /// <returns>
    /// <see cref="WindowSettings.DpiScale"/> when it is positive, otherwise the
    /// framebuffer-to-window width ratio. Invalid values fall back to one.
    /// </returns>
    /// <remarks>
    /// Desktop backends expose the scale through a larger framebuffer than window
    /// size. Mobile hosts report a physical-pixel surface with the ratio already
    /// supplied through <see cref="WindowSettings.DpiScale"/>.
    /// </remarks>
    private float GetViewDpi()
    {
        var width = Math.Max(1, _window?.Size.X ?? 1);
        var framebuffer = Math.Max(1, _window?.FramebufferSize.X ?? 1);
        var dpi = _dpiScale > 0
            ? _dpiScale
            : framebuffer / (float)width;

        return dpi > 0 && !float.IsNaN(dpi) && !float.IsInfinity(dpi) ? dpi : 1;
    }

    /// <summary>
    /// Converts a window-space length to the CSS-pixel length used by layout.
    /// </summary>
    /// <param name="length">Window-space width or height.</param>
    /// <returns>The CSS-pixel length, at least one.</returns>
    /// <remarks>
    /// When <see cref="WindowSettings.DpiScale"/> is zero the view already
    /// reports CSS pixels and the value is only clamped. When it is positive the
    /// view reports device pixels, so the length is divided by the ratio.
    /// </remarks>
    private int GetViewCssLength(int length)
    {
        if (_dpiScale <= 0)
        {
            return Math.Max(1, length);
        }

        return Math.Max(1, (int)MathF.Round(length / _dpiScale));
    }

    /// <summary>
    /// Produces one frame: refreshes UI state and scroll animations, runs only the
    /// layout work that the dirty flags and version counters call for, builds the
    /// overlays, submits the display lists and records frame timings.
    /// </summary>
    /// <param name="delta">Seconds elapsed since the previous frame.</param>
    /// <remarks>
    /// <para>The order is deliberate:</para>
    /// <list type="number">
    /// <item><description>
    /// <see cref="BeforeFrame"/> runs first, before any queued UILab update is
    /// flushed, so a handler can still change state for this frame.
    /// </description></item>
    /// <item><description>
    /// Scroll animations advance and the animation clock is sampled.
    /// </description></item>
    /// <item><description>
    /// Both UILab renderers flush, and the elapsed time is published as
    /// <see cref="LastUpdateMilliseconds"/>.
    /// </description></item>
    /// <item><description>
    /// Queued inspector edits are applied on this thread, and devtools
    /// visibility/window hosting is synchronized.
    /// </description></item>
    /// <item><description>
    /// Geometry is rebuilt only when a dirty flag, a UILab version change, a
    /// viewport or app-viewport change, or a DPI change is detected; a repaint or
    /// animated repaint is used instead when possible.
    /// </description></item>
    /// <item><description>
    /// Dead interaction references are pruned, animation work is re-requested at
    /// the 60 Hz layout cadence, overlays are rebuilt and the frame is submitted.
    /// </description></item>
    /// </list>
    /// <para>
    /// The framebuffer size is read separately from the logical size: their ratio
    /// is the DPI scale used for layout and rasterization. Docked inspectors
    /// reduce the app viewport before layout, never after.
    /// </para>
    /// <para>
    /// A pending screenshot is written after presentation and then closes the
    /// window, which ends the loop.
    /// </para>
    /// </remarks>
    private void OnRender(double delta)
    {
        if (_renderer is null || _gl is null || _window is null || _root is null)
        {
            return;
        }

        ProcessPendingMouseMove();
        UpdateLongPress();
        UpdatePointerAutoScroll();
        UpdateKeyRepeat();

        BeforeFrame?.Invoke(this, delta);

        // Worker-thread completions and frame clocks run before the flush so any
        // state they change is applied in this frame instead of the next one.
        Host.PumpPostedActions();
        Host.RaiseFrameTick(delta);

        if (_renderer is null || _window is null)
        {
            return;
        }

        AdvanceScrollAnimations(delta);
        _animationTimeSeconds = Stopwatch.GetElapsedTime(_animationStartTicks).TotalSeconds;

        var flushStart = Stopwatch.GetTimestamp();
        _ui.Flush();
        _devToolsUi?.Flush();
        LastUpdateMilliseconds = Stopwatch.GetElapsedTime(flushStart).TotalMilliseconds;

        UpdateDevTools(delta);
        SyncAudioElements();
        SyncVideoElements();
        SyncWebViewElements();

        var size = _window.Size;
        var framebuffer = _window.FramebufferSize;
        var width = GetViewCssLength(size.X);
        var height = GetViewCssLength(size.Y);
        var dpi = GetViewDpi();

        // Docked devtools take space from the app viewport instead of covering
        // it, so the page reflows exactly as it would in a smaller window.
        var appWidth = width;
        var appHeight = height;
        var docked = _settings.EnableDevTools && _devTools.Visible && _devTools.Dock != DevToolsDock.Window;
        _devTools.ViewportWidth = width;
        _devTools.ViewportHeight = height;

        if (docked && _devTools.Dock == DevToolsDock.Bottom)
        {
            appHeight = Math.Max(1, height - _devTools.DockBottomHeight);
        }
        else if (docked && _devTools.Dock == DevToolsDock.Right)
        {
            appWidth = Math.Max(1, width - _devTools.DockRightWidth);
        }

        if (_needsLayout
            || _lastUiVersion != _ui.Version
            || _lastWidth != width
            || _lastHeight != height
            || _lastAppWidth != appWidth
            || _lastAppHeight != appHeight
            || MathF.Abs(_lastDpi - dpi) > 0.001f)
        {
            var start = Stopwatch.GetTimestamp();
            var options = CreateLayoutOptions(appWidth, appHeight, dpi, _context, isApp: true);
            _layoutResult = _layoutEngine!.Layout(_root, options);
            LastLayoutMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _lastUiVersion = _ui.Version;
            _lastWidth = width;
            _lastHeight = height;
            _lastAppWidth = appWidth;
            _lastAppHeight = appHeight;
            _lastDpi = dpi;
            _needsLayout = false;
            _needsPaint = false;
            _needsAnimatedPaint = false;
            _needsDevToolsPaint = false;
            _cachedLayoutBoxCount = CountLayoutBoxes(_layoutResult.Root);
            _cachedNodeCount = CountNodes(_appRoot);

            // A text edit changes the scrollable extent, so keep a long value
            // scrolled to the caret using the fresh metrics. A scroll change only
            // needs a new display list, not another box tree.
            EnsureCaretVisible();

            if (_needsPaint)
            {
                _layoutResult = _layoutEngine!.Repaint(_layoutResult, options);
                _needsPaint = false;
            }
        }
        else if (_needsAnimatedPaint && _layoutResult is not null)
        {
            // Transform/opacity animations only change paint state. Refresh
            // their styles and the display list without rebuilding geometry.
            var start = Stopwatch.GetTimestamp();
            var options = CreateLayoutOptions(
                _lastAppWidth,
                _lastAppHeight,
                _lastDpi,
                _context,
                isApp: true);
            _layoutResult = _layoutEngine!.RepaintAnimated(_layoutResult, options);
            LastLayoutMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _needsAnimatedPaint = false;
            _needsPaint = false;
        }
        else if (_needsPaint && _layoutResult is not null)
        {
            // Scroll offsets never affect geometry, so a scroll only rebuilds
            // the display list rather than the whole box tree.
            var start = Stopwatch.GetTimestamp();
            var options = CreateLayoutOptions(
                _lastAppWidth,
                _lastAppHeight,
                _lastDpi,
                _context,
                isApp: true);
            _layoutResult = _layoutEngine!.Repaint(_layoutResult, options);
            LastLayoutMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _needsPaint = false;
        }

        var devToolsVisible = _settings.EnableDevTools
            && _devTools.Visible
            && _devTools.Dock != DevToolsDock.Window;

        if (devToolsVisible
            && _devToolsRoot is not null
            && _devToolsLayoutEngine is not null
            && (_lastDevToolsVersion != _devToolsUi!.Version
                || _lastDevToolsWidth != width
                || _lastDevToolsHeight != height
                || _lastDevToolsDock != (int)_devTools.Dock
                || _lastDevToolsVisible != devToolsVisible
                || MathF.Abs(_lastDevToolsDpi - dpi) > 0.001f))
        {
            _devToolsLayout = _devToolsLayoutEngine.Layout(
                _devToolsRoot,
                CreateLayoutOptions(width, height, dpi, _devToolsContext, isApp: false));
            _lastDevToolsVersion = _devToolsUi.Version;
            _lastDevToolsWidth = width;
            _lastDevToolsHeight = height;
            _lastDevToolsDock = (int)_devTools.Dock;
            _lastDevToolsVisible = devToolsVisible;
            _lastDevToolsDpi = dpi;
            _needsDevToolsPaint = false;
        }
        else if (!devToolsVisible)
        {
            _devToolsLayout = null;
            _lastDevToolsVisible = false;
            _needsDevToolsPaint = false;
        }
        else if (_needsDevToolsPaint
            && _devToolsLayout is not null
            && _devToolsLayoutEngine is not null)
        {
            // Scroll offsets are paint-time state. A wheel over the inspector
            // updates the node offset, so its display list has to be rebuilt
            // just like the app's.
            _devToolsLayout = _devToolsLayoutEngine.Repaint(
                _devToolsLayout,
                CreateLayoutOptions(width, height, dpi, _devToolsContext, isApp: false));
            _needsDevToolsPaint = false;
        }

        PruneInteractionNodes();

        // Animated styles change every frame, so keep the box tree and display
        // list fresh while any CSS animation is running.
        // CSS animations do not need a fresh box tree at the display refresh
        // rate. Re-layout at 60 Hz and let the renderer reuse the display list
        // in between, which keeps 144 Hz presentation while bounding CPU cost.
        if (_layoutResult?.HasAnimations == true)
        {
            if (_animationTimeSeconds - _lastAnimationLayoutTime >= AnimationLayoutInterval)
            {
                _lastAnimationLayoutTime = _animationTimeSeconds;

                if (_layoutResult.HasLayoutAnimations)
                {
                    _needsLayout = true;
                }
                else
                {
                    _needsAnimatedPaint = true;
                }
            }
        }
        else
        {
            _lastAnimationLayoutTime = _animationTimeSeconds;
        }

        if (_devToolsLayout?.HasAnimations == true)
        {
            if (_animationTimeSeconds - _lastDevToolsAnimationLayoutTime >= AnimationLayoutInterval)
            {
                _lastDevToolsAnimationLayoutTime = _animationTimeSeconds;
                _lastDevToolsVersion = -1;
            }
        }
        else
        {
            _lastDevToolsAnimationLayoutTime = _animationTimeSeconds;
        }

        var sharedDevTools = SharedDevToolsState;
        var shouldScrollSelection =
            _devTools.Dock != DevToolsDock.Window && _devTools.ScrollSelectedIntoView
            || sharedDevTools is not null && sharedDevTools.ScrollSelectedIntoView;

        if (shouldScrollSelection)
        {
            ScrollDevToolsSelectionIntoView();
            _devTools.ScrollSelectedIntoView = false;

            if (sharedDevTools is not null)
            {
                sharedDevTools.ScrollSelectedIntoView = false;
            }
        }

        _devToolsOverlay.Clear();

        if (_focused is not null && IsInDevToolsTree(_focused))
        {
            BuildCaretOverlay(_devToolsOverlay);
        }

        var renderStart = Stopwatch.GetTimestamp();
        var clear = _settings.ClearColor != 0 ? _settings.ClearColor : 0xFFFFFFFF;
        var windowCorners = ResolveWindowCorners(width, height);

        // The shader mask rounds the framebuffer alpha; the native region makes
        // the same shape apply to decorations and to compositors that ignore the
        // framebuffer alpha. It is only updated when the geometry changes.
        SyncWindowRegion(windowCorners, width, height, dpi);

        _renderer.BeginFrame(
            framebuffer.X,
            framebuffer.Y,
            width,
            height,
            dpi,
            Color(clear),
            windowCorners);

        if (_layoutResult is not null)
        {
            var hasOverlay = BuildOverlays(out var overlay, out var overlayConstants);

            if (hasOverlay && _devToolsOverlay.Count > 0)
            {
                SubmitDisplayList(_layoutResult);
                _renderer.Submit(overlay.Span, overlayConstants);

                if (_devToolsLayout is not null)
                {
                    SubmitDisplayList(_devToolsLayout);
                }

                _renderer.Submit(_devToolsOverlay.Span, _devToolsOverlayConstants);
            }
            else if (hasOverlay)
            {
                SubmitDisplayList(_layoutResult);
                _renderer.Submit(overlay.Span, overlayConstants);

                if (_devToolsLayout is not null)
                {
                    SubmitDisplayList(_devToolsLayout);
                }
            }
            else if (_devToolsOverlay.Count > 0)
            {
                SubmitDisplayList(_layoutResult);

                if (_devToolsLayout is not null)
                {
                    SubmitDisplayList(_devToolsLayout);
                }

                _renderer.Submit(_devToolsOverlay.Span, _devToolsOverlayConstants);
            }
            else
            {
                SubmitDisplayList(_layoutResult);

                if (_devToolsLayout is not null)
                {
                    SubmitDisplayList(_devToolsLayout);
                }
            }
        }

        _renderer.Flush();

        // Raw GL callbacks own their element's pixels, so they run after the
        // batched pass has painted the canvas background and content.
        DrawCanvasContexts();

        LastRenderMilliseconds = Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;

        FrameCount++;
        LastFrameMilliseconds = delta * 1000;

        if (_settings.EnableDevTools)
        {
            _devTools.Layout = _layoutResult;
            _devTools.Context = _context;

            // Sampling the process, the heap and the tree walk every frame is
            // far more expensive than the frame itself. A live monitor only
            // needs a handful of updates per second.
            if (_devTools.Visible && _devTools.Tab == DevToolsTab.Performance)
            {
                _performanceSampleTimer += delta;

                if (_performanceSampleTimer >= 0.25)
                {
                    _performanceSampleTimer = 0;
                    _devTools.Performance.Sample(
                        LastFrameMilliseconds,
                        LastLayoutMilliseconds,
                        LastRenderMilliseconds,
                        LastUpdateMilliseconds,
                        FrameCount,
                        LastInstructionCount,
                        _cachedLayoutBoxCount,
                        _cachedNodeCount);
                }
            }
            else
            {
                _performanceSampleTimer = 0;
            }
        }

        if (_screenshotPath is { } path)
        {
            _screenshotPath = null;
            SaveFramebuffer(path, framebuffer.X, framebuffer.Y);
            _window.Close();
        }
    }

    /// <summary>
    /// Applies queued inspector edits on the frame thread, keeps the standalone
    /// inspector window in sync and refreshes the inspector model when it is due.
    /// </summary>
    /// <param name="delta">Seconds elapsed since the previous frame.</param>
    /// <remarks>
    /// <para>
    /// The inspector may live in its own window on another thread, so edits are
    /// queued and drained here, before layout, rather than applied directly.
    /// </para>
    /// <para>
    /// Refreshes are throttled: the Performance tab rebuilds once per second, the
    /// Elements tab only when the app's UILab version changed. Selection changes
    /// refresh the model at their source instead of through this timer.
    /// </para>
    /// </remarks>
    private void UpdateDevTools(double delta)
    {
        if (!_settings.EnableDevTools)
        {
            return;
        }

        // The inspector may live in its own window on another thread, so edits
        // are queued and applied here, on the frame thread, before layout.
        while (_devTools.TryDequeueEdit(out var edit))
        {
            edit();
        }

        if (_devToolsPanel is null)
        {
            return;
        }

        if (_devTools.Visible && _devTools.Dock == DevToolsDock.Window)
        {
            _devToolsWindow ??= new DevToolsWindowHost();
            _devToolsWindow.Open(_devTools);
        }
        else
        {
            _devToolsWindow?.Close();
        }

        if (!_devTools.Visible)
        {
            _lastDevToolsRefresh = 0;
            return;
        }

        _lastDevToolsRefresh += delta;

        // The Performance tab is a live monitor and refreshes on a timer. The
        // Elements tab only needs to rebuild when the mounted app changed or
        // the user selected something, which already bumps the state version.
        var appChanged = _ui.Version != _lastInspectorAppVersion;
        var due = _devTools.Tab == DevToolsTab.Performance
            ? _lastDevToolsRefresh >= 1.0
            : appChanged;

        if (due || _devTools.Version == 0)
        {
            _lastDevToolsRefresh = 0;
            _lastInspectorAppVersion = _ui.Version;
            _devTools.Refresh();
        }

        _devToolsPanel.Tick();

        if (_devTools.Dock != DevToolsDock.Window)
        {
            FocusPendingDevToolsInput();
        }
    }

    /// <summary>
    /// Focuses an inspector control requested by the panel (for example the
    /// property field of a newly opened "Add property" row).
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a pending class was present and a matching
    /// element was found and focused; <see langword="false"/> otherwise.
    /// </returns>
    /// <remarks>
    /// The pending class is consumed even when no element matches, so a stale
    /// request cannot fire on a later frame. Called automatically while a docked
    /// inspector is visible.
    /// </remarks>
    public bool FocusPendingDevToolsInput()
    {
        if (_devTools.PendingFocusClass is not { } className || _devToolsRoot is null)
        {
            return false;
        }

        _devTools.PendingFocusClass = null;
        var element = FindByClass(_devToolsRoot, className);

        if (element is null)
        {
            return false;
        }

        Focus(element);
        return true;
    }

    /// <summary>
    /// Finds the first element carrying <paramref name="className"/> in a subtree.
    /// </summary>
    /// <param name="node">Subtree root; may be <see langword="null"/>.</param>
    /// <param name="className">The exact class token to match.</param>
    /// <returns>The first matching element in document order, or <see langword="null"/>.</returns>
    /// <remarks>
    /// Depth-first and recursive; intended for one-off lookups in the inspector tree.
    /// </remarks>
    private static ElementNode? FindByClass(IgniteSupportedDomNode? node, string className)
    {
        if (node is ElementNode element && element.HasClass(className))
        {
            return element;
        }

        var children = node?.Children;

        if (children is null)
        {
            return null;
        }

        for (var i = 0; i < children.Length; i++)
        {
            if (FindByClass(children[i], className) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Invalidates every cached style after a CSS declaration was edited in the
    /// inspector, then forces both trees to restyle and the panel to rebuild.
    /// </summary>
    /// <remarks>
    /// Both engines share one <see cref="DataTable"/>, so both caches must be
    /// dropped; clearing only the app's would leave the inspector showing stale
    /// computed values.
    /// </remarks>
    private void OnDevToolsStylesChanged()
    {
        // A declaration was edited. Drop every cached style so the next layout
        // re-matches the changed rule, and force the inspector to rebuild too.
        _layoutEngine?.ClearCaches();
        _devToolsLayoutEngine?.ClearCaches();
        _needsLayout = true;
        _needsDevToolsPaint = false;
        _lastDevToolsVersion = -1;
    }

    /// <summary>Counts boxes in a laid-out subtree, including the root box itself.</summary>
    /// <param name="box">Subtree root; <see langword="null"/> counts as zero.</param>
    /// <returns>The total number of boxes in the subtree.</returns>
    private static int CountLayoutBoxes(LayoutBox? box)
    {
        if (box is null)
        {
            return 0;
        }

        var count = 1;

        for (var i = 0; i < box.Children.Count; i++)
        {
            count += CountLayoutBoxes(box.Children[i]);
        }

        return count;
    }

    /// <summary>Counts DOM nodes in a subtree, including <paramref name="node"/> itself.</summary>
    /// <param name="node">Subtree root; <see langword="null"/> counts as zero.</param>
    /// <returns>The total number of nodes in the subtree.</returns>
    private static int CountNodes(IgniteSupportedDomNode? node)
    {
        if (node is null)
        {
            return 0;
        }

        var count = 1;
        var children = node.Children;

        for (var i = 0; i < children.Length; i++)
        {
            count += CountNodes(children[i]);
        }

        return count;
    }

    /// <summary>
    /// Reads the default framebuffer back and writes it as an uncompressed
    /// 24-bit BMP.
    /// </summary>
    /// <param name="path">Destination file; missing parent directories are created.</param>
    /// <param name="width">Framebuffer width in physical pixels.</param>
    /// <param name="height">Framebuffer height in physical pixels.</param>
    /// <remarks>
    /// <para>
    /// The read uses <c>PackAlignment = 1</c> so rows are tightly packed, and the
    /// data is written bottom-up as BMP expects. Each row is padded to a 4-byte
    /// boundary and RGB is swapped to BGR.
    /// </para>
    /// <para>
    /// Must run while the GL context is current. Silent no-op for a null context
    /// or non-positive dimensions; file or GL failures propagate to the caller.
    /// </para>
    /// </remarks>
    private unsafe void SaveFramebuffer(string path, int width, int height)
    {
        if (_gl is null || width <= 0 || height <= 0)
        {
            return;
        }

        var pixels = new byte[width * height * 3];

        fixed (byte* data = pixels)
        {
            _gl.PixelStore(PixelStoreParameter.PackAlignment, 1);
            _gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.Rgb, PixelType.UnsignedByte, data);
        }

        var rowSize = (width * 3 + 3) & ~3;
        var fileSize = 54 + rowSize * height;
        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream);

        writer.Write((byte)'B');
        writer.Write((byte)'M');
        writer.Write(fileSize);
        writer.Write(0);
        writer.Write(54);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((short)1);
        writer.Write((short)24);
        writer.Write(0);
        writer.Write(rowSize * height);
        writer.Write(2835);
        writer.Write(2835);
        writer.Write(0);
        writer.Write(0);

        var row = new byte[rowSize];

        for (var y = 0; y < height; y++)
        {
            var source = y * width * 3;
            Array.Clear(row);

            for (var x = 0; x < width; x++)
            {
                row[x * 3] = pixels[source + x * 3 + 2];
                row[x * 3 + 1] = pixels[source + x * 3 + 1];
                row[x * 3 + 2] = pixels[source + x * 3];
            }

            writer.Write(row);
        }
    }

    /// <summary>
    /// Populates the cached layout options for one tree and returns them for the
    /// engine.
    /// </summary>
    /// <param name="width">Viewport width in CSS pixels.</param>
    /// <param name="height">Viewport height in CSS pixels.</param>
    /// <param name="dpi">Device pixel ratio applied to the viewport context.</param>
    /// <param name="context">
    /// Root length context to publish the viewport into. The app and inspector
    /// each keep their own so a viewport change in one cannot invalidate the
    /// other's style cache.
    /// </param>
    /// <param name="isApp">
    /// <see langword="true"/> for the application tree, <see langword="false"/>
    /// for the inspector.
    /// </param>
    /// <returns>
    /// The shared options instance for that tree, mutated in place. Do not store
    /// it beyond the layout call.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Box reuse is disabled for the app while the inspector runs in its own
    /// window: that inspector can read the app's <see cref="LayoutResult"/> from
    /// another thread, and in-place box reuse would mutate the tree while it is
    /// being read. In that mode results are snapshotted instead.
    /// </para>
    /// <para>
    /// Text layout caching is enabled for the app only; the inspector renders
    /// live numbers whose strings would otherwise accumulate in the cache.
    /// </para>
    /// <para>
    /// Only the app call assigns <c>_lengthContext</c>, which the painters use to
    /// resolve font and line-height lengths against the current viewport.
    /// </para>
    /// </remarks>
    private LayoutOptions CreateLayoutOptions(
        int width,
        int height,
        float dpi,
        RendererContext context,
        bool isApp)
    {
        context.ViewportWidth = width;
        context.ViewportHeight = height;

        // The standalone inspector reads the app's LayoutResult from another
        // thread. Box reuse mutates that tree in place, so keep a stable
        // snapshot while the inspector owns a separate window.
        var reuseBoxes = !isApp
            || !(_settings.EnableDevTools
                && _devTools.Visible
                && _devTools.Dock == DevToolsDock.Window);

        var options = isApp ? _appOptions : _devToolsOptions;
        options.ViewportWidth = width;
        options.ViewportHeight = height;
        options.RootScrolls = isApp;
        options.DevicePixelRatio = dpi;
        options.Context = context;
        options.TextMeasurer = _measurer;
        options.TextProvider = _textProvider;
        options.TextColorProvider = _textColorProvider;
        options.IntrinsicSizeProvider = _intrinsicSizeProvider;
        options.ImageProvider = _imageProvider;
        options.CustomPainter = isApp ? _appPainter : _devToolsPainter;
        options.Optimise = true;
        options.CullOffscreen = true;
        options.MergeDraws = true;
        options.CompactConstants = false;
        options.EnableCaching = true;
        options.InteractionVersion = _interactionVersion;
        options.ReuseLayoutBoxes = reuseBoxes;
        options.SnapshotResults = !reuseBoxes;
        // The inspector renders live, constantly changing numbers. Caching
        // those one-off strings would retain thousands of text layouts.
        options.CacheTextLayouts = isApp;
        options.AnimationsEnabled = true;
        options.AnimationTimeSeconds = _animationTimeSeconds;

        // The app and the inspector must not share a RendererContext: each
        // layout writes its viewport into the context, and a changed context
        // version invalidates every cached style. Sharing one context while
        // docked made both trees restyle on every frame.
        if (isApp)
        {
            _lengthContext = options.CreateRootLengthContext();
        }

        return options;
    }

    /// <summary>
    /// Recompiles the cascade from user-agent rules, author sheets and the
    /// inspector sheet, then recreates both layout engines.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called by the constructor and by every stylesheet change. Rule ranges are
    /// recorded per sheet so the inspector can attribute a matched declaration to
    /// its source.
    /// </para>
    /// <para>
    /// Both engines are replaced rather than reused: their style caches, value
    /// caches and box maps are all keyed to the previous table and must not
    /// survive it. The mounted tree is unaffected; the next layout re-matches it.
    /// </para>
    /// </remarks>
    private void RebuildStyles()
    {
        var table = new DataTable();
        var engine = new Donkeh.DataEngine.DataEngine(Donkeh.DataEngine.MediaConditionCompiler.Instance);
        var ranges = new List<StyleSheetRange>();

        var start = table.RuleCount;
        engine.Build(Tokenizer.Parse(HtmlDefaults.Css), table);
        ranges.Add(new StyleSheetRange("user-agent", start, table.RuleCount));

        for (var i = 0; i < _stylesheets.Count; i++)
        {
            start = table.RuleCount;
            var css = ExternalStyleLoader.Load(_stylesheets[i], _fonts);
            engine.Build(Tokenizer.Parse(css), table);
            ranges.Add(new StyleSheetRange($"author #{i + 1}", start, table.RuleCount));
        }

        if (_settings.EnableDevTools)
        {
            start = table.RuleCount;
            engine.Build(Tokenizer.Parse(InspectorStyles.Css + InspectorStyles.HeightClasses), table);
            ranges.Add(new StyleSheetRange("devtools", start, table.RuleCount));
        }

        _table = table;
        _devTools.Table = table;
        _devTools.StyleSheets = ranges;
        _layoutEngine = new LayoutEngine(table);
        _devToolsLayoutEngine = _settings.EnableDevTools ? new LayoutEngine(table) : null;
        _needsLayout = true;
    }

    // ------------------------------------------------------------------ text

    /// <summary>
    /// Resolves the text a node contributes to layout, accounting for form
    /// control values, placeholders and replaced elements.
    /// </summary>
    /// <param name="node">The node being laid out.</param>
    /// <returns>
    /// The text to lay out, or <see langword="null"/> when the node contributes
    /// no text (image with a source, progress/meter/br, non-text inputs).
    /// </returns>
    /// <remarks>
    /// <para>
    /// A focused text control reports its live <c>_editText</c> instead of the
    /// stored value, so typing reflows without committing to the DOM. A focused
    /// but empty control keeps showing its placeholder: browsers do the same, and
    /// it keeps the line box from collapsing on focus.
    /// </para>
    /// <para>
    /// A <c>select</c> reports the label of its currently selected option, using
    /// the committed index when the user has picked one and the markup otherwise.
    /// </para>
    /// </remarks>
    private string? GetDisplayText(IgniteSupportedDomNode node)
    {
        if (node is not ElementNode element || HtmlDefaults.IsHidden(element.Tag))
        {
            return node.TextContent;
        }

        switch (element.Tag)
        {
            case "input":
            {
                var type = GetAttribute(element, "type");
                if (type is "checkbox" or "radio" or "range" or "color")
                {
                    return null;
                }

                if (type == "file")
                {
                    var fileName = GetAttribute(element, "value");
                    return string.IsNullOrEmpty(fileName)
                        ? "No file chosen"
                        : Path.GetFileName(fileName);
                }

                if (IsTextControl(element) && ReferenceEquals(element, _focused))
                {
                    // Browsers keep the placeholder visible while the control is
                    // focused but still empty. Besides matching that behaviour,
                    // it keeps the text run (and therefore the line box height)
                    // in place instead of collapsing the input on focus.
                    if (string.IsNullOrEmpty(_editText))
                    {
                        return GetAttribute(element, "placeholder") ?? string.Empty;
                    }

                    return type == "password" ? MaskPassword(_editText) : _editText;
                }

                var value = GetAttribute(element, "value");

                if (string.IsNullOrEmpty(value))
                {
                    return GetAttribute(element, "placeholder");
                }

                // Non-text inputs (submit, reset, button) keep their label when
                // focused; only text controls have an edit buffer.
                return type == "password" ? MaskPassword(value) : value;
            }

            case "textarea":
                if (ReferenceEquals(element, _focused))
                {
                    return string.IsNullOrEmpty(_editText)
                        ? GetAttribute(element, "placeholder") ?? string.Empty
                        : _editText;
                }

                return element.TextContent ?? GetAttribute(element, "value") ?? GetAttribute(element, "placeholder");

            case "select":
            {
                var options = FindOptions(element);

                if (options.Count == 0)
                {
                    return string.Empty;
                }

                var index = GetSelectedIndex(element, options);
                return options[index].TextContent
                    ?? GetAttribute(options[index], "value")
                    ?? string.Empty;
            }

            case "progress":
            case "meter":
            case "br":
                return null;

            case "img":
                return string.IsNullOrEmpty(GetAttribute(element, "src"))
                    ? GetAttribute(element, "alt")
                    : null;

            default:
                return element.TextContent;
        }
    }

    /// <summary>Masks a password value with the same bullet Chrome paints.</summary>
    private static string MaskPassword(string value) => new('\u2022', value.Length);

    /// <summary>
    /// Placeholder text colour, in the engine's packed 0xAARRGGBB form, chosen to
    /// match the default HTML sheet's muted foreground.
    /// </summary>
    private const uint PlaceholderTextColor = 0xFF8C959F;

    /// <summary>
    /// Returns an override colour for placeholder text, or <see langword="null"/>
    /// to use the element's computed colour.
    /// </summary>
    /// <param name="node">The node whose text is being painted.</param>
    /// <param name="text">The text run being painted; not inspected.</param>
    /// <returns>
    /// <see cref="PlaceholderTextColor"/> for an empty text control that has a
    /// placeholder, otherwise <see langword="null"/>.
    /// </returns>
    private static uint? GetTextColorOverride(IgniteSupportedDomNode node, string text)
    {
        if (node is not ElementNode element || !IsTextControl(element))
        {
            return null;
        }

        if (string.IsNullOrEmpty(GetAttribute(element, "placeholder")))
        {
            return null;
        }

        var value = GetAttribute(element, "value");

        if (!string.IsNullOrEmpty(value) || !string.IsNullOrEmpty(element.TextContent))
        {
            return null;
        }

        return PlaceholderTextColor;
    }

    /// <summary>
    /// Collects the <c>option</c> descendants of a <c>select</c> in document order.
    /// </summary>
    /// <param name="select">The select element to search.</param>
    /// <returns>A new list, empty when the select has no options.</returns>
    private static List<ElementNode> FindOptions(ElementNode select)
    {
        var results = new List<ElementNode>();
        CollectOptions(select, results);
        return results;
    }

    /// <summary>
    /// Appends <c>option</c> descendants to <paramref name="results"/>, descending
    /// through wrappers such as <c>optgroup</c>.
    /// </summary>
    /// <param name="node">Subtree to walk.</param>
    /// <param name="results">Accumulator; not cleared.</param>
    /// <remarks>Stops descending once an option is found, since options are not nested.</remarks>
    private static void CollectOptions(Node node, List<ElementNode> results)
    {
        if (node is ElementNode element
            && string.Equals(element.Tag, "option", StringComparison.OrdinalIgnoreCase))
        {
            results.Add(element);
            return;
        }

        // Option lists are often produced through a fragment (Each/Show/F), so
        // descend every node kind rather than only ElementNode.
        var children = node.Children;

        for (var i = 0; i < children.Length; i++)
        {
            if (children[i] is Node child)
            {
                CollectOptions(child, results);
            }
        }
    }

    // ---------------------------------------------------------------- select

    /// <summary>
    /// Resolves which option a <c>select</c> currently shows.
    /// </summary>
    /// <param name="select">The select element.</param>
    /// <param name="options">Its options, in document order.</param>
    /// <returns>
    /// A valid index into <paramref name="options"/>; <c>0</c> when nothing is marked.
    /// </returns>
    /// <remarks>
    /// A committed index wins over markup, but is ignored if it fell out of range
    /// (options added or removed since the user picked). The markup fallback is
    /// the first option carrying the <c>selected</c> attribute.
    /// </remarks>
    private int GetSelectedIndex(ElementNode select, List<ElementNode> options)
    {
        if (_selectIndices.TryGetValue(select, out var index) && index >= 0 && index < options.Count)
        {
            return index;
        }

        for (var i = 0; i < options.Count; i++)
        {
            if (options[i].TryGetAttribute(SelectedAttribute, out var ignored))
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>
    /// Opens the dropdown of a <c>select</c> and highlights its current option.
    /// </summary>
    /// <param name="select">The select to open.</param>
    /// <remarks>
    /// No-op for a select without options. Opening does not invalidate layout: the
    /// menu is an overlay rebuilt from <c>_openSelect</c> every frame. Only one
    /// menu can be open at a time, and <see cref="Focus"/> closes it when focus
    /// moves elsewhere.
    /// </remarks>
    private void OpenSelectMenu(ElementNode select)
    {
        var options = FindOptions(select);

        if (options.Count == 0)
        {
            return;
        }

        _openSelect = select;
        _openSelectHover = GetSelectedIndex(select, options);
    }

    /// <summary>Closes any open dropdown and forgets its highlight row.</summary>
    private void CloseSelectMenu()
    {
        _openSelect = null;
        _openSelectHover = -1;
    }

    /// <summary>
    /// Commits an option as the selection of a <c>select</c> and dispatches its
    /// <c>change</c> event.
    /// </summary>
    /// <param name="select">The select being changed.</param>
    /// <param name="index">
    /// Zero-based option index; clamped into the valid range instead of throwing.
    /// </param>
    /// <remarks>
    /// The committed index is stored per element, the <c>selected</c> attribute is
    /// moved onto exactly one option, and a full relayout is requested because the
    /// control's displayed text changed. The <c>change</c> event receives the
    /// option's text, falling back to its <c>value</c> attribute.
    /// </remarks>
    private void SelectOption(ElementNode select, int index)
    {
        var options = FindOptions(select);

        if (options.Count == 0)
        {
            return;
        }

        index = Math.Clamp(index, 0, options.Count - 1);
        _selectIndices[select] = index;

        for (var i = 0; i < options.Count; i++)
        {
            if (i == index)
            {
                options[i].SetAttribute(SelectedAttribute, InternTable.Intern(string.Empty));
            }
            else
            {
                options[i].RemoveAttribute(SelectedAttribute);
            }
        }

        _needsLayout = true;
        Invoke(select, "change", options[index].TextContent ?? GetAttribute(options[index], "value") ?? string.Empty);
    }

    /// <summary>
    /// Implements the browser select shortcut where typing a prefix jumps to the
    /// matching option.
    /// </summary>
    /// <param name="select">The focused select.</param>
    /// <param name="character">The typed character.</param>
    /// <remarks>
    /// Characters typed within one second build a prefix. If no option starts
    /// with the full prefix, the first option starting with the latest character
    /// is used, so typing <c>b</c> then <c>a</c> can still land on
    /// <c>Banana</c>. An open dropdown moves its highlight without committing;
    /// a closed select commits the option and dispatches <c>change</c>.
    /// </remarks>
    private void TypeAheadSelect(ElementNode select, char character)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _selectTypeAheadTicks) / (double)Stopwatch.Frequency;

        _selectTypeAhead = elapsed <= SelectTypeAheadSeconds
            ? _selectTypeAhead + character
            : character.ToString();
        _selectTypeAheadTicks = now;

        var options = FindOptions(select);
        var index = FindOptionByPrefix(options, _selectTypeAhead);

        if (index < 0 && _selectTypeAhead.Length > 1)
        {
            index = FindOptionByPrefix(options, _selectTypeAhead[^1].ToString());
        }

        if (index < 0)
        {
            return;
        }

        if (ReferenceEquals(_openSelect, select))
        {
            _openSelectHover = index;
        }
        else
        {
            SelectOption(select, index);
        }
    }

    /// <summary>Finds the first option whose label starts with a prefix.</summary>
    /// <param name="options">Options in document order.</param>
    /// <param name="prefix">Case-insensitive prefix.</param>
    /// <returns>The option index, or <c>-1</c> when nothing matches.</returns>
    private static int FindOptionByPrefix(List<ElementNode> options, string prefix)
    {
        for (var i = 0; i < options.Count; i++)
        {
            var label = options[i].TextContent
                ?? GetAttribute(options[i], "value")
                ?? string.Empty;

            if (label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Geometry of an open dropdown, in window CSS pixels.</summary>
    /// <param name="Menu">The full menu rectangle, including its padding.</param>
    /// <param name="RowHeight">Height of one option row.</param>
    private readonly record struct SelectMenuLayout(Rect Menu, float RowHeight);

    /// <summary>
    /// Tests whether a window point falls on a row of an open dropdown.
    /// </summary>
    /// <param name="select">The select whose dropdown is open.</param>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <param name="index">The row index under the point, or <c>-1</c>.</param>
    /// <returns><see langword="true"/> when the point is inside a valid option row.</returns>
    /// <remarks>
    /// The row is derived from the same geometry used for painting
    /// (<see cref="ComputeSelectMenu"/>), so hit testing and rendering cannot drift.
    /// </remarks>
    private bool TryHitSelectOption(ElementNode select, float x, float y, out int index)
    {
        index = -1;

        if (_layoutResult is null || !_layoutResult.TryGetBox(select, out var box))
        {
            return false;
        }

        var options = FindOptions(select);

        if (options.Count == 0)
        {
            return false;
        }

        var layout = ComputeSelectMenu(box, options.Count);

        if (!layout.Menu.Contains(x, y))
        {
            return false;
        }

        var row = (int)MathF.Floor((y - layout.Menu.Y - SelectMenuPadding) / layout.RowHeight);

        if (row < 0 || row >= options.Count)
        {
            return false;
        }

        index = row;
        return true;
    }

    /// <summary>Padding in CSS pixels between the dropdown edge and its rows.</summary>
    private const float SelectMenuPadding = 4;

    /// <summary>
    /// Computes where a dropdown opens relative to its control.
    /// </summary>
    /// <param name="box">The select's layout box, in unscrolled layout coordinates.</param>
    /// <param name="optionCount">Number of rows to fit.</param>
    /// <returns>The menu rectangle and row height, already clamped to the window.</returns>
    /// <remarks>
    /// The menu prefers the space below the control, flips above when it does not
    /// fit, and finally clamps inside the viewport. It is at least as wide as the
    /// control and never narrower than 140 CSS px. Row height is the line height
    /// plus 10 px, with a 28 px floor.
    /// </remarks>
    private SelectMenuLayout ComputeSelectMenu(LayoutBox box, int optionCount)
    {
        var selectRect = PaintedBorderBox(box);
        var fontSize = box.Style.ResolveFontSize(in _lengthContext);
        var lineHeight = box.Style.ResolveLineHeight(in _lengthContext);
        var rowHeight = MathF.Max(28, lineHeight + 10);

        var width = MathF.Max(selectRect.Width, 140);
        var height = optionCount * rowHeight + SelectMenuPadding * 2;
        var viewportWidth = MathF.Max(1, _lastWidth);
        var viewportHeight = MathF.Max(1, _lastHeight);

        var x = Math.Clamp(selectRect.X, 0, MathF.Max(0, viewportWidth - width));
        var below = selectRect.Bottom + 2;
        var above = selectRect.Y - height - 2;
        float y;

        if (below + height <= viewportHeight)
        {
            y = below;
        }
        else if (above >= 0)
        {
            y = above;
        }
        else
        {
            y = Math.Clamp(below, 0, MathF.Max(0, viewportHeight - height));
        }

        return new SelectMenuLayout(new Rect(x, y, width, height), rowHeight);
    }

    /// <summary>
    /// Returns a box's border box translated into painted (window) coordinates by
    /// subtracting every scrolling ancestor's offset.
    /// </summary>
    /// <param name="box">The box to project.</param>
    /// <returns>The border box as it appears on screen, in CSS pixels.</returns>
    /// <remarks>
    /// Layout boxes keep unscrolled absolute coordinates; the display list applies
    /// the scroll translation during paint. Anything comparing against pointer
    /// coordinates must apply the same translation, which is why hit testing,
    /// overlays and caret placement all route through this helper.
    /// </remarks>
    private static Rect PaintedBorderBox(LayoutBox box)
    {
        var scrollX = 0f;
        var scrollY = 0f;

        for (var parent = box.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.IsScrollContainer)
            {
                scrollX += parent.ScrollOffsetX;
                scrollY += parent.ScrollOffsetY;
            }
        }

        return box.BorderBox.Translate(-scrollX, -scrollY);
    }

    /// <summary>
    /// Returns a box's content box translated into painted (window) coordinates by
    /// subtracting every scrolling ancestor's offset.
    /// </summary>
    /// <param name="box">The box to project.</param>
    /// <returns>The content box as it appears on screen, in CSS pixels.</returns>
    /// <remarks>
    /// Custom control painters receive the unscrolled layout box, unlike the
    /// background and border painters which are handed an already translated
    /// rectangle. Anything drawn from <see cref="LayoutBox.ContentBox"/> must use
    /// this projection or it will not follow its scroll container.
    /// </remarks>
    private static Rect PaintedContentBox(LayoutBox box)
    {
        var (scrollX, scrollY) = AccumulatedScroll(box.Parent);
        return box.ContentBox.Translate(-scrollX, -scrollY);
    }

    /// <summary>
    /// Rebuilds the app overlay display list (open dropdown, caret and inspector
    /// hover highlight).
    /// </summary>
    /// <param name="overlay">Receives the overlay instructions.</param>
    /// <param name="constants">Receives the constants those instructions reference.</param>
    /// <returns>
    /// <see langword="true"/> when at least one overlay instruction was produced.
    /// </returns>
    /// <remarks>
    /// Returns early without clearing the buffers when no overlay can exist, which
    /// keeps the common idle frame allocation-free. The order matters: the dropdown
    /// paints first so the caret stays visible above it, and the inspector highlight
    /// paints last so it always sits on top.
    /// </remarks>
    private bool BuildOverlays(out InstructionBuffer overlay, out ConstantPool constants)
    {
        var hasHover = _settings.EnableDevTools
            && _devTools.Visible
            && _devTools.Hovered is not null;

        if (_openSelect is null
            && (_focused is null || IsInDevToolsTree(_focused))
            && !hasHover
            && !_dragGhostActive)
        {
            overlay = null!;
            constants = null!;
            return false;
        }

        overlay = _overlay;
        constants = _overlayConstants;
        overlay.Clear();
        constants.Clear();

        BuildSelectOverlay(overlay, constants);

        if (_focused is not null && !IsInDevToolsTree(_focused))
        {
            BuildCaretOverlay(overlay);
        }

        BuildHoverOverlay(overlay, constants);
        BuildDragGhostOverlay(overlay, constants);

        return overlay.Count > 0;
    }

    /// <summary>
    /// Paints the browser-style drag image beside the pointer. It is rebuilt
    /// from the overlay buffer every frame and never enters the layout tree, so
    /// moving it cannot invalidate the app or disturb drop hit testing.
    /// </summary>
    /// <param name="overlay">Overlay display list to append to.</param>
    /// <param name="constants">Constant pool for the label, colours and radius.</param>
    private void BuildDragGhostOverlay(InstructionBuffer overlay, ConstantPool constants)
    {
        if (!_dragGhostActive || _dragGhostText.Length == 0)
        {
            return;
        }

        var width = MathF.Min(_dragGhostWidth, MathF.Max(48, _lastWidth - 16));
        var height = MathF.Min(_dragGhostHeight, 72);
        var x = _mouseX - _dragGhostOffsetX + 12;
        var y = _mouseY - _dragGhostOffsetY + 12;

        x = Math.Clamp(x, 4, MathF.Max(4, _lastWidth - width - 4));
        y = Math.Clamp(y, 4, MathF.Max(4, _lastHeight - height - 4));

        var rect = new Rect(x, y, width, height);
        var radius = checked((ushort)constants.AddRadius(CornerRadius.All(6)));

        overlay.AddDrawRoundedRect(new Rect(x + 2, y + 3, width, height), 0x33000000, radius);
        overlay.AddDrawRoundedRect(rect, _dragGhostBackground, radius);

        var border = _dragGhostBorder == 0 ? 0x33000000 : _dragGhostBorder;
        overlay.AddDrawRect(new Rect(x, y, width, 1), border);
        overlay.AddDrawRect(new Rect(x, y + height - 1, width, 1), border);
        overlay.AddDrawRect(new Rect(x, y, 1, height), border);
        overlay.AddDrawRect(new Rect(x + width - 1, y, 1, height), border);

        var textStyle = TextStyle.Default with
        {
            FontFamily = _dragGhostFontFamily,
            FontSize = 12,
            FontWeight = 600,
            Color = _dragGhostTextColor,
            WhiteSpace = WhiteSpace.NoWrap,
        };

        var textId = constants.AddText(_dragGhostText, textStyle);
        overlay.Add(Instruction.DrawText(rect.Deflate(11, 4, 9, 4), textId));
    }

    /// <summary>
    /// Paints the inspect-mode highlight: a translucent fill, a 1 px outline and a
    /// size label for the element hovered in the inspector.
    /// </summary>
    /// <param name="overlay">Overlay display list to append to.</param>
    /// <param name="constants">Constant pool for the label text and corner radius.</param>
    /// <remarks>
    /// The label is positioned above the highlight and flips below when it would
    /// leave the top of the window. Label width is estimated from the character
    /// count rather than measured, so it is deliberately padded.
    /// </remarks>
    private void BuildHoverOverlay(InstructionBuffer overlay, ConstantPool constants)
    {
        if (!_settings.EnableDevTools
            || !_devTools.Visible
            || _devTools.Hovered is not { } hovered
            || _layoutResult is not { } layout
            || !TryFindBox(layout, hovered, out var box))
        {
            return;
        }

        var rect = PaintedBorderBox(box);

        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        overlay.AddDrawRect(rect, 0x33007FD4);

        const uint border = 0xFF007FD4;
        overlay.AddDrawRect(new Rect(rect.X, rect.Y, rect.Width, 1), border);
        overlay.AddDrawRect(new Rect(rect.X, rect.Bottom - 1, rect.Width, 1), border);
        overlay.AddDrawRect(new Rect(rect.X, rect.Y, 1, rect.Height), border);
        overlay.AddDrawRect(new Rect(rect.Right - 1, rect.Y, 1, rect.Height), border);

        var label = $"{MathF.Round(rect.Width):0} × {MathF.Round(rect.Height):0}";
        var textStyle = TextStyle.Default with
        {
            FontFamily = "Segoe UI",
            FontSize = 12,
            Color = 0xFF202124,
            WhiteSpace = WhiteSpace.NoWrap
        };
        var textId = constants.AddText(label, textStyle);
        var labelWidth = label.Length * 7f + 10f;
        const float labelHeight = 18f;
        var labelX = MathF.Min(rect.X, MathF.Max(0, _lastWidth - labelWidth - 4));
        var labelY = rect.Y - labelHeight - 2;

        if (labelY < 0)
        {
            labelY = rect.Y + 2;
        }

        var labelRect = new Rect(labelX, labelY, labelWidth, labelHeight);
        var radius = checked((ushort)constants.AddRadius(CornerRadius.All(2)));
        overlay.AddDrawRoundedRect(labelRect, 0xFFFFFFFF, radius);
        overlay.Add(Instruction.DrawText(labelRect.Deflate(5, 5, 2, 2), textId));
    }

    /// <summary>
    /// Finds a laid-out box for a node, falling back to a descendant and then to
    /// the nearest ancestor.
    /// </summary>
    /// <param name="layout">Layout result to search.</param>
    /// <param name="node">The DOM node to locate.</param>
    /// <param name="box">The first usable box, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when a box was found.</returns>
    /// <remarks>
    /// The inspector can hover a wrapper, a text node's parent or a
    /// <c>display: contents</c> element that owns no box; outlining the descendant
    /// or ancestor box is more useful than drawing nothing.
    /// </remarks>
    private static bool TryFindBox(
        LayoutResult layout,
        IgniteSupportedDomNode node,
        out LayoutBox box)
    {
        if (layout.TryGetBox(node, out box!))
        {
            return true;
        }

        var children = node.Children;

        for (var i = 0; i < children.Length; i++)
        {
            if (TryFindBox(layout, children[i], out box))
            {
                return true;
            }
        }

        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            if (layout.TryGetBox(parent, out box))
            {
                return true;
            }
        }

        box = null!;
        return false;
    }

    /// <summary>
    /// Paints the open dropdown: rounded border, translucent background, the hover
    /// row, the selected row and one text run per option.
    /// </summary>
    /// <param name="overlay">Overlay display list to append to.</param>
    /// <param name="constants">Constant pool for borders, radii and text.</param>
    /// <remarks>
    /// The current row is highlighted more strongly than the committed selection,
    /// matching native combo boxes. Text uses the select's computed font and
    /// colour, with the selected row in the accent colour and a fallback to the
    /// default foreground when the colour is <c>currentColor</c>.
    /// </remarks>
    private void BuildSelectOverlay(InstructionBuffer overlay, ConstantPool constants)
    {
        if (_openSelect is null
            || _layoutResult is null
            || !_layoutResult.TryGetBox(_openSelect, out var box))
        {
            return;
        }

        var options = FindOptions(_openSelect);

        if (options.Count == 0)
        {
            return;
        }

        var layout = ComputeSelectMenu(box, options.Count);
        var menu = layout.Menu;
        var innerRadius = constants.AddRadius(CornerRadius.All(7));

        var textColor = box.Style.Color == ComputedStyle.CurrentColor
            ? 0xFF212529u
            : box.Style.Color;
        var background = box.Style.BackgroundColor;
        bool dark = (background >> 24) == 0
            ? !IsDarkColor(textColor)
            : IsDarkColor(background);

        if ((background >> 24) == 0)
        {
            background = dark ? 0xFF1E232B : 0xFFFFFFFF;
        }

        uint borderColor = box.Style.ResolveBorderColor(box.Style.BorderColorTop);

        if ((borderColor >> 24) == 0)
        {
            borderColor = dark ? 0xFF3A414D : 0xFFCED4DA;
        }

        uint hoverRow = dark ? 0xFF2B323D : 0xFFE9ECEF;
        uint selectedRow = dark ? 0xFF24344F : 0xFFE7F1FF;
        uint selectedText = dark ? 0xFF8FB3FF : 0xFF0D6EFD;

        var border = new BorderSpec(
            new BorderSide(1, BorderStyle.Solid, borderColor),
            new BorderSide(1, BorderStyle.Solid, borderColor),
            new BorderSide(1, BorderStyle.Solid, borderColor),
            new BorderSide(1, BorderStyle.Solid, borderColor),
            CornerRadius.All(8));

        overlay.Add(Instruction.DrawBorder(menu, constants.AddBorder(border)));
        overlay.AddDrawRoundedRect(
            menu.Deflate(1, 1, 1, 1),
            background,
            checked((ushort)innerRadius));

        var fontSize = box.Style.ResolveFontSize(in _lengthContext);
        var lineHeight = box.Style.ResolveLineHeight(in _lengthContext);
        var textY = (layout.RowHeight - lineHeight) * 0.5f;
        var selected = GetSelectedIndex(_openSelect, options);
        var rowRadius = checked((ushort)constants.AddRadius(CornerRadius.All(4)));

        for (var i = 0; i < options.Count; i++)
        {
            var rowY = menu.Y + SelectMenuPadding + i * layout.RowHeight;
            var row = new Rect(
                menu.X + SelectMenuPadding,
                rowY,
                menu.Width - SelectMenuPadding * 2,
                layout.RowHeight);

            if (i == _openSelectHover)
            {
                overlay.AddDrawRoundedRect(row, hoverRow, rowRadius);
            }
            else if (i == selected)
            {
                overlay.AddDrawRoundedRect(row, selectedRow, rowRadius);
            }

            var text = options[i].TextContent ?? GetAttribute(options[i], "value") ?? string.Empty;

            if (text.Length == 0)
            {
                continue;
            }

            var color = i == selected ? selectedText : textColor;
            var textStyle = box.Style.ToTextStyle(in _lengthContext, fontSize, color);
            var textId = constants.AddText(text, textStyle);
            var textRect = new Rect(
                row.X + 10,
                rowY + textY,
                MathF.Max(0, row.Width - 20),
                lineHeight);

            overlay.Add(Instruction.DrawText(textRect, textId));
        }
    }

    /// <summary>Reports whether a packed ARGB colour is perceptually dark.</summary>
    private static bool IsDarkColor(uint argb)
    {
        float r = ((argb >> 16) & 0xFF) / 255f;
        float g = ((argb >> 8) & 0xFF) / 255f;
        float b = (argb & 0xFF) / 255f;
        return (0.2126f * r + 0.7152f * g + 0.0722f * b) < 0.5f;
    }

    /// <summary>
    /// Appends a caret quad for the focused control to an overlay display list.
    /// </summary>
    /// <param name="overlay">Overlay display list to append to.</param>
    /// <remarks>
    /// Uses the control's computed colour, falling back to the default foreground
    /// when it resolves to <c>currentColor</c>. Produces nothing while the control
    /// owns a text selection, while the blink phase is off, or when the focused
    /// element is not a text control; see <see cref="TryGetCaretRect"/>.
    /// </remarks>
    private void BuildCaretOverlay(InstructionBuffer overlay)
    {
        var layout = LayoutFor(_focused);

        if (_focused is null
            || layout is null
            || !layout.TryGetBox(_focused, out var box)
            || !TryGetCaretRect(out var caret))
        {
            return;
        }

        var color = box.Style.CaretColor;

        if (color == ComputedStyle.CurrentColor)
        {
            color = box.Style.Color == ComputedStyle.CurrentColor
                ? 0xFF212529u
                : box.Style.Color;
        }

        // caret-color: transparent is the CSS way to hide the caret entirely.
        if ((color & 0xFF000000u) == 0)
        {
            return;
        }

        overlay.AddDrawRect(caret, color);
    }

    /// <summary>Returns the layout result that contains the given element.</summary>
    /// <param name="element">Element to locate; may be <see langword="null"/>.</param>
    /// <returns>The inspector layout for inspector nodes, otherwise the app layout.</returns>
    private LayoutResult? LayoutFor(ElementNode? element) => LayoutForNode(element);

    /// <summary>
    /// Chooses the layout result that owns a node: the inspector's tree when the
    /// node descends from the inspector root, the app's tree otherwise.
    /// </summary>
    /// <param name="node">Node to classify; may be <see langword="null"/>.</param>
    /// <returns>
    /// The matching <see cref="LayoutResult"/>, which may be
    /// <see langword="null"/> before the first layout.
    /// </returns>
    private LayoutResult? LayoutForNode(IgniteSupportedDomNode? node)
    {
        if (node is not null
            && _devToolsRoot is not null
            && IsInDevToolsTree(node))
        {
            return _devToolsLayout;
        }

        return _layoutResult;
    }

    /// <summary>
    /// Drops interaction references to nodes that left the tree. Keeping a
    /// hovered, focused or open-select node alive also keeps its whole unmounted
    /// subtree and event delegates reachable.
    /// </summary>
    /// <remarks>
    /// Runs once per frame after layout, when box lookups can finally answer
    /// whether a node still exists. It clears committed select indices, the open
    /// dropdown, the pressed and pointer-capture targets, scroll animations, the
    /// focused element (dispatching <c>blur</c> and <c>change</c>) and the hover
    /// chain; the app tree and the inspector tree are both considered.
    /// </remarks>
    private void PruneInteractionNodes()
    {
        if (_layoutResult is null && _devToolsLayout is null)
        {
            return;
        }

        if (_selectIndices.Count > 0)
        {
            _staleSelects.Clear();

            foreach (var pair in _selectIndices)
            {
                if (!IsLiveNode(pair.Key))
                {
                    _staleSelects.Add(pair.Key);
                }
            }

            for (var i = 0; i < _staleSelects.Count; i++)
            {
                _selectIndices.Remove(_staleSelects[i]);
            }
        }

        if (_openSelect is not null && !IsLiveNode(_openSelect))
        {
            CloseSelectMenu();
        }

        if (_pressed is not null && !IsLiveNode(_pressed))
        {
            _pressed = null;
        }

        if (_pointerTarget is not null && !IsLiveNode(_pointerTarget))
        {
            _pointerTarget = null;
        }

        if (_dragSource is not null && !IsLiveNode(_dragSource))
        {
            _dragSource = null;
            _dragData = null;
            _dragPending = false;
            _dragActive = false;
        }

        if (_dragOver is not null && !IsLiveNode(_dragOver))
        {
            _dragOver = null;
        }

        if (_scrollAnimations.Count > 0)
        {
            _staleScrollAnimations.Clear();

            foreach (var pair in _scrollAnimations)
            {
                if (pair.Key is ElementNode element && !IsLiveNode(element))
                {
                    _staleScrollAnimations.Add(pair.Key);
                }
            }

            for (var i = 0; i < _staleScrollAnimations.Count; i++)
            {
                _scrollAnimations.Remove(_staleScrollAnimations[i]);
            }
        }

        if (_focused is not null && !IsLiveNode(_focused))
        {
            Focus(null);
        }

        if (_hovered is not null && !IsLiveNode(_hovered))
        {
            SetChainState(
                _hoverChain,
                null,
                static node => node.IsHovered = true,
                static node => node.IsHovered = false);
            _hovered = null;
        }
    }

    /// <summary>Reports whether a node still has a box in the layout that owns it.</summary>
    /// <param name="node">The element to check.</param>
    /// <returns><see langword="true"/> when the node is still part of a laid-out tree.</returns>
    /// <remarks>
    /// Box presence is the cheapest reliable liveness signal: a
    /// <see cref="Display.None"/> node is not laid out, so it is treated as gone
    /// here and its interaction state is dropped.
    /// </remarks>
    private bool IsLiveNode(ElementNode node)
    {
        var layout = LayoutForNode(node);
        return layout is not null && layout.TryGetBox(node, out var ignoredBox);
    }

    /// <summary>
    /// Reports whether an element accepts typed text: <c>textarea</c>, or an
    /// <c>input</c> whose type is text-like or absent.
    /// </summary>
    /// <param name="element">The element to test.</param>
    /// <returns><see langword="true"/> for editable text controls.</returns>
    /// <remarks>
    /// Checkbox, radio, range, colour and file inputs are excluded; they respond to
    /// clicks and keys but not to character input.
    /// </remarks>
    private static bool IsTextControl(ElementNode element)
    {
        if (element.Tag == "textarea")
        {
            return true;
        }

        if (element.Tag != "input")
        {
            return false;
        }

        var type = GetAttribute(element, "type");
        return type is null or "text" or "search" or "email" or "url" or "tel"
            or "password" or "number";
    }

    /// <summary>
    /// Returns the painted top-left corner of a box's content area, in window CSS
    /// pixels.
    /// </summary>
    /// <param name="box">The box to project.</param>
    /// <returns>The content origin after ancestor scroll offsets are applied.</returns>
    /// <remarks>
    /// Computed as the painted border box plus the content box's offset inside it,
    /// so padding, borders and scrolling are all accounted for.
    /// </remarks>
    private (float X, float Y) ContentOrigin(LayoutBox box)
    {
        var painted = PaintedBorderBox(box);
        return (
            painted.X + (box.ContentBox.X - box.BorderBox.X),
            painted.Y + (box.ContentBox.Y - box.BorderBox.Y));
    }

    /// <summary>
    /// Builds the text style used to measure and paint a control's editable text.
    /// </summary>
    /// <param name="box">The control's layout box.</param>
    /// <param name="color">ARGB colour to force, usually the caret or text colour.</param>
    /// <returns>The computed style adapted to a <see cref="TextStyle"/>.</returns>
    /// <remarks>Font size is resolved against the current root length context.</remarks>
    private TextStyle GetControlTextStyle(LayoutBox box, uint color)
    {
        var fontSize = box.Style.ResolveFontSize(in _lengthContext);
        return box.Style.ToTextStyle(in _lengthContext, fontSize, color);
    }

    /// <summary>
    /// Moves the caret of a text control to the character boundary nearest the
    /// pointer, and restarts the blink cycle.
    /// </summary>
    /// <param name="element">The control whose caret moves.</param>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <remarks>
    /// <para>
    /// Both single-line inputs and textareas map the point through the same
    /// laid-out lines used for painting, so clicking a wrapped line, a scrolled
    /// textarea or an input with padding lands exactly where the glyph was
    /// clicked. The pointer Y is read from the last move event.
    /// </para>
    /// <para>
    /// The trailing edge of the clicked line is treated as the caret when the
    /// pointer is past the text, which is what makes clicking the empty area to
    /// the right of a short value place the caret at the end.
    /// </para>
    /// </remarks>
    private void PlaceCaretFromPoint(ElementNode element, float x)
    {
        var boxLayout = LayoutFor(element);

        if (!IsTextControl(element)
            || boxLayout is null
            || !boxLayout.TryGetBox(element, out var box))
        {
            return;
        }

        _caretDesiredX = null;

        var text = _editText ?? string.Empty;

        if (text.Length == 0)
        {
            _caretIndex = 0;
            ResetCaretBlink();
            return;
        }

        // A freshly focused control may still have the previous frame's text
        // block: an empty input shows its placeholder, for example. Always
        // measure the live buffer so the click is never mapped to the
        // placeholder string.
        var lines = LayoutControlText(box, text);

        if (lines is null || lines.Lines.Length == 0)
        {
            _caretIndex = 0;
            ResetCaretBlink();
            return;
        }

        var starts = LineStarts(text, lines.Lines);
        _caretIndex = Math.Clamp(
            HitTestTextLines(box, lines.Lines, starts, lines.Style, x, _mouseY),
            0,
            text.Length);
        ResetCaretBlink();
    }

    /// <summary>
    /// Lays out a text control's working text with the same settings the layout
    /// engine used for its box.
    /// </summary>
    /// <param name="box">The control's layout box.</param>
    /// <param name="text">The working edit buffer.</param>
    /// <returns>The wrapped layout, or <see langword="null"/> for an empty buffer.</returns>
    /// <remarks>
    /// This is the fallback used on the click path when the box still describes
    /// the previous frame. It mirrors the argument order of the layout engine's
    /// control text pass so wrapping and caret hit testing agree.
    /// </remarks>
    private TextLayout? LayoutControlText(LayoutBox box, string text)
    {
        if (text.Length == 0)
        {
            return null;
        }

        var color = box.Style.Color == ComputedStyle.CurrentColor
            ? 0xFF212529u
            : box.Style.Color;
        var style = GetControlTextStyle(box, color);

        return TextLayoutEngine.Layout(
            text,
            in style,
            _measurer,
            MathF.Max(0, box.ContentBox.Width),
            box.Style.WhiteSpace,
            box.Style.OverflowWrap,
            box.Style.WebkitLineClamp,
            box.Style.TextOverflow);
    }

    /// <summary>
    /// Moves the caret one visual line, or one visible page, up or down in a
    /// <c>textarea</c>, keeping the preferred horizontal position across short
    /// lines.
    /// </summary>
    /// <param name="down">
    /// <see langword="true"/> to move down, <see langword="false"/> to move up.
    /// </param>
    /// <param name="extend">
    /// <see langword="true"/> to extend the selection, as Shift+Up/Down does.
    /// </param>
    /// <param name="byPage">
    /// <see langword="true"/> to move by the number of lines that fit in the
    /// control, as PageUp/PageDown does; <see langword="false"/> for one line.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the key belongs to a textarea and was consumed,
    /// even if the caret did not move because it was already on the first or last
    /// line.
    /// </returns>
    /// <remarks>
    /// Moving past the first line places the caret at the start of the buffer and
    /// moving past the last line places it at the end, matching browser
    /// textareas. Single-line inputs do not handle Up or Down here; the caller
    /// falls back to <see cref="MoveCaretToBufferEdge"/>.
    /// </remarks>
    private bool MoveCaretVertically(bool down, bool extend, bool byPage = false)
    {
        if (_focused is null
            || _focused.Tag != "textarea"
            || _editText is not { } text)
        {
            return false;
        }

        var boxLayout = LayoutFor(_focused);

        if (boxLayout is null || !boxLayout.TryGetBox(_focused, out var box))
        {
            return false;
        }

        if (text.Length == 0)
        {
            _caretIndex = 0;
            _caretDesiredX = 0;
            ResetCaretBlink();
            return true;
        }

        var color = box.Style.Color == ComputedStyle.CurrentColor
            ? 0xFF212529u
            : box.Style.Color;
        var style = GetControlTextStyle(box, color);
        var contentWidth = MathF.Max(0, box.ContentBox.Width);
        var index = Math.Clamp(_caretIndex, 0, text.Length);
        var prefix = TextLayoutEngine.Layout(
            text[..index],
            in style,
            _measurer,
            contentWidth,
            box.Style.WhiteSpace,
            box.Style.OverflowWrap,
            box.Style.WebkitLineClamp,
            box.Style.TextOverflow);
        var currentLine = prefix.Lines.Length > 0 ? prefix.Lines.Length - 1 : 0;
        var currentX = prefix.Lines.Length > 0
            ? prefix.Lines[^1].X + prefix.Lines[^1].Width
            : 0;
        var desiredX = _caretDesiredX ?? currentX;
        var layout = TextLayoutEngine.Layout(
            text,
            in style,
            _measurer,
            contentWidth,
            box.Style.WhiteSpace,
            box.Style.OverflowWrap,
            box.Style.WebkitLineClamp,
            box.Style.TextOverflow);

        if (layout.Lines.Length == 0)
        {
            _caretIndex = 0;
            ResetCaretBlink();
            return true;
        }

        var targetLine = currentLine + (down ? 1 : -1);
        int target;

        if (byPage)
        {
            var lineHeight = MathF.Max(1, layout.Lines[0].Height);
            var visibleLines = MathF.Max(1, MathF.Floor(box.ContentBox.Height / lineHeight));
            var pageLines = Math.Max(1, (int)visibleLines - 1);
            targetLine = currentLine + (down ? pageLines : -pageLines);
        }

        if (targetLine < 0)
        {
            target = 0;
        }
        else if (targetLine >= layout.Lines.Length)
        {
            target = text.Length;
        }
        else
        {
            var line = layout.Lines[targetLine];
            var starts = LineStarts(text, layout.Lines);
            target = Math.Clamp(
                starts[targetLine] + OffsetInLine(line.Text, desiredX - line.X, in style),
                0,
                text.Length);
        }

        _caretDesiredX = desiredX;

        if (extend)
        {
            ExtendControlSelection(target);
        }
        else
        {
            _caretIndex = target;
            ClearControlSelectionForCaretMove();
            ResetCaretBlink();
        }

        return true;
    }

    /// <summary>
    /// Moves the caret to the start or end of a single-line text control, which is
    /// what Up/Down, PageUp and PageDown do in a browser input.
    /// </summary>
    /// <param name="toEnd">
    /// <see langword="true"/> for the end of the buffer, <see langword="false"/> for
    /// the start.
    /// </param>
    /// <param name="extend">
    /// <see langword="true"/> to extend the selection to that edge.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the focused element is a single-line text control.
    /// </returns>
    private bool MoveCaretToBufferEdge(bool toEnd, bool extend)
    {
        if (_focused is null
            || !IsTextControl(_focused)
            || _focused.Tag == "textarea")
        {
            return false;
        }

        _caretDesiredX = null;
        var target = toEnd ? _editText?.Length ?? 0 : 0;

        if (extend)
        {
            ExtendControlSelection(target);
        }
        else
        {
            _caretIndex = target;
            ClearControlSelectionForCaretMove();
            ResetCaretBlink();
        }

        return true;
    }

    /// <summary>
    /// Moves the caret to the start or end of its current visual line in a
    /// <c>textarea</c>.
    /// </summary>
    /// <param name="toEnd">
    /// <see langword="true"/> for End, <see langword="false"/> for Home.
    /// </param>
    /// <param name="extend">
    /// <see langword="true"/> to extend the selection, as Shift+Home/End does.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when a textarea consumed the key.
    /// </returns>
    /// <remarks>
    /// Ctrl+Home and Ctrl+End continue to reach the start and end of the whole
    /// buffer through the normal Home/End path; this helper only implements the
    /// unmodified per-line behaviour.
    /// </remarks>
    private bool MoveCaretToLineEdge(bool toEnd, bool extend)
    {
        if (_focused is null
            || _focused.Tag != "textarea"
            || _editText is not { } text)
        {
            return false;
        }

        var boxLayout = LayoutFor(_focused);

        if (boxLayout is null || !boxLayout.TryGetBox(_focused, out var box))
        {
            return false;
        }

        _caretDesiredX = null;

        if (text.Length == 0)
        {
            if (extend)
            {
                ExtendControlSelection(0);
            }
            else
            {
                _caretIndex = 0;
                ClearControlSelectionForCaretMove();
                ResetCaretBlink();
            }

            return true;
        }

        var color = box.Style.Color == ComputedStyle.CurrentColor
            ? 0xFF212529u
            : box.Style.Color;
        var style = GetControlTextStyle(box, color);
        var contentWidth = MathF.Max(0, box.ContentBox.Width);
        var index = Math.Clamp(_caretIndex, 0, text.Length);
        var prefix = TextLayoutEngine.Layout(
            text[..index],
            in style,
            _measurer,
            contentWidth,
            box.Style.WhiteSpace,
            box.Style.OverflowWrap,
            box.Style.WebkitLineClamp,
            box.Style.TextOverflow);
        var currentLine = prefix.Lines.Length > 0 ? prefix.Lines.Length - 1 : 0;
        var layout = TextLayoutEngine.Layout(
            text,
            in style,
            _measurer,
            contentWidth,
            box.Style.WhiteSpace,
            box.Style.OverflowWrap,
            box.Style.WebkitLineClamp,
            box.Style.TextOverflow);

        if (layout.Lines.Length == 0)
        {
            _caretIndex = 0;
            ClearControlSelectionForCaretMove();
            ResetCaretBlink();
            return true;
        }

        currentLine = Math.Clamp(currentLine, 0, layout.Lines.Length - 1);
        var starts = LineStarts(text, layout.Lines);
        var line = layout.Lines[currentLine];
        var target = toEnd
            ? Math.Min(text.Length, starts[currentLine] + line.Text.Length)
            : Math.Min(text.Length, starts[currentLine]);

        if (extend)
        {
            ExtendControlSelection(target);
        }
        else
        {
            _caretIndex = target;
            ClearControlSelectionForCaretMove();
            ResetCaretBlink();
        }

        return true;
    }

    /// <summary>
    /// Collapses a control selection when a caret-only navigation key is used.
    /// </summary>
    /// <remarks>
    /// Up, Down, Home and End without Shift move the caret and discard a
    /// selection, exactly as browsers do. The caret has already been positioned by
    /// the caller.
    /// </remarks>
    private void ClearControlSelectionForCaretMove()
    {
        if (_selection is { IsControl: true })
        {
            ClearSelection();
        }
    }

    /// <summary>
    /// Computes the caret rectangle for the focused control, in window CSS pixels.
    /// </summary>
    /// <param name="caret">
    /// The rectangle to paint; <c>default</c> when this returns <see langword="false"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when a caret should be drawn right now.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Returns <see langword="false"/> when nothing is focused, the focus is not a
    /// text control, the blink phase is off, or the control owns a text selection
    /// (a selected run replaces the caret visually).
    /// </para>
    /// <para>
    /// A <c>textarea</c> caret sits at the end of the last laid-out line of the
    /// text before the index, which follows wrapping, <c>white-space</c> and line
    /// clamping. Single-line carets use the measured prefix width.
    /// </para>
    /// <para>
    /// The caret is clamped inside the content box and is at least one pixel tall;
    /// its width scales with font size so it stays visible at small text sizes.
    /// </para>
    /// </remarks>
    private bool TryGetCaretRect(out Rect caret)
    {
        caret = default;
        var boxLayout = LayoutFor(_focused);

        if (_focused is null
            || !IsTextControl(_focused)
            || !IsCaretVisible
            || HasControlSelection
            || boxLayout is null
            || !boxLayout.TryGetBox(_focused, out var box))
        {
            return false;
        }

        var text = _editText ?? string.Empty;
        var index = Math.Clamp(_caretIndex, 0, text.Length);
        var scrollX = box.IsScrollContainer ? box.ScrollOffsetX : 0;
        var scrollY = box.IsScrollContainer ? box.ScrollOffsetY : 0;

        if (_caretCacheValid
            && ReferenceEquals(_caretCacheElement, _focused)
            && ReferenceEquals(_caretCacheText, text)
            && _caretCacheIndex == index
            && ReferenceEquals(_caretCacheLayout, boxLayout)
            && _caretCacheRevision == _focused.Revision
            && _caretCacheScrollX == scrollX
            && _caretCacheScrollY == scrollY)
        {
            caret = _caretCacheRect;
            return true;
        }

        var color = box.Style.Color == ComputedStyle.CurrentColor
            ? 0xFF212529u
            : box.Style.Color;
        var textStyle = GetControlTextStyle(box, color);
        var (originX, originY) = ContentOrigin(box);
        originX -= scrollX;
        originY -= scrollY;
        var contentWidth = MathF.Max(0, box.ContentBox.Width);
        var contentHeight = MathF.Max(0, box.ContentBox.Height);
        var lineHeight = box.Style.ResolveLineHeight(in _lengthContext);
        float x;
        float y;
        float height;

        if (_focused.Tag == "textarea")
        {
            var layout = TextLayoutEngine.Layout(
                text[..index],
                in textStyle,
                _measurer,
                contentWidth,
                box.Style.WhiteSpace,
                box.Style.OverflowWrap,
                box.Style.WebkitLineClamp,
                box.Style.TextOverflow);

            if (layout.Lines.Length == 0)
            {
                x = originX;
                y = originY;
                height = lineHeight;
            }
            else
            {
                var line = layout.Lines[^1];
                x = originX + line.X + line.Width;
                y = originY + line.Y;
                height = line.Height;
            }
        }
        else
        {
            x = originX + _measurer.Measure(text.AsSpan(0, index), in textStyle).Width;
            y = originY;
            height = lineHeight;

            // Single-line form controls centre their line box inside the
            // content box; the caret has to follow the glyphs.
            if (_focused.Tag is "input" or "select")
            {
                float spare = contentHeight - lineHeight;

                if (spare > 0)
                {
                    y += spare * 0.5f;
                }
            }
        }

        if (contentHeight > 0)
        {
            height = MathF.Min(height, contentHeight);
        }

        height = MathF.Max(1, height);

        var maxX = originX + MathF.Max(0, contentWidth - 1);
        x = Math.Clamp(x, originX, maxX);
        y = Math.Clamp(y, originY, originY + MathF.Max(0, contentHeight - height));

        var width = MathF.Max(1, textStyle.FontSize * 0.07f);
        caret = new Rect(x, y, width, height);

        _caretCacheElement = _focused;
        _caretCacheText = text;
        _caretCacheIndex = index;
        _caretCacheLayout = boxLayout;
        _caretCacheRevision = _focused.Revision;
        _caretCacheScrollX = scrollX;
        _caretCacheScrollY = scrollY;
        _caretCacheRect = caret;
        _caretCacheValid = true;
        return true;
    }

    // -------------------------------------------------------------- replaced

    /// <summary>
    /// Supplies the intrinsic size of replaced elements so layout can size them
    /// before CSS constraints apply.
    /// </summary>
    /// <param name="node">The node being laid out.</param>
    /// <returns>
    /// The intrinsic size, or <see langword="null"/> when the element is not
    /// replaced or has no usable size.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Images prefer the decoded pixel size so aspect ratio is preserved, then the
    /// <c>width</c>/<c>height</c> attributes, then nothing. Canvas, video, iframe,
    /// object and embed default to the HTML 300 × 150 box.
    /// </para>
    /// <para>
    /// Form controls deliberately return <see langword="null"/>: they are sized by
    /// CSS plus their text line box, and reporting an intrinsic height here would
    /// be treated as a border-box height and clip that line box.
    /// </para>
    /// </remarks>
    private Size? GetIntrinsicSize(IgniteSupportedDomNode node)
    {
        if (node is not ElementNode element)
        {
            return null;
        }

        switch (element.Tag)
        {
            case "img":
            {
                var source = GetAttribute(element, "src");

                if (!string.IsNullOrEmpty(source) && _images.TryGetInfo(source, out var width, out var height))
                {
                    return new Size(width, height);
                }

                var attrWidth = HtmlDefaults.AttributeLength(element, "width", 0);
                var attrHeight = HtmlDefaults.AttributeLength(element, "height", 0);

                if (attrWidth > 0 && attrHeight > 0)
                {
                    return new Size(attrWidth, attrHeight);
                }

                return null;
            }

            case "canvas":
                return new Size(
                    HtmlDefaults.AttributeLength(element, "width", 300),
                    HtmlDefaults.AttributeLength(element, "height", 150));

            case "audio":
                return element.TryGetAttribute("controls", out var ignoredAudioControls)
                    ? new Size(
                        HtmlDefaults.AttributeLength(element, "width", 300),
                        HtmlDefaults.AttributeLength(element, "height", 54))
                    : new Size(0, 0);

            case "video":
            case "iframe":
            case "webview":
            case "object":
            case "embed":
                return new Size(
                    HtmlDefaults.AttributeLength(element, "width", 300),
                    HtmlDefaults.AttributeLength(element, "height", 150));

            case "input":
            case "textarea":
            case "select":
            case "progress":
            case "meter":
                // Form controls are sized by their CSS width/min-height and their
                // text line box. Supplying an "intrinsic height" here would be
                // interpreted as a border-box height and clip the line box.
                return null;
        }

        return null;
    }

    /// <summary>
    /// Resolves the image to draw for a box: an <c>img</c> with a non-empty
    /// <c>src</c> attribute.
    /// </summary>
    /// <param name="box">The box being painted.</param>
    /// <returns>The image descriptor, or <see langword="null"/> for any other box.</returns>
    /// <remarks>
    /// The fit mode comes from the computed <c>object-fit</c>. The descriptor is
    /// produced every layout, so the caller must treat it as transient; the image
    /// cache owns the decoded texture.
    /// </remarks>
    private ImageSpec? GetImage(LayoutBox box)
    {
        if (box.Node is not ElementNode element)
        {
            return null;
        }

        if (string.Equals(element.Tag, "video", StringComparison.OrdinalIgnoreCase))
        {
            var videoKey = _videoHost?.GetTextureKey(element);

            return videoKey is null
                ? null
                : new ImageSpec(videoKey, box.Style.ObjectFit, 1, 0xFFFFFFFF);
        }

        if (string.Equals(element.Tag, "webview", StringComparison.OrdinalIgnoreCase))
        {
            var webViewKey = _webViewHost?.GetTextureKey(element);

            return webViewKey is null
                ? null
                : new ImageSpec(webViewKey, ObjectFit.Fill, 1, 0xFFFFFFFF);
        }

        if (!string.Equals(element.Tag, "img", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var source = GetAttribute(element, "src");

        if (string.IsNullOrEmpty(source))
        {
            return null;
        }

        return new ImageSpec(
            source,
            box.Style.ObjectFit,
            1,
            0xFFFFFFFF);
    }

    // --------------------------------------------------------------- controls

    /// <summary>
    /// Custom painter for inspector chrome; runs after the box's background and
    /// border have been written.
    /// </summary>
    /// <param name="box">The box being painted.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <param name="constants">Constant pool for radii and colours.</param>
    /// <remarks>
    /// Paints the text selection first, then delegates to the colour wheel and
    /// swatch painters based on the element's classes. Everything else is left to
    /// the standard painter.
    /// </remarks>
    private void PaintDevToolsContent(
        LayoutBox box,
        InstructionBuffer instructions,
        ConstantPool constants)
    {
        PaintSelection(box, instructions);

        if (box.Node is not ElementNode element)
        {
            return;
        }

        if (element.HasClass("dt-color-wheel"))
        {
            PaintColorWheel(box, instructions, element);
            return;
        }

        if (!element.HasClass("dt-swatch"))
        {
            return;
        }

        if (!ColorPreview.TryParse(GetAttribute(element, "data-color"), out var color))
        {
            return;
        }

        var rect = PaintedBorderBox(box);

        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        var radius = checked((ushort)constants.AddRadius(CornerRadius.All(2)));
        instructions.AddDrawRoundedRect(rect, 0xFF5F6368, radius);

        var inner = rect.Deflate(1, 1, 1, 1);

        if (inner.Width <= 0 || inner.Height <= 0)
        {
            return;
        }

        // A light base keeps translucent colours readable on the dark panel.
        instructions.AddDrawRoundedRect(inner, 0xFFFFFFFF, radius);
        instructions.AddDrawRoundedRect(inner, color, radius);
    }

    /// <summary>
    /// Paints a hue/saturation wheel as a grid of small ellipses, plus the current
    /// colour knob.
    /// </summary>
    /// <param name="box">The wheel's layout box.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <param name="element">The element holding <c>data-color</c>.</param>
    /// <remarks>
    /// This is a software approximation, not a shader: 96 hues × 10 saturation
    /// rings of ellipses approximate a continuous wheel at low cost. The centre is
    /// drawn as a white dot to hide the innermost gap.
    /// </remarks>
    private static void PaintColorWheel(
        LayoutBox box,
        InstructionBuffer instructions,
        ElementNode element)
    {
        var rect = PaintedBorderBox(box);

        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        var centerX = rect.X + rect.Width / 2f;
        var centerY = rect.Y + rect.Height / 2f;
        var radius = MathF.Min(rect.Width, rect.Height) / 2f - 2f;
        const int angles = 96;
        const int rings = 10;
        var ring = radius / rings;
        var size = ring * 1.3f;

        for (var r = 1; r <= rings; r++)
        {
            var saturation = r / (float)rings;
            var distance = ring * (r - 0.5f);

            for (var a = 0; a < angles; a++)
            {
                var hue = a / (float)angles;
                var angle = hue * MathF.PI * 2f;
                var x = centerX + MathF.Cos(angle) * distance;
                var y = centerY + MathF.Sin(angle) * distance;
                var color = ColorPreview.FromHsv(hue, saturation, 1f);

                instructions.Add(new Instruction(
                    InstructionOpCode.DrawEllipse,
                    x - size / 2f,
                    y - size / 2f,
                    size,
                    size,
                    unchecked((int)color)));
            }
        }

        instructions.Add(new Instruction(
            InstructionOpCode.DrawEllipse,
            centerX - ring / 2f,
            centerY - ring / 2f,
            ring,
            ring,
            unchecked((int)0xFFFFFFFF)));

        PaintColorWheelKnob(box, instructions, element);
    }

    /// <summary>
    /// Draws the two-tone knob marking the current hue and saturation on a colour
    /// wheel.
    /// </summary>
    /// <param name="box">The wheel's layout box.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <param name="element">The element holding <c>data-color</c>.</param>
    /// <remarks>Silently draws nothing when the attribute is missing or unparsable.</remarks>
    private static void PaintColorWheelKnob(
        LayoutBox box,
        InstructionBuffer instructions,
        ElementNode element)
    {
        if (!ColorPreview.TryParse(GetAttribute(element, "data-color"), out var color))
        {
            return;
        }

        var rect = PaintedBorderBox(box);

        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        var (hue, saturation, value) = ColorPreview.ToHsv(color);
        var centerX = rect.X + rect.Width / 2f;
        var centerY = rect.Y + rect.Height / 2f;
        var radius = MathF.Min(rect.Width, rect.Height) / 2f - 9f;
        var angle = hue * MathF.PI * 2f;
        var x = centerX + MathF.Cos(angle) * radius * saturation;
        var y = centerY + MathF.Sin(angle) * radius * saturation;

        instructions.Add(new Instruction(
            InstructionOpCode.DrawEllipse,
            x - 6f,
            y - 6f,
            12f,
            12f,
            unchecked((int)0xFF202124)));
        instructions.Add(new Instruction(
            InstructionOpCode.DrawEllipse,
            x - 4.5f,
            y - 4.5f,
            9f,
            9f,
            unchecked((int)0xFFFFFFFF)));
    }

    /// <summary>
    /// Custom painter for app content that CSS alone cannot express: spinners, the
    /// the host toggler icon and native-looking form controls.
    /// </summary>
    /// <param name="box">The box being painted.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <param name="constants">Constant pool for radii and colours.</param>
    /// <remarks>
    /// Paints the text selection first so highlights stay behind glyphs. Control
    /// painting is additive: the box background and border have already been
    /// emitted by the layout engine.
    /// </remarks>
    private void PaintElementContent(LayoutBox box, InstructionBuffer instructions, ConstantPool constants)
    {
        PaintSelection(box, instructions);

        if (box.Node is not ElementNode element)
        {
            return;
        }

        switch (element.Tag)
        {
            case "input":
            {
                var type = GetAttribute(element, "type");

                if (type == "checkbox" || type == "radio")
                {
                    PaintCheckControl(box, instructions, constants, type == "radio");
                }
                else if (type == "range")
                {
                    PaintRange(box, instructions, constants, element);
                }
                else if (type == "color")
                {
                    PaintColorSwatch(box, instructions, constants, element);
                }
                else if (type == "file")
                {
                    PaintFileControl(box, instructions, constants);
                }

                break;
            }

            case "select":
                PaintSelectIndicator(box, instructions);
                break;

            case "textarea":
                PaintResizeGrip(box, instructions);
                break;

            case "progress":
            case "meter":
                PaintProgress(box, instructions, constants, element);
                break;

            case "audio":
            case "video":
                PaintMediaControls(box, element, instructions, constants);
                break;
        }
    }

    /// <summary>
    /// Draws the small downward chevron on a closed <c>select</c>.
    /// </summary>
    /// <param name="box">The select's layout box.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <remarks>
    /// Browsers reserve space on the inline end of a select for a platform
    /// indicator. The default stylesheet reserves that padding; this painter
    /// supplies the arrow itself. The indicator follows the control's text colour
    /// and stays inside the border box, so rounded or custom-styled selects keep
    /// working.
    /// </remarks>
    private static void PaintSelectIndicator(
        LayoutBox box,
        InstructionBuffer instructions)
    {
        var rect = PaintedBorderBox(box);

        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        var width = MathF.Max(6, MathF.Min(10, rect.Height * 0.5f));
        var height = MathF.Max(4, width * 0.6f);
        var centerX = rect.Right - width * 0.5f - 6;
        var top = rect.Y + (rect.Height - height) * 0.5f;
        var color = box.Style.Color == ComputedStyle.CurrentColor
            ? 0xFF212529u
            : box.Style.Color;

        // A four-step triangle avoids depending on a chevron glyph being present
        // in the resolved font while still reading as a native dropdown arrow.
        const int steps = 4;
        var stepHeight = height / steps;

        for (var i = 0; i < steps; i++)
        {
            var stepWidth = width * (steps - i) / steps;

            if (stepWidth <= 0)
            {
                continue;
            }

            instructions.AddDrawRect(
                new Rect(centerX - stepWidth * 0.5f, top + i * stepHeight, stepWidth, stepHeight),
                color);
        }
    }

    /// <summary>Gets the playback state for an audio or video element.</summary>
    private (bool IsPlaying, float Time, float Duration)? GetMediaState(ElementNode element)
    {
        if (string.Equals(element.Tag, "audio", StringComparison.OrdinalIgnoreCase))
        {
            var audio = _audioHost?.GetPlayer(element);
            return audio is null ? null : (audio.IsPlaying, audio.Time, audio.Duration);
        }

        if (string.Equals(element.Tag, "video", StringComparison.OrdinalIgnoreCase))
        {
            var video = _videoHost?.GetPlayer(element);
            return video is null ? null : (video.IsPlaying, video.Time, video.Duration);
        }

        return null;
    }

    /// <summary>Starts or pauses an audio/video element.</summary>
    private void ToggleMedia(ElementNode element)
    {
        if (string.Equals(element.Tag, "audio", StringComparison.OrdinalIgnoreCase))
        {
            var audio = _audioHost?.GetPlayer(element);

            if (audio is null)
            {
                return;
            }

            if (audio.IsPlaying)
            {
                audio.Pause();
            }
            else
            {
                audio.Play();
            }

            return;
        }

        var video = _videoHost?.GetPlayer(element);

        if (video is null)
        {
            return;
        }

        if (video.IsPlaying)
        {
            video.Pause();
        }
        else
        {
            video.Play();
        }
    }

    /// <summary>Seeks an audio/video element to a fraction of its duration.</summary>
    private void SeekMedia(ElementNode element, float fraction)
    {
        var duration = GetMediaState(element)?.Duration ?? 0;

        if (duration <= 0)
        {
            return;
        }

        if (string.Equals(element.Tag, "audio", StringComparison.OrdinalIgnoreCase))
        {
            _audioHost?.GetPlayer(element)?.Seek(duration * fraction);
        }
        else
        {
            _videoHost?.GetPlayer(element)?.Seek(duration * fraction);
        }
    }

    /// <summary>
    /// Paints the optional transport bar of an <c>audio</c> element: a
    /// play/pause button, a clickable progress bar and elapsed/total time.
    /// </summary>
    private void PaintMediaControls(
        LayoutBox box,
        ElementNode element,
        InstructionBuffer instructions,
        ConstantPool constants)
    {
        if (!element.TryGetAttribute("controls", out var ignoredControls))
        {
            return;
        }

        var (bar, button, progress) = GetAudioControlRects(box);

        if (bar.Width <= 0 || bar.Height <= 0)
        {
            return;
        }

        var state = GetMediaState(element);
        var playing = state?.IsPlaying == true;
        var time = state?.Time ?? 0;
        var duration = state?.Duration ?? 0;

        instructions.AddDrawRect(bar, 0xFFF6F8FA);
        instructions.AddDrawRect(new Rect(bar.X, bar.Y, bar.Width, 1), 0xFFD0D7DE);

        var iconStyle = TextStyle.Default with
        {
            FontFamily = box.Style.FontFamily,
            FontSize = MathF.Max(10, button.Height * 0.8f),
            LineHeight = button.Height,
            Color = 0xFF212529
        };
        var icon = constants.AddText(playing ? "❚❚" : "▶", iconStyle);
        instructions.Add(Instruction.DrawText(button, icon));

        instructions.AddDrawRect(progress, 0xFFD0D7DE);

        var fraction = duration > 0 ? Math.Clamp(time / duration, 0f, 1f) : 0f;

        if (fraction > 0)
        {
            instructions.AddDrawRect(
                new Rect(progress.X, progress.Y, progress.Width * fraction, progress.Height),
                0xFF0969DA);
        }

        var thumbSize = MathF.Max(8f, progress.Height * 2.5f);
        instructions.AddDrawRect(
            new Rect(
                progress.X + progress.Width * fraction - thumbSize / 2f,
                progress.Y - (thumbSize - progress.Height) / 2f,
                thumbSize,
                thumbSize),
            0xFF0969DA);

        var label = $"{FormatAudioTime(time)} / {FormatAudioTime(duration)}";
        var labelStyle = TextStyle.Default with
        {
            FontFamily = box.Style.FontFamily,
            FontSize = 11,
            LineHeight = bar.Height,
            Color = 0xFF57606A
        };
        var labelId = constants.AddText(label, labelStyle);
        var labelX = progress.X + progress.Width + 8;
        var labelWidth = MathF.Max(0, bar.X + bar.Width - labelX - 8);

        if (labelWidth > 0)
        {
            instructions.Add(Instruction.DrawText(
                new Rect(labelX, bar.Y, labelWidth, bar.Height),
                labelId));
        }
    }

    /// <summary>Computes the transport-bar, button and progress rects for an audio box.</summary>
    private static (Rect Bar, Rect Button, Rect Progress) GetAudioControlRects(LayoutBox box)
    {
        var rect = PaintedBorderBox(box);
        var barHeight = MathF.Min(rect.Height, 48f);
        var bar = new Rect(rect.X, rect.Y + rect.Height - barHeight, rect.Width, barHeight);
        var buttonSize = MathF.Min(24f, MathF.Max(12f, barHeight - 12f));
        var button = new Rect(
            rect.X + 12f,
            bar.Y + (barHeight - buttonSize) / 2f,
            buttonSize,
            buttonSize);
        var progressX = button.X + button.Width + 12f;
        const float labelWidth = 96f;
        var progressWidth = MathF.Max(0f, rect.X + rect.Width - 12f - labelWidth - progressX);
        var progress = new Rect(progressX, bar.Y + barHeight / 2f - 2f, progressWidth, 4f);
        return (bar, button, progress);
    }

    /// <summary>Formats a duration as <c>m:ss</c> for the audio control bar.</summary>
    private static string FormatAudioTime(float seconds)
    {
        if (float.IsNaN(seconds) || seconds <= 0)
        {
            return "0:00";
        }

        var total = (int)seconds;
        return $"{total / 60}:{total % 60:00}";
    }

    /// <summary>
    /// Starts a native window drag when the press lands in an
    /// <c>app-region: drag</c> area.
    /// </summary>
    private bool TryBeginWindowDrag(ElementNode? element)
    {
        if (NativeWindow is not { } window || element is null || ResolveAppRegion(element) != AppRegion.Drag)
        {
            return false;
        }

        var point = new Vector2D<int>(
            (int)MathF.Round(_mouseX),
            (int)MathF.Round(_mouseY));

        _windowDragStartScreen = window.PointToScreen(point);
        _windowDragStartPosition = window.Position;
        _windowDragging = true;
        _pressed = null;
        _pointerTarget = null;
        SetActive(null);
        return true;
    }

    /// <summary>Moves the window by the pointer delta accumulated since the drag began.</summary>
    private void UpdateWindowDrag()
    {
        if (NativeWindow is not { } window || !_windowDragging)
        {
            return;
        }

        var point = new Vector2D<int>(
            (int)MathF.Round(_mouseX),
            (int)MathF.Round(_mouseY));
        var screen = window.PointToScreen(point);
        var deltaX = screen.X - _windowDragStartScreen.X;
        var deltaY = screen.Y - _windowDragStartScreen.Y;

        window.Position = new Vector2D<int>(
            _windowDragStartPosition.X + deltaX,
            _windowDragStartPosition.Y + deltaY);
    }

    /// <summary>Gets whether the native window is currently maximized.</summary>
    internal bool IsWindowMaximized => NativeWindow?.WindowState == WindowState.Maximized;

    /// <summary>Minimizes the native window.</summary>
    internal void MinimizeWindow()
    {
        if (NativeWindow is { } window)
        {
            window.WindowState = WindowState.Minimized;
        }
    }

    /// <summary>Maximizes the native window, or restores it when already maximized.</summary>
    internal void ToggleMaximizeWindow()
    {
        if (NativeWindow is not { } window)
        {
            return;
        }

        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    /// <summary>Closes the native window.</summary>
    internal void CloseWindow() => NativeWindow?.Close();

    /// <summary>
    /// Starts a manual resize when the press lands on an edge or corner of a
    /// frameless, resizable window.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a resize interaction began and the press was
    /// consumed.
    /// </returns>
    /// <remarks>
    /// The window follows the pointer edge for the whole drag, so the pointer
    /// remains inside the client area and no native mouse capture is required.
    /// </remarks>
    private bool TryBeginFramelessResize()
    {
        if (NativeWindow is not { } window)
        {
            return false;
        }

        var edges = HitTestFramelessResize(_mouseX, _mouseY);

        if (edges == WindowResizeEdges.None)
        {
            return false;
        }

        var point = new Vector2D<int>(
            (int)MathF.Round(_mouseX),
            (int)MathF.Round(_mouseY));

        _resizeStartScreen = window.PointToScreen(point);
        _resizeStartPosition = window.Position;
        _resizeStartSize = window.Size;
        _resizeEdges = edges;
        _windowResizing = true;
        _pressed = null;
        _pointerTarget = null;
        SetActive(null);
        SetCursor(ToStandardCursor(edges));
        return true;
    }

    /// <summary>
    /// Moves the edge or edges held by the active frameless resize interaction.
    /// </summary>
    /// <remarks>
    /// The screen-space delta is applied to the window bounds captured when the
    /// drag began. Left and top drags move the window origin as well as its size,
    /// and every axis is clamped to the configured minimum and maximum before it
    /// is applied. The window position is updated before the size so a left/top
    /// drag does not visibly slide the content twice.
    /// </remarks>
    private void UpdateFramelessResize()
    {
        if (NativeWindow is not { } window || !_windowResizing)
        {
            return;
        }

        var point = new Vector2D<int>(
            (int)MathF.Round(_mouseX),
            (int)MathF.Round(_mouseY));
        var screen = window.PointToScreen(point);
        var deltaX = screen.X - _resizeStartScreen.X;
        var deltaY = screen.Y - _resizeStartScreen.Y;

        var minWidth = _settings.MinWidth > 0 ? _settings.MinWidth : 1;
        var minHeight = _settings.MinHeight > 0 ? _settings.MinHeight : 1;
        var maxWidth = _settings.MaxWidth > 0 ? _settings.MaxWidth : int.MaxValue;
        var maxHeight = _settings.MaxHeight > 0 ? _settings.MaxHeight : int.MaxValue;

        var x = _resizeStartPosition.X;
        var y = _resizeStartPosition.Y;
        var width = _resizeStartSize.X;
        var height = _resizeStartSize.Y;

        if ((_resizeEdges & WindowResizeEdges.Left) != 0)
        {
            width = Math.Clamp(_resizeStartSize.X - deltaX, minWidth, maxWidth);
            x = _resizeStartPosition.X + (_resizeStartSize.X - width);
        }
        else if ((_resizeEdges & WindowResizeEdges.Right) != 0)
        {
            width = Math.Clamp(_resizeStartSize.X + deltaX, minWidth, maxWidth);
        }

        if ((_resizeEdges & WindowResizeEdges.Top) != 0)
        {
            height = Math.Clamp(_resizeStartSize.Y - deltaY, minHeight, maxHeight);
            y = _resizeStartPosition.Y + (_resizeStartSize.Y - height);
        }
        else if ((_resizeEdges & WindowResizeEdges.Bottom) != 0)
        {
            height = Math.Clamp(_resizeStartSize.Y + deltaY, minHeight, maxHeight);
        }

        var position = window.Position;
        var size = window.Size;

        if (position.X != x || position.Y != y)
        {
            window.Position = new Vector2D<int>(x, y);
        }

        if (size.X != width || size.Y != height)
        {
            window.Size = new Vector2D<int>(width, height);
        }
    }

    /// <summary>Ends the active frameless resize interaction.</summary>
    /// <remarks>
    /// The cursor is refreshed from the final pointer position; if the pointer is
    /// still over an edge it keeps the appropriate resize shape, otherwise it
    /// returns to the element cursor or the arrow.
    /// </remarks>
    private void EndFramelessResize()
    {
        if (!_windowResizing)
        {
            return;
        }

        _windowResizing = false;
        _resizeEdges = WindowResizeEdges.None;
        UpdateCursor(HitTest(_mouseX, _mouseY));
    }

    /// <summary>
    /// Determines which frameless resize edges, if any, are under the pointer.
    /// </summary>
    /// <param name="x">Pointer X in client CSS pixels.</param>
    /// <param name="y">Pointer Y in client CSS pixels.</param>
    /// <returns>The edge flags under the pointer, or <see cref="WindowResizeEdges.None"/>.</returns>
    /// <remarks>
    /// The handles are only active for normal (not maximized or full-screen)
    /// frameless windows whose <see cref="WindowSettings.Resizable"/> flag is set.
    /// The border is six CSS pixels wide and corners combine two flags.
    /// </remarks>
    private WindowResizeEdges HitTestFramelessResize(float x, float y)
    {
        if (NativeWindow is not { } window
            || !_settings.Frameless
            || !_settings.Resizable
            || _settings.FullScreen
            || window.WindowState != WindowState.Normal)
        {
            return WindowResizeEdges.None;
        }

        var size = window.Size;
        var edges = WindowResizeEdges.None;

        if (x <= FramelessResizeBorder)
        {
            edges |= WindowResizeEdges.Left;
        }
        else if (x >= size.X - FramelessResizeBorder)
        {
            edges |= WindowResizeEdges.Right;
        }

        if (y <= FramelessResizeBorder)
        {
            edges |= WindowResizeEdges.Top;
        }
        else if (y >= size.Y - FramelessResizeBorder)
        {
            edges |= WindowResizeEdges.Bottom;
        }

        return edges;
    }

    /// <summary>Maps a set of frameless resize edges to the closest native cursor.</summary>
    /// <param name="edges">The active edge flags.</param>
    /// <returns>
    /// A diagonal cursor for corners, a horizontal or vertical cursor for single
    /// edges, or the arrow when no edge is active.
    /// </returns>
    private static StandardCursor ToStandardCursor(WindowResizeEdges edges)
    {
        var left = (edges & WindowResizeEdges.Left) != 0;
        var right = (edges & WindowResizeEdges.Right) != 0;
        var top = (edges & WindowResizeEdges.Top) != 0;
        var bottom = (edges & WindowResizeEdges.Bottom) != 0;

        if ((left || right) && (top || bottom))
        {
            return left == top
                ? StandardCursor.NwseResize
                : StandardCursor.NeswResize;
        }

        if (left || right)
        {
            return StandardCursor.HResize;
        }

        return top || bottom ? StandardCursor.VResize : StandardCursor.Arrow;
    }

    /// <summary>
    /// Polls the attached mice for the left button, used to recover from a
    /// release that arrived outside the client area.
    /// </summary>
    /// <returns><see langword="true"/> when any attached mouse reports the left button down.</returns>
    private bool IsLeftMouseButtonDown()
    {
        if (_input is null)
        {
            return false;
        }

        foreach (var mouse in _input.Mice)
        {
            try
            {
                if (mouse.IsButtonPressed(MouseButton.Left))
                {
                    return true;
                }
            }
            catch
            {
                // Treat an unavailable button state as released.
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves the nearest explicit <c>app-region</c> on the hit element or its
    /// ancestors. A closer <c>no-drag</c> region opts out of an enclosing drag
    /// region.
    /// </summary>
    private AppRegion ResolveAppRegion(ElementNode element)
    {
        for (IgniteSupportedDomNode? node = element; node is not null; node = node.Parent)
        {
            if (node is not ElementNode current)
            {
                continue;
            }

            var layout = LayoutFor(current);

            if (layout is not null
                && layout.TryGetBox(current, out var box)
                && box.Style.AppRegion != AppRegion.None)
            {
                return box.Style.AppRegion;
            }
        }

        return AppRegion.None;
    }

    /// <summary>
    /// Handles a press on an audio or video transport bar. Returns
    /// <see langword="true"/> when the press landed on the bar and was consumed.
    /// </summary>
    private bool TryHandleMediaPointer(ElementNode element, float x, float y)
    {
        if (!element.TryGetAttribute("controls", out var ignoredControls))
        {
            return false;
        }

        var layout = LayoutFor(element);

        if (layout is null || !layout.TryGetBox(element, out var box))
        {
            return false;
        }

        var (bar, button, progress) = GetAudioControlRects(box);

        if (x < bar.X || x > bar.X + bar.Width || y < bar.Y || y > bar.Y + bar.Height)
        {
            return false;
        }

        if (GetMediaState(element) is null)
        {
            return true;
        }

        if (x >= button.X && x <= button.X + button.Width
            && y >= button.Y && y <= button.Y + button.Height)
        {
            ToggleMedia(element);
        }
        else if (progress.Width > 0
            && x >= progress.X && x <= progress.X + progress.Width)
        {
            _mediaSeekElement = element;
            SeekMediaFromX(element, progress, x);
        }

        _needsPaint = true;
        return true;
    }

    /// <summary>Continues a thumb drag on an audio/video progress bar.</summary>
    private void UpdateMediaSeekDrag(float x)
    {
        if (_mediaSeekElement is null)
        {
            return;
        }

        var layout = LayoutFor(_mediaSeekElement);

        if (layout is null || !layout.TryGetBox(_mediaSeekElement, out var box))
        {
            return;
        }

        var (_, _, progress) = GetAudioControlRects(box);
        SeekMediaFromX(_mediaSeekElement, progress, x);
        _needsPaint = true;
    }

    /// <summary>Maps a horizontal pointer position to a media seek operation.</summary>
    private void SeekMediaFromX(ElementNode element, Rect progress, float x)
    {
        if (progress.Width <= 0)
        {
            return;
        }

        SeekMedia(element, Math.Clamp((x - progress.X) / progress.Width, 0f, 1f));
    }


    /// <summary>
    /// Draws the accent mark of a checked checkbox (rounded square) or radio
    /// button (ellipse).
    /// </summary>
    /// <param name="box">The input's layout box.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <param name="constants">Constant pool for the checkbox radius.</param>
    /// <param name="radio">Whether to draw a radio dot instead of a check box.</param>
    /// <remarks>
    /// The mark is inset to 56% of the content box. Unchecked controls paint
    /// nothing: their appearance comes from CSS borders and background.
    /// </remarks>
    private static void PaintCheckControl(
        LayoutBox box,
        InstructionBuffer instructions,
        ConstantPool constants,
        bool radio)
    {
        var boxRect = PaintedContentBox(box);

        if (boxRect.IsEmpty)
        {
            var border = PaintedBorderBox(box);
            boxRect = border.Deflate(box.Style.BorderWidth.Top.Value, box.Style.BorderWidth.Right.Value,
                box.Style.BorderWidth.Bottom.Value, box.Style.BorderWidth.Left.Value);
        }

        var checkedState = box.Node.TryGetAttribute(CheckedAttribute, out var ignored);

        if (!checkedState)
        {
            return;
        }

        var accent = 0xFF0969DA;
        var rect = boxRect.Deflate(boxRect.Width * 0.22f, boxRect.Height * 0.22f,
            boxRect.Width * 0.22f, boxRect.Height * 0.22f);

        if (rect.IsEmpty)
        {
            return;
        }

        if (radio)
        {
            instructions.Add(new Instruction(
                InstructionOpCode.DrawEllipse,
                rect.X,
                rect.Y,
                rect.Width,
                rect.Height,
                unchecked((int)accent)));
        }
        else
        {
            var radius = constants.AddRadius(CornerRadius.All(MathF.Max(2, rect.Width * 0.2f)));
            instructions.AddDrawRoundedRect(rect, accent, checked((ushort)radius));
        }
    }

    /// <summary>
    /// Draws the diagonal resize grip in the bottom-right corner of a textarea.
    /// </summary>
    /// <param name="box">The textarea's layout box.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <remarks>
    /// The grip is decorative; hit testing uses the same sixteen-pixel corner in
    /// <see cref="IsOverTextareaResizeHandle"/>.
    /// </remarks>
    private static void PaintResizeGrip(LayoutBox box, InstructionBuffer instructions)
    {
        var rect = PaintedBorderBox(box);

        if (rect.Width < 24 || rect.Height < 24)
        {
            return;
        }

        const uint color = 0xFF666666;

        // Chrome paints two parallel 45° strokes in the corner. Both end at the
        // same point on the bottom edge, three pixels in from the right and
        // bottom borders, and run up and to the right: the outer stroke is
        // eight pixels long and the inner one four. The instruction stream has
        // no diagonal primitive, so each stroke is a one-pixel staircase.
        DrawGripStroke(instructions, rect, 8, color);
        DrawGripStroke(instructions, rect, 4, color);

        static void DrawGripStroke(
            InstructionBuffer instructions,
            Rect rect,
            int length,
            uint color)
        {
            for (var step = 0; step < length; step++)
            {
                instructions.AddDrawRect(
                    new Rect(rect.Right - 3 - length + step, rect.Bottom - 3 - step, 1, 1),
                    color);
            }
        }
    }

    /// <summary>
    /// Paints the colour swatch inside an <c>input[type=color]</c>.
    /// </summary>
    /// <param name="box">The input's layout box.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <param name="constants">Constant pool for the swatch radius.</param>
    /// <param name="element">The input, read for its <c>value</c>.</param>
    /// <remarks>
    /// Native colour inputs draw a small inset rectangle over the button face.
    /// Without this pass the control would only show its CSS border and surface.
    /// </remarks>
    private static void PaintColorSwatch(
        LayoutBox box,
        InstructionBuffer instructions,
        ConstantPool constants,
        ElementNode element)
    {
        var rect = PaintedContentBox(box);

        if (rect.IsEmpty)
        {
            var border = PaintedBorderBox(box);
            rect = border.Deflate(
                box.Style.BorderWidth.Top.Value,
                box.Style.BorderWidth.Right.Value,
                box.Style.BorderWidth.Bottom.Value,
                box.Style.BorderWidth.Left.Value);
        }

        if (rect.IsEmpty)
        {
            return;
        }

        var inset = MathF.Min(2, MathF.Min(rect.Width, rect.Height) * 0.1f);
        var swatch = rect.Deflate(inset, inset, inset, inset);

        if (swatch.IsEmpty)
        {
            swatch = rect;
        }

        var value = GetAttribute(element, "value");
        var color = CssColor.TryParse(value, CssColor.Black, out var parsed)
            ? parsed
            : CssColor.Black;
        var radius = constants.AddRadius(CornerRadius.All(1));
        instructions.AddDrawRoundedRect(swatch, color, checked((ushort)radius));
    }

    /// <summary>
    /// Paints Chrome's "Choose File" button inside an <c>input[type=file]</c>.
    /// </summary>
    /// <param name="box">The file input's layout box.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <param name="constants">Constant pool for the button radius and label.</param>
    /// <remarks>
    /// The filename text is supplied by the text provider and starts after the
    /// stylesheet's left padding. This painter supplies the button segment, which
    /// a plain CSS background cannot separate from the filename.
    /// </remarks>
    private void PaintFileControl(
        LayoutBox box,
        InstructionBuffer instructions,
        ConstantPool constants)
    {
        var border = PaintedBorderBox(box);

        if (border.IsEmpty)
        {
            return;
        }

        var color = box.Style.Color == ComputedStyle.CurrentColor
            ? 0xFF000000u
            : box.Style.Color;
        var textStyle = GetControlTextStyle(box, color);
        const string label = "Choose File";
        var labelWidth = _measurer.Measure(label, in textStyle).Width;
        var buttonWidth = MathF.Min(border.Width, MathF.Max(84, labelWidth + 12));
        var button = new Rect(border.X, border.Y, buttonWidth, border.Height);
        var radius = constants.AddRadius(CornerRadius.All(2));
        instructions.AddDrawRoundedRect(button, 0xFF767676, checked((ushort)radius));

        var inner = button.Deflate(1, 1, 1, 1);
        var innerRadius = constants.AddRadius(CornerRadius.All(1));
        instructions.AddDrawRoundedRect(inner, 0xFFF0F0F0, checked((ushort)innerRadius));

        var textId = constants.AddText(label, textStyle);
        var textX = button.X + MathF.Max(0, (button.Width - labelWidth) * 0.5f);
        var textY = button.Y + MathF.Max(0, (button.Height - textStyle.LineHeight) * 0.5f);
        instructions.Add(Instruction.DrawText(
            new Rect(textX, textY, labelWidth, textStyle.LineHeight),
            textId));
    }

    /// <summary>
    /// Draws a range input as a rounded track with an accent-colored fill and a
    /// draggable thumb up to the current value.
    /// </summary>
    /// <param name="box">The input's layout box.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <param name="constants">Constant pool for the track radius.</param>
    /// <param name="element">The input, read for <c>min</c>, <c>max</c> and <c>value</c>.</param>
    /// <remarks>
    /// The ratios are clamped to 0–1 and the divisor is floored at 0.0001, so equal
    /// bounds or a zero-height box cannot produce NaN geometry. Geometry is
    /// projected through <see cref="PaintedContentBox"/> so the control scrolls
    /// with its container.
    /// </remarks>
    private static void PaintRange(
        LayoutBox box,
        InstructionBuffer instructions,
        ConstantPool constants,
        ElementNode element)
    {
        var rect = PaintedContentBox(box);

        if (rect.IsEmpty)
        {
            var border = PaintedBorderBox(box);
            rect = border.Deflate(
                box.Style.BorderWidth.Top.Value,
                box.Style.BorderWidth.Right.Value,
                box.Style.BorderWidth.Bottom.Value,
                box.Style.BorderWidth.Left.Value);
        }

        if (rect.IsEmpty)
        {
            return;
        }

        var (min, max, _) = ReadRangeBounds(element);
        var value = HtmlDefaults.AttributeLength(element, "value", min);
        var ratio = max > min ? Math.Clamp((value - min) / (max - min), 0, 1) : 0;
        var trackHeight = MathF.Max(4, rect.Height * 0.2f);
        var trackY = rect.Y + (rect.Height - trackHeight) * 0.5f;
        var track = new Rect(rect.X, trackY, rect.Width, trackHeight);
        var radius = constants.AddRadius(CornerRadius.All(track.Height * 0.5f));

        // Host-painted sliders read their palette from CSS custom properties so
        // themes can restyle tracks, fills, thumbs and rims without a rebuild.
        var trackColor = ReadRangeColor(box, "--range-track", 0xFFD0D7DE);
        var fillColor = ReadRangeColor(box, "--range-fill", 0xFF0969DA);
        var thumbColor = ReadRangeColor(box, "--range-thumb", 0xFF0969DA);
        var rimColor = ReadRangeColor(box, "--range-rim", 0xFFFFFFFF);

        instructions.AddDrawRoundedRect(track, trackColor, checked((ushort)radius));

        var fillWidth = track.Width * ratio;

        if (fillWidth > 0)
        {
            instructions.AddDrawRoundedRect(
                track.WithSize(MathF.Max(track.Height, fillWidth), track.Height),
                fillColor,
                checked((ushort)radius));
        }

        // A visible handle is what tells the user the track can be dragged.
        var thumbSize = Math.Clamp(rect.Height * 0.72f, 10f, 16f);
        var thumbX = Math.Clamp(
            rect.X + fillWidth - thumbSize * 0.5f,
            rect.X,
            rect.X + rect.Width - thumbSize);
        var thumbY = rect.Y + (rect.Height - thumbSize) * 0.5f;
        var rim = new Rect(thumbX - 1, thumbY - 1, thumbSize + 2, thumbSize + 2);
        instructions.Add(new Instruction(
            InstructionOpCode.DrawEllipse,
            rim.X,
            rim.Y,
            rim.Width,
            rim.Height,
            unchecked((int)rimColor)));
        instructions.Add(new Instruction(
            InstructionOpCode.DrawEllipse,
            thumbX,
            thumbY,
            thumbSize,
            thumbSize,
            unchecked((int)thumbColor)));
    }

    /// <summary>
    /// Resolves a theme colour for a host-painted range slider.
    /// </summary>
    /// <param name="box">The slider's layout box, used to read inherited custom properties.</param>
    /// <param name="name">Custom property name, including the leading <c>--</c>.</param>
    /// <param name="fallback">Colour used when the property is absent or unparseable.</param>
    /// <returns>The parsed packed ARGB colour, or <paramref name="fallback"/>.</returns>
    /// <remarks>
    /// Custom properties are returned unsubstituted by the style engine, so the
    /// declared value must already be a concrete colour (a <c>var()</c> chain is
    /// not followed here). Unparseable values fall back silently.
    /// </remarks>
    private static uint ReadRangeColor(LayoutBox box, string name, uint fallback)
    {
        return box.Style.TryGetCustomProperty(name, out var value)
            ? CssColor.ParseOr(value, fallback)
            : fallback;
    }

    /// <summary>
    /// Reports whether an element is a range input.
    /// </summary>
    /// <param name="element">Element to test.</param>
    /// <returns><see langword="true"/> for <c>input type="range"</c>.</returns>
    private static bool IsRangeInput(ElementNode element)
    {
        return element.Tag == "input"
            && string.Equals(GetAttribute(element, "type"), "range", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads the numeric bounds and step of a range input.</summary>
    /// <param name="element">Range input to inspect.</param>
    /// <returns>The clamped <c>min</c>/<c>max</c> and the step, or zero for <c>any</c>.</returns>
    private static (float Min, float Max, float Step) ReadRangeBounds(ElementNode element)
    {
        var min = HtmlDefaults.AttributeLength(element, "min", 0);
        var max = HtmlDefaults.AttributeLength(element, "max", 100);

        if (max < min)
        {
            (min, max) = (max, min);
        }

        var step = HtmlDefaults.AttributeLength(element, "step", 1);
        return (min, max, step > 0 ? step : 0);
    }

    /// <summary>Formats a range value for the DOM.</summary>
    private static string FormatRangeValue(float value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>
    /// Commits a value to a range input, quantised to its step, and raises
    /// <c>input</c> when it changed.
    /// </summary>
    /// <param name="element">Range input to update.</param>
    /// <param name="value">Requested value; clamped and snapped to the step.</param>
    /// <param name="dispatch">Whether to raise an <c>input</c> event.</param>
    private void SetRangeValue(ElementNode element, float value, bool dispatch)
    {
        var (min, max, step) = ReadRangeBounds(element);

        if (max <= min)
        {
            return;
        }

        value = Math.Clamp(value, min, max);

        if (step > 0)
        {
            value = Math.Clamp(min + MathF.Round((value - min) / step) * step, min, max);
        }

        var text = FormatRangeValue(value);

        if (string.Equals(GetAttribute(element, "value"), text, StringComparison.Ordinal))
        {
            return;
        }

        element.SetAttribute(ValueAttribute, InternTable.Intern(text));
        _needsPaint = true;

        if (dispatch)
        {
            Invoke(element, "input", text);
        }
    }

    /// <summary>
    /// Maps a pointer X coordinate onto a range input's track and commits the
    /// resulting value.
    /// </summary>
    /// <param name="element">Range input being scrubbed.</param>
    /// <param name="x">Pointer X in client coordinates.</param>
    private void SetRangeFromPoint(ElementNode element, float x)
    {
        var layout = LayoutFor(element);

        if (layout is null || !layout.TryGetBox(element, out var box))
        {
            return;
        }

        var rect = PaintedContentBox(box);

        if (rect.Width <= 0)
        {
            return;
        }

        var (min, max, _) = ReadRangeBounds(element);
        var ratio = Math.Clamp((x - rect.X) / rect.Width, 0f, 1f);
        SetRangeValue(element, min + (max - min) * ratio, dispatch: true);
    }

    /// <summary>
    /// Moves a range input by a number of steps, used by the arrow keys.
    /// </summary>
    /// <param name="element">Range input to adjust.</param>
    /// <param name="steps">Number of steps to add; negative values move left.</param>
    private void NudgeRange(ElementNode element, int steps)
    {
        var (min, max, step) = ReadRangeBounds(element);

        if (max <= min)
        {
            return;
        }

        if (step <= 0)
        {
            step = MathF.Max(0.01f, (max - min) / 100f);
        }

        var current = HtmlDefaults.AttributeLength(element, "value", min);
        SetRangeValue(element, current + step * steps, dispatch: true);
    }


    /// <summary>
    /// Draws a <c>progress</c> or <c>meter</c> element as a pill track with a fill
    /// proportional to its value.
    /// </summary>
    /// <param name="box">The element's layout box.</param>
    /// <param name="instructions">Display list to append to.</param>
    /// <param name="constants">Constant pool for the track radius.</param>
    /// <param name="element">The element, read for <c>min</c>, <c>max</c> and <c>value</c>.</param>
    /// <remarks>
    /// <c>max</c> defaults to 1, matching the HTML progress default, whereas range
    /// inputs default it to 100. The fill is at least one track height wide so a
    /// tiny non-zero value stays visible.
    /// </remarks>
    private static void PaintProgress(
        LayoutBox box,
        InstructionBuffer instructions,
        ConstantPool constants,
        ElementNode element)
    {
        var rect = PaintedContentBox(box);

        if (rect.IsEmpty)
        {
            return;
        }

        var min = HtmlDefaults.AttributeLength(element, "min", 0);
        var max = HtmlDefaults.AttributeLength(element, "max", 1);
        var value = HtmlDefaults.AttributeLength(element, "value", min);
        var ratio = Math.Clamp((value - min) / MathF.Max(0.0001f, max - min), 0, 1);
        var radius = constants.AddRadius(CornerRadius.All(MathF.Max(1, rect.Height * 0.5f)));
        instructions.AddDrawRoundedRect(rect, 0xFFEFF2F5, checked((ushort)radius));

        if (ratio > 0)
        {
            instructions.AddDrawRoundedRect(
                rect.WithSize(MathF.Max(rect.Height, rect.Width * ratio), rect.Height),
                0xFF0969DA,
                checked((ushort)radius));
        }
    }

    // ------------------------------------------------------------------ input

    /// <summary>
    /// Subscribes every keyboard and mouse reported by the input context to the
    /// window's routing handlers.
    /// </summary>
    /// <remarks>
    /// Called once from <see cref="OnLoad"/>. Handlers are anonymous closures that
    /// forward to the instance methods; they are never unsubscribed because the
    /// whole input context is disposed on close.
    /// </remarks>
    private void ConfigureInput()
    {
        if (_input is null)
        {
            return;
        }

        foreach (var keyboard in _input.Keyboards)
        {
            keyboard.KeyDown += (_, key, _) => OnKeyDown(keyboard, key);
            keyboard.KeyUp += (_, key, _) => OnKeyUp(keyboard, key);
            keyboard.KeyChar += (_, character) => OnKeyChar(character);
        }

        foreach (var mouse in _input.Mice)
        {
            mouse.MouseMove += (_, position) => OnMouseMove(position.X, position.Y);
            mouse.MouseDown += (_, button) => OnMouseDown(button);
            mouse.MouseUp += (_, button) => OnMouseUp(button);
            mouse.Scroll += (_, wheel) => OnScroll(wheel.Y, wheel.X);
        }
    }

    /// <summary>
    /// Routes a pointer move: drags win first, then pointer capture, then an open
    /// dropdown, and finally hit testing, cursor and hover chain updates.
    /// </summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <remarks>
    /// <para>
    /// The last position is cached for click handling and for wheel routing. An
    /// active selection drag or scrollbar drag consumes the move entirely; a
    /// captured pointer target receives coordinates relative to its own painted
    /// border box.
    /// </para>
    /// <para>
    /// While a dropdown is open, hovering a row suppresses page hover so the row
    /// highlight is not competed with by <c>:hover</c> styles underneath.
    /// </para>
    /// <para>
    /// In inspect mode the hit result is published to
    /// <see cref="DevToolsState.Hovered"/> but only for app nodes, never for the
    /// inspector's own chrome.
    /// </para>
    /// </remarks>
    private void OnMouseMove(float x, float y)
    {
        // Android reports pointer coordinates in device pixels while layout uses
        // CSS pixels. DpiScale is only set by hosts in that situation; desktop
        // backends already deliver window-space coordinates.
        if (_dpiScale > 0)
        {
            x /= _dpiScale;
            y /= _dpiScale;
        }

        _mouseX = x;
        _mouseY = y;
        _devTools.PointerX = x;
        _devTools.PointerY = y;
        InputState.SetPointer(x, y);
        _pendingMouseX = x;
        _pendingMouseY = y;
        _mouseMovePending = true;
    }

    /// <summary>
    /// Processes the latest coalesced pointer move once per frame. Hit testing is
    /// two tree walks, so running it for every raw mouse event made high-polling
    /// mice disproportionately expensive.
    /// </summary>
    private void ProcessPendingMouseMove()
    {
        if (!_mouseMovePending)
        {
            return;
        }

        _mouseMovePending = false;
        var x = _pendingMouseX;
        var y = _pendingMouseY;

        if (_webViewHost is not null
            && TryGetWebViewAt(x, y, out var webView, out var webX, out var webY))
        {
            var dpi = GetViewDpi();
            _webViewHost.SendMouseMove(
                webView,
                (int)MathF.Round(webX * dpi),
                (int)MathF.Round(webY * dpi),
                GetWebViewModifiers(),
                leave: false);
            return;
        }

        UpdateLongPressMove(x, y);

        if (_touchPanPending || _touchPanning)
        {
            UpdateTouchPan(x, y);
            return;
        }

        if (_dragActive)
        {
            if (!IsLeftMouseButtonDown())
            {
                EndDrag(cancel: true);
                return;
            }

            UpdateDrag(x, y);
            return;
        }

        if (_dragPending)
        {
            if (!IsLeftMouseButtonDown())
            {
                ClearDragState();
            }
            else if (MathF.Abs(x - _dragStartX) >= 4 || MathF.Abs(y - _dragStartY) >= 4)
            {
                BeginDrag(x, y);

                if (_dragActive)
                {
                    UpdateDrag(x, y);
                    return;
                }
            }
        }

        if (_rangeDragElement is not null)
        {
            if (!IsLeftMouseButtonDown())
            {
                _rangeDragElement = null;
                _pressed = null;
                SetActive(null);
                _needsPaint = true;
                return;
            }

            if (IsLiveNode(_rangeDragElement))
            {
                SetRangeFromPoint(_rangeDragElement, x);
            }
            else
            {
                _rangeDragElement = null;
            }

            return;
        }

        if (_resizeTarget is not null)
        {
            if (!IsLeftMouseButtonDown())
            {
                EndTextareaResize();
                return;
            }

            if (IsLiveNode(_resizeTarget))
            {
                UpdateTextareaResize(x, y);
            }
            else
            {
                _resizeTarget = null;
            }

            return;
        }

        if (_windowDragging)
        {
            UpdateWindowDrag();
            return;
        }

        if (_windowResizing)
        {
            // A release can be missed when the pointer leaves the client area
            // during a fast drag; polling the button ends the interaction.
            if (!IsLeftMouseButtonDown())
            {
                EndFramelessResize();
                return;
            }

            UpdateFramelessResize();
            return;
        }

        if (_selectionDragging)
        {
            UpdateSelectionDrag(x, y);
            return;
        }

        if (_scrollDrag is not null)
        {
            UpdateScrollbarDrag(x, y);
            return;
        }

        if (_mediaSeekElement is not null)
        {
            UpdateMediaSeekDrag(x);
            return;
        }

        if (_pointerTarget is not null)
        {
            UpdateCursor(_pointerTarget);
            InvokePointer(_pointerTarget, "pointermove", x, y);

            // The handler may have changed the cursor for the gesture (for
            // example to a grabbing hand); apply it in the same frame.
            UpdateCursor(_pointerTarget);
            return;
        }

        if (_openSelect is not null)
        {
            var overOption = TryHitSelectOption(_openSelect, x, y, out var optionIndex);
            _openSelectHover = overOption ? optionIndex : -1;

            if (overOption)
            {
                SetHovered(null);
                return;
            }
        }

        var element = HitTest(x, y);
        UpdateCursor(element);
        if (_devTools.InspectMode)
        {
            _devTools.Hovered = element is not null && !IsInDevToolsTree(element)
                ? element
                : null;
        }

        SetHovered(element);

        // Hover does not capture the pointer, so no pointermove is dispatched.
        // A component that draws a pointer preview (a brush ring, a ruler
        // marker) still needs the display list refreshed while the pointer
        // moves over it.
        if (FindPointerTarget(element, "pointermove") is not null)
        {
            _needsPaint = true;
        }
    }

    /// <summary>
    /// Scrolls a captured pointer's nearest scroll container while a left-button
    /// drag is held near its vertical edges. Re-dispatching pointermove after the
    /// scroll keeps drag-selection geometry in sync even when the pointer pauses.
    /// </summary>
    private void UpdatePointerAutoScroll()
    {
        if (_pointerTarget is null || !IsLeftMouseButtonDown())
        {
            return;
        }

        var layout = LayoutFor(_pointerTarget);

        if (layout is null)
        {
            return;
        }

        for (var node = (IgniteSupportedDomNode?)_pointerTarget; node is not null; node = node.Parent)
        {
            if (node is not ElementNode element || !layout.TryGetBox(element, out var box)
                || box.ScrollHeight <= box.ClientHeight + 0.5f)
            {
                continue;
            }

            var bounds = PaintedBorderBox(box);
            const float edge = 28;
            var delta = _mouseY < bounds.Y + edge
                ? -4
                : _mouseY > bounds.Bottom - edge ? 4 : 0;

            if (delta == 0)
            {
                return;
            }

            var (_, appliedY) = ScrollBy(box, 0, delta);

            if (appliedY != 0)
            {
                Invoke(HitTest(_mouseX, _mouseY), "scroll", 0, appliedY);
                InvokePointer(_pointerTarget, "pointermove", _mouseX, _mouseY);
            }

            return;
        }
    }

    /// <summary>
    /// Starts a touch-pan candidate when a press lands on plain scrollable
    /// content.
    /// </summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <returns>
    /// <see langword="true"/> when the press was captured and must not run the
    /// normal press path.
    /// </returns>
    /// <remarks>
    /// <para>
    /// This is the Android/finger equivalent of a browser touch pan. The press is
    /// held until the pointer either crosses <see cref="TouchPanThreshold"/> and
    /// becomes a scroll, or is released and replayed as a tap.
    /// </para>
    /// <para>
    /// Interactive content keeps its existing behaviour: scrollbars, range and
    /// text inputs, buttons, links, media controls and any element with a
    /// <c>pointerdown</c> handler are excluded. That lets a component such as a
    /// timeline capture implement its own drag without the host stealing it.
    /// </para>
    /// </remarks>
    private bool TryBeginTouchPan(float x, float y)
    {
        if (!_settings.EnableTouchScrolling)
        {
            return false;
        }

        // An open dropdown should close through the normal press path.
        if (_openSelect is not null)
        {
            return false;
        }

        var element = HitTest(x, y);

        if (element is null || FindPointerTarget(element, "pointerdown") is not null)
        {
            return false;
        }

        for (IgniteSupportedDomNode? node = element; node is not null; node = node.Parent)
        {
            if (node is not ElementNode current)
            {
                continue;
            }

            if (current.Tag is "input" or "textarea" or "select" or "button" or "a"
                or "audio" or "video")
            {
                return false;
            }
        }

        // A press on the bar itself is a scrollbar drag, not a content pan.
        if (FindScrollbarAt(x, y) is not null)
        {
            return false;
        }

        var scroll = FindScrollContainer(HitTestBox(x, y), 1, 1);

        if (scroll is null
            || (scroll.ScrollHeight <= scroll.ClientHeight + 0.5f
                && scroll.ScrollWidth <= scroll.ClientWidth + 0.5f))
        {
            return false;
        }

        _touchPanPending = true;
        _touchPanning = false;
        _touchPanStartTarget = element;
        _touchPanStartX = _touchPanLastX = x;
        _touchPanStartY = _touchPanLastY = y;
        _pressed = null;
        SetActive(null);
        return true;
    }

    /// <summary>
    /// Advances a touch gesture: waits for the slop threshold, then scrolls the
    /// captured container one-to-one with the finger.
    /// </summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <remarks>
    /// The first movement past the threshold chooses a scroll axis. On a
    /// container that can scroll both ways the dominant finger direction wins,
    /// so a diagonal swipe does not jitter between the two. Subsequent movement
    /// is applied as a delta, negated because dragging content down moves the
    /// scroll offset down.
    /// </remarks>
    private void UpdateTouchPan(float x, float y)
    {
        if (!_touchPanning)
        {
            if (MathF.Abs(x - _touchPanStartX) < TouchPanThreshold
                && MathF.Abs(y - _touchPanStartY) < TouchPanThreshold)
            {
                return;
            }

            // A real swipe wins over a pending long press.
            CancelLongPress();

            // Choose the axis first, then the nearest container that can actually
            // scroll along it. This lets a vertical page scroll when the finger
            // starts inside a nested horizontal scroller.
            _touchPanVertical = MathF.Abs(y - _touchPanStartY) >= MathF.Abs(x - _touchPanStartX);
            var start = FindScrollContainer(
                HitTestBox(_touchPanStartX, _touchPanStartY),
                _touchPanVertical ? 1 : 0,
                _touchPanVertical ? 0 : 1);

            if (start is null || !CanScrollAlong(start, _touchPanVertical))
            {
                ResetTouchPan();
                return;
            }

            _touchPanNode = start.Node;
            _touchPanning = true;
            _touchPanLastX = _touchPanStartX;
            _touchPanLastY = _touchPanStartY;
            CloseSelectMenu();
            _pressed = null;
            _pointerTarget = null;
            _selectionDragging = false;
            _selectionDragged = false;
            _rangeDragElement = null;
            _scrollDrag = null;
            _mediaSeekElement = null;
            _dragPending = false;

            if (_dragActive)
            {
                EndDrag(cancel: true);
            }

            SetActive(null);
        }

        if (_touchPanNode is null
            || LayoutForNode(_touchPanNode)?.TryGetBox(_touchPanNode, out var scroll) != true)
        {
            ResetTouchPan();
            return;
        }

        var dx = x - _touchPanLastX;
        var dy = y - _touchPanLastY;
        _touchPanLastX = x;
        _touchPanLastY = y;

        if (_touchPanVertical)
        {
            dx = 0;
        }
        else
        {
            dy = 0;
        }

        if (dx == 0 && dy == 0)
        {
            return;
        }

        // Immediate scrolling keeps the content under the finger while dragging;
        // scroll-behavior only applies to wheel and programmatic scrolls.
        var (appliedX, appliedY) = ScrollBy(scroll, -dx, -dy, immediate: true);

        if (appliedX != 0 || appliedY != 0)
        {
            Invoke(HitTest(x, y), "scroll", appliedX, appliedY);
        }
    }

    /// <summary>Returns whether a box actually overflows on one axis.</summary>
    /// <param name="box">The candidate scroll container.</param>
    /// <param name="vertical">Whether to test the vertical axis.</param>
    /// <returns><see langword="true"/> when there is scrollable content on the axis.</returns>
    private static bool CanScrollAlong(LayoutBox box, bool vertical) => vertical
        ? box.ScrollHeight > box.ClientHeight + 0.5f
        : box.ScrollWidth > box.ClientWidth + 0.5f;

    /// <summary>Clears every field owned by a touch-pan gesture.</summary>
    private void ResetTouchPan()
    {
        _touchPanPending = false;
        _touchPanning = false;
        _touchPanNode = null;
        _touchPanStartTarget = null;
        _touchPanVertical = false;
    }

    /// <summary>
    /// Starts tracking a touch press that may become a context menu.
    /// </summary>
    /// <remarks>
    /// Long press is a mobile behaviour: Android has no right mouse button. Only
    /// presses that can reach an <c>OnContextMenu</c> handler are tracked, so an
    /// ordinary tap keeps its normal click behaviour.
    /// </remarks>
    private void BeginLongPress()
    {
        CancelLongPress();
        _longPressFired = false;

        if (!Host.IsMobile)
        {
            return;
        }

        var hit = HitTest(_mouseX, _mouseY);

        if (hit is null
            || FindContextMenuTarget(hit, out var contextHandler) is null
            || contextHandler is null)
        {
            return;
        }

        _longPressPending = true;
        _longPressStartTicks = Stopwatch.GetTimestamp();
        _longPressX = _mouseX;
        _longPressY = _mouseY;
        _longPressHit = hit;
    }

    /// <summary>Drops a pending long-press candidate without firing it.</summary>
    private void CancelLongPress()
    {
        _longPressPending = false;
        _longPressHit = null;
    }

    /// <summary>Cancels a pending long press once the finger drifts too far.</summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    private void UpdateLongPressMove(float x, float y)
    {
        if (!_longPressPending)
        {
            return;
        }

        if (MathF.Abs(x - _longPressX) > LongPressMoveTolerance
            || MathF.Abs(y - _longPressY) > LongPressMoveTolerance)
        {
            CancelLongPress();
        }
    }

    /// <summary>
    /// Fires a pending long press as a context-menu event.
    /// </summary>
    /// <remarks>
    /// Called once per frame. The press must still be down and the hit element
    /// must still be mounted; a drag or pan cancels the candidate first. Once it
    /// fires, <see cref="_longPressFired"/> suppresses the click that would
    /// otherwise run on release.
    /// </remarks>
    private void UpdateLongPress()
    {
        if (!_longPressPending)
        {
            return;
        }

        if (!IsLeftMouseButtonDown() || _dragActive || _touchPanning)
        {
            CancelLongPress();
            return;
        }

        if (Stopwatch.GetElapsedTime(_longPressStartTicks).TotalMilliseconds < LongPressMilliseconds)
        {
            return;
        }

        var hit = _longPressHit;
        CancelLongPress();
        ResetTouchPan();

        if (hit is null || !IsLiveNode(hit))
        {
            return;
        }

        var currentTarget = FindContextMenuTarget(hit, out var handler);

        if (currentTarget is null || handler is null)
        {
            return;
        }

        _longPressFired = true;
        ClearDragState();
        InvokeContextMenu(currentTarget, hit, handler, _mouseX, _mouseY);
    }

    /// <summary>
    /// Routes a pointer press, from inspect-mode picking and pointer capture down
    /// to focus, text selection, dropdowns and control activation.
    /// </summary>
    /// <param name="button">
    /// The pressed button. Only the left button has browser-like semantics; other
    /// buttons run the same path because the engine exposes no context menu.
    /// </param>
    /// <remarks>
    /// <para>Precedence, highest first:</para>
    /// <list type="number">
    /// <item><description>
    /// Inspect mode consumes app hits so picking never activates the app.
    /// </description></item>
    /// <item><description>
    /// A <c>pointerdown</c> handler on the hit element or an ancestor captures the
    /// pointer; the element becomes active and no other press work runs.
    /// </description></item>
    /// <item><description>
    /// A scrollbar track or thumb starts a scroll interaction.
    /// </description></item>
    /// <item><description>
    /// An open dropdown either commits a row or closes; pressing the control itself
    /// re-focuses it without reopening.
    /// </description></item>
    /// <item><description>
    /// A text control focuses, places the caret, starts a selection drag and counts
    /// multi-clicks (2 selects a word, 3 or more selects everything).
    /// </description></item>
    /// <item><description>
    /// A selectable text run starts a text selection with the same click counting.
    /// </description></item>
    /// <item><description>
    /// Anything else focuses the target, opens a <c>select</c> and dispatches
    /// <c>mousedown</c>.
    /// </description></item>
    /// </list>
    /// <para>
    /// Shift suppresses the initial selection clear, so a click extends the existing
    /// selection instead of replacing it.
    /// </para>
    /// </remarks>
    private void OnMouseDown(MouseButton button)
    {
        InputState.Update(_input);
        InputState.SetButton(button, true);
        PressPointer(button, allowTouchPan: true);
    }

    /// <summary>
    /// Implements a pointer press, optionally taking ownership of a drag as a
    /// touch pan.
    /// </summary>
    /// <param name="button">The pressed button.</param>
    /// <param name="allowTouchPan">
    /// Whether this press may become a touch pan. A replay of a tap after a
    /// touch release passes <see langword="false"/> so it cannot be captured
    /// twice.
    /// </param>
    private void PressPointer(MouseButton button, bool allowTouchPan)
    {
        if (button == MouseButton.Left)
        {
            // A new press always starts a new gesture; never let a missed
            // release leave a stale pan intercepting pointer moves.
            ResetTouchPan();
        }

        _devTools.PointerX = _mouseX;
        _devTools.PointerY = _mouseY;
        InputState.SetPointer(_mouseX, _mouseY);

        // A webview owns its pointer and keyboard interaction. Forward the press
        // and stop before Donkeh's own gesture, selection and focus handling.
        if (_webViewHost is not null
            && TryGetWebViewAt(_mouseX, _mouseY, out var webView, out var webX, out var webY))
        {
            var dpi = GetViewDpi();
            _webViewHost.SendMouseClick(
                webView,
                (int)MathF.Round(webX * dpi),
                (int)MathF.Round(webY * dpi),
                GetWebViewModifiers(),
                button,
                up: false,
                clickCount: 1);
            Focus(webView, focusVisible: false);
            SetActive(webView);
            _webViewPressed = webView;
            _pressed = null;
            _pointerTarget = null;
            return;
        }

        // The middle button is an application gesture (typically panning), not a
        // press. Capture the pointer so moves keep arriving, but do not dispatch
        // pointerdown: that would start painting, a text selection or a drag
        // under the pointer.
        if (button == MouseButton.Middle)
        {
            _pointerTarget = FindPointerTarget(HitTest(_mouseX, _mouseY), "pointermove");
            _pressed = null;
            return;
        }

        // Resize handles sit above the page, so the outer few pixels remain
        // reachable even when a drag region or an inspector pick target covers
        // the whole client area.
        if (button == MouseButton.Left && TryBeginFramelessResize())
        {
            return;
        }

        if (_devTools.InspectMode)
        {
            var inspectHit = HitTest(_mouseX, _mouseY);

            if (inspectHit is not null && !IsInDevToolsTree(inspectHit))
            {
                _inspectPressed = true;
                return;
            }
        }

        if (button == MouseButton.Left && TryBeginWindowDrag(HitTest(_mouseX, _mouseY)))
        {
            return;
        }

        // The resize grip sits in the corner where a scrollbar may also be
        // present, so claim it before scrollbar hit testing.
        if (button == MouseButton.Left
            && HitTest(_mouseX, _mouseY) is { } resizeHit
            && TryBeginTextareaResize(resizeHit))
        {
            _pressed = resizeHit;
            SetActive(resizeHit);
            Invoke(resizeHit, "mousedown");
            return;
        }

        // A finger drag over plain scrollable content becomes a pan. Content
        // that owns the gesture (pointerdown handlers, controls, media and
        // scrollbars) keeps the normal press path.
        if (button == MouseButton.Left)
        {
            BeginLongPress();
        }

        if (button == MouseButton.Left && allowTouchPan && TryBeginTouchPan(_mouseX, _mouseY))
        {
            return;
        }

        if (button == MouseButton.Right)
        {
            CancelLongPress();
            var hit = HitTest(_mouseX, _mouseY);
            var contextTarget = FindContextMenuTarget(hit, out var contextHandler);

            if (contextTarget is not null && contextHandler is not null && hit is not null)
            {
                InvokeContextMenu(contextTarget, hit, contextHandler, _mouseX, _mouseY);
            }

            return;
        }

        if (button == MouseButton.Left)
        {
            if (_dragActive)
            {
                EndDrag(cancel: true);
            }

            var dragSource = FindDraggable(HitTest(_mouseX, _mouseY));

            if (dragSource is not null)
            {
                _dragSource = dragSource;
                _dragData = new DataTransfer();
                _dragStartX = _mouseX;
                _dragStartY = _mouseY;
                _dragPending = true;
                _dragActive = false;
                _dragOver = null;
            }
            else
            {
                ClearDragState();
            }
        }

        if (!IsShiftPressed())
        {
            ClearSelection();
        }

        var pointerTarget = FindPointerTarget(HitTest(_mouseX, _mouseY), "pointerdown");

        if (pointerTarget is not null)
        {
            _pointerTarget = pointerTarget;
            _pressed = null;
            SetActive(pointerTarget);
            InvokePointer(pointerTarget, "pointerdown", _mouseX, _mouseY);
            return;
        }

        if (TryBeginScrollbarInteraction(_mouseX, _mouseY))
        {
            return;
        }

        var element = HitTest(_mouseX, _mouseY);
        _pressX = _mouseX;
        _pressY = _mouseY;

        if (element is not null
            && (element.Tag == "audio" || element.Tag == "video")
            && TryHandleMediaPointer(element, _mouseX, _mouseY))
        {
            _pressed = element;
            SetActive(element);
            return;
        }

        if (_openSelect is not null)
        {
            if (TryHitSelectOption(_openSelect, _mouseX, _mouseY, out var optionIndex))
            {
                SelectOption(_openSelect, optionIndex);
                CloseSelectMenu();
                _pressed = null;
                SetActive(null);
                return;
            }

            var closed = _openSelect;
            CloseSelectMenu();

            // Clicking the open control itself closes the menu; clicking
            // anything else continues through the normal press handling.
            if (ReferenceEquals(element, closed))
            {
                _pressed = element;
                SetActive(element);
                Focus(element, focusVisible: false);
                Invoke(element, "mousedown");
                return;
            }
        }

        _pressed = element;
        SetActive(element);

        var shift = IsShiftPressed();

        if (element is not null && TryBeginTextareaResize(element))
        {
            Invoke(element, "mousedown");
            return;
        }

        if (element is not null && IsRangeInput(element))
        {
            Focus(element, focusVisible: false);
            _rangeDragElement = element;
            SetRangeFromPoint(element, _mouseX);
            Invoke(element, "mousedown");
            return;
        }

        if (element is not null && IsTextControl(element))
        {
            Focus(element, focusVisible: false, preserveSelection: shift);
            PlaceCaretFromPoint(element, _mouseX);

            var anchor = shift && HasControlSelection
                ? _selection!.AnchorOffset
                : _caretIndex;
            SetControlSelection(anchor, _caretIndex);
            BeginSelectionDrag();

            var clicks = RegisterClick(element, _mouseX, _mouseY);

            if (clicks == 2)
            {
                SelectWordInControl(_caretIndex);
            }
            else if (clicks >= 3)
            {
                SelectAllInControl();
            }

            Invoke(element, "mousedown");
            return;
        }

        if (element is not null
            && TryHitText(_mouseX, _mouseY, IsInDevToolsTree(element), out var run, out var offset))
        {
            var previous = _selection;
            Focus(element, focusVisible: false, preserveSelection: shift);

            if (shift
                && previous is { IsControl: false } preserved
                && preserved.IsDevTools == run.IsDevTools)
            {
                _selection = preserved;
                SetTextSelectionFocus(run, offset);
            }
            else
            {
                StartTextSelection(run, offset);
            }

            BeginSelectionDrag();

            var clicks = RegisterClick(element, _mouseX, _mouseY);

            if (clicks == 2)
            {
                SelectWord(run, offset);
            }
            else if (clicks >= 3)
            {
                SelectAllInRun(run);
            }

            Invoke(element, "mousedown");
            return;
        }

        if (!shift)
        {
            ClearSelection();
        }

        if (element is not null)
        {
            Focus(element, focusVisible: false);
        }

        if (element is { Tag: "select" })
        {
            OpenSelectMenu(element);
        }

        Invoke(element, "mousedown");
    }

    /// <summary>
    /// Routes a pointer release: completes inspect picks, selection drags, pointer
    /// capture and scrollbar drags, then synthesizes <c>mouseup</c> and <c>click</c>.
    /// </summary>
    /// <param name="button">The released button; all buttons share one path.</param>
    /// <remarks>
    /// <para>
    /// A pick is committed when the release lands on an app node, not on the
    /// inspector's own chrome; a drag that actually moved ends the selection and
    /// suppresses the click, which prevents selecting text from also activating
    /// the element under the pointer.
    /// </para>
    /// <para>
    /// A click is synthesized only when press and release hit the same element and
    /// that element is not disabled. It runs control activation first (checkbox,
    /// radio), then dispatches <c>click</c>, and finally focuses text controls so a
    /// click always leaves the caret in the field.
    /// </para>
    /// <para>
    /// <c>mouseup</c> is dispatched to the pressed element even when the pointer
    /// moved away, mirroring browsers; the click is not.
    /// </para>
    /// </remarks>
    private void OnMouseUp(MouseButton button)
    {
        InputState.SetButton(button, false);
        _devTools.PointerX = _mouseX;
        _devTools.PointerY = _mouseY;
        InputState.SetPointer(_mouseX, _mouseY);

        if (_webViewHost is not null && _webViewPressed is not null)
        {
            var pressed = _webViewPressed;
            _webViewPressed = null;

            var dpi = GetViewDpi();
            TryGetWebViewAt(_mouseX, _mouseY, out var ignored, out var webX, out var webY);
            _webViewHost.SendMouseClick(
                pressed,
                (int)MathF.Round(webX * dpi),
                (int)MathF.Round(webY * dpi),
                GetWebViewModifiers(),
                button,
                up: true,
                clickCount: 1);

            if (button == MouseButton.Left)
            {
                SetActive(null);
            }

            return;
        }

        if (button is MouseButton.Right or MouseButton.Middle)
        {
            if (button == MouseButton.Middle)
            {
                _pointerTarget = null;
                SetActive(null);
                InputState.CursorOverride = null;
                UpdateCursor(HitTest(_mouseX, _mouseY));
            }

            return;
        }

        if (_resizeTarget is not null)
        {
            EndTextareaResize();
            return;
        }

        var longPressed = _longPressFired;
        _longPressFired = false;
        CancelLongPress();

        // A fast flick can move and lift between two frames. Apply the last
        // coalesced move before deciding whether the gesture was a pan or a tap.
        if ((_touchPanPending || _touchPanning) && _mouseMovePending)
        {
            _mouseMovePending = false;
            UpdateTouchPan(_mouseX, _mouseY);
        }

        if (_touchPanPending || _touchPanning)
        {
            var panned = _touchPanning;
            var startTarget = _touchPanStartTarget;
            ResetTouchPan();

            if (panned)
            {
                SetActive(null);
                return;
            }

            // The finger never crossed the pan threshold. Replay the press now so
            // the normal release path can dispatch the click exactly once. If the
            // release landed on a different element, treat it as a cancelled tap.
            if (!ReferenceEquals(HitTest(_mouseX, _mouseY), startTarget))
            {
                return;
            }

            PressPointer(MouseButton.Left, allowTouchPan: false);
        }

        if (_dragActive)
        {
            EndDrag(cancel: false);
            return;
        }

        if (_dragPending)
        {
            ClearDragState();
        }

        if (_windowResizing)
        {
            EndFramelessResize();
            return;
        }

        if (_windowDragging)
        {
            _windowDragging = false;
            return;
        }

        if (_inspectPressed)
        {
            _inspectPressed = false;
            var inspectHit = HitTest(_mouseX, _mouseY);

            if (inspectHit is not null && !IsInDevToolsTree(inspectHit))
            {
                SelectInspectElement(inspectHit);
            }

            return;
        }

        if (_mediaSeekElement is not null)
        {
            _mediaSeekElement = null;
            _pressed = null;
            SetActive(null);
            _needsPaint = true;
            return;
        }

        if (_rangeDragElement is not null)
        {
            var range = _rangeDragElement;
            _rangeDragElement = null;
            _pressed = null;
            SetActive(null);
            Invoke(range, "change", GetAttribute(range, "value") ?? string.Empty);
            _needsPaint = true;
            return;
        }

        if (_selectionDragging)
        {
            _selectionDragging = false;

            if (_selectionDragged)
            {
                _selectionDragged = false;

                if (_pressed is not null)
                {
                    SetActive(null);
                    Invoke(_pressed, "mouseup");
                    _pressed = null;
                }

                return;
            }
        }

        if (_pointerTarget is not null)
        {
            InvokePointer(_pointerTarget, "pointerup", _mouseX, _mouseY);
            _pointerTarget = null;
            SetActive(null);
            return;
        }

        if (_scrollDrag is not null)
        {
            _scrollDrag = null;
            _pressed = null;
            SetActive(null);
            return;
        }

        var element = HitTest(_mouseX, _mouseY);

        SetActive(null);
        Invoke(_pressed, "mouseup");

        // Focus and :focus/:active styles can relayout between press and
        // release, which moves a button under the pointer. As long as the
        // pointer did not actually drag, the press target remains the click
        // target, matching what the user sees and expects.
        var nearPress = _pressed is not null
            && MathF.Abs(_mouseX - _pressX) < 4
            && MathF.Abs(_mouseY - _pressY) < 4;

        if (!longPressed
            && (ReferenceEquals(element, _pressed) || nearPress)
            && _pressed is not null
            && !_pressed.TryGetAttribute("disabled", out var ignoredDisabled))
        {
            if (_pressed.Tag == "input")
            {
                ToggleInput(_pressed);
            }

            Invoke(_pressed, "click");

            if (_pressed.Tag == "input" && GetAttribute(_pressed, "type") is "color" or "file")
            {
                if (GetAttribute(_pressed, "type") == "color")
                {
                    PickColor(_pressed);
                }
                else
                {
                    PickFile(_pressed);
                }
            }

            if (_pressed.Tag is "input" or "textarea" or "select")
            {
                Focus(_pressed);
            }
        }

        _pressed = null;
        _selectionDragged = false;
    }

    /// <summary>
    /// Activates an <c>input</c> on click: toggles checkboxes, and selects radios
    /// while clearing same-named siblings.
    /// </summary>
    /// <param name="element">The input element that was clicked.</param>
    /// <remarks>
    /// <para>
    /// Checkbox state is mirrored into both the DOM attribute and the node's
    /// <c>IsChecked</c> flag so CSS selectors and layout agree. Radio grouping is by
    /// parent and <c>name</c> attribute only, matching the simplest browser rule;
    /// a radio without a name still clears nothing.
    /// </para>
    /// <para>
    /// Both paths dispatch <c>change</c> with no value and request a relayout. Other
    /// input types are ignored.
    /// </para>
    /// </remarks>
    private void ToggleInput(ElementNode element)
    {
        if (element.TryGetAttribute("disabled", out var ignoredDisabled))
        {
            return;
        }

        var type = GetAttribute(element, "type");

        if (type == "checkbox")
        {
            var checkedState = !element.IsChecked
                && !element.TryGetAttribute(CheckedAttribute, out var ignoredChecked);
            element.IsChecked = checkedState;

            if (checkedState)
            {
                element.SetAttribute(CheckedAttribute, InternTable.Intern(string.Empty));
            }
            else
            {
                element.RemoveAttribute(CheckedAttribute);
            }

            Invoke(element, "change");
            _needsLayout = true;
        }
        else if (type == "radio")
        {
            var parent = element.Parent as ElementNode;

            if (parent is not null)
            {
                var siblings = parent.Children;

                for (var i = 0; i < siblings.Length; i++)
                {
                    if (siblings[i] is ElementNode sibling
                        && sibling.Tag == "input"
                        && GetAttribute(sibling, "type") == "radio"
                        && GetAttribute(sibling, "name") is { } name
                        && name == GetAttribute(element, "name"))
                    {
                        sibling.IsChecked = false;
                        sibling.RemoveAttribute(CheckedAttribute);
                    }
                }
            }

            element.IsChecked = true;
            element.SetAttribute(CheckedAttribute, InternTable.Intern(string.Empty));
            Invoke(element, "change");
            _needsLayout = true;
        }
    }

    /// <summary>
    /// Opens the native colour chooser for an <c>input[type=color]</c> and
    /// commits the selected value.
    /// </summary>
    /// <param name="element">The colour input that was clicked.</param>
    /// <remarks>
    /// The value is stored as a lower-case <c>#rrggbb</c> attribute, matching the
    /// DOM representation Chrome exposes. <c>input</c> and <c>change</c> are
    /// dispatched so an app can observe the edit like any other form control.
    /// </remarks>
    private void PickColor(ElementNode element)
    {
        if (element.TryGetAttribute("disabled", out var ignoredDisabled))
        {
            return;
        }

        var initial = ColorDialog.ToColorRef(GetAttribute(element, "value"));
        var hwnd = NativeWindow?.Native?.Win32?.Hwnd ?? IntPtr.Zero;

        if (!ColorDialog.TryPick(hwnd, initial, _colorDialogCustomColors, out var selected))
        {
            return;
        }

        var hex = ColorDialog.Apply(element, selected);
        _needsLayout = true;
        Invoke(element, "input", hex);
        Invoke(element, "change", hex);
    }

    /// <summary>Returns whether a point is inside a textarea's resize grip.</summary>
    private bool IsOverTextareaResizeHandle(ElementNode element, float x, float y)
    {
        if (element.Tag != "textarea")
        {
            return false;
        }

        var layout = LayoutFor(element);

        if (layout is null || !layout.TryGetBox(element, out var box))
        {
            return false;
        }

        var rect = PaintedBorderBox(box);

        if (rect.Width < 24 || rect.Height < 24)
        {
            return false;
        }

        return x >= rect.Right - 16 && y >= rect.Bottom - 16;
    }

    /// <summary>Starts a resize gesture when the press lands on a textarea grip.</summary>
    private bool TryBeginTextareaResize(ElementNode element)
    {
        if (!IsOverTextareaResizeHandle(element, _mouseX, _mouseY))
        {
            return false;
        }

        var layout = LayoutFor(element);

        if (layout is null || !layout.TryGetBox(element, out var box))
        {
            return false;
        }

        var style = GetAttribute(element, "style");
        _resizeStylePrefix = string.IsNullOrWhiteSpace(style)
            ? string.Empty
            : style.TrimEnd().TrimEnd(';') + ";";
        _resizeBorderBox = box.Style.BoxSizing == BoxSizing.BorderBox;
        _resizeEdgeWidth = box.Padding.Horizontal + box.Border.Horizontal;
        _resizeEdgeHeight = box.Padding.Vertical + box.Border.Vertical;
        _resizeStartX = _mouseX;
        _resizeStartY = _mouseY;
        _resizeStartWidth = box.BorderBox.Width;
        _resizeStartHeight = box.BorderBox.Height;
        _resizeTarget = element;
        return true;
    }

    /// <summary>Applies the current pointer delta to the resized textarea.</summary>
    private void UpdateTextareaResize(float x, float y)
    {
        if (_resizeTarget is null)
        {
            return;
        }

        var width = MathF.Max(32, _resizeStartWidth + (x - _resizeStartX));
        var height = MathF.Max(24, _resizeStartHeight + (y - _resizeStartY));
        var cssWidth = _resizeBorderBox ? width : width - _resizeEdgeWidth;
        var cssHeight = _resizeBorderBox ? height : height - _resizeEdgeHeight;
        cssWidth = MathF.Max(1, cssWidth);
        cssHeight = MathF.Max(1, cssHeight);

        _resizeTarget.SetAttribute(
            "style",
            $"{_resizeStylePrefix}width:{cssWidth:0.##}px;height:{cssHeight:0.##}px;");
        _needsLayout = true;
    }

    /// <summary>Ends a textarea resize gesture.</summary>
    private void EndTextareaResize()
    {
        _resizeTarget = null;
        _pressed = null;
        SetActive(null);
        _needsLayout = true;
    }

    /// <summary>
    /// Opens the native file chooser for an <c>input[type=file]</c> and commits
    /// the selected path.
    /// </summary>
    /// <param name="element">The file input that was clicked.</param>
    /// <remarks>
    /// The full path is stored in <c>value</c> so the app can read it, while the
    /// control displays only the file name like a browser does. <c>input</c> and
    /// <c>change</c> are dispatched after selection.
    /// </remarks>
    private void PickFile(ElementNode element)
    {
        if (element.TryGetAttribute("disabled", out var ignoredDisabled))
        {
            return;
        }

        var hwnd = NativeWindow?.Native?.Win32?.Hwnd ?? IntPtr.Zero;

        if (!FileDialog.TryPickFile(hwnd, out var path))
        {
            return;
        }

        var fileName = FileDialog.Apply(element, path);
        _needsLayout = true;
        Invoke(element, "input", fileName);
        Invoke(element, "change", fileName);
    }

    /// <summary>
    /// Routes wheel input to the nearest scrollable ancestor of the pointer.
    /// </summary>
    /// <param name="vertical">
    /// Vertical wheel delta in notches, positive away from the user.
    /// </param>
    /// <param name="horizontal">Horizontal wheel delta in notches.</param>
    /// <remarks>
    /// <para>
    /// An open dropdown is closed first so a wheel cannot leave a stale menu
    /// floating. Each axis is only applied when the chosen container actually
    /// overflows on that axis, which lets a nested horizontal scroller pass vertical
    /// input through to its parent.
    /// </para>
    /// <para>
    /// One notch is 48 CSS px, negated so scrolling down moves content up, and the
    /// result is clamped to the scrollable range to keep the opposite direction
    /// responsive.
    /// </para>
    /// <para>
    /// After the offset changes, a <c>scroll</c> event is dispatched to the element
    /// under the pointer (<see cref="_mouseX"/>, <see cref="_mouseY"/>) with the
    /// horizontal and vertical delta that was actually applied, in CSS pixels. The
    /// handler lookup walks ancestors, so a container that owns the scroll can
    /// listen even when the pointer is over one of its children.
    /// </para>
    /// </remarks>
    private void OnScroll(float vertical, float horizontal)
    {
        InputState.Update(_input);
        CloseSelectMenu();

        if (_webViewHost is not null
            && TryGetWebViewAt(_mouseX, _mouseY, out var webView, out var webX, out var webY))
        {
            var dpi = GetViewDpi();
            _webViewHost.SendMouseWheel(
                webView,
                (int)MathF.Round(webX * dpi),
                (int)MathF.Round(webY * dpi),
                GetWebViewModifiers(),
                vertical,
                horizontal);
            return;
        }

        // Ctrl/Alt+wheel is reserved for the application (zoom, brush size and
        // similar gestures). Skip the native scroll step and forward the raw
        // wheel direction so a component handler can act on it.
        if (InputState.Control || InputState.Alt)
        {
            Invoke(HitTest(_mouseX, _mouseY), "scroll", horizontal, vertical);
            return;
        }

        var box = HitTestBox(_mouseX, _mouseY);
        var scroll = FindScrollContainer(box, vertical, horizontal);

        if (scroll is null)
        {
            return;
        }

        // Only adjust the axes the chosen container can actually scroll, so a
        // nested non-scrolling container (such as a horizontally scrolling
        // table wrapper) never swallows vertical wheel input. Clamp to the
        // scrollable range so the stored offset cannot grow past the end and
        // make subsequent scrolls in the other direction feel stuck.
        var dx = 0f;
        var dy = 0f;

        if (vertical != 0 && scroll.ScrollHeight > scroll.ClientHeight + 0.5f)
        {
            dy = -vertical * 48;
        }

        if (horizontal != 0 && scroll.ScrollWidth > scroll.ClientWidth + 0.5f)
        {
            dx = -horizontal * 48;
        }

        if (dx != 0 || dy != 0)
        {
            var (appliedX, appliedY) = ScrollBy(scroll, dx, dy);

            if (appliedX != 0 || appliedY != 0)
            {
                // The content moved under a stationary pointer, so re-run hit
                // testing. Without this the previous :hover target keeps its
                // highlight even though it has scrolled away.
                var hovered = HitTest(_mouseX, _mouseY);
                SetHovered(hovered);
                UpdateCursor(hovered);

                // Target the element under the pointer and let the handler walk
                // up the tree, matching how the other input events bubble.
                Invoke(hovered, "scroll", appliedX, appliedY);
            }
        }
    }

    /// <summary>
    /// Adds a relative scroll delta to a container and clamps it to its range.
    /// </summary>
    /// <param name="scroll">The container box providing scroll metrics.</param>
    /// <param name="dx">Horizontal delta in CSS pixels.</param>
    /// <param name="dy">Vertical delta in CSS pixels.</param>
    /// <param name="immediate">
    /// Bypass <c>scroll-behavior</c> so a finger pan tracks the pointer one-to-one.
    /// </param>
    /// <remarks>
    /// While a smooth scroll is animating, the delta is applied to the animation's
    /// pending target rather than the current offset, so a fast train of wheel
    /// events accumulates instead of fighting the interpolation.
    /// </remarks>
    /// <returns>
    /// The horizontal and vertical delta actually applied after clamping to the
    /// scrollable range, in CSS pixels. Both are zero when the container is already
    /// at the requested edge.
    /// </returns>
    private (float X, float Y) ScrollBy(LayoutBox scroll, float dx, float dy, bool immediate = false)
    {
        var node = scroll.Node;

        // Build on the pending target while an animation is running so a fast
        // train of wheel events accumulates instead of fighting the current
        // interpolation.
        var animating = _scrollAnimations.TryGetValue(node, out var animation);
        var baseX = animating ? animation!.ToX : node.ScrollOffsetX;
        var baseY = animating ? animation!.ToY : node.ScrollOffsetY;

        var maxX = MathF.Max(0, scroll.ScrollWidth - scroll.ClientWidth);
        var maxY = MathF.Max(0, scroll.ScrollHeight - scroll.ClientHeight);

        var targetX = Math.Clamp(baseX + dx, 0, maxX);
        var targetY = Math.Clamp(baseY + dy, 0, maxY);

        ScrollTo(scroll, targetX, targetY, immediate);

        return (targetX - baseX, targetY - baseY);
    }

    /// <summary>
    /// Requests a scroll offset, animating it when the container asks for smooth
    /// scrolling and applying it immediately otherwise.
    /// </summary>
    /// <param name="scroll">The container box providing scroll metrics.</param>
    /// <param name="x">Target horizontal offset in CSS pixels; clamped to range.</param>
    /// <param name="y">Target vertical offset in CSS pixels; clamped to range.</param>
    /// <param name="immediate">
    /// Apply the offset without easing, used by finger panning and other direct
    /// pointer drags.
    /// </param>
    /// <remarks>
    /// Distance-dependent duration (0.18–0.45 s) keeps short hops quick and long
    /// jumps readable. A target within half a pixel of the current offset cancels
    /// any running animation instead of starting a new one.
    /// </remarks>
    private void ScrollTo(LayoutBox scroll, float x, float y, bool immediate = false)
    {
        var maxX = MathF.Max(0, scroll.ScrollWidth - scroll.ClientWidth);
        var maxY = MathF.Max(0, scroll.ScrollHeight - scroll.ClientHeight);
        x = Math.Clamp(x, 0, maxX);
        y = Math.Clamp(y, 0, maxY);

        if (immediate || !IsSmoothScrolling(scroll))
        {
            SetScrollOffset(scroll.Node, x, y);
            return;
        }

        var node = scroll.Node;
        var fromX = node.ScrollOffsetX;
        var fromY = node.ScrollOffsetY;

        if (MathF.Abs(x - fromX) < 0.5f && MathF.Abs(y - fromY) < 0.5f)
        {
            _scrollAnimations.Remove(node);
            return;
        }

        var distance = MathF.Sqrt((x - fromX) * (x - fromX) + (y - fromY) * (y - fromY));
        var duration = Math.Clamp(0.18 + distance * 0.0004, 0.18, 0.45);

        _scrollAnimations[node] = new ScrollAnimation
        {
            FromX = fromX,
            FromY = fromY,
            ToX = x,
            ToY = y,
            Elapsed = 0,
            Duration = duration
        };
    }

    /// <summary>
    /// Decides whether a scroll should be animated.
    /// </summary>
    /// <param name="scroll">The container being scrolled.</param>
    /// <returns><see langword="true"/> when the offset should ease to its target.</returns>
    /// <remarks>
    /// <c>scroll-behavior: smooth</c> on the container always animates.
    /// <c>auto</c> inherits a smooth root style only for the outermost scrollable
    /// container: browsers apply the root's behaviour to the viewport, and the
    /// engine has no viewport scroller, so the outermost container stands in.
    /// Overflow-hidden containers are skipped when deciding "outermost" because
    /// they cannot scroll.
    /// </remarks>
    private bool IsSmoothScrolling(LayoutBox scroll)
    {
        if (scroll.Style.ScrollBehavior == ScrollBehavior.Smooth)
        {
            return true;
        }

        if (scroll.Style.ScrollBehavior != ScrollBehavior.Auto
            || _layoutResult?.Root is not { } root
            || root.Style.ScrollBehavior != ScrollBehavior.Smooth)
        {
            return false;
        }

        // Browsers apply a root scroll-behavior to the viewport. The engine has
        // no viewport scroller, so the outermost scrollable container stands in
        // for it (this keeps the host's :root rule effective). Hidden overflow
        // boxes are scroll containers too, but they cannot actually scroll, so
        // they do not make a nested container less "outermost" here.
        for (var parent = scroll.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.IsScrollContainer
                && (parent.ScrollHeight > parent.ClientHeight + 0.5f
                    || parent.ScrollWidth > parent.ClientWidth + 0.5f))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Applies a scroll offset immediately, cancelling any animation for the node.
    /// </summary>
    /// <param name="node">The scrolling node.</param>
    /// <param name="x">New horizontal offset in CSS pixels.</param>
    /// <param name="y">New vertical offset in CSS pixels.</param>
    /// <remarks>
    /// A change smaller than a thousandth of a pixel is ignored, which avoids
    /// re-building display lists for no visual difference. A real change sets both
    /// the app and inspector paint flags, because a shared scroll container can feed
    /// painters of either tree.
    /// </remarks>
    private void SetScrollOffset(IgniteSupportedDomNode node, float x, float y)
    {
        _scrollAnimations.Remove(node);

        if (MathF.Abs(node.ScrollOffsetX - x) < 0.001f
            && MathF.Abs(node.ScrollOffsetY - y) < 0.001f)
        {
            return;
        }

        node.ScrollOffsetX = x;
        node.ScrollOffsetY = y;
        _needsPaint = true;
        _needsDevToolsPaint = true;
    }

    /// <summary>
    /// Advances every smooth-scroll animation by one frame and publishes the new
    /// offsets.
    /// </summary>
    /// <param name="delta">Seconds elapsed since the previous frame.</param>
    /// <remarks>
    /// Uses a cubic ease-out. Finished animations snap exactly to their target and
    /// are removed after iteration; a sub-hundredth-of-a-pixel move is skipped to
    /// avoid needless repaints. Any actual movement sets both paint flags.
    /// </remarks>
    private void AdvanceScrollAnimations(double delta)
    {
        if (_scrollAnimations.Count == 0)
        {
            return;
        }

        List<IgniteSupportedDomNode>? finished = null;
        var changed = false;

        foreach (var (node, animation) in _scrollAnimations)
        {
            animation.Elapsed += delta;
            var progress = animation.Duration <= 0
                ? 1
                : Math.Clamp(animation.Elapsed / animation.Duration, 0, 1);
            var eased = 1 - Math.Pow(1 - progress, 3);

            var x = (float)(animation.FromX + (animation.ToX - animation.FromX) * eased);
            var y = (float)(animation.FromY + (animation.ToY - animation.FromY) * eased);

            if (progress >= 1)
            {
                x = animation.ToX;
                y = animation.ToY;
                (finished ??= []).Add(node);
            }

            if (MathF.Abs(node.ScrollOffsetX - x) > 0.01f
                || MathF.Abs(node.ScrollOffsetY - y) > 0.01f)
            {
                node.ScrollOffsetX = x;
                node.ScrollOffsetY = y;
                changed = true;
            }
        }

        if (finished is not null)
        {
            foreach (var node in finished)
            {
                _scrollAnimations.Remove(node);
            }
        }

        if (changed)
        {
            _needsPaint = true;
            _needsDevToolsPaint = true;
        }
    }

    /// <summary>
    /// Starts a scrollbar interaction at a point: dragging a thumb or jumping to a
    /// track position.
    /// </summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <returns>
    /// <see langword="true"/> when a scrollbar was hit and the press was consumed.
    /// </returns>
    /// <remarks>
    /// A thumb press records the pointer and scroll origins so subsequent moves are
    /// relative and do not jump; a track press centres the thumb on the pointer.
    /// Hitting a scrollbar also closes the dropdown and clears press/active state,
    /// because scrollbars are chrome rather than content.
    /// </remarks>
    private bool TryBeginScrollbarInteraction(float x, float y)
    {
        var hit = FindScrollbarAt(x, y);

        if (hit is null)
        {
            return false;
        }

        CloseSelectMenu();
        _pressed = null;
        SetActive(null);

        var box = hit.Value.Box;
        var metrics = hit.Value.Metrics;
        var node = box.Node;
        var slop = _settings.EnableTouchScrolling ? TouchScrollbarHitSlop : 0;

        if (IsOnScrollbarThumb(metrics, x, y, slop))
        {
            _scrollDrag = new ScrollbarDrag
            {
                Node = node,
                Vertical = metrics.Vertical,
                PointerStart = metrics.Vertical ? y : x,
                ScrollStart = metrics.Vertical ? node.ScrollOffsetY : node.ScrollOffsetX
            };
            return true;
        }

        var maxScroll = metrics.Vertical
            ? MathF.Max(0, box.ScrollHeight - box.ClientHeight)
            : MathF.Max(0, box.ScrollWidth - box.ClientWidth);
        var target = metrics.ScrollOffsetForPoint(
            metrics.Vertical ? y : x,
            maxScroll);

        if (metrics.Vertical)
        {
            ScrollTo(box, node.ScrollOffsetX, target);
        }
        else
        {
            ScrollTo(box, target, node.ScrollOffsetY);
        }

        return true;
    }

    /// <summary>
    /// Continues an active scrollbar thumb drag for the current pointer position.
    /// </summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <remarks>
    /// The scrollbar metrics are recomputed from the live box, so a resize or reflow
    /// mid-drag cannot desynchronize the thumb. Silently stops when the node or its
    /// scrollbar disappeared.
    /// </remarks>
    private void UpdateScrollbarDrag(float x, float y)
    {
        if (_scrollDrag is not { } drag
            || LayoutForNode(drag.Node)?.TryGetBox(drag.Node, out var box) != true)
        {
            return;
        }

        ScrollbarMetrics metrics;

        if (drag.Vertical)
        {
            if (!ScrollbarLayout.TryGetVertical(box, out metrics))
            {
                return;
            }
        }
        else if (!ScrollbarLayout.TryGetHorizontal(box, out metrics))
        {
            return;
        }

        var maxScroll = drag.Vertical
            ? MathF.Max(0, box.ScrollHeight - box.ClientHeight)
            : MathF.Max(0, box.ScrollWidth - box.ClientWidth);
        var offset = metrics.ScrollOffsetForDrag(
            drag.ScrollStart,
            (drag.Vertical ? y : x) - drag.PointerStart,
            maxScroll);

        SetScrollOffset(
            drag.Node,
            drag.Vertical ? drag.Node.ScrollOffsetX : offset,
            drag.Vertical ? offset : drag.Node.ScrollOffsetY);
    }

    /// <summary>
    /// Finds the scrollbar under a window point, checking a docked inspector first.
    /// </summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <returns>The hit box and its scrollbar metrics, or <see langword="null"/>.</returns>
    /// <remarks>
    /// The inspector is composited above the app, so it gets first refusal. A
    /// standalone inspector window has its own input loop and is not tested here.
    /// </remarks>
    private ScrollbarHit? FindScrollbarAt(float x, float y)
    {
        var slop = _settings.EnableTouchScrolling ? TouchScrollbarHitSlop : 0;

        if (_settings.EnableDevTools
            && _devTools.Visible
            && _devTools.Dock != DevToolsDock.Window
            && _devToolsLayout?.Root is { } devRoot)
        {
            var devHit = FindScrollbarAt(devRoot, x, y, 0, 0, slop);

            if (devHit is not null)
            {
                return devHit;
            }
        }

        return _layoutResult?.Root is { } root
            ? FindScrollbarAt(root, x, y, 0, 0, slop)
            : null;
    }

    /// <summary>
    /// Recursively searches a box subtree for a scrollbar track under a point.
    /// </summary>
    /// <param name="box">Subtree root.</param>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <param name="scrollX">Accumulated horizontal scroll offset from ancestors.</param>
    /// <param name="scrollY">Accumulated vertical scroll offset from ancestors.</param>
    /// <param name="slop">
    /// Extra CSS pixels added toward the content on a touch host, so a finger can
    /// grab a bar that is only ten pixels thick.
    /// </param>
    /// <returns>The deepest matching scrollbar, or <see langword="null"/>.</returns>
    /// <remarks>
    /// Children are visited in reverse paint order so the topmost scrollbar wins.
    /// A container's own scrollbar is tested only after its children, since content
    /// can overlap the track. Scroll offsets are accumulated exactly as the painter
    /// applies them. The reported track keeps its painted geometry; only the hit
    /// test grows.
    /// </remarks>
    private static ScrollbarHit? FindScrollbarAt(
        LayoutBox box,
        float x,
        float y,
        float scrollX,
        float scrollY,
        float slop)
    {
        if (box.Style.Display == Display.None
            || box.Style.Visibility is Visibility.Hidden or Visibility.Collapse)
        {
            return null;
        }

        var painted = box.BorderBox.Translate(-scrollX, -scrollY);

        if (!painted.Contains(x, y))
        {
            return null;
        }

        var childScrollX = scrollX;
        var childScrollY = scrollY;

        if (box.IsScrollContainer)
        {
            var clip = box.PaddingBox.Translate(-scrollX, -scrollY);

            if (!clip.Contains(x, y))
            {
                return null;
            }

            childScrollX += box.ScrollOffsetX;
            childScrollY += box.ScrollOffsetY;
        }

        for (var i = box.Children.Count - 1; i >= 0; i--)
        {
            var hit = FindScrollbarAt(box.Children[i], x, y, childScrollX, childScrollY, slop);

            if (hit is not null)
            {
                return hit;
            }
        }

        if (!box.IsScrollContainer)
        {
            return null;
        }

        if (ScrollbarLayout.TryGetVertical(box, out var vertical))
        {
            var track = vertical.Track.Translate(-scrollX, -scrollY);

            if (ContainsScrollbar(track, x, y, vertical: true, slop))
            {
                return new ScrollbarHit(box, vertical with { Track = track });
            }
        }

        if (ScrollbarLayout.TryGetHorizontal(box, out var horizontal))
        {
            var track = horizontal.Track.Translate(-scrollX, -scrollY);

            if (ContainsScrollbar(track, x, y, vertical: false, slop))
            {
                return new ScrollbarHit(box, horizontal with { Track = track });
            }
        }

        return null;
    }

    /// <summary>Tests whether a point grabs a scrollbar thumb, with touch margin.</summary>
    /// <param name="metrics">The hit scrollbar geometry in window CSS pixels.</param>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <param name="slop">Extra inward CSS pixels used on touch hosts.</param>
    /// <returns><see langword="true"/> when the point should start a thumb drag.</returns>
    /// <remarks>
    /// The expanded area alongside the thumb also starts a drag instead of a
    /// track jump, so touching near a finger-width thumb grabs it rather than
    /// teleporting the scroll position.
    /// </remarks>
    private static bool IsOnScrollbarThumb(
        in ScrollbarMetrics metrics,
        float x,
        float y,
        float slop)
    {
        if (metrics.ThumbRect.Contains(x, y))
        {
            return true;
        }

        if (slop <= 0)
        {
            return false;
        }

        var thumb = metrics.ThumbRect;
        var track = metrics.Track;

        if (metrics.Vertical)
        {
            return y >= thumb.Y
                && y <= thumb.Bottom
                && x >= track.X - slop
                && x <= track.Right;
        }

        return x >= thumb.X
            && x <= thumb.Right
            && y >= track.Y - slop
            && y <= track.Bottom;
    }

    /// <summary>Tests a scrollbar track with an optional inward touch margin.</summary>
    /// <param name="track">Painted track rectangle in window CSS pixels.</param>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <param name="vertical">Whether the track is vertical.</param>
    /// <param name="slop">Extra inward CSS pixels, or zero for the exact track.</param>
    /// <returns><see langword="true"/> when the point is on the painted or expanded track.</returns>
    /// <remarks>
    /// Vertical bars sit at the right edge, so they grow left into content;
    /// horizontal bars sit at the bottom, so they grow up into content. Growing
    /// outward instead would fall outside the container's clip box.
    /// </remarks>
    private static bool ContainsScrollbar(
        in Rect track,
        float x,
        float y,
        bool vertical,
        float slop)
    {
        if (track.Contains(x, y))
        {
            return true;
        }

        if (slop <= 0)
        {
            return false;
        }

        var expanded = vertical
            ? new Rect(track.X - slop, track.Y, track.Width + slop, track.Height)
            : new Rect(track.X, track.Y - slop, track.Width, track.Height + slop);

        return expanded.Contains(x, y);
    }

    /// <summary>
    /// Routes a key press: window shortcuts first, then <c>select</c> navigation,
    /// then text editing keys on the focused element.
    /// </summary>
    /// <param name="keyboard">
    /// The keyboard that reported the event, read for modifiers and clipboard.
    /// </param>
    /// <param name="key">The pressed key.</param>
    /// <param name="isRepeat">
    /// <see langword="true"/> for a synthetic auto-repeat step of a held key; such
    /// events skip the held-key bookkeeping and mark <c>keydown</c> as repeating.
    /// </param>
    /// <remarks>
    /// <para>Order of handling:</para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>Ctrl+Shift+I</c> and <c>F12</c> toggle devtools when enabled
    /// (<c>⌘Option+I</c> on macOS).
    /// </description></item>
    /// <item><description>
    /// <c>Ctrl+C</c> and <c>Ctrl+X</c> run selection commands and consume the key
    /// only when they actually had something to act on; <c>Ctrl+A</c> always
    /// selects all text. On macOS the same commands listen to Command instead
    /// of Ctrl (<c>⌘C</c>, <c>⌘X</c>, <c>⌘A</c>), matching every other macOS
    /// text field; see <see cref="PlatformShortcuts"/>.
    /// </description></item>
    /// <item><description>
    /// With no focused element, nothing further happens.
    /// </description></item>
    /// <item><description>
    /// The focused element's <c>keydown</c> handler receives the key text built by
    /// <see cref="KeyChord.Format(string, KeyModifiers)"/>, so Ctrl+C arrives as
    /// <c>Ctrl+C</c> and a bare C as <c>C</c>.
    /// </description></item>
    /// <item><description>
    /// <c>Ctrl+V</c> on a text control prefers a <c>paste</c> handler, otherwise
    /// normalizes the clipboard text and inserts it (<c>⌘V</c> on macOS).
    /// </description></item>
    /// <item><description>
    /// A focused <c>select</c> handles arrows, Enter/Space and Escape to navigate
    /// its dropdown.
    /// </description></item>
    /// <item><description>
    /// Backspace, Delete, arrows, Home/End, PageUp/PageDown, Enter, Escape and Tab
    /// edit text, commit or move focus, with Ctrl switching between character and
    /// word steps and Shift extending the selection. On macOS Option takes the
    /// word-step role, Command+arrows move to line/buffer edges and
    /// Command+Backspace deletes to the line start, as in native text fields.
    /// </description></item>
    /// <item><description>
    /// A held editing or navigation key auto-repeats after the usual OS delay and
    /// dispatches <c>keydown</c> with <see cref="KeyDownEvent.Repeat"/> set, while
    /// typed characters repeat through the platform's character stream.
    /// </description></item>
    /// </list>
    /// <para>
    /// Enter commits the working text, dispatches <c>change</c> and relayouts, except
    /// in a <c>textarea</c> where Enter inserts a line break; Escape drops focus
    /// without committing. In the inspector, Enter on a value
    /// field also advances to the next row via
    /// <see cref="DevToolsState.AdvanceAfterCommit"/>.
    /// </para>
    /// </remarks>
    private void OnKeyDown(IKeyboard keyboard, Key key, bool isRepeat = false)
    {
        var control = keyboard.IsKeyPressed(Key.ControlLeft) || keyboard.IsKeyPressed(Key.ControlRight);
        var shift = keyboard.IsKeyPressed(Key.ShiftLeft) || keyboard.IsKeyPressed(Key.ShiftRight);
        var alt = keyboard.IsKeyPressed(Key.AltLeft) || keyboard.IsKeyPressed(Key.AltRight);
        var meta = keyboard.IsKeyPressed(Key.SuperLeft) || keyboard.IsKeyPressed(Key.SuperRight);

        if (!isRepeat)
        {
            UpdateKeyRepeatForPress(keyboard, key);
        }

        var modifiers = KeyModifiers.None;

        if (control)
        {
            modifiers |= KeyModifiers.Control;
        }

        if (shift)
        {
            modifiers |= KeyModifiers.Shift;
        }

        if (alt)
        {
            modifiers |= KeyModifiers.Alt;
        }

        if (meta)
        {
            modifiers |= KeyModifiers.Meta;
        }

        // Shortcut chords follow the platform: Command+C/V/X/A on macOS,
        // Ctrl+C/V/X/A elsewhere (see PlatformShortcuts). The keydown handler
        // below still receives the physical modifiers, so applications can
        // tell ⌘C (Meta+C) from Ctrl+C themselves.
        var isMacOS = OperatingSystem.IsMacOS();
        var shortcut = PlatformShortcuts.ShortcutHeld(control, meta, isMacOS);
        var wordStep = PlatformShortcuts.WordStepHeld(control, alt, isMacOS);
        InputState.Meta = meta;
        InputState.Control = control;

        if (_settings.EnableDevTools
            && ((key == Key.I && PlatformShortcuts.DevToolsHeld(control, shift, alt, meta, isMacOS))
                || key == Key.F12))
        {
            ToggleDevTools();
            return;
        }

        if (_webViewFocused is not null && _webViewHost is not null)
        {
            _webViewHost.SendKey(
                _webViewFocused,
                WebViewHost.KeyEventRawKeyDown,
                WebViewHost.ToVirtualKey(key),
                GetWebViewKeyModifiers(control, shift, alt));
            return;
        }

        if (shortcut && key == Key.C && CopySelection(keyboard))
        {
            return;
        }

        if (shortcut && key == Key.X && CutSelection(keyboard))
        {
            return;
        }

        if (shortcut && key == Key.A)
        {
            SelectAllText();
            return;
        }

        if (_focused is null)
        {
            return;
        }

        // Application key handlers run before the host's editing shortcuts, so
        // the same keydown delegate fires on desktop and in the browser. Modifiers
        // are folded into the key text, which keeps the delegate a plain string
        // while still letting a handler tell Ctrl+C from C.
        Invoke(_focused, "keydown", KeyChord.Format(key.ToString(), modifiers), modifiers, isRepeat);

        if (key == Key.V && shortcut && IsTextControl(_focused))
        {
            var text = keyboard.ClipboardText;

            if (!string.IsNullOrEmpty(text))
            {
                if (_focused.TryGetEventHandler("paste", out var pasteHandler)
                    && pasteHandler is not null)
                {
                    Invoke(_focused, "paste", text);
                    return;
                }

                text = NormalizeEditText(_focused, text);
                DeleteControlSelectionCore();
                _caretDesiredX = null;
                _editText ??= string.Empty;
                _caretIndex = Math.Clamp(_caretIndex, 0, _editText.Length);
                _editText = _editText.Insert(_caretIndex, text);
                _caretIndex += text.Length;
                ResetCaretBlink();
                CascadeEdit(_focused);
                Invoke(_focused, "input", _editText);
                return;
            }
        }

        if (_focused.Tag is "select")
        {
            var options = FindOptions(_focused);

            switch (key)
            {
                case Key.Down:
                case Key.Up:
                    if (options.Count > 0)
                    {
                        if (_openSelect is null)
                        {
                            OpenSelectMenu(_focused);
                        }
                        else
                        {
                            var step = key == Key.Down ? 1 : -1;
                            _openSelectHover = (_openSelectHover + step + options.Count) % options.Count;
                        }
                    }

                    return;

                case Key.Enter:
                case Key.Space:
                    if (options.Count > 0)
                    {
                        if (_openSelect is null)
                        {
                            OpenSelectMenu(_focused);
                        }
                        else
                        {
                            SelectOption(_focused, _openSelectHover);
                            CloseSelectMenu();
                        }
                    }

                    return;

                case Key.Home:
                case Key.End:
                    if (options.Count > 0)
                    {
                        var index = key == Key.Home ? 0 : options.Count - 1;

                        if (_openSelect is null)
                        {
                            SelectOption(_focused, index);
                        }
                        else
                        {
                            _openSelectHover = index;
                        }
                    }

                    return;

                case Key.Escape:
                    if (_openSelect is not null)
                    {
                        CloseSelectMenu();
                        return;
                    }

                    break;
            }
        }

        if (IsRangeInput(_focused))
        {
            var handled = true;

            switch (key)
            {
                case Key.Left:
                case Key.Down:
                    NudgeRange(_focused, -1);
                    break;

                case Key.Right:
                case Key.Up:
                    NudgeRange(_focused, 1);
                    break;

                case Key.PageDown:
                    NudgeRange(_focused, -10);
                    break;

                case Key.PageUp:
                    NudgeRange(_focused, 10);
                    break;

                case Key.Home:
                    SetRangeValue(_focused, ReadRangeBounds(_focused).Min, dispatch: true);
                    break;

                case Key.End:
                    SetRangeValue(_focused, ReadRangeBounds(_focused).Max, dispatch: true);
                    break;

                case Key.Backspace:
                case Key.Delete:
                    break;

                default:
                    handled = false;
                    break;
            }

            if (handled)
            {
                return;
            }
        }

        switch (key)
        {
            case Key.Up:
            case Key.Down:
                // ⌘Up/⌘Down jumps to the buffer edge on macOS.
                if (isMacOS && meta && MoveCaretToBufferEdge(key == Key.Down, shift))
                {
                    return;
                }

                if (!control)
                {
                    if (MoveCaretVertically(key == Key.Down, shift))
                    {
                        return;
                    }

                    if (MoveCaretToBufferEdge(key == Key.Down, shift))
                    {
                        return;
                    }
                }

                break;

            case Key.PageUp:
            case Key.PageDown:
                if (isMacOS && meta && MoveCaretToBufferEdge(key == Key.PageDown, shift))
                {
                    return;
                }

                if (!control)
                {
                    if (MoveCaretVertically(key == Key.PageDown, shift, byPage: true))
                    {
                        return;
                    }

                    if (MoveCaretToBufferEdge(key == Key.PageDown, shift))
                    {
                        return;
                    }
                }

                break;

            case Key.Backspace:
                _caretDesiredX = null;

                if (HasControlSelection)
                {
                    if (DeleteControlSelectionCore())
                    {
                        AfterControlEdit();
                    }
                }
                else if (isMacOS && meta && IsTextControl(_focused)
                    && _editText is { Length: > 0 } && _caretIndex > 0)
                {
                    // ⌘Backspace deletes to the start of the line on macOS.
                    var lineStart = _editText.LastIndexOf(
                        '\n',
                        Math.Min(_caretIndex - 1, _editText.Length - 1)) + 1;

                    if (lineStart < _caretIndex)
                    {
                        _editText = _editText.Remove(lineStart, _caretIndex - lineStart);
                        _caretIndex = lineStart;
                        ResetCaretBlink();
                        CascadeEdit(_focused);
                        Invoke(_focused, "input", _editText ?? string.Empty);
                    }
                }
                else if (_editText is { Length: > 0 } && _caretIndex > 0)
                {
                    var start = wordStep && IsTextControl(_focused)
                        ? PreviousWord(_editText, _caretIndex)
                        : PreviousTextElement(_editText, _caretIndex);
                    _editText = _editText.Remove(start, _caretIndex - start);
                    _caretIndex = start;
                    ResetCaretBlink();
                    CascadeEdit(_focused);
                    Invoke(_focused, "input", _editText ?? string.Empty);
                }

                break;

            case Key.Delete:
                _caretDesiredX = null;

                if (HasControlSelection)
                {
                    if (DeleteControlSelectionCore())
                    {
                        AfterControlEdit();
                    }
                }
                else if (_editText is { Length: > 0 } && _caretIndex < _editText.Length)
                {
                    var end = wordStep && IsTextControl(_focused)
                        ? NextWord(_editText, _caretIndex)
                        : NextTextElement(_editText, _caretIndex);
                    _editText = _editText.Remove(_caretIndex, end - _caretIndex);
                    ResetCaretBlink();
                    CascadeEdit(_focused);
                    Invoke(_focused, "input", _editText ?? string.Empty);
                }

                break;

            case Key.Left:
            case Key.Right:
                _caretDesiredX = null;

                // ⌘Left/⌘Right moves to the line edge on macOS. Textareas go
                // through the line-edge helper; single-line controls fall
                // through to the buffer edge in the target computation below.
                if (isMacOS && meta && MoveCaretToLineEdge(key == Key.Right, shift))
                {
                    break;
                }

                if (IsTextControl(_focused) && _editText is { } editText)
                {
                    var current = Math.Clamp(_caretIndex, 0, editText.Length);
                    var target = isMacOS && meta
                        ? key == Key.Right ? editText.Length : 0
                        : key == Key.Left
                            ? wordStep
                                ? PreviousWord(editText, current)
                                : PreviousTextElement(editText, current)
                            : wordStep
                                ? NextWord(editText, current)
                                : NextTextElement(editText, current);

                    if (shift)
                    {
                        ExtendControlSelection(target);
                    }
                    else if (HasControlSelection)
                    {
                        CollapseControlSelection(toStart: key == Key.Left);
                    }
                    else
                    {
                        _caretIndex = target;
                        ResetCaretBlink();
                    }
                }
                else if (_editText is { Length: > 0 })
                {
                    _caretIndex = key == Key.Left
                        ? PreviousTextElement(_editText, _caretIndex)
                        : NextTextElement(_editText, _caretIndex);

                    if (!shift)
                    {
                        ClearSelection();
                    }

                    ResetCaretBlink();
                }
                else if (!shift)
                {
                    ClearSelection();
                }

                break;

            case Key.Home:
                if (!control && MoveCaretToLineEdge(toEnd: false, shift))
                {
                    return;
                }

                _caretDesiredX = null;

                if (IsTextControl(_focused) && shift)
                {
                    ExtendControlSelection(0);
                }
                else
                {
                    _caretIndex = 0;
                    ClearSelection();
                    ResetCaretBlink();
                }

                break;

            case Key.End:
                if (!control && MoveCaretToLineEdge(toEnd: true, shift))
                {
                    return;
                }

                _caretDesiredX = null;

                if (IsTextControl(_focused) && shift)
                {
                    ExtendControlSelection(_editText?.Length ?? 0);
                }
                else
                {
                    _caretIndex = _editText?.Length ?? 0;
                    ClearSelection();
                    ResetCaretBlink();
                }

                break;

            case Key.Enter:
                if (_focused.Tag == "textarea")
                {
                    // Enter is content, not a commit, in a multi-line control.
                    if (_selection is { IsControl: false })
                    {
                        ClearSelection();
                    }

                    DeleteControlSelectionCore();
                    _caretDesiredX = null;
                    _editText ??= string.Empty;
                    _caretIndex = Math.Clamp(_caretIndex, 0, _editText.Length);
                    _editText = _editText.Insert(_caretIndex, "\n");
                    _caretIndex++;
                    ResetCaretBlink();
                    CascadeEdit(_focused);
                    Invoke(_focused, "input", _editText);
                    break;
                }

                if (IsInDevToolsTree(_focused) && _focused.HasClass("dt-value-input"))
                {
                    _devTools.AdvanceAfterCommit = true;
                }

                ClearSelection();
                CommitEdit(_focused);
                Invoke(_focused, "change", _editText ?? string.Empty);
                _needsLayout = true;
                break;

            case Key.Escape:
                Focus(null);
                break;

            case Key.Tab:
                FocusNext();
                break;
        }
    }

    /// <summary>
    /// Moves one text element backwards, keeping surrogate pairs together.
    /// </summary>
    /// <param name="text">The text being edited.</param>
    /// <param name="index">Current caret offset in UTF-16 code units.</param>
    /// <returns>The previous caret offset, or <c>0</c> at the start.</returns>
    /// <remarks>
    /// Only surrogate pairing is handled; combining marks and grapheme clusters are
    /// not grouped.
    /// </remarks>
    private static int PreviousTextElement(string text, int index)
    {
        if (index <= 0)
        {
            return 0;
        }

        index--;

        if (index > 0 && char.IsLowSurrogate(text[index]) && char.IsHighSurrogate(text[index - 1]))
        {
            index--;
        }

        return index;
    }

    /// <summary>
    /// Moves one text element forwards, keeping surrogate pairs together.
    /// </summary>
    /// <param name="text">The text being edited.</param>
    /// <param name="index">Current caret offset in UTF-16 code units.</param>
    /// <returns>The next caret offset, or <c>text.Length</c> at the end.</returns>
    /// <remarks>
    /// Mirrors <see cref="PreviousTextElement"/>; grapheme clusters are not grouped.
    /// </remarks>
    private static int NextTextElement(string text, int index)
    {
        if (index >= text.Length)
        {
            return text.Length;
        }

        index++;

        if (index < text.Length && char.IsLowSurrogate(text[index]) && char.IsHighSurrogate(text[index - 1]))
        {
            index++;
        }

        return index;
    }

    /// <summary>
    /// Clears held-key bookkeeping and auto-repeat for a released key, then
    /// forwards the release to a focused webview's browser.
    /// </summary>
    /// <param name="keyboard">Keyboard providing modifier state.</param>
    /// <param name="key">The released key.</param>
    private void OnKeyUp(IKeyboard keyboard, Key key)
    {
        _heldKeys.Remove(key);

        if (_repeatKey == key)
        {
            StopKeyRepeat();
        }

        if (_webViewFocused is null || _webViewHost is null)
        {
            return;
        }

        var control = keyboard.IsKeyPressed(Key.ControlLeft) || keyboard.IsKeyPressed(Key.ControlRight);
        var shift = keyboard.IsKeyPressed(Key.ShiftLeft) || keyboard.IsKeyPressed(Key.ShiftRight);
        var alt = keyboard.IsKeyPressed(Key.AltLeft) || keyboard.IsKeyPressed(Key.AltRight);

        _webViewHost.SendKey(
            _webViewFocused,
            WebViewHost.KeyEventKeyUp,
            WebViewHost.ToVirtualKey(key),
            GetWebViewKeyModifiers(control, shift, alt));
    }

    /// <summary>
    /// Starts, switches or ends synthetic auto-repeat when a key is pressed.
    /// </summary>
    /// <param name="keyboard">Keyboard that delivered the press.</param>
    /// <param name="key">The pressed key.</param>
    /// <remarks>
    /// <para>
    /// GLFW reports presses and releases but not its repeat callbacks, so Silk.NET
    /// never turns a held key into repeated <c>KeyDown</c> events. The host therefore
    /// repeats the editing and navigation keys itself on the frame clock. Character
    /// repeats continue to arrive through the platform's character stream.
    /// </para>
    /// <para>
    /// A platform that does deliver repeats is detected from the held-key set and
    /// left to drive its own stream, so the two mechanisms never run together.
    /// </para>
    /// <para>
    /// Modifier presses do not cancel the repeat: pressing Shift while an arrow is
    /// held must keep moving so the repeat can extend the selection.
    /// </para>
    /// </remarks>
    private void UpdateKeyRepeatForPress(IKeyboard keyboard, Key key)
    {
        if (!_heldKeys.Add(key))
        {
            // A second key-down without a key-up is the platform's own repeat.
            // Let it drive the editing path and retire any synthetic stream.
            if (_repeatKey == key)
            {
                StopKeyRepeat();
            }

            return;
        }

        if (IsModifierKey(key))
        {
            return;
        }

        if (_webViewFocused is null
            && _focused is not null
            && (IsRepeatableEditKey(key)
                || (key == Key.Enter && _focused.Tag == "textarea")))
        {
            _repeatKey = key;
            _repeatKeyboard = keyboard;
            _repeatTarget = _focused;
            _repeatNextTicks = Stopwatch.GetTimestamp()
                + (long)(KeyRepeatDelaySeconds * Stopwatch.Frequency);
            return;
        }

        StopKeyRepeat();
    }

    /// <summary>
    /// Fires the held editing key again once its repeat deadline passes.
    /// </summary>
    /// <remarks>
    /// Runs once per frame before the UI flush. The repeat stops as soon as the
    /// target loses focus, a webview takes the keyboard, or the key is no longer
    /// reported as pressed, which covers releases that never reached the window.
    /// </remarks>
    private void UpdateKeyRepeat()
    {
        if (_repeatKey is not { } key || _repeatKeyboard is not { } keyboard)
        {
            return;
        }

        if (!ReferenceEquals(_focused, _repeatTarget)
            || _webViewFocused is not null
            || !keyboard.IsKeyPressed(key))
        {
            StopKeyRepeat();
            return;
        }

        var now = Stopwatch.GetTimestamp();

        if (now < _repeatNextTicks)
        {
            return;
        }

        _repeatNextTicks = now + (long)(KeyRepeatIntervalSeconds * Stopwatch.Frequency);
        OnKeyDown(keyboard, key, isRepeat: true);
    }

    /// <summary>Clears the synthetic auto-repeat state.</summary>
    private void StopKeyRepeat()
    {
        _repeatKey = null;
        _repeatKeyboard = null;
        _repeatTarget = null;
    }

    /// <summary>Reports whether a key is a modifier that must not cancel a repeat.</summary>
    /// <param name="key">The key to test.</param>
    /// <returns><see langword="true"/> for Shift, Ctrl, Alt and Super keys.</returns>
    private static bool IsModifierKey(Key key) => key
        is Key.ShiftLeft or Key.ShiftRight
        or Key.ControlLeft or Key.ControlRight
        or Key.AltLeft or Key.AltRight
        or Key.SuperLeft or Key.SuperRight;

    /// <summary>
    /// Reports whether a key moves the caret or edits text and should repeat while
    /// held. Character keys repeat through the platform's character stream instead.
    /// </summary>
    /// <param name="key">The key to test.</param>
    /// <returns><see langword="true"/> for the editing and navigation keys.</returns>
    private static bool IsRepeatableEditKey(Key key) => key
        is Key.Left or Key.Right or Key.Up or Key.Down
        or Key.Home or Key.End or Key.PageUp or Key.PageDown
        or Key.Backspace or Key.Delete;

    /// <summary>
    /// Inserts a typed character into the focused control, replacing any control
    /// selection, then dispatches <c>input</c>.
    /// </summary>
    /// <param name="character">The character produced by the platform keyboard layout.</param>
    /// <remarks>
    /// <para>
    /// Control characters are ignored (Enter, Tab and Escape arrive separately), as
    /// are disabled elements and element types that do not accept text: select,
    /// button, anchor, checkbox, radio and range.
    /// </para>
    /// <para>
    /// In the inspector, <c>:</c> on a property-name field moves focus to the next
    /// field and <c>;</c> on a value field commits and advances, matching the
    /// spreadsheet-style entry the panel is designed around.
    /// </para>
    /// <para>
    /// Any non-control text selection is cleared before inserting, so typing over a
    /// selection behaves as expected.
    /// </para>
    /// </remarks>
    private void OnKeyChar(char character)
    {
        if (_webViewFocused is not null && _webViewHost is not null)
        {
            _webViewHost.SendChar(
                _webViewFocused,
                character,
                GetWebViewKeyModifiers(InputState.Control, InputState.Shift, InputState.Alt));
            return;
        }

        if (_focused is null || char.IsControl(character))
        {
            return;
        }

        // A platform shortcut chord types nothing: ⌘C on macOS (or Ctrl+C
        // elsewhere) must not insert its letter into the focused control on
        // platforms whose character stream reports shortcut keys.
        if (PlatformShortcuts.ShortcutHeld(
                InputState.Control,
                InputState.Meta,
                OperatingSystem.IsMacOS()))
        {
            return;
        }

        if (_focused.TryGetAttribute("disabled", out var ignored))
        {
            return;
        }

        if (_focused.Tag == "select")
        {
            TypeAheadSelect(_focused, character);
            return;
        }

        if (_focused.Tag is "button" or "a")
        {
            return;
        }

        var type = GetAttribute(_focused, "type");

        if (type is "checkbox" or "radio" or "range")
        {
            return;
        }

        if (IsInDevToolsTree(_focused))
        {
            if (character == ':' && _focused.HasClass("dt-prop-input"))
            {
                FocusNext();
                return;
            }

            if (character == ';' && _focused.HasClass("dt-value-input"))
            {
                _devTools.AdvanceAfterCommit = true;
                CommitEdit(_focused);
                Invoke(_focused, "change", _editText ?? string.Empty);
                _needsLayout = true;
                return;
            }
        }

        if (_selection is { IsControl: false })
        {
            ClearSelection();
        }

        DeleteControlSelectionCore();
        _caretDesiredX = null;
        _editText ??= string.Empty;
        _caretIndex = Math.Clamp(_caretIndex, 0, _editText.Length);
        _editText = _editText.Insert(_caretIndex, character.ToString());
        _caretIndex++;
        ResetCaretBlink();
        CascadeEdit(_focused);
        Invoke(_focused, "input", _editText ?? string.Empty);
    }

    /// <summary>
    /// Restarts the caret blink so the caret is visible immediately after an edit or
    /// focus change.
    /// </summary>
    private void ResetCaretBlink()
    {
        _caretBlinkStart = Stopwatch.GetTimestamp();
        EnsureCaretVisible();
    }

    /// <summary>
    /// Scrolls a focused control just enough to keep the caret inside its content
    /// box.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Single-line inputs scroll horizontally and textareas scroll in both
    /// directions, which is what makes a long value usable when the caret moves
    /// with the arrow keys. The calculation uses the same wrapped layout as the
    /// caret painter, so soft-wrapped lines are handled.
    /// </para>
    /// <para>
    /// Runs only for scroll containers. A control with visible overflow shows its
    /// full value and needs no adjustment. Offsets are clamped to the engine's
    /// scroll metrics so the caret can never scroll past the content.
    /// </para>
    /// </remarks>
    private void EnsureCaretVisible()
    {
        if (_focused is null
            || !IsTextControl(_focused)
            || _editText is not { } text
            || LayoutFor(_focused) is not { } layout
            || !layout.TryGetBox(_focused, out var box)
            || !box.IsScrollContainer)
        {
            return;
        }

        var color = box.Style.Color == ComputedStyle.CurrentColor
            ? 0xFF212529u
            : box.Style.Color;
        var style = GetControlTextStyle(box, color);
        var contentWidth = MathF.Max(0, box.ContentBox.Width);
        var contentHeight = MathF.Max(0, box.ContentBox.Height);
        var index = Math.Clamp(_caretIndex, 0, text.Length);
        var lineHeight = MathF.Max(1, style.LineHeight);
        var caretX = 0f;
        var caretY = 0f;
        var caretHeight = lineHeight;

        if (text.Length > 0)
        {
            var prefix = TextLayoutEngine.Layout(
                text[..index],
                in style,
                _measurer,
                contentWidth,
                box.Style.WhiteSpace,
                box.Style.OverflowWrap,
                box.Style.WebkitLineClamp,
                box.Style.TextOverflow);

            if (prefix.Lines.Length > 0)
            {
                var line = prefix.Lines[^1];
                caretX = line.X + line.Width;
                caretY = line.Y;
                caretHeight = line.Height;
            }
        }

        var caretWidth = MathF.Max(1, style.FontSize * 0.07f);
        var scrollX = box.ScrollOffsetX;
        var scrollY = box.ScrollOffsetY;

        if (caretX < scrollX)
        {
            scrollX = MathF.Max(0, caretX - 1);
        }
        else if (caretX + caretWidth > scrollX + contentWidth)
        {
            scrollX = caretX + caretWidth - contentWidth + 1;
        }

        if (caretY < scrollY)
        {
            scrollY = MathF.Max(0, caretY - 1);
        }
        else if (caretY + caretHeight > scrollY + contentHeight)
        {
            scrollY = caretY + caretHeight - contentHeight + 1;
        }

        var maxX = MathF.Max(0, box.ScrollWidth - box.ClientWidth);
        var maxY = MathF.Max(0, box.ScrollHeight - box.ClientHeight);
        scrollX = Math.Clamp(scrollX, 0, maxX);
        scrollY = Math.Clamp(scrollY, 0, maxY);

        if (MathF.Abs(scrollX - box.ScrollOffsetX) > 0.01f
            || MathF.Abs(scrollY - box.ScrollOffsetY) > 0.01f)
        {
            SetScrollOffset(box.Node, scrollX, scrollY);
        }
    }

    /// <summary>
    /// Gets whether the caret is in the visible half of its one-second blink cycle.
    /// </summary>
    /// <value>
    /// <see langword="true"/> for the first 500 ms after <see cref="ResetCaretBlink"/>,
    /// <see langword="false"/> for the next 500 ms.
    /// </value>
    /// <remarks>
    /// The phase is derived from a timestamp rather than a frame counter, so the
    /// blink rate is independent of the refresh rate and of skipped frames.
    /// </remarks>
    private bool IsCaretVisible
    {
        get
        {
            var elapsed = (Stopwatch.GetTimestamp() - _caretBlinkStart) / (double)Stopwatch.Frequency;
            return elapsed % 1.0 < 0.5;
        }
    }

    /// <summary>
    /// Mirrors the working edit text into the DOM on every keystroke so both CSS
    /// selectors (<c>:placeholder-shown</c>, <c>value</c>) and layout see it.
    /// </summary>
    /// <param name="element">The focused control being edited.</param>
    /// <remarks>
    /// A <c>textarea</c> stores the text as its <c>TextContent</c>, an <c>input</c>
    /// stores it in the interned <c>value</c> attribute. The layout is invalidated
    /// because the control's intrinsic width and text run change; the inspector is
    /// invalidated only when the element belongs to its tree.
    /// </remarks>
    private void CascadeEdit(ElementNode element)
    {
        if (!IsTextControl(element))
        {
            return;
        }

        if (string.Equals(element.Tag, "textarea", StringComparison.OrdinalIgnoreCase))
        {
            element.TextContent = _editText;
        }
        else
        {
            element.SetAttribute(ValueAttribute, InternTable.Intern(_editText ?? string.Empty));
        }

        _needsLayout = true;

        if (IsInDevToolsTree(element))
        {
            _lastDevToolsVersion = -1;
        }
    }

    /// <summary>
    /// Writes the working edit text into the DOM when an edit is accepted (Enter or
    /// focus loss).
    /// </summary>
    /// <param name="element">The control whose edit is being committed.</param>
    /// <remarks>
    /// Semantically separate from <see cref="CascadeEdit"/> but currently performs
    /// the same attributes update and invalidation; it exists so the commit points
    /// read clearly and can diverge from per-keystroke mirroring later.
    /// </remarks>
    private void CommitEdit(ElementNode element)
    {
        if (!IsTextControl(element))
        {
            return;
        }

        if (string.Equals(element.Tag, "textarea", StringComparison.OrdinalIgnoreCase))
        {
            element.TextContent = _editText;
        }
        else
        {
            element.SetAttribute(ValueAttribute, InternTable.Intern(_editText ?? string.Empty));
        }

        _needsLayout = true;

        if (IsInDevToolsTree(element))
        {
            _lastDevToolsVersion = -1;
        }
    }

    /// <summary>
    /// Starts or ends the platform text-input session, which is what raises and
    /// hides the on-screen keyboard on mobile hosts.
    /// </summary>
    /// <param name="active">
    /// <see langword="true"/> while a text control owns focus, otherwise
    /// <see langword="false"/>.
    /// </param>
    /// <remarks>
    /// Every connected keyboard is updated because mobile platforms may report a
    /// single virtual keyboard while desktop hosts expose several devices.
    /// <see cref="IKeyboard.BeginInput"/> and <see cref="IKeyboard.EndInput"/> are
    /// no-ops in Silk.NET's desktop backends and forward to
    /// <c>SDL_StartTextInput</c>/<c>SDL_StopTextInput</c> in the SDL backend, which
    /// drives the Android soft keyboard. A backend that cannot change its text
    /// input state must not prevent focus from moving, so failures are logged and
    /// ignored.
    /// </remarks>
    private void SetTextInputActive(bool active)
    {
        if (_input is null)
        {
            return;
        }

        foreach (var keyboard in _input.Keyboards)
        {
            try
            {
                if (active)
                {
                    keyboard.BeginInput();
                }
                else
                {
                    keyboard.EndInput();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[Donkeh] Text input {(active ? "begin" : "end")} failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Moves keyboard focus to an element, or clears focus when passed
    /// <see langword="null"/>.
    /// </summary>
    /// <param name="element">The element to focus, or <see langword="null"/> to blur.</param>
    /// <param name="focusVisible">
    /// Whether the focus should use the <c>:focus-visible</c> style. Text controls
    /// are always treated as visible because a caret is drawn.
    /// </param>
    /// <param name="preserveSelection">
    /// Keep the current text selection across the focus change, used by shift-click
    /// so extending a selection does not collapse it.
    /// </param>
    /// <remarks>
    /// <para>
    /// Focusing a disabled element is ignored and leaves the current focus intact.
    /// An open dropdown closes when focus moves to a different element.
    /// </para>
    /// <para>
    /// Leaving a control commits its working text first, dispatches <c>change</c>
    /// when the control was an input or textarea, then dispatches <c>blur</c>.
    /// Entering a control loads its current value into the working text and puts the
    /// caret at the end, then dispatches <c>focus</c>.
    /// </para>
    /// <para>
    /// The hover flag <c>:focus-visible</c> is only written when it actually
    /// changes, and the inspector's layout is invalidated so its own focus rings
    /// update even though it is a separate tree.
    /// </para>
    /// </remarks>
    private void Focus(ElementNode? element, bool focusVisible = false, bool preserveSelection = false)
    {
        if (element is not null && element.TryGetAttribute("disabled", out var ignoredDisabled))
        {
            return;
        }

        if (_openSelect is not null && !ReferenceEquals(_openSelect, element))
        {
            CloseSelectMenu();
        }

        // Text controls always show their focus affordance (a caret), and the
        // host marks them focus-visible because browsers keep the ring while
        // typing. Buttons and checkboxes only show it for keyboard focus.
        var visible = focusVisible
            || element is not null && IsTextControl(element);

        var wasTextControl = _focused is not null && IsTextControl(_focused);

        if (ReferenceEquals(_focused, element))
        {
            if (element is not null && element.IsFocusVisible != visible)
            {
                element.IsFocusVisible = visible;
                _interactionVersion++;
                _needsLayout = true;
                _lastDevToolsVersion = -1;
            }

            // A tap on the control that already owns focus must still ask the
            // platform for text input: a mobile user can dismiss the on-screen
            // keyboard without moving focus and then tap the field again.
            if (element is not null && IsTextControl(element))
            {
                SetTextInputActive(true);
            }

            return;
        }

        if (!preserveSelection)
        {
            ClearSelection();
        }

        if (_focused is not null)
        {
            _focused.IsFocused = false;
            _focused.IsFocusVisible = false;

            if (IsTextControl(_focused))
            {
                CommitEdit(_focused);
                Invoke(_focused, "change", _editText ?? string.Empty);
            }

            Invoke(_focused, "blur");
        }

        _focused = element;

        _webViewFocused = element is not null
            && string.Equals(element.Tag, "webview", StringComparison.OrdinalIgnoreCase)
                ? element
                : null;
        _webViewHost?.SetFocused(_webViewFocused);

        if (element is not null && IsTextControl(element))
        {
            // Opening the platform text-input session is what raises the
            // on-screen keyboard on mobile hosts.
            SetTextInputActive(true);
        }
        else if (wasTextControl)
        {
            SetTextInputActive(false);
        }

        if (element is not null)
        {
            element.IsFocused = true;
            element.IsFocusVisible = visible;
            _editText = IsTextControl(element)
                ? NormalizeEditText(
                    element,
                    GetAttribute(element, "value") ?? element.TextContent ?? string.Empty)
                : null;
            _caretIndex = _editText?.Length ?? 0;
            _caretDesiredX = null;
            ResetCaretBlink();

            if (element.TryGetEventHandler("focus", out var handler) && handler is not null)
            {
                var focusEvent = new FocusEvent
                {
                    Target = element,
                    CurrentTarget = element
                };

                try
                {
                    if (!focusEvent.TryInvoke(handler))
                    {
                        if (handler is Action action)
                        {
                            action();
                        }
                        else
                        {
                            handler.DynamicInvoke();
                        }
                    }
                }
                catch
                {
                    // A host event must not tear down the frame loop.
                }
            }
        }
        else
        {
            _editText = null;
            _caretIndex = 0;
            _caretDesiredX = null;
        }

        _interactionVersion++;
        _needsLayout = true;
        _lastDevToolsVersion = -1;
    }

    /// <summary>
    /// Moves focus to the next focusable element in document order, wrapping at the
    /// end.
    /// </summary>
    /// <remarks>
    /// The candidate list is rebuilt on every Tab press by walking the app tree, or
    /// the inspector tree when focus is inside it, so focus roving never escapes
    /// its own document. The new element is focused with
    /// <c>focusVisible: true</c>. Disabled elements are not filtered out of the
    /// list, so a disabled control can consume one Tab stop without taking focus.
    /// </remarks>
    private void FocusNext()
    {
        var focusable = new List<ElementNode>();
        var root = _focused is not null
            && _devToolsRoot is not null
            && IsInDevToolsTree(_focused)
            ? _devToolsRoot
            : _root;
        CollectFocusable(root, focusable);

        if (focusable.Count == 0)
        {
            return;
        }

        var index = _focused is null ? -1 : focusable.IndexOf(_focused);
        Focus(focusable[(index + 1) % focusable.Count], focusVisible: true);
    }

    /// <summary>Reports whether a node is the inspector root or a descendant of it.</summary>
    /// <param name="node">Node to classify; may be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for the inspector subtree.</returns>
    /// <remarks>
    /// The check walks parent references, so it stays O(depth) and never depends on
    /// the node still having a layout box.
    /// </remarks>
    private bool IsInDevToolsTree(IgniteSupportedDomNode? node)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, _devToolsRoot))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Appends every focusable element in document order: inputs, textareas,
    /// selects, buttons and anchors.
    /// </summary>
    /// <param name="node">Subtree root; may be <see langword="null"/>.</param>
    /// <param name="result">Accumulator; not cleared.</param>
    /// <remarks>
    /// Recurses through non-element nodes (text, fragments) so focusables nested in
    /// them are still found. Tab order is plain DOM order; there is no
    /// <c>tabindex</c> support and no radio-group skipping.
    /// </remarks>
    private static void CollectFocusable(Node? node, List<ElementNode> result)
    {
        if (node is not ElementNode element)
        {
            if (node is not null)
            {
                var children = node.Children;

                for (var i = 0; i < children.Length; i++)
                {
                    if (children[i] is Node child)
                    {
                        CollectFocusable(child, result);
                    }
                }
            }

            return;
        }

        if (element.Tag is "input" or "textarea" or "select" or "button" or "a")
        {
            result.Add(element);
        }

        var elementChildren = element.Children;

        for (var i = 0; i < elementChildren.Length; i++)
        {
            if (elementChildren[i] is Node child)
            {
                CollectFocusable(child, result);
            }
        }
    }

    /// <summary>
    /// Chooses the pointer cursor for the element under the pointer.
    /// </summary>
    /// <param name="element">The hovered element, or <see langword="null"/>.</param>
    /// <remarks>
    /// An explicit CSS <c>cursor</c> wins; <c>auto</c> falls back to the
    /// browser-like default: inspector splitters resize, text controls and
    /// elements with selectable text show an I-beam, and everything else uses
    /// the arrow.
    /// </remarks>
    private void UpdateCursor(ElementNode? element)
    {
        // A component that owns a drag may pin the cursor for the gesture, such
        // as a grabbing hand while panning. It wins over element cursors until
        // the gesture ends.
        if (InputState.CursorOverride is { } overrideCursor)
        {
            SetCursor(ToStandardCursor(overrideCursor));
            return;
        }

        // A captured pointer keeps the target's cursor; otherwise the frameless
        // resize border wins over element cursors so the edge is discoverable.
        if (_pointerTarget is null && !_windowResizing)
        {
            var edges = HitTestFramelessResize(_mouseX, _mouseY);

            if (edges != WindowResizeEdges.None)
            {
                SetCursor(ToStandardCursor(edges));
                return;
            }
        }

        var cursor = Cursor.Auto;

        if (element is not null
            && LayoutFor(element) is { } layout
            && layout.TryGetBox(element, out var box))
        {
            cursor = box.Style.Cursor;
        }

        if (cursor != Cursor.Auto)
        {
            SetCursor(ToStandardCursor(cursor));
        }
        else if (element is not null && element.HasClass("dt-splitter"))
        {
            SetCursor(element.HasClass("dt-splitter-bottom")
                ? StandardCursor.VResize
                : StandardCursor.HResize);
        }
        else if (element is not null && IsOverTextareaResizeHandle(element, _mouseX, _mouseY))
        {
            SetCursor(StandardCursor.NwseResize);
        }
        else if (element is not null
            && (IsTextControl(element) || HasSelectableText(element)))
        {
            SetCursor(StandardCursor.IBeam);
        }
        else
        {
            SetCursor(StandardCursor.Arrow);
        }
    }

    /// <summary>Maps a CSS cursor keyword to the closest native pointer shape.</summary>
    /// <param name="cursor">The CSS cursor value.</param>
    /// <returns>The native shape to request from the backend.</returns>
    /// <remarks>
    /// CSS has more cursor shapes than most platform backends expose. Values
    /// without a native equivalent (the overlay cursors, zoom and the hidden
    /// cursor) fall back to the arrow; grab and grabbing use the hand, and
    /// progress uses the arrow-plus-wait shape.
    /// </remarks>
    private static StandardCursor ToStandardCursor(Cursor cursor)
    {
        return cursor switch
        {
            Cursor.Pointer or Cursor.Hand or Cursor.Grab or Cursor.Grabbing
                => StandardCursor.Hand,
            Cursor.Text or Cursor.VerticalText => StandardCursor.IBeam,
            Cursor.Crosshair or Cursor.Cell => StandardCursor.Crosshair,
            Cursor.Move or Cursor.AllScroll => StandardCursor.ResizeAll,
            Cursor.NoDrop or Cursor.NotAllowed => StandardCursor.NotAllowed,
            Cursor.Wait => StandardCursor.Wait,
            Cursor.Progress => StandardCursor.WaitArrow,
            Cursor.EResize or Cursor.WResize or Cursor.EwResize
                or Cursor.ColResize => StandardCursor.HResize,
            Cursor.NResize or Cursor.SResize or Cursor.NsResize
                or Cursor.RowResize => StandardCursor.VResize,
            Cursor.NeResize or Cursor.SwResize => StandardCursor.NeswResize,
            Cursor.NwResize or Cursor.SeResize => StandardCursor.NwseResize,
            Cursor.NeswResize => StandardCursor.NeswResize,
            Cursor.NwseResize => StandardCursor.NwseResize,
            _ => StandardCursor.Arrow
        };
    }

    /// <summary>Applies a standard cursor to every attached mouse, if it changed.</summary>
    /// <param name="cursor">The cursor shape to show.</param>
    /// <remarks>
    /// The last shape is cached so pointer moves over the same element do not issue
    /// redundant platform calls. Backends that reject cursor changes are ignored:
    /// a missing hand cursor must never break input.
    /// </remarks>
    private void SetCursor(StandardCursor cursor)
    {
        if (_cursorKind == cursor)
        {
            return;
        }

        _cursorKind = cursor;

        if (_input is null)
        {
            return;
        }

        foreach (var mouse in _input.Mice)
        {
            try
            {
                var pointer = mouse.Cursor;

                if (pointer is null)
                {
                    continue;
                }

                pointer.Type = CursorType.Standard;
                pointer.StandardCursor = cursor;
            }
            catch
            {
                // Cursor changes are best-effort per backend.
            }
        }
    }

    /// <summary>
    /// Updates the hovered element, propagating <c>IsHovered</c> to its ancestors
    /// and dispatching <c>mouseout</c>/<c>mouseover</c>.
    /// </summary>
    /// <param name="element">The new hovered element, or <see langword="null"/>.</param>
    /// <remarks>
    /// Hover is stored on the whole ancestor chain because CSS <c>:hover</c> matches
    /// every ancestor of the pointed element, not just the leaf. A no-op move keeps
    /// the previous chain. Both events are dispatched through
    /// <see cref="Invoke(ElementNode?, string, string?, KeyModifiers, bool)"/>, which walks up to the
    /// nearest handler.
    /// </remarks>
    private void SetHovered(ElementNode? element)
    {
        if (ReferenceEquals(_hovered, element))
        {
            return;
        }

        if (_hovered is not null)
        {
            Invoke(_hovered, "mouseout");
        }

        SetChainState(_hoverChain, element, static node => node.IsHovered = true,
            static node => node.IsHovered = false);

        _hovered = element;

        if (element is not null)
        {
            Invoke(element, "mouseover");
        }

        _interactionVersion++;

        if (_table is not null && !_table.HasHoverRules)
        {
            // Without hover rules the cascade cannot change, so a repaint is
            // enough. The inspector highlight still needs a fresh display list.
            _needsPaint = true;
        }
        else
        {
            _needsLayout = true;
        }
    }

    /// <summary>
    /// Updates the pressed element, propagating <c>IsActive</c> to its ancestors.
    /// </summary>
    /// <param name="element">
    /// The element to mark active, or <see langword="null"/> to clear.
    /// </param>
    /// <remarks>
    /// Like hover, active state is applied up the ancestor chain so <c>:active</c>
    /// matches parents. Clearing is skipped when nothing was active, which keeps
    /// every mouse-up from forcing a layout. The inspector's layout is invalidated
    /// when either the old or the new chain belongs to it.
    /// </remarks>
    private void SetActive(ElementNode? element)
    {
        if (element is null && _activeChain.Count == 0)
        {
            return;
        }

        var wasDevTools = _activeChain.Count > 0 && IsInDevToolsTree(_activeChain[0]);
        SetChainState(_activeChain, element, static node => node.IsActive = true,
            static node => node.IsActive = false);

        if (wasDevTools || element is not null && IsInDevToolsTree(element))
        {
            _lastDevToolsVersion = -1;
        }

        _interactionVersion++;
        _needsLayout = true;
    }

    /// <summary>
    /// Walks from a hit element up to the nearest ancestor that handles a
    /// two-coordinate pointer event.
    /// </summary>
    /// <param name="element">The hit element, or <see langword="null"/>.</param>
    /// <param name="eventName">The handler key, such as <c>pointerdown</c>.</param>
    /// <returns>The capturing element, or <see langword="null"/> when nobody handles it.</returns>
    /// <remarks>
    /// Only <c>Action&lt;float, float&gt;</c> handlers are accepted;
    /// other delegate shapes are treated as no handler and are not invoked.
    /// </remarks>
    private static ElementNode? FindPointerTarget(ElementNode? element, string eventName)
    {
        for (var node = (IgniteSupportedDomNode?)element; node is not null; node = node.Parent)
        {
            if (node is ElementNode current
                && current.TryGetEventHandler(eventName, out var handler)
                && handler is not null
                && IsPointerHandler(eventName, handler))
            {
                return current;
            }
        }

        return null;
    }

    /// <summary>
    /// Reports whether a delegate has the shape a pointer dispatcher can invoke.
    /// </summary>
    private static bool IsPointerHandler(string eventName, Delegate handler)
    {
        if (handler is Action<float, float> or Action<PointerEvent> or Action<MouseEvent> or Action<Event>)
        {
            return true;
        }

        return eventName switch
        {
            "pointerdown" => handler is Action<PointerDownEvent>,
            "pointermove" => handler is Action<PointerMoveEvent>,
            "pointerup" => handler is Action<PointerUpEvent>,
            _ => false
        };
    }

    /// <summary>
    /// Dispatches a two-coordinate pointer event with coordinates relative to the
    /// target's painted border box.
    /// </summary>
    /// <param name="target">The element that captured the pointer.</param>
    /// <param name="eventName">The handler key, such as <c>pointermove</c>.</param>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <remarks>
    /// Local coordinates make handlers independent of scrolling and of where the
    /// element happens to sit. Nothing is dispatched when the target has no box in
    /// its layout result.
    /// </remarks>
    private void InvokePointer(ElementNode target, string eventName, float x, float y)
    {
        if (!target.TryGetEventHandler(eventName, out var handler)
            || handler is null)
        {
            return;
        }

        var layout = LayoutFor(target);

        if (layout is null || !layout.TryGetBox(target, out var box))
        {
            return;
        }

        var painted = PaintedBorderBox(box);
        var modifiers = CurrentInputModifiers();
        var localX = x - painted.X;
        var localY = y - painted.Y;

        PointerEvent pointerEvent = eventName switch
        {
            "pointerdown" => new PointerDownEvent(x, y, localX, localY, 0, modifiers),
            "pointermove" => new PointerMoveEvent(x, y, localX, localY, modifiers: modifiers),
            "pointerup" => new PointerUpEvent(x, y, localX, localY, 0, modifiers),
            _ => new PointerEvent(eventName, x, y, localX, localY, 0, modifiers)
        };

        pointerEvent.Target = target;
        pointerEvent.CurrentTarget = target;

        try
        {
            if (pointerEvent.TryInvoke(handler))
            {
                return;
            }

            if (handler is Action<float, float> action)
            {
                action(localX, localY);
            }
            else
            {
                handler.DynamicInvoke(localX, localY);
            }
        }
        catch
        {
            // A host event must not tear down the frame loop.
        }
    }

    /// <summary>
    /// Walks from a hit element up to the nearest ancestor that handles a
    /// context-menu event.
    /// </summary>
    /// <param name="element">The hit element, or <see langword="null"/>.</param>
    /// <param name="handler">Receives the registered handler, or <see langword="null"/>.</param>
    /// <returns>The handling element, or <see langword="null"/> when nobody handles it.</returns>
    /// <remarks>
    /// Both <see cref="ContextMenuEvent"/> handlers and the older
    /// two-coordinate <c>Action&lt;float, float&gt;</c> shape are accepted, so
    /// hosts built against the earlier API keep working.
    /// </remarks>
    private static ElementNode? FindContextMenuTarget(ElementNode? element, out Delegate? handler)
    {
        for (var node = (IgniteSupportedDomNode?)element; node is not null; node = node.Parent)
        {
            if (node is ElementNode current
                && current.TryGetEventHandler("contextmenu", out var candidate)
                && candidate is Action<ContextMenuEvent>
                    or Action<float, float>
                    or Action<MouseEvent>
                    or Action<Event>)
            {
                handler = candidate;
                return current;
            }
        }

        handler = null;
        return null;
    }

    /// <summary>
    /// Dispatches a right-button context-menu event to the handling element.
    /// </summary>
    /// <param name="currentTarget">The element whose handler runs.</param>
    /// <param name="target">The deepest element under the pointer.</param>
    /// <param name="handler">The registered handler.</param>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <remarks>
    /// Coordinates are translated into <paramref name="currentTarget"/>'s painted
    /// border box, matching the pointer-event contract. The event object also
    /// carries the original window coordinates for positioning a menu.
    /// </remarks>
    private void InvokeContextMenu(ElementNode currentTarget, ElementNode target, Delegate handler, float x, float y)
    {
        var layout = LayoutFor(currentTarget);

        if (layout is null || !layout.TryGetBox(currentTarget, out var box))
        {
            return;
        }

        var painted = PaintedBorderBox(box);
        var localX = x - painted.X;
        var localY = y - painted.Y;
        var contextMenuEvent = new ContextMenuEvent(target, currentTarget, localX, localY, x, y, CurrentInputModifiers());

        try
        {
            if (contextMenuEvent.TryInvoke(handler))
            {
                return;
            }

            if (handler is Action<float, float> legacy)
            {
                legacy(localX, localY);
            }
            else
            {
                handler.DynamicInvoke(localX, localY);
            }
        }
        catch
        {
            // A host event must not tear down the frame loop.
        }
    }

    /// <summary>Finds the nearest ancestor marked as draggable.</summary>
    /// <param name="element">The hit element, or <see langword="null"/>.</param>
    /// <returns>The draggable element, or <see langword="null"/>.</returns>
    private static ElementNode? FindDraggable(ElementNode? element)
    {
        for (var node = (IgniteSupportedDomNode?)element; node is not null; node = node.Parent)
        {
            if (node is ElementNode current
                && current.TryGetAttribute("draggable", out var value)
                && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }
        }

        return null;
    }

    /// <summary>Finds the nearest ancestor that handles a drag event.</summary>
    /// <param name="element">The hit element, or <see langword="null"/>.</param>
    /// <param name="eventName">The handler key, such as <c>dragover</c>.</param>
    /// <returns>The handling element, or <see langword="null"/>.</returns>
    private static ElementNode? FindDragTarget(ElementNode? element, string eventName)
    {
        for (var node = (IgniteSupportedDomNode?)element; node is not null; node = node.Parent)
        {
            if (node is ElementNode current
                && current.TryGetEventHandler(eventName, out var handler)
                && handler is Action<DragEvent> or Action<MouseEvent> or Action<Event>)
            {
                return current;
            }
        }

        return null;
    }

    /// <summary>
    /// Dispatches a drag event to the nearest handler at or above an element.
    /// </summary>
    /// <param name="element">The starting element, or <see langword="null"/>.</param>
    /// <param name="eventName">The handler key, such as <c>drop</c>.</param>
    /// <param name="dragEvent">The event payload to fill in and dispatch.</param>
    /// <remarks>
    /// Bubbling stops at the first handler, matching the host's other DOM-style
    /// events. Exceptions are swallowed so a bad handler cannot tear down the frame
    /// loop. Local coordinates are recomputed for the handled element.
    /// </remarks>
    private void InvokeDrag(ElementNode? element, string eventName, DragEvent dragEvent)
    {
        for (var node = (IgniteSupportedDomNode?)element; node is not null; node = node.Parent)
        {
            if (node is not ElementNode current
                || !current.TryGetEventHandler(eventName, out var handler)
                || handler is null)
            {
                continue;
            }

            dragEvent.Target = current;
            dragEvent.CurrentTarget = current;
            var layout = LayoutFor(current);

            if (layout is not null && layout.TryGetBox(current, out var box))
            {
                var painted = PaintedBorderBox(box);
                dragEvent.LocalX = dragEvent.ClientX - painted.X;
                dragEvent.LocalY = dragEvent.ClientY - painted.Y;
            }
            else
            {
                dragEvent.LocalX = 0;
                dragEvent.LocalY = 0;
            }

            try
            {
                if (!dragEvent.TryInvoke(handler))
                {
                    handler.DynamicInvoke(dragEvent);
                }
            }
            catch
            {
                // A host event must not tear down the frame loop.
            }

            return;

        }
    }

    /// <summary>
    /// Starts a drag after the press has moved past the threshold.
    /// </summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    private void BeginDrag(float x, float y)
    {
        CancelLongPress();
        _dragPending = false;
        var source = _dragSource;

        if (source is null || _dragData is null || !IsLiveNode(source))
        {
            ClearDragState();
            return;
        }

        CaptureDragGhost(source);

        var start = new DragEvent("dragstart", _dragData, x, y, source)
        {
            Target = source
        };
        InvokeDrag(source, "dragstart", start);

        if (start.Cancel)
        {
            ClearDragState();
            return;
        }

        _dragActive = true;
        _pointerTarget = null;
        _pressed = null;
        _selectionDragging = false;
        _selectionDragged = false;
        SetActive(null);
    }

    /// <summary>
    /// Dispatches <c>drag</c> on the source and the enter/over/leave events on the
    /// element under the pointer.
    /// </summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    private void UpdateDrag(float x, float y)
    {
        var source = _dragSource;
        var data = _dragData;

        if (source is null || data is null)
        {
            ClearDragState();
            return;
        }

        var hit = HitTest(x, y);
        var over = FindDragTarget(hit, "dragover")
            ?? FindDragTarget(hit, "drop")
            ?? FindDragTarget(hit, "dragenter");

        if (!ReferenceEquals(over, _dragOver))
        {
            if (_dragOver is not null)
            {
                InvokeDrag(_dragOver, "dragleave", new DragEvent("dragleave", data, x, y, source)
                {
                    Target = _dragOver
                });
            }

            _dragOver = over;

            if (_dragOver is not null)
            {
                data.DropEffect = "move";
                InvokeDrag(_dragOver, "dragenter", new DragEvent("dragenter", data, x, y, source)
                {
                    Target = _dragOver
                });
            }
        }

        if (_dragOver is not null)
        {
            // Each target sees the browser default, then may set copy/move/none.
            data.DropEffect = "move";
            InvokeDrag(_dragOver, "dragover", new DragEvent("dragover", data, x, y, source)
            {
                Target = _dragOver
            });
        }

        InvokeDrag(source, "drag", new DragEvent("drag", data, x, y, source)
        {
            Target = source
        });
    }

    /// <summary>
    /// Finishes a drag, optionally dispatching <c>drop</c>, then always
    /// <c>dragend</c> on the source.
    /// </summary>
    /// <param name="cancel">True to skip the drop, for example on a missed release.</param>
    private void EndDrag(bool cancel)
    {
        var source = _dragSource;
        var data = _dragData ?? new DataTransfer();

        if (!cancel
            && source is not null
            && _dragData is not null
            && _dragOver is not null
            && IsLiveNode(_dragOver))
        {
            InvokeDrag(_dragOver, "drop", new DragEvent("drop", data, _mouseX, _mouseY, source)
            {
                Target = _dragOver
            });
        }

        if (source is not null && IsLiveNode(source))
        {
            InvokeDrag(source, "dragend", new DragEvent("dragend", data, _mouseX, _mouseY, source)
            {
                Target = source
            });
        }

        ClearDragState();
    }

    /// <summary>Clears every field owned by the drag interaction.</summary>
    private void ClearDragState()
    {
        _dragSource = null;
        _dragData = null;
        _dragPending = false;
        _dragActive = false;
        _dragOver = null;
        _dragGhostActive = false;
        _dragGhostText = "";
    }

    /// <summary>
    /// Captures a browser-style drag image from the source element. The box,
    /// background, border and text are recorded once at drag start; the image
    /// itself is painted from the overlay display list so it never affects
    /// layout or hit testing while the pointer moves.
    /// </summary>
    /// <param name="source">The draggable element that started the drag.</param>
    private void CaptureDragGhost(ElementNode source)
    {
        _dragGhostActive = false;
        _dragGhostText = "";

        if (LayoutForNode(source) is not { } layout
            || !layout.TryGetBox(source, out var box))
        {
            return;
        }

        var rect = PaintedBorderBox(box);

        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        var style = box.Style;
        var background = NearestBackground(source, layout);

        var text = DragGhostLabel(source);

        if (text.Length == 0)
        {
            return;
        }

        _dragGhostBackground = background;
        _dragGhostBorder = style.ResolveBorderColor(style.BorderColorTop);
        _dragGhostTextColor = style.Color == ComputedStyle.CurrentColor ? 0xFF202124 : style.Color;
        _dragGhostFontFamily = string.IsNullOrWhiteSpace(style.FontFamily) ? "Segoe UI" : style.FontFamily;
        _dragGhostWidth = Math.Clamp(rect.Width, 96, 280);
        _dragGhostHeight = Math.Clamp(rect.Height, 28, 72);
        _dragGhostOffsetX = Math.Clamp(_dragStartX - rect.X, 0, Math.Max(0, rect.Width));
        _dragGhostOffsetY = Math.Clamp(_dragStartY - rect.Y, 0, Math.Max(0, rect.Height));
        _dragGhostText = text;
        _dragGhostActive = true;
    }

    /// <summary>
    /// Finds the first opaque background at or above the source. Palette rows are
    /// often transparent, so this keeps the drag image looking like a real tile
    /// instead of a floating white rectangle.
    /// </summary>
    private static uint NearestBackground(ElementNode source, LayoutResult layout)
    {
        for (var node = (IgniteSupportedDomNode?)source; node is not null; node = node.Parent)
        {
            if (node is ElementNode element
                && layout.TryGetBox(element, out var box)
                && (box.Style.BackgroundColor >> 24) != 0)
            {
                return box.Style.BackgroundColor;
            }
        }

        return 0xFFF7F8FA;
    }

    /// <summary>
    /// Picks the cleanest available label for a drag image. Applications can set
    /// <c>data-drag-label</c>; aria labels and titles are sensible fallbacks, and
    /// the element's text is the final option.
    /// </summary>
    private static string DragGhostLabel(ElementNode source)
    {
        foreach (var name in new[] { "data-drag-label", "aria-label", "title" })
        {
            if (source.TryGetAttribute(name, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return Shorten(Flatten(value), 46);
            }
        }

        return Shorten(Flatten(source.TextContent), 46);
    }

    /// <summary>Collapses whitespace and removes control characters from a label.</summary>
    private static string Flatten(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var builder = new System.Text.StringBuilder(value.Length);
        var space = false;

        foreach (var ch in value)
        {
            if (char.IsControl(ch) && ch is not '\n' and not '\r' and not '\t')
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                space = true;
                continue;
            }

            if (space && builder.Length > 0)
            {
                builder.Append(' ');
            }

            space = false;
            builder.Append(ch);
        }

        return builder.ToString().Trim();
    }

    private static string Shorten(string value, int limit) =>
        value.Length <= limit ? value : value[..(limit - 1)].TrimEnd() + "…";

    /// <summary>
    /// Selects an app element from an inspect-mode pick, expands the tree to it and
    /// requests that it be scrolled into view.
    /// </summary>
    /// <param name="element">The picked application element.</param>
    /// <remarks>
    /// Turns inspect mode off after a pick, clears the hover highlight and forces
    /// the inspector to rebuild. <see cref="DevToolsState.ScrollSelectedIntoView"/>
    /// is consumed by the next frame, which calls
    /// <see cref="ScrollDevToolsSelectionIntoView"/>.
    /// </remarks>
    private void SelectInspectElement(ElementNode element)
    {
        _devTools.Selected = element;
        _devTools.Hovered = null;
        _devTools.InspectMode = false;
        InspectorPanel.ExpandPathTo(_devTools, element);

        _devTools.Refresh();
        _lastDevToolsVersion = -1;
        _needsLayout = true;
        _devTools.ScrollSelectedIntoView = true;
    }

    /// <summary>
    /// Scrolls the inspector's DOM tree pane so the selected row is centred.
    /// </summary>
    /// <remarks>
    /// Finds the row by its <c>dt-tree-selected</c> class, walks up to the nearest
    /// vertical scroll container and sets its offset directly, clamped to its range.
    /// The offset is applied immediately without smooth scrolling because this is a
    /// programmatic reveal. Uses the inspector layout when docked and the app layout
    /// when the inspector is composed into the app.
    /// </remarks>
    private void ScrollDevToolsSelectionIntoView()
    {
        var root = _devToolsRoot ?? _root;
        var layout = _devToolsLayout ?? _layoutResult;

        if (root is null || layout is null)
        {
            return;
        }

        var row = FindByClass(root, "dt-tree-selected");

        if (row is null || !layout.TryGetBox(row, out var rowBox))
        {
            return;
        }

        var pane = rowBox.Parent;

        while (pane is not null
            && !(pane.IsScrollContainer
                && pane.Style.OverflowY is Overflow.Auto or Overflow.Scroll))
        {
            pane = pane.Parent;
        }

        if (pane is null)
        {
            return;
        }

        var max = MathF.Max(0, pane.ScrollHeight - pane.ClientHeight);
        var target = rowBox.BorderBox.Y
            - pane.ContentBox.Y
            - (pane.ClientHeight - rowBox.BorderBox.Height) / 2f;
        pane.Node.ScrollOffsetY = Math.Clamp(target, 0, max);

        if (_devToolsLayout is not null)
        {
            _needsDevToolsPaint = true;
        }
        else
        {
            _needsPaint = true;
        }
    }

    /// <summary>
    /// Replaces a cached ancestor chain and applies the new state to every element
    /// in it.
    /// </summary>
    /// <param name="chain">The list holding the previous chain; cleared and refilled.</param>
    /// <param name="element">The leaf element, or <see langword="null"/> to clear only.</param>
    /// <param name="apply">Sets the state on one element.</param>
    /// <param name="clear">Clears the state on one element.</param>
    /// <remarks>
    /// The chain always runs leaf-first up to the root element. Every old entry is
    /// cleared before the new chain is built, so a move between two branches cannot
    /// leave a stale hover/active flag behind.
    /// </remarks>
    private static void SetChainState(
        List<ElementNode> chain,
        ElementNode? element,
        Action<ElementNode> apply,
        Action<ElementNode> clear)
    {
        for (var i = 0; i < chain.Count; i++)
        {
            clear(chain[i]);
        }

        chain.Clear();

        var node = element;

        while (node is not null)
        {
            chain.Add(node);
            apply(node);
            node = node.Parent as ElementNode;
        }
    }

    /// <summary>Finds the element under a window point.</summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <returns>
    /// The topmost element at the point, or <see langword="null"/> when the point is
    /// outside every box.
    /// </returns>
    /// <remarks>
    /// Text and other non-element boxes resolve to their nearest element ancestor.
    /// </remarks>
    private ElementNode? HitTest(float x, float y)
    {
        var box = HitTestBox(x, y);
        var node = box?.Node;
        return node as ElementNode ?? FindElement(node);
    }

    /// <summary>Finds the box under a window point, giving a docked inspector priority.</summary>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <returns>The topmost box, or <see langword="null"/>.</returns>
    /// <remarks>
    /// The inspector is composited above the app but lives in a separate box tree, so
    /// it is tested first. A hit on the inspector's root is treated as a miss: the
    /// root covers the whole window and would otherwise swallow every app click.
    /// </remarks>
    private LayoutBox? HitTestBox(float x, float y)
    {
        // The inspector is composited above the app but lives in its own box
        // tree, so it gets first refusal on pointer input.
        if (_settings.EnableDevTools
            && _devTools.Visible
            && _devTools.Dock != DevToolsDock.Window
            && _devToolsLayout?.Root is { } devRoot)
        {
            var devHit = HitTestRoot(devRoot, x, y);

            if (devHit is not null && !ReferenceEquals(devHit, devRoot))
            {
                return devHit;
            }
        }

        if (_layoutResult?.Root is not { } root)
        {
            return null;
        }

        return HitTestRoot(root, x, y);
    }

    /// <summary>
    /// Tests a point against a root box after first testing <c>position: fixed</c>
    /// boxes.
    /// </summary>
    /// <param name="root">The root of the box tree to test.</param>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <returns>The topmost hit box, or <see langword="null"/>.</returns>
    /// <remarks>
    /// Fixed boxes paint after the normal tree, so they are tested first, in reverse
    /// paint order, and with zero scroll offset so an ancestor's scroll cannot move
    /// them. The normal tree is then walked with fixed boxes skipped.
    /// </remarks>
    private LayoutBox? HitTestRoot(LayoutBox root, float x, float y)
    {
        if (ReferenceEquals(root, _layoutResult?.Root))
        {
            if (!ReferenceEquals(_hitFixedBoxesResult, _layoutResult))
            {
                _hitFixedBoxes.Clear();
                CollectFixedBoxes(root, _hitFixedBoxes);
                _hitFixedBoxesResult = _layoutResult;
            }
        }
        else
        {
            _hitFixedBoxes.Clear();
            CollectFixedBoxes(root, _hitFixedBoxes);
        }

        // Fixed boxes are painted after the normal tree, so they are tested
        // first and in reverse order. Starting at the fixed box with the
        // identity transform also keeps ancestor scroll and transforms out of
        // the hit test.
        for (var i = _hitFixedBoxes.Count - 1; i >= 0; i--)
        {
            var hit = HitTestBox(_hitFixedBoxes[i], x, y, Matrix3x2.Identity, skipFixed: false);

            if (hit is not null)
            {
                return hit;
            }
        }

        return HitTestBox(root, x, y, Matrix3x2.Identity, skipFixed: true);
    }

    /// <summary>
    /// Collects fixed-position boxes in paint order, skipping invisible subtrees.
    /// </summary>
    /// <param name="box">Subtree root.</param>
    /// <param name="boxes">Accumulator; not cleared.</param>
    /// <remarks>Hidden and <c>display: none</c> subtrees contribute no fixed boxes.</remarks>
    private static void CollectFixedBoxes(LayoutBox box, List<LayoutBox> boxes)
    {
        if (box.Style.Display == Display.None
            || box.Style.Visibility is Visibility.Hidden or Visibility.Collapse)
        {
            return;
        }

        if (box.IsFixed)
        {
            boxes.Add(box);
        }

        for (var i = 0; i < box.Children.Count; i++)
        {
            CollectFixedBoxes(box.Children[i], boxes);
        }
    }

    /// <summary>
    /// Recursively hit-tests a box subtree in reverse paint order.
    /// </summary>
    /// <param name="box">Subtree root.</param>
    /// <param name="x">Pointer X in window CSS pixels.</param>
    /// <param name="y">Pointer Y in window CSS pixels.</param>
    /// <param name="worldToLocal">
    /// Accumulated inverse transform mapping window points into this box's
    /// unscrolled, untransformed layout space.
    /// </param>
    /// <param name="skipFixed">Skip fixed-position boxes, which are tested separately.</param>
    /// <returns>The deepest hit box, or <see langword="null"/>.</returns>
    /// <remarks>
    /// <para>
    /// Layout boxes keep unscrolled, untransformed coordinates. Every containment
    /// test therefore maps the pointer through the accumulated scroll and CSS
    /// transform chain first. Scroll containers clip their children to the padding
    /// box and add their own offset before recursing.
    /// </para>
    /// <para>
    /// A <c>display: contents</c> box has no geometry of its own: it is never
    /// rejected for an empty border box, and it is never returned, so it cannot
    /// swallow a point meant for a sibling.
    /// </para>
    /// </remarks>
    private LayoutBox? HitTestBox(
        LayoutBox box,
        float x,
        float y,
        Matrix3x2 worldToLocal,
        bool skipFixed)
    {
        if (box.Style.Display == Display.None || box.Style.Visibility is Visibility.Hidden or Visibility.Collapse)
        {
            return null;
        }

        if (skipFixed && box.IsFixed)
        {
            return null;
        }

        var style = box.Style;
        var border = box.BorderBox;

        // CSS transforms are paint-time matrices. A hit test must invert them
        // before comparing the pointer with the box's unscaled layout geometry;
        // otherwise a scaled canvas highlights the element above the cursor.
        if (style.Transform is { } transform && !transform.IsIdentity)
        {
            var matrix = transform.Resolve(border.Width, border.Height, in _lengthContext);

            if (!matrix.IsIdentity)
            {
                float originX = border.X + style.TransformOriginX.ResolveOr(
                    in _lengthContext, border.Width, border.Width * 0.5f);
                float originY = border.Y + style.TransformOriginY.ResolveOr(
                    in _lengthContext, border.Height, border.Height * 0.5f);
                var centered = Matrix3x2.CreateTranslation(-originX, -originY)
                               * matrix
                               * Matrix3x2.CreateTranslation(originX, originY);

                if (Matrix3x2.Invert(centered, out var inverse))
                {
                    worldToLocal *= inverse;
                }
            }
        }

        var local = Vector2.Transform(new Vector2(x, y), worldToLocal);

        // A display:contents box has no box of its own; its children are laid
        // out in the parent. Never reject a point against its (often empty)
        // border box or the children can never be hit.
        var isContents = box.IsContents || style.Display == Display.Contents;

        // Clipping containers reject points outside their padding box before
        // their subtree is considered. Everything else keeps descending even
        // when the point lies outside the box: an absolutely positioned
        // dropdown menu, for example, paints outside the cell that placed it
        // and must still receive pointer input.
        if (!isContents && box.IsScrollContainer)
        {
            if (!box.PaddingBox.Contains(local.X, local.Y))
            {
                return null;
            }

            // Child layout coordinates are unscrolled. Convert the pointer into
            // that space by adding the container's scroll offset back in.
            worldToLocal *= Matrix3x2.CreateTranslation(box.ScrollOffsetX, box.ScrollOffsetY);
        }

        var inside = (isContents || border.Contains(local.X, local.Y))
            && style.PointerEvents != PointerEvents.None;

        // Pointer-events: none makes this box transparent to input but still
        // lets an explicitly interactive child opt back in. Positive z-index
        // subtrees paint above their static siblings (dropdown popups are the
        // common case), so test those first rather than relying on DOM order.
        List<(LayoutBox Box, int Index, int Z)>? promoted = null;

        for (var i = 0; i < box.Children.Count; i++)
        {
            var child = box.Children[i];
            int z = MaxPromotedZ(child);

            if (z > 0)
            {
                promoted ??= [];
                promoted.Add((child, i, z));
            }
        }

        if (promoted is not null)
        {
            promoted.Sort(static (left, right) =>
            {
                int byZ = right.Z.CompareTo(left.Z);
                return byZ != 0 ? byZ : right.Index.CompareTo(left.Index);
            });

            foreach (var entry in promoted)
            {
                var hit = HitTestBox(entry.Box, x, y, worldToLocal, skipFixed);

                if (hit is not null)
                {
                    return hit;
                }
            }
        }

        for (var i = box.Children.Count - 1; i >= 0; i--)
        {
            if (promoted is not null && promoted.Exists(entry => entry.Index == i))
            {
                continue;
            }

            var hit = HitTestBox(box.Children[i], x, y, worldToLocal, skipFixed);

            if (hit is not null)
            {
                return hit;
            }
        }

        // Only the box's own border box makes the box itself a hit. A contents
        // box has no geometry of its own. Returning it would make it swallow
        // points that belong to a later sibling (for example the disclosure
        // triangle next to a tree row's content fragment).
        return inside && !isContents ? box : null;
    }

    /// <summary>
    /// Returns the highest positive z-index in a subtree, or zero when none is
    /// promoted. Hit testing uses this to test popovers before static siblings.
    /// </summary>
    /// <remarks>
    /// Fixed boxes are tested separately, and boxes with <c>pointer-events: none</c>
    /// cannot receive the pointer themselves. Counting either one here would let a
    /// hidden tooltip promote its whole ancestor subtree above a real modal overlay,
    /// which made palette, dialog and menu rows fall through to the content below.
    /// Interactive children of a transparent box are still inspected.
    /// </remarks>
    private static int MaxPromotedZ(LayoutBox box)
    {
        int z = 0;

        if (!box.IsFixed && box.Style.PointerEvents != PointerEvents.None)
        {
            z = box.Style.HasZIndex && box.Style.ZIndex > 0 ? box.Style.ZIndex : 0;
        }

        for (var i = 0; i < box.Children.Count; i++)
        {
            z = Math.Max(z, MaxPromotedZ(box.Children[i]));
        }

        return z;
    }

    /// <summary>Climbs from a node to the nearest element ancestor, including itself.</summary>
    /// <param name="node">Starting node; may be <see langword="null"/>.</param>
    /// <returns>The nearest <see cref="ElementNode"/>, or <see langword="null"/>.</returns>
    private static ElementNode? FindElement(IgniteSupportedDomNode? node)
    {
        while (node is not null)
        {
            if (node is ElementNode element)
            {
                return element;
            }

            node = node.Parent;
        }

        return null;
    }

    /// <summary>
    /// Walks up from a hit box to the container that should consume a wheel event.
    /// </summary>
    /// <param name="box">The box under the pointer, or <see langword="null"/>.</param>
    /// <param name="vertical">Vertical wheel delta; zero when the wheel is horizontal only.</param>
    /// <param name="horizontal">
    /// Horizontal wheel delta; zero when the wheel is vertical only.
    /// </param>
    /// <returns>The best scroll container, or <see langword="null"/> for none.</returns>
    /// <remarks>
    /// A container qualifies only when the CSS overflow allows user scrolling on the
    /// requested axis and it actually overflows; this keeps <c>overflow: hidden</c>
    /// boxes, such as a text input clipping its text, from swallowing the wheel. If
    /// no ancestor overflows on the requested axis, the nearest user-scrollable
    /// ancestor is returned so scrolling still lands somewhere sensible.
    /// </remarks>
    private static LayoutBox? FindScrollContainer(LayoutBox? box, float vertical, float horizontal)
    {
        var firstScrollContainer = (LayoutBox?)null;

        while (box is not null)
        {
            if (box.IsScrollContainer)
            {
                // overflow:hidden/clip creates a scroll container for clipping
                // but the user cannot scroll it. Skipping those keeps a text
                // input (which clips its text) from swallowing the wheel.
                var userScrollY = box.Style.OverflowY is Overflow.Auto or Overflow.Scroll;
                var userScrollX = box.Style.OverflowX is Overflow.Auto or Overflow.Scroll;

                if (userScrollX || userScrollY)
                {
                    firstScrollContainer ??= box;

                    if ((vertical != 0 && userScrollY && box.ScrollHeight > box.ClientHeight + 0.5f)
                        || (horizontal != 0 && userScrollX && box.ScrollWidth > box.ClientWidth + 0.5f))
                    {
                        return box;
                    }
                }
            }

            box = box.Parent;
        }

        return firstScrollContainer;
    }

    /// <summary>
    /// Dispatches a DOM-style event to the nearest handler at or above an element.
    /// </summary>
    /// <param name="element">The target, or <see langword="null"/> for no dispatch.</param>
    /// <param name="eventName">The handler key, such as <c>click</c> or <c>change</c>.</param>
    /// <param name="value">
    /// Optional payload passed to string handlers; <see langword="null"/> invokes a
    /// parameterless handler instead.
    /// </param>
    /// <param name="modifiers">The modifier keys held when a key event is dispatched.</param>
    /// <param name="repeat">
    /// Whether a keyboard event is an auto-repeat of a held key.
    /// </param>
    /// <remarks>
    /// <para>
    /// Bubbling is modelled by walking parents and invoking only the first handler
    /// found, so an event never fires twice. Delegate shapes are matched against
    /// <see cref="Action"/> and <see cref="Action{T}"/> of <see cref="string"/>,
    /// falling back to dynamic invocation for anything else.
    /// </para>
    /// <para>
    /// Handler exceptions are swallowed deliberately: a throwing app handler must not
    /// tear down the frame loop. The trade-off is that a bug in a handler is silent.
    /// </para>
    /// </remarks>
    private void Invoke(
        ElementNode? element,
        string eventName,
        string? value = null,
        KeyModifiers modifiers = KeyModifiers.None,
        bool repeat = false)
    {
        IgniteSupportedDomNode? node = element;

        while (node is not null)
        {
            if (node is ElementNode current
                && current.TryGetEventHandler(eventName, out var handler)
                && handler is not null)
            {
                try
                {
                    var uiEvent = CreateEvent(eventName, value, modifiers, repeat);
                    PrepareEvent(uiEvent, element, current);

                    if (uiEvent.TryInvoke(handler))
                    {
                        return;
                    }

                    if (handler is Action action)
                    {
                        action();
                    }
                    else if (value is not null && handler is Action<string> stringAction)
                    {
                        stringAction(value);
                    }
                    else if (value is null)
                    {
                        handler.DynamicInvoke();
                    }
                    else
                    {
                        handler.DynamicInvoke(value);
                    }
                }
                catch
                {
                    // A host event must not tear down the frame loop.
                }

                return;
            }

            node = node.Parent;
        }
    }

    /// <summary>
    /// Creates the concrete payload for a named event.
    /// </summary>
    private Event CreateEvent(string eventName, string? value, KeyModifiers modifiers, bool repeat)
    {
        var mouseModifiers = modifiers == KeyModifiers.None
            ? CurrentInputModifiers()
            : modifiers;

        return eventName switch
        {
            "click" => new ClickEvent(_mouseX, _mouseY, 0, 0, 0, mouseModifiers),
            "mousedown" => new MouseDownEvent(_mouseX, _mouseY, 0, 0, 0, mouseModifiers),
            "mouseup" => new MouseUpEvent(_mouseX, _mouseY, 0, 0, 0, mouseModifiers),
            "mouseover" => new MouseOverEvent(_mouseX, _mouseY, 0, 0, mouseModifiers),
            "mouseout" => new MouseOutEvent(_mouseX, _mouseY, 0, 0, mouseModifiers),
            "input" => new InputEvent(value ?? string.Empty),
            "change" => new ChangeEvent(value ?? string.Empty),
            "paste" => new PasteEvent(value ?? string.Empty),
            "submit" => new SubmitEvent(),
            "keydown" => new KeyDownEvent(value ?? string.Empty, modifiers, value, repeat),
            "focus" => new FocusEvent(),
            "blur" => new BlurEvent(),
            "play" => new PlayEvent(),
            "pause" => new PauseEvent(),
            "ended" => new EndedEvent(),
            _ => new Event(eventName)
        };
    }

    /// <summary>
    /// Fills in the target chain and element-local pointer coordinates.
    /// </summary>
    private void PrepareEvent(Event uiEvent, ElementNode? target, ElementNode currentTarget)
    {
        uiEvent.Target = target;
        uiEvent.CurrentTarget = currentTarget;

        if (uiEvent is not MouseEvent mouse)
        {
            return;
        }

        var layout = LayoutFor(currentTarget);

        if (layout is not null && layout.TryGetBox(currentTarget, out var box))
        {
            var painted = PaintedBorderBox(box);
            mouse.LocalX = _mouseX - painted.X;
            mouse.LocalY = _mouseY - painted.Y;
        }
    }

    /// <summary>Reads the current pointer modifiers from the input snapshot.</summary>
    private static KeyModifiers CurrentInputModifiers()
    {
        var modifiers = KeyModifiers.None;

        if (InputState.Control)
        {
            modifiers |= KeyModifiers.Control;
        }

        if (InputState.Shift)
        {
            modifiers |= KeyModifiers.Shift;
        }

        if (InputState.Alt)
        {
            modifiers |= KeyModifiers.Alt;
        }

        return modifiers;
    }

    /// <summary>
    /// Dispatches a media <c>timeupdate</c> event with its playback position.
    /// </summary>
    private static void InvokeTimeUpdate(ElementNode element, float time)
    {
        if (!element.TryGetEventHandler("timeupdate", out var handler) || handler is null)
        {
            return;
        }

        var timeUpdateEvent = new TimeUpdateEvent(time)
        {
            Target = element,
            CurrentTarget = element
        };

        try
        {
            if (timeUpdateEvent.TryInvoke(handler))
            {
                return;
            }

            if (handler is Action<float> action)
            {
                action(time);
            }
            else
            {
                handler.DynamicInvoke(time);
            }
        }
        catch
        {
            // A host event must not tear down the frame loop.
        }
    }

    /// <summary>
    /// Dispatches a DOM-style event carrying two numeric values to the nearest
    /// handler at or above an element.
    /// </summary>
    /// <param name="element">The target, or <see langword="null"/> for no dispatch.</param>
    /// <param name="eventName">The handler key, such as <c>scroll</c>.</param>
    /// <param name="x">The first value, typically a horizontal delta.</param>
    /// <param name="y">The second value, typically a vertical delta.</param>
    /// <remarks>
    /// The parent walk and exception handling match the other
    /// <see cref="Invoke(ElementNode?, string, string?, KeyModifiers, bool)"/> overload: only the nearest
    /// handler runs, so an event never fires twice, and a throwing handler cannot
    /// tear down the frame loop.
    /// </remarks>
    private void Invoke(ElementNode? element, string eventName, float x, float y)
    {
        IgniteSupportedDomNode? node = element;

        while (node is not null)
        {
            if (node is ElementNode current
                && current.TryGetEventHandler(eventName, out var handler)
                && handler is not null)
            {
                try
                {
                    var uiEvent = eventName == "scroll"
                        ? new ScrollEvent(x, y, CurrentInputModifiers())
                        : new Event(eventName);

                    uiEvent.Target = element;
                    uiEvent.CurrentTarget = current;

                    if (uiEvent.TryInvoke(handler))
                    {
                        return;
                    }

                    if (handler is Action<float, float> action)
                    {
                        action(x, y);
                    }
                    else
                    {
                        handler.DynamicInvoke(x, y);
                    }
                }
                catch
                {
                    // A host event must not tear down the frame loop.
                }

                return;
            }

            node = node.Parent;
        }
    }

    /// <summary>
    /// Reads an attribute, treating a missing attribute as <see langword="null"/>.
    /// </summary>
    /// <param name="element">The element to read.</param>
    /// <param name="name">The attribute name.</param>
    /// <returns>The attribute value, or <see langword="null"/> when absent.</returns>
    private static string? GetAttribute(ElementNode element, string name)
    {
        return element.TryGetAttribute(name, out var value) ? value : null;
    }

    /// <summary>
    /// Resolves the corner shape used to mask the native window for this frame.
    /// </summary>
    /// <param name="width">Client width in CSS pixels.</param>
    /// <param name="height">Client height in CSS pixels.</param>
    /// <returns>
    /// The radii to apply, or <see cref="CornerRadius.Zero"/> for a square
    /// window.
    /// </returns>
    /// <remarks>
    /// An explicit <see cref="WindowSettings.CornerRadius"/> wins. Otherwise a
    /// frameless window derives its shape from the root element's resolved
    /// <c>border-radius</c>, which lets a stylesheet own the window geometry.
    /// Radii are clamped to half the smaller window dimension, matching the CSS
    /// rule that stops opposite corners from overlapping. Full-screen windows
    /// are never rounded.
    /// </remarks>
    private CornerRadius ResolveWindowCorners(int width, int height)
    {
        if (_settings.FullScreen)
        {
            return CornerRadius.Zero;
        }

        CornerRadius corners;

        if (_settings.CornerRadius.HasValue)
        {
            corners = _settings.CornerRadius.Value;
        }
        else if (_settings.Frameless && _layoutResult?.Root is { } root)
        {
            corners = root.Radius;
        }
        else
        {
            return CornerRadius.Zero;
        }

        if (corners.IsZero)
        {
            return CornerRadius.Zero;
        }

        var max = MathF.Min(width, height) * 0.5f;

        return new CornerRadius(
            Math.Clamp(corners.TopLeft, 0, max),
            Math.Clamp(corners.TopRight, 0, max),
            Math.Clamp(corners.BottomRight, 0, max),
            Math.Clamp(corners.BottomLeft, 0, max));
    }

    /// <summary>
    /// Keeps the native Win32 window region in sync with the resolved corner
    /// radii.
    /// </summary>
    /// <param name="corners">The radii that mask the window this frame.</param>
    /// <param name="width">Client width in CSS pixels.</param>
    /// <param name="height">Client height in CSS pixels.</param>
    /// <param name="dpi">Device-to-CSS-pixel ratio used to scale the radii.</param>
    /// <remarks>
    /// <para>
    /// The framebuffer mask already cuts the content to the rounded outline. The
    /// native region is what gives decorated windows rounded title-bar corners and
    /// keeps the shape visible on systems that do not support per-pixel
    /// framebuffer transparency.
    /// </para>
    /// <para>
    /// Maximized and full-screen windows are left to the platform, so the region
    /// is cleared for them. The call is skipped when the radii, client size and DPI
    /// are unchanged, which keeps per-frame cost to a few field comparisons.
    /// </para>
    /// </remarks>
    private void SyncWindowRegion(CornerRadius corners, int width, int height, float dpi)
    {
        if (!OperatingSystem.IsWindows() || NativeWindow is not { } window)
        {
            return;
        }

        if (window.WindowState is WindowState.Maximized or WindowState.Fullscreen)
        {
            corners = CornerRadius.Zero;
        }

        if (corners == _windowRegionCorners
            && width == _windowRegionWidth
            && height == _windowRegionHeight
            && MathF.Abs(dpi - _windowRegionDpi) <= 0.001f)
        {
            return;
        }

        _windowRegionCorners = corners;
        _windowRegionWidth = width;
        _windowRegionHeight = height;
        _windowRegionDpi = dpi;

        var hwnd = window.Native?.Win32?.Hwnd ?? 0;

        if (corners.IsZero)
        {
            // Only touch the native window when this helper previously applied a
            // region; a plain square window keeps the platform's default shape.
            if (_windowRegionSet)
            {
                WindowRegion.Apply(hwnd, CornerRadius.Zero, dpi);
                _windowRegionSet = false;
            }

            return;
        }

        _windowRegionSet = WindowRegion.Apply(hwnd, corners, dpi);
    }

    /// <summary>Converts a packed 0xAARRGGBB colour to normalized RGBA components.</summary>
    /// <param name="argb">The packed colour.</param>
    /// <returns>RGBA components in the 0–1 range, as expected by OpenGL clear calls.</returns>
    private static Vector4 Color(uint argb)
    {
        return new Vector4(
            ((argb >> 16) & 0xFF) / 255f,
            ((argb >> 8) & 0xFF) / 255f,
            (argb & 0xFF) / 255f,
            ((argb >> 24) & 0xFF) / 255f);
    }

    /// <summary>
    /// Releases input devices and GPU objects while the native window and OpenGL
    /// context are still alive, then raises <see cref="Closed"/>.
    /// </summary>
    /// <remarks>
    /// This is the only safe moment to destroy textures, buffers and fonts: the
    /// context becomes invalid as soon as the Silk.NET loop returns. The native
    /// window itself is disposed later, by <see cref="Run(Donkeh.UILab.Node, string)"/>, because disposing it
    /// from inside the closing callback resets an active context.
    /// </remarks>
    private void OnClosing()
    {
        // CEF must be shut down on the thread that initialized it, which is the
        // frame thread this callback runs on.
        _webViewHost?.Dispose();
        _webViewHost = null;
        _webViewFocused = null;
        _webViewPressed = null;

        // The GLFW window and OpenGL context are still alive here, which is the
        // only safe time to release input devices, textures and buffers. The
        // native window itself is disposed by Run() after the loop has finished.
        // End the text-input session first so a mobile soft keyboard does not
        // stay on screen after the host is gone.
        SetTextInputActive(false);
        _input?.Dispose();
        _input = null;
        try { _devTools.Builds.Dispose(); }
        catch { }
        DisposeGpu();
        try { _settings.OnClose?.Invoke(this); }
        catch { }
        Closed?.Invoke(this);
    }

    /// <summary>
    /// Disposes the display-list renderer, image textures and font atlas exactly
    /// once.
    /// </summary>
    /// <remarks>
    /// Must run with the OpenGL context current. The instance stays marked as
    /// disposed so both <see cref="OnClosing"/> and <see cref="Dispose"/> can call it
    /// safely. After this the renderer reference is null and the frame loop stops
    /// producing frames.
    /// </remarks>
    private void DisposeGpu()
    {
        if (_gpuDisposed)
        {
            return;
        }

        _gpuDisposed = true;
        _renderer?.Dispose();
        _renderer = null;
        _images.Dispose();
        _fonts.Dispose();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Idempotent: the first call releases the input context, the GPU objects and the
    /// native window; later calls do nothing. <see cref="Run(Donkeh.UILab.Node, string)"/> invokes it when the
    /// frame loop exits, so hosts rarely need to call it directly.
    /// </para>
    /// <para>
    /// GPU teardown requires a current OpenGL context. Disposing after the loop has
    /// exited, or without ever calling <see cref="Run(Donkeh.UILab.Node, string)"/>, is safe because there is
    /// nothing left to release in that case.
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        WindowChrome.Detach(this);
        _webViewHost?.Dispose();
        _webViewHost = null;
        _input?.Dispose();
        _devTools.Builds.Dispose();
        DisposeGpu();
        _window?.Dispose();
    }

    /// <summary>State of one in-flight smooth scroll.</summary>
    /// <remarks>
    /// Stored per scrolling node; a new target replaces the entry rather than
    /// stacking animations. Distances and offsets are CSS pixels, times seconds.
    /// </remarks>
    private sealed class ScrollAnimation
    {
        /// <summary>Horizontal offset when the animation started.</summary>
        public float FromX;

        /// <summary>Vertical offset when the animation started.</summary>
        public float FromY;

        /// <summary>Horizontal target offset, already clamped to range.</summary>
        public float ToX;

        /// <summary>Vertical target offset, already clamped to range.</summary>
        public float ToY;

        /// <summary>Seconds elapsed since the animation started.</summary>
        public double Elapsed;

        /// <summary>Total duration in seconds, in the range 0.18–0.45.</summary>
        public double Duration;
    }

    /// <summary>State of an active scrollbar thumb drag.</summary>
    private sealed class ScrollbarDrag
    {
        /// <summary>The node whose scrollbar is being dragged.</summary>
        public required IgniteSupportedDomNode Node;

        /// <summary><see langword="true"/> for a vertical scrollbar.</summary>
        public bool Vertical;

        /// <summary>Pointer coordinate on the drag axis when the drag began.</summary>
        public float PointerStart;

        /// <summary>Scroll offset on the drag axis when the drag began.</summary>
        public float ScrollStart;
    }

    /// <summary>A scrollbar hit: the owning box and the metrics used to resolve the drag.</summary>
    /// <param name="Box">The scroll container whose scrollbar was hit.</param>
    /// <param name="Metrics">Track and thumb geometry, already in window coordinates.</param>
    private readonly record struct ScrollbarHit(LayoutBox Box, ScrollbarMetrics Metrics);

    /// <summary>Edges of a frameless window that participate in a resize drag.</summary>
    [Flags]
    private enum WindowResizeEdges
    {
        /// <summary>No edge is under the pointer.</summary>
        None = 0,

        /// <summary>The left client edge.</summary>
        Left = 1,

        /// <summary>The right client edge.</summary>
        Right = 2,

        /// <summary>The top client edge.</summary>
        Top = 4,

        /// <summary>The bottom client edge.</summary>
        Bottom = 8
    }
}
