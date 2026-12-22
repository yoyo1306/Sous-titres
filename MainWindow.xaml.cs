using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SousTitresFR.Audio;
using SousTitresFR.Engines;
using SousTitresFR.Models;
using SousTitresFR.Native;
using SousTitresFR.Pipeline;
using Windows.Graphics;
using WinRT.Interop;

namespace SousTitresFR;

public sealed partial class MainWindow : Window
{
    private const int HotkeyId = 0x5346;
    private const uint VkL = 0x4C;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const int MaxHistorySentences = 18;
    private static readonly UIntPtr SubclassId = new(0x5354);

    // Tray menu command IDs
    private const uint CmdToggle = 1001;
    private const uint CmdPosTop = 1002;
    private const uint CmdPosBottom = 1003;
    private const uint CmdPosFloat = 1004;
    private const uint CmdLangAuto = 1010;
    private const uint CmdLangEnFr = 1011;
    private const uint CmdLangFr = 1012;
    private const uint CmdLangEn = 1013;
    private const uint CmdStyleDef = 1005;
    private const uint CmdStyleLight = 1006;
    private const uint CmdStyleDark = 1007;
    private const uint CmdPause = 1008;
    private const uint CmdQuit = 1009;

    private readonly AppSettings _settings;
    private readonly AppBarController _appBar;
    private readonly NativeTrayIcon _trayIcon;
    private readonly SystemAudioCapture _audio;
    private readonly WhisperEngine _whisper;
    private readonly TranslateGemmaEngine _translator;
    private readonly CaptionPipeline _pipeline;
    private readonly CancellationTokenSource _initCts = new();

    private readonly List<string> _committedSentences = new();
    private string _currentLiveSentence = "";
    private string _lastOriginalLine = "";
    private int _scrollBackLines;

    private readonly TextBlock _measureTb = new()
    {
        FontFamily = new FontFamily("Segoe UI Variable Text"),
        FontWeight = Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = TextWrapping.NoWrap
    };

    private IntPtr _hwnd;
    private Win32.SUBCLASSPROC? _subclassProc;
    private OverlappedPresenter? _presenter;
    private InputNonClientPointerSource? _nonClientInput;

    private bool _hotkeyRegistered;
    private string _activeShortcutLabel = "Win+Alt+L";
    private bool _isInitialized;
    private bool _isVisibleBar = true;
    private bool _allowClose;
    private bool _suppressBoundsSave;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        _appBar = new AppBarController();
        _trayIcon = new NativeTrayIcon();
        _audio = new SystemAudioCapture
        {
            IncludeSystemAudio = _settings.IncludeSystemAudio,
            IncludeMicrophone = _settings.IncludeMicrophone
        };
        _whisper = new WhisperEngine();
        _translator = new TranslateGemmaEngine();
        _pipeline = new CaptionPipeline(_audio, _whisper, _translator)
        {
            FilterProfanity = _settings.FilterProfanity
        };

        _pipeline.CaptionUpdated += OnCaptionUpdated;
        _pipeline.StatusChanged += msg => DispatcherQueue.TryEnqueue(() => SetStatusText(msg, isError: true));
        _audio.StatusMessage += msg => DispatcherQueue.TryEnqueue(() => SetStatusText(msg, isError: true));

        // Exact Windows 11 Live Captions frosted translucent Acrylic backdrop
        SystemBackdrop = new DesktopAcrylicBackdrop();
        ExtendsContentIntoTitleBar = true;

        _hwnd = WindowNative.GetWindowHandle(this);
        _presenter = AppWindow.Presenter as OverlappedPresenter;
        _nonClientInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);

        if (_presenter != null)
        {
            _presenter.IsAlwaysOnTop = true;
            _presenter.IsMinimizable = false;
            _presenter.IsMaximizable = false;
        }

        Win32.SetToolWindow(_hwnd);
        _appBar.Attach(_hwnd);
        InstallSubclass();
        RegisterGlobalHotkey();
        _trayIcon.Create(_hwnd, $"Sous-titres ({_activeShortcutLabel})");

        AppWindow.Closing += OnAppWindowClosing;
        AppWindow.Changed += OnAppWindowChanged;

        ApplyVisualSettings();
        ApplyPositionMode(_settings.PositionMode, save: false);

        _ = InitializeEnginesAsync(_initCts.Token);
    }

    private void InstallSubclass()
    {
        _subclassProc = SubclassWndProc;
        Win32.SetWindowSubclass(_hwnd, _subclassProc, SubclassId, IntPtr.Zero);
    }

    private IntPtr SubclassWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == Win32.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            DispatcherQueue.TryEnqueue(ToggleBarVisibility);
            return IntPtr.Zero;
        }

        if (_appBar.IsDocked && uMsg == _appBar.CallbackMessageId && wParam.ToInt32() == Win32.ABN_POSCHANGED)
        {
            _appBar.UpdatePosition();
            return IntPtr.Zero;
        }

        if (_appBar.IsDocked && (uMsg == Win32.WM_DISPLAYCHANGE || uMsg == Win32.WM_DPICHANGED))
        {
            DispatcherQueue.TryEnqueue(() => _appBar.UpdatePosition());
        }

        if (uMsg == Win32.WM_GETMINMAXINFO && lParam != IntPtr.Zero)
        {
            var mmi = Marshal.PtrToStructure<Win32.MINMAXINFO>(lParam);
            double scale = Win32.GetDpiScale(hWnd);
            mmi.ptMinTrackSize.X = (int)Math.Round(340 * scale);
            mmi.ptMinTrackSize.Y = (int)Math.Round(72 * scale);
            Marshal.StructureToPtr(mmi, lParam, false);
            return IntPtr.Zero;
        }

        if (uMsg == WM_MOUSEWHEEL)
        {
            short delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (delta > 0) _scrollBackLines++;
                else _scrollBackLines = Math.Max(0, _scrollBackLines - 1);
                RenderCaptions();
            });
            return IntPtr.Zero;
        }

        if (uMsg == Win32.WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == Win32.WM_LBUTTONUP)
            {
                DispatcherQueue.TryEnqueue(ToggleBarVisibility);
            }
            else if (mouseMsg == Win32.WM_RBUTTONUP || mouseMsg == Win32.WM_CONTEXTMENU)
            {
                DispatcherQueue.TryEnqueue(ShowTrayContextMenu);
            }
            return IntPtr.Zero;
        }

        return Win32.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowTrayContextMenu()
    {
        IntPtr menu = Win32.CreatePopupMenu();
        IntPtr posMenu = Win32.CreatePopupMenu();
        IntPtr langMenu = Win32.CreatePopupMenu();
        IntPtr styleMenu = Win32.CreatePopupMenu();

        try
        {
            Win32.AppendMenu(menu, Win32.MF_STRING, (UIntPtr)CmdToggle, $"Afficher / Masquer  ({_activeShortcutLabel})");
            Win32.AppendMenu(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);

            Win32.AppendMenu(posMenu, Win32.MF_STRING | (_settings.PositionMode == CaptionPositionMode.Top ? Win32.MF_CHECKED : 0), (UIntPtr)CmdPosTop, "Au-dessus de l'écran");
            Win32.AppendMenu(posMenu, Win32.MF_STRING | (_settings.PositionMode == CaptionPositionMode.Bottom ? Win32.MF_CHECKED : 0), (UIntPtr)CmdPosBottom, "En dessous de l'écran");
            Win32.AppendMenu(posMenu, Win32.MF_STRING | (_settings.PositionMode == CaptionPositionMode.Floating ? Win32.MF_CHECKED : 0), (UIntPtr)CmdPosFloat, "Superposé à l'écran");
            Win32.AppendMenu(menu, Win32.MF_POPUP, (UIntPtr)(ulong)posMenu.ToInt64(), "Position");

            Win32.AppendMenu(langMenu, Win32.MF_STRING | (_settings.LanguageMode == CaptionLanguageMode.AutoToFrench ? Win32.MF_CHECKED : 0), (UIntPtr)CmdLangAuto, "Auto → Français");
            Win32.AppendMenu(langMenu, Win32.MF_STRING | (_settings.LanguageMode == CaptionLanguageMode.EnglishToFrench ? Win32.MF_CHECKED : 0), (UIntPtr)CmdLangEnFr, "Anglais → Français");
            Win32.AppendMenu(langMenu, Win32.MF_STRING | (_settings.LanguageMode == CaptionLanguageMode.FrenchDirect ? Win32.MF_CHECKED : 0), (UIntPtr)CmdLangFr, "Français");
            Win32.AppendMenu(langMenu, Win32.MF_STRING | (_settings.LanguageMode == CaptionLanguageMode.EnglishDirect ? Win32.MF_CHECKED : 0), (UIntPtr)CmdLangEn, "Anglais");
            Win32.AppendMenu(menu, Win32.MF_POPUP, (UIntPtr)(ulong)langMenu.ToInt64(), "Modifier la langue");

            Win32.AppendMenu(styleMenu, Win32.MF_STRING | (_settings.StylePreset == CaptionStylePreset.Default ? Win32.MF_CHECKED : 0), (UIntPtr)CmdStyleDef, "Par défaut");
            Win32.AppendMenu(styleMenu, Win32.MF_STRING | (_settings.StylePreset == CaptionStylePreset.Light ? Win32.MF_CHECKED : 0), (UIntPtr)CmdStyleLight, "Clair");
            Win32.AppendMenu(styleMenu, Win32.MF_STRING | (_settings.StylePreset == CaptionStylePreset.Dark ? Win32.MF_CHECKED : 0), (UIntPtr)CmdStyleDark, "Sombre");
            Win32.AppendMenu(menu, Win32.MF_POPUP, (UIntPtr)(ulong)styleMenu.ToInt64(), "Style des sous-titres");

            Win32.AppendMenu(menu, Win32.MF_STRING | (_pipeline.IsPaused ? Win32.MF_CHECKED : 0), (UIntPtr)CmdPause, "Mettre en pause");
            Win32.AppendMenu(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32.AppendMenu(menu, Win32.MF_STRING, (UIntPtr)CmdQuit, "Quitter");

            Win32.GetCursorPos(out var pt);
            Win32.SetForegroundWindow(_hwnd);
            uint cmd = Win32.TrackPopupMenuEx(menu, Win32.TPM_RETURNCMD | Win32.TPM_RIGHTBUTTON | Win32.TPM_NONOTIFY, pt.X, pt.Y, _hwnd, IntPtr.Zero);

            switch (cmd)
            {
                case CmdToggle: ToggleBarVisibility(); break;
                case CmdPosTop: SetPositionMode(CaptionPositionMode.Top); break;
                case CmdPosBottom: SetPositionMode(CaptionPositionMode.Bottom); break;
                case CmdPosFloat: SetPositionMode(CaptionPositionMode.Floating); break;
                case CmdLangAuto: SetLanguageMode(CaptionLanguageMode.AutoToFrench); break;
                case CmdLangEnFr: SetLanguageMode(CaptionLanguageMode.EnglishToFrench); break;
                case CmdLangFr: SetLanguageMode(CaptionLanguageMode.FrenchDirect); break;
                case CmdLangEn: SetLanguageMode(CaptionLanguageMode.EnglishDirect); break;
                case CmdStyleDef: SetStylePreset(CaptionStylePreset.Default); break;
                case CmdStyleLight: SetStylePreset(CaptionStylePreset.Light); break;
                case CmdStyleDark: SetStylePreset(CaptionStylePreset.Dark); break;
                case CmdPause: TogglePause(); break;
                case CmdQuit:
                    if (Application.Current is App app) app.ExitApplication();
                    break;
            }
        }
        finally
        {
            Win32.DestroyMenu(posMenu);
            Win32.DestroyMenu(langMenu);
            Win32.DestroyMenu(styleMenu);
            Win32.DestroyMenu(menu);
        }
    }

    private void RegisterGlobalHotkey()
    {
        if (Win32.RegisterHotKey(_hwnd, HotkeyId, Win32.MOD_WIN | Win32.MOD_ALT | Win32.MOD_NOREPEAT, VkL))
        {
            _hotkeyRegistered = true;
            _activeShortcutLabel = "Win+Alt+L";
        }
        else if (Win32.RegisterHotKey(_hwnd, HotkeyId, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, VkL))
        {
            _hotkeyRegistered = true;
            _activeShortcutLabel = "Ctrl+Alt+L";
        }

        ShortcutInfoItem.Text = $"Raccourci : {_activeShortcutLabel}";
        ToolTipService.SetToolTip(HideButton, $"Fermer ({_activeShortcutLabel} pour rouvrir)");
        _trayIcon.UpdateTooltip($"Sous-titres ({_activeShortcutLabel})");
    }

    private async Task InitializeEnginesAsync(CancellationToken ct)
    {
        try
        {
            if (!ModelBootstrapper.AreAllAssetsPresent())
            {
                await ModelBootstrapper.EnsureAssetsAsync(
                    msg => DispatcherQueue.TryEnqueue(() => SetStatusText(msg)), ct);
            }

            DispatcherQueue.TryEnqueue(() => SetStatusText("Prêt à sous-titrer..."));
            var whisperTask = _whisper.InitializeAsync(
                AppSettings.WhisperModelPath,
                _settings.CustomGlossary,
                _settings.LanguageMode,
                ct);

            var translateTask = _translator.InitializeAsync(
                AppSettings.LlamaServerPath,
                AppSettings.TranslateModelPath,
                msg => DispatcherQueue.TryEnqueue(() => SetStatusText(msg)),
                ct);

            await Task.WhenAll(whisperTask, translateTask);

            _isInitialized = true;
            _pipeline.Start();

            DispatcherQueue.TryEnqueue(() => SetStatusText(GetReadyPlaceholder()));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() => SetStatusText($"Erreur : {ex.Message}", isError: true));
        }
    }

    private string GetReadyPlaceholder() => _settings.LanguageMode switch
    {
        CaptionLanguageMode.EnglishDirect => "Prêt à sous-titrer en anglais",
        _ => "Prêt à sous-titrer en français"
    };

    private void OnCaptionUpdated(CaptionUpdate update)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isVisibleBar) return;

            _lastOriginalLine = update.EnglishText;

            if (update.IsFinal)
            {
                _committedSentences.Add(update.FrenchText);
                while (_committedSentences.Count > MaxHistorySentences)
                    _committedSentences.RemoveAt(0);
                _currentLiveSentence = "";
            }
            else
            {
                _currentLiveSentence = update.FrenchText;
            }

            RenderCaptions();
        });
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateDragRegions();
    private void ControlsPanel_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateDragRegions();
    private void CaptionTextHost_SizeChanged(object sender, SizeChangedEventArgs e) => RenderCaptions();

    private void UpdateDragRegions()
    {
        if (_nonClientInput == null || _hwnd == IntPtr.Zero) return;

        if (_settings.PositionMode != CaptionPositionMode.Floating)
        {
            _nonClientInput.ClearRegionRects(NonClientRegionKind.Caption);
            return;
        }

        double scale = Win32.GetDpiScale(_hwnd);
        int totalW = (int)Math.Round(RootGrid.ActualWidth * scale);
        int totalH = (int)Math.Round(RootGrid.ActualHeight * scale);
        int controlsW = (int)Math.Round((ControlsPanel.ActualWidth + 14) * scale);

        int dragW = Math.Max(40, totalW - controlsW);
        if (totalH > 0 && dragW > 0)
        {
            var rect = new RectInt32(0, 0, dragW, totalH);
            _nonClientInput.SetRegionRects(NonClientRegionKind.Caption, [rect]);
        }
    }

    private void RenderCaptions()
    {
        bool showOrig = _settings.ShowOriginalEnglish &&
                        !string.IsNullOrWhiteSpace(_lastOriginalLine) &&
                        _settings.LanguageMode is CaptionLanguageMode.AutoToFrench or CaptionLanguageMode.EnglishToFrench;

        if (showOrig)
        {
            EnglishTextBlock.Text = _lastOriginalLine;
            EnglishTextBlock.Visibility = Visibility.Visible;
        }
        else
        {
            EnglishTextBlock.Visibility = Visibility.Collapsed;
        }

        var parts = new List<string>(_committedSentences);
        if (!string.IsNullOrWhiteSpace(_currentLiveSentence))
            parts.Add(_currentLiveSentence);

        if (parts.Count == 0)
        {
            ApplyTextForeground(muted: true);
            CaptionTextBlock.TextWrapping = TextWrapping.Wrap;
            CaptionTextBlock.Text = !_isInitialized
                ? "Chargement des sous-titres..."
                : (_pipeline.IsPaused ? "Sous-titres en pause" : GetReadyPlaceholder());
            return;
        }

        ApplyTextForeground(muted: false);
        CaptionTextBlock.TextWrapping = TextWrapping.NoWrap;

        string joined = string.Join(" ", parts);

        double fontSize = GetEffectiveFontSize();
        double lineH = Math.Round(fontSize * 1.42);
        double availW = CaptionTextHost.ActualWidth;
        double availH = CaptionTextHost.ActualHeight - (EnglishTextBlock.Visibility == Visibility.Visible ? 18 : 0);
        if (availW < 60) availW = 430;
        if (availH < 20) availH = 54;

        int maxLines = Math.Max(1, (int)Math.Floor((availH + 4) / lineH));

        var wrappedLines = WrapTextToExactLines(joined, availW, fontSize);
        int total = wrappedLines.Count;

        int maxScroll = Math.Max(0, total - maxLines);
        _scrollBackLines = Math.Clamp(_scrollBackLines, 0, maxScroll);

        int endIdx = total - _scrollBackLines;
        int startIdx = Math.Max(0, endIdx - maxLines);

        CaptionTextBlock.Text = string.Join("\n", wrappedLines.GetRange(startIdx, endIdx - startIdx));
    }

    private List<string> WrapTextToExactLines(string text, double maxWidth, double fontSize)
    {
        var lines = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return lines;

        _measureTb.FontSize = fontSize;
        var infinite = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);

        double Measure(string s)
        {
            _measureTb.Text = s;
            _measureTb.Measure(infinite);
            return _measureTb.DesiredSize.Width;
        }

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string current = "";

        foreach (var word in words)
        {
            string candidate = string.IsNullOrEmpty(current) ? word : $"{current} {word}";
            if (Measure(candidate) <= maxWidth - 4)
            {
                current = candidate;
            }
            else
            {
                if (!string.IsNullOrEmpty(current))
                {
                    lines.Add(current);
                    current = word;
                }
                else
                {
                    lines.Add(word);
                    current = "";
                }
            }
        }

        if (!string.IsNullOrEmpty(current))
            lines.Add(current);

        return lines;
    }

    private double GetEffectiveFontSize() => _settings.StylePreset == CaptionStylePreset.LargeText
        ? 24.0
        : _settings.FontSize;

    private void ApplyTextForeground(bool muted)
    {
        if (_settings.StylePreset == CaptionStylePreset.WhiteOnBlack)
        {
            CaptionTextBlock.Foreground = new SolidColorBrush(muted
                ? Microsoft.UI.ColorHelper.FromArgb(180, 255, 255, 255)
                : Microsoft.UI.ColorHelper.FromArgb(255, 255, 255, 255));
            return;
        }

        bool isDark = IsEffectiveDarkTheme();
        if (isDark)
        {
            CaptionTextBlock.Foreground = new SolidColorBrush(muted
                ? Microsoft.UI.ColorHelper.FromArgb(175, 255, 255, 255)
                : Microsoft.UI.ColorHelper.FromArgb(255, 255, 255, 255));
        }
        else
        {
            CaptionTextBlock.Foreground = new SolidColorBrush(muted
                ? Microsoft.UI.ColorHelper.FromArgb(145, 36, 36, 36)
                : Microsoft.UI.ColorHelper.FromArgb(255, 36, 36, 36));
        }
    }

    private bool IsEffectiveDarkTheme() => _settings.StylePreset switch
    {
        CaptionStylePreset.Light => false,
        CaptionStylePreset.Dark or CaptionStylePreset.WhiteOnBlack => true,
        _ => RootGrid.ActualTheme == ElementTheme.Dark
    };

    private void SetStatusText(string text, bool isError = false)
    {
        if (!isError && (_committedSentences.Count > 0 || !string.IsNullOrWhiteSpace(_currentLiveSentence)))
            return;

        CaptionTextBlock.TextWrapping = TextWrapping.Wrap;
        if (isError)
        {
            CaptionTextBlock.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 210, 58, 50));
        }
        else
        {
            ApplyTextForeground(muted: true);
        }
        CaptionTextBlock.Text = text;
    }

    public void ShowBar()
    {
        _isVisibleBar = true;
        _scrollBackLines = 0;
        AppWindow.Show(activateWindow: false);
        ApplyPositionMode(_settings.PositionMode, save: false);
        if (_isInitialized) _pipeline.IsPaused = false;
        RenderCaptions();
    }

    public void HideBar()
    {
        _isVisibleBar = false;
        _appBar.Undock();
        if (_isInitialized) _pipeline.IsPaused = true;
        AppWindow.Hide();
    }

    public void ToggleBarVisibility()
    {
        if (_isVisibleBar) HideBar();
        else ShowBar();
    }

    public void TogglePause()
    {
        if (!_isInitialized) return;
        _pipeline.IsPaused = !_pipeline.IsPaused;
        RenderCaptions();
    }

    public void SetPositionMode(CaptionPositionMode mode)
    {
        if (!_isVisibleBar) ShowBar();
        ApplyPositionMode(mode, save: true);
    }

    public void SetLanguageMode(CaptionLanguageMode mode)
    {
        _settings.LanguageMode = mode;
        _settings.Save();
        _whisper.SetLanguageMode(mode);
        _pipeline.ResetBuffer();
        RenderCaptions();
    }

    public void SetStylePreset(CaptionStylePreset preset)
    {
        _settings.StylePreset = preset;
        _settings.Save();
        ApplyVisualSettings();
    }

    private double ComputeDockedHeight()
    {
        double fontSize = GetEffectiveFontSize();
        double lineH = Math.Round(fontSize * 1.42);
        double baseH = lineH * 2.0 + 24;
        if (_settings.ShowOriginalEnglish) baseH += 18;
        return Math.Clamp(Math.Round(baseH), 78, 148);
    }

    private void ApplyPositionMode(CaptionPositionMode mode, bool save)
    {
        _settings.PositionMode = mode;
        _suppressBoundsSave = true;
        try
        {
            bool isDark = IsEffectiveDarkTheme();
            double scale = Win32.GetDpiScale(_hwnd);

            if (mode == CaptionPositionMode.Floating)
            {
                _appBar.Undock();
                if (_presenter != null)
                {
                    _presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                    _presenter.IsResizable = true;
                    _presenter.IsAlwaysOnTop = true;
                }
                Win32.SetWindowCornersAndTheme(_hwnd, rounded: true, isDark: isDark);
                CaptionTextHost.MaxWidth = double.PositiveInfinity;

                int wPx = (int)Math.Round(Math.Max(340, _settings.FloatingWidth) * scale);
                int hPx = (int)Math.Round(Math.Max(72, _settings.FloatingHeight) * scale);

                int xPx, yPx;
                if (_settings.FloatingLeft >= 0 && _settings.FloatingTop >= 0)
                {
                    xPx = (int)Math.Round(_settings.FloatingLeft * scale);
                    yPx = (int)Math.Round(_settings.FloatingTop * scale);
                }
                else
                {
                    var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
                    xPx = area.X + (area.Width - wPx) / 2;
                    yPx = area.Y + area.Height - hPx - (int)Math.Round(24 * scale);
                }

                AppWindow.MoveAndResize(new RectInt32(xPx, yPx, wPx, hPx));
            }
            else
            {
                if (_presenter != null)
                {
                    _presenter.SetBorderAndTitleBar(hasBorder: false, hasTitleBar: false);
                    _presenter.IsResizable = false;
                    _presenter.IsAlwaysOnTop = true;
                }
                Win32.SetWindowCornersAndTheme(_hwnd, rounded: false, isDark: isDark);
                CaptionTextHost.MaxWidth = 1120;

                double h = ComputeDockedHeight();
                _settings.BarHeight = h;
                int edge = mode == CaptionPositionMode.Top ? Win32.ABE_TOP : Win32.ABE_BOTTOM;
                _appBar.Dock(edge, h);
            }
        }
        finally
        {
            _suppressBoundsSave = false;
        }

        if (save) _settings.Save();
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateDragRegions();
            RenderCaptions();
        });
    }

    private void ApplyVisualSettings()
    {
        RootGrid.RequestedTheme = _settings.StylePreset switch
        {
            CaptionStylePreset.Light => ElementTheme.Light,
            CaptionStylePreset.Dark or CaptionStylePreset.WhiteOnBlack => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        bool isDark = IsEffectiveDarkTheme();
        Win32.SetWindowCornersAndTheme(_hwnd, rounded: _settings.PositionMode == CaptionPositionMode.Floating, isDark: isDark);

        // Transparent over DesktopAcrylicBackdrop for exact frosted glass look (only solid black for WhiteOnBlack)
        RootGrid.Background = _settings.StylePreset == CaptionStylePreset.WhiteOnBlack
            ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0, 0, 0))
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        ScrollIndicatorPill.Background = new SolidColorBrush(isDark
            ? Microsoft.UI.ColorHelper.FromArgb(110, 255, 255, 255)
            : Microsoft.UI.ColorHelper.FromArgb(110, 0, 0, 0));

        double fontSize = GetEffectiveFontSize();
        CaptionTextBlock.FontSize = fontSize;
        CaptionTextBlock.LineHeight = Math.Round(fontSize * 1.42);

        if (_appBar.IsDocked)
        {
            _appBar.UpdateHeight(ComputeDockedHeight());
        }

        RenderCaptions();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_suppressBoundsSave || _settings.PositionMode != CaptionPositionMode.Floating) return;
        if (!args.DidPositionChange && !args.DidSizeChange) return;

        double scale = Win32.GetDpiScale(_hwnd);
        if (scale <= 0) scale = 1.0;

        _settings.FloatingLeft = sender.Position.X / scale;
        _settings.FloatingTop = sender.Position.Y / scale;
        _settings.FloatingWidth = Math.Max(340, sender.Size.Width / scale);
        _settings.FloatingHeight = Math.Max(72, sender.Size.Height / scale);
        _settings.Save();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) { }

    private void SettingsFlyout_Opening(object? sender, object e)
    {
        PosTopItem.IsChecked = _settings.PositionMode == CaptionPositionMode.Top;
        PosBottomItem.IsChecked = _settings.PositionMode == CaptionPositionMode.Bottom;
        PosFloatingItem.IsChecked = _settings.PositionMode == CaptionPositionMode.Floating;

        LangAutoItem.IsChecked = _settings.LanguageMode == CaptionLanguageMode.AutoToFrench;
        LangEnFrItem.IsChecked = _settings.LanguageMode == CaptionLanguageMode.EnglishToFrench;
        LangFrItem.IsChecked = _settings.LanguageMode == CaptionLanguageMode.FrenchDirect;
        LangEnItem.IsChecked = _settings.LanguageMode == CaptionLanguageMode.EnglishDirect;

        SysAudioToggleItem.IsChecked = _settings.IncludeSystemAudio;
        MicToggleItem.IsChecked = _settings.IncludeMicrophone;

        ProfanityToggleItem.IsChecked = _settings.FilterProfanity;
        EnglishToggleItem.IsChecked = _settings.ShowOriginalEnglish;
        PauseToggleItem.IsChecked = _pipeline.IsPaused;

        StyleDefaultItem.IsChecked = _settings.StylePreset == CaptionStylePreset.Default;
        StyleLightItem.IsChecked = _settings.StylePreset == CaptionStylePreset.Light;
        StyleDarkItem.IsChecked = _settings.StylePreset == CaptionStylePreset.Dark;
        StyleWhiteOnBlackItem.IsChecked = _settings.StylePreset == CaptionStylePreset.WhiteOnBlack;
        StyleLargeItem.IsChecked = _settings.StylePreset == CaptionStylePreset.LargeText;
    }

    private void PosTop_Click(object sender, RoutedEventArgs e) => ApplyPositionMode(CaptionPositionMode.Top, save: true);
    private void PosBottom_Click(object sender, RoutedEventArgs e) => ApplyPositionMode(CaptionPositionMode.Bottom, save: true);
    private void PosFloating_Click(object sender, RoutedEventArgs e) => ApplyPositionMode(CaptionPositionMode.Floating, save: true);

    private void LangAuto_Click(object sender, RoutedEventArgs e) => SetLanguageMode(CaptionLanguageMode.AutoToFrench);
    private void LangEnFr_Click(object sender, RoutedEventArgs e) => SetLanguageMode(CaptionLanguageMode.EnglishToFrench);
    private void LangFr_Click(object sender, RoutedEventArgs e) => SetLanguageMode(CaptionLanguageMode.FrenchDirect);
    private void LangEn_Click(object sender, RoutedEventArgs e) => SetLanguageMode(CaptionLanguageMode.EnglishDirect);

    private void StyleDefault_Click(object sender, RoutedEventArgs e) => SetStylePreset(CaptionStylePreset.Default);
    private void StyleLight_Click(object sender, RoutedEventArgs e) => SetStylePreset(CaptionStylePreset.Light);
    private void StyleDark_Click(object sender, RoutedEventArgs e) => SetStylePreset(CaptionStylePreset.Dark);
    private void StyleWhiteOnBlack_Click(object sender, RoutedEventArgs e) => SetStylePreset(CaptionStylePreset.WhiteOnBlack);
    private void StyleLarge_Click(object sender, RoutedEventArgs e) => SetStylePreset(CaptionStylePreset.LargeText);

    private void OpenWinSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:easeofaccess-closedcaptioning") { UseShellExecute = true });
        }
        catch { }
    }

    private void SysAudioToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.IncludeSystemAudio = SysAudioToggleItem.IsChecked;
        _audio.IncludeSystemAudio = _settings.IncludeSystemAudio;
        _settings.Save();
    }

    private void MicToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.IncludeMicrophone = MicToggleItem.IsChecked;
        _audio.IncludeMicrophone = _settings.IncludeMicrophone;
        _settings.Save();
    }

    private void ProfanityToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.FilterProfanity = ProfanityToggleItem.IsChecked;
        _pipeline.FilterProfanity = _settings.FilterProfanity;
        _settings.Save();
    }

    private void EnglishToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowOriginalEnglish = EnglishToggleItem.IsChecked;
        _settings.Save();
        ApplyVisualSettings();
    }

    private void PauseToggle_Click(object sender, RoutedEventArgs e) => TogglePause();

    private void ClearText_Click(object sender, RoutedEventArgs e)
    {
        _committedSentences.Clear();
        _currentLiveSentence = "";
        _lastOriginalLine = "";
        _scrollBackLines = 0;
        _pipeline.ResetBuffer();
        RenderCaptions();
    }

    private void HideButton_Click(object sender, RoutedEventArgs e) => HideBar();

    private void Quit_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app) app.ExitApplication();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowClose)
        {
            args.Cancel = true;
            HideBar();
        }
    }

    public void ForceClose()
    {
        _allowClose = true;
        _initCts.Cancel();
        if (_hotkeyRegistered && _hwnd != IntPtr.Zero)
        {
            Win32.UnregisterHotKey(_hwnd, HotkeyId);
            _hotkeyRegistered = false;
        }
        if (_subclassProc != null && _hwnd != IntPtr.Zero)
        {
            Win32.RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
            _subclassProc = null;
        }
        _trayIcon.Dispose();
        _appBar.Dispose();
        _pipeline.Dispose();
        _audio.Dispose();
        _whisper.Dispose();
        _translator.Dispose();
        Close();
    }
}
