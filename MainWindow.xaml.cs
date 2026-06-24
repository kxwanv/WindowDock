using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WindowDock;

public partial class MainWindow : Window
{
    // Core state
    private IntPtr _hwnd;
    private IntPtr _winEventHook;
    private NativeMethods.WinEventDelegate? _winEventDelegate;
    private CancellationTokenSource? _collapseCts;
    private readonly ObservableCollection<AppEntry> _appEntries = new();
    private ConfigManager _config = null!;
    private Rect _workArea;
    private int _screenWidth;
    private int _screenHeight;

    // Dock state
    private bool _indicatorShown;
    private bool _dockShown;
    private bool _filesDetected;
    private bool _listDirty = true;

    // Hover state
    private AppEntry? _hoveredEntry;
    private DateTime _hoverBegan;
    private bool _hoverActivated;

    // Drag detection (timer-based polling)
    private System.Threading.Timer? _dragDetectTimer;
    private bool _dragActive; // left button is down and cursor is near edge (held >= 200ms)
    private DateTime _btnDownAt;
    private POINT _btnDownPos;
    private bool _btnWasDown;

    // Position / sizing
    private bool _isBottomDock;
    private const int IndicatorHeight = 8;
    private const int IndicatorGap = 11; // 5px visual + ~6px for DropShadowEffect blur spread
    private const int DockHeight = 68;
    private const int TriggerPad = 10; // extra hit zone above/below indicator

    private static readonly string _iniPath =
        System.IO.Path.Combine(AppContext.BaseDirectory, "WindowDock.ini");

    public MainWindow()
    {
        InitializeComponent();
        AppsList.ItemsSource = _appEntries;

        _config = new ConfigManager(_iniPath);
        _config.Load();
        Log($"Config: Dock={_config.DockPosition}, HoverDelay={_config.HoverDelayMs}ms");

        PreviewDragEnter += OnPreviewDragEnter;
        PreviewDragOver += OnPreviewDragOver;
        PreviewDragLeave += OnPreviewDragLeave;
        PreviewDrop += OnPreviewDrop;
    }

    // ── Init ───────────────────────────────────────────

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _workArea = SystemParameters.WorkArea;
        _screenWidth = (int)SystemParameters.PrimaryScreenWidth;
        _screenHeight = (int)SystemParameters.PrimaryScreenHeight;
        _isBottomDock = _config.DockPosition.Equals("Bottom", StringComparison.OrdinalIgnoreCase);

        ApplyDockOrientation();
        HideWindow();

        // Start drag-detection timer (poll every 50ms)
        _dragDetectTimer = new System.Threading.Timer(DragDetectCallback, null, 200, 50);
    }

    private void ApplyDockOrientation()
    {
        if (_isBottomDock)
        {
            CollapsedIndicator.VerticalAlignment = VerticalAlignment.Center;
            ExpandedPanel.VerticalAlignment = VerticalAlignment.Top;
            ExpandedPanel.Margin = new Thickness(0, 0, 0, IndicatorHeight);
            SeparatorLine.VerticalAlignment = VerticalAlignment.Bottom;
            SeparatorLine.BorderThickness = new Thickness(0, 0, 0, 1);
        }
        else
        {
            CollapsedIndicator.VerticalAlignment = VerticalAlignment.Center;
            ExpandedPanel.VerticalAlignment = VerticalAlignment.Bottom;
            ExpandedPanel.Margin = new Thickness(0, IndicatorHeight, 0, 0);
            SeparatorLine.VerticalAlignment = VerticalAlignment.Top;
            SeparatorLine.BorderThickness = new Thickness(0, 0, 0, 1);
        }
    }

    private void Window_SourceInitialized(object sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Log($"HWND: 0x{_hwnd:X}");

        long exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
        exStyle &= ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, exStyle);

        _winEventDelegate = OnWinEvent;
        _winEventHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_SHOW,
            NativeMethods.EVENT_OBJECT_HIDE,
            IntPtr.Zero, _winEventDelegate, 0, 0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (idObject != 0 || idChild != 0) return;
        if (hwnd == _hwnd) return;
        _listDirty = true;
        // Never refresh while dock is open — prevents icons from jumping around.
        // The list will refresh on next ExpandToDock() when the user drags files again.
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        Log("Window_Closed");
        _dragDetectTimer?.Dispose();
        if (_winEventHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }
    }

    // ── Drag detection timer ──────────────────────────

    private void DragDetectCallback(object? state)
    {
        try
        {
            bool btnDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
            NativeMethods.GetCursorPos(out POINT cursor);
            bool inZone = InTriggerZone(cursor);

            // Track button state to filter out clicks (require >= 200ms hold)
            if (btnDown && !_btnWasDown)
            {
                _btnDownAt = DateTime.UtcNow;
                _btnDownPos = cursor;
            }
            _btnWasDown = btnDown;
            bool heldLongEnough = btnDown && (DateTime.UtcNow - _btnDownAt).TotalMilliseconds >= 200;
            bool cursorMoved = btnDown && (Math.Abs(cursor.x - _btnDownPos.x) > 4 || Math.Abs(cursor.y - _btnDownPos.y) > 4);

            bool shouldShow = heldLongEnough && inZone && cursorMoved;

            if (shouldShow != _dragActive)
            {
                _dragActive = shouldShow;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (shouldShow)
                        ShowIndicator();
                    else if (!_dockShown)
                        HideWindow();
                }));
            }
            else if (!btnDown && (_indicatorShown || _dockShown))
            {
                Dispatcher.BeginInvoke(new Action(HideWindow));
            }
        }
        catch { /* timer must not throw */ }
    }

    private bool InTriggerZone(POINT cursor)
    {
        if (_isBottomDock)
        {
            // Trigger when cursor is in the bottom area, near the taskbar
            // Bottom trigger zone: below workArea bottom minus 80px
            return cursor.y >= _workArea.Bottom - 80;
        }
        else
        {
            // Trigger when cursor is in the top 1/3 of the screen
            return cursor.y <= _screenHeight / 3;
        }
    }

    // ── Show / Hide ────────────────────────────────────

    private int GetTaskbarTop()
    {
        IntPtr hTaskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (hTaskbar != IntPtr.Zero && NativeMethods.GetWindowRect(hTaskbar, out RECT r))
        {
            Log($"Taskbar rect: ({r.Left},{r.Top})-({r.Right},{r.Bottom}), workArea.Bottom={_workArea.Bottom}");
            return r.Top;
        }
        // Fallback
        return (int)_workArea.Bottom;
    }

    private void ShowIndicator()
    {
        if (_indicatorShown) return;
        _indicatorShown = true;
        _filesDetected = false;

        // Refresh work area in case taskbar position changed
        _workArea = SystemParameters.WorkArea;

        int halfWidth = _screenWidth / 2;
        double left = _workArea.Left + (_workArea.Width - halfWidth) / 2.0;
        double top;

        if (_isBottomDock)
            top = GetTaskbarTop() - IndicatorGap - IndicatorHeight - TriggerPad;
        else
            top = _workArea.Top + IndicatorGap - TriggerPad;

        Width = halfWidth;
        Height = IndicatorHeight + TriggerPad * 2;
        Left = left;
        Top = top;

        CollapsedIndicator.Visibility = Visibility.Visible;
        ExpandedPanel.Visibility = Visibility.Collapsed;
        _appEntries.Clear();
    }

    private void HideWindow()
    {
        _indicatorShown = false;
        _dockShown = false;
        _filesDetected = false;
        _dragActive = false;
        _listDirty = true;
        _hoveredEntry = null;

        Width = 0;
        Height = 0;
        Left = -100;
        Top = -100;

        CollapsedIndicator.Visibility = Visibility.Collapsed;
        ExpandedPanel.Visibility = Visibility.Collapsed;
        _appEntries.Clear();
    }

    private void ExpandToDock()
    {
        if (_dockShown) return;
        _dockShown = true;

        CollapsedIndicator.Visibility = Visibility.Collapsed;
        ExpandedPanel.Visibility = Visibility.Visible;
        ExpandedPanel.Height = DockHeight;
        ExpandedPanel.Opacity = 0;

        EmptyHint.Visibility = _appEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        int baseWidth = _screenWidth / 2;
        int iconCount = _appEntries.Count;
        int targetWidth = Math.Max(baseWidth, Math.Min(Math.Max(iconCount * 80 + 20, baseWidth), _screenWidth - 40));

        double left = _workArea.Left + (_workArea.Width - targetWidth) / 2.0;
        double targetTop;

        if (_isBottomDock)
            targetTop = GetTaskbarTop() - DockHeight - IndicatorGap;
        else
            targetTop = _workArea.Top + IndicatorGap;

        double startWidth = Width;
        double startHeight = Height;
        double startTop = Top;

        var duration = TimeSpan.FromMilliseconds(250);
        var ease = new System.Windows.Media.Animation.QuadraticEase();

        var widthAnim = new System.Windows.Media.Animation.DoubleAnimation(startWidth, targetWidth, duration) { EasingFunction = ease };
        var heightAnim = new System.Windows.Media.Animation.DoubleAnimation(startHeight, DockHeight, duration) { EasingFunction = ease };
        var topAnim = new System.Windows.Media.Animation.DoubleAnimation(startTop, targetTop, duration) { EasingFunction = ease };
        var opacityAnim = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };

        heightAnim.Completed += (_, _) =>
        {
            BeginAnimation(Window.WidthProperty, null);
            BeginAnimation(Window.HeightProperty, null);
            BeginAnimation(Window.TopProperty, null);
            ExpandedPanel.BeginAnimation(OpacityProperty, null);
            Width = targetWidth;
            Height = DockHeight;
            Top = targetTop;
            Left = left;
            ExpandedPanel.Opacity = 1;
        };

        BeginAnimation(Window.WidthProperty, widthAnim);
        BeginAnimation(Window.HeightProperty, heightAnim);
        BeginAnimation(Window.TopProperty, topAnim);
        ExpandedPanel.BeginAnimation(OpacityProperty, opacityAnim);
    }

    // ── Drag events ────────────────────────────────────

    private void OnPreviewDragEnter(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            _filesDetected = true;

            CancelCollapse();
            if (!_dockShown)
            {
                ExpandToDock();
                if (_listDirty)
                    RefreshAppList();
            }
        }
        catch (Exception ex) { Log($"ERR DragEnter: {ex.Message}"); }
    }

    private void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            e.Effects = DragDropEffects.Copy;
            e.Handled = true;

            if (!_dockShown) return;

            var pt = e.GetPosition(AppsList);
            var entry = GetAppUnderCursor(pt);
            HighlightAppUnderCursor(pt);

            if (entry != _hoveredEntry)
            {
                _hoveredEntry = entry;
                _hoverBegan = DateTime.UtcNow;
                _hoverActivated = false;
            }

            if (entry != null && !_hoverActivated &&
                (DateTime.UtcNow - _hoverBegan).TotalMilliseconds >= _config.HoverDelayMs)
            {
                _hoverActivated = true;
                Log($"Hover: {entry.Title}");

                RestoreAndActivateWindow(entry.Hwnd);
                ScheduleCollapse(0);
            }
        }
        catch (Exception ex) { Log($"ERR DragOver: {ex.Message}"); }
    }

    private void OnPreviewDragLeave(object sender, DragEventArgs e)
    {
        _hoveredEntry = null;
        if (_filesDetected)
            ScheduleCollapse(1800);
    }

    private void OnPreviewDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;

            e.Effects = DragDropEffects.Copy;
            e.Handled = true;

            int limit = _config.MaxDropFiles;
            if (files.Length > limit)
            {
                Log($"Drop: limiting {files.Length} files to {limit}");
                files = files.Take(limit).ToArray();
            }

            var pt = e.GetPosition(AppsList);
            var target = GetAppUnderCursor(pt);

            if (target != null)
            {
                Log($"Drop: {target.Title}, {files.Length} files");
                RestoreAndActivateWindow(target.Hwnd);
                var hwnd = target.Hwnd;
                var dropped = files;
                Task.Delay(300).ContinueWith(_ =>
                {
                    if (!Dispatcher.HasShutdownStarted)
                        Dispatcher.Invoke(() => SendFilesToWindow(hwnd, dropped));
                });
            }
            else
            {
                var opened = OpenFilesWithAssociations(files);
                Log($"Drop: no target, opened {opened} files via associations");
            }

            _hoveredEntry = null;
            ScheduleCollapse(0);
        }
        catch (Exception ex) { Log($"ERR Drop: {ex.Message}"); }
    }

    private int OpenFilesWithAssociations(string[] files)
    {
        int count = 0;
        foreach (var file in files)
        {
            try
            {
                var ext = System.IO.Path.GetExtension(file);
                if (string.IsNullOrEmpty(ext)) continue;

                if (_config.FileAssociations.TryGetValue(ext, out var rawValue))
                {
                    try
                    {
                        var (prog, args, delaySec) = ParseAssociationValue(rawValue);
                        if (delaySec > 0)
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = prog,
                                Arguments = args,
                                UseShellExecute = true
                            });
                            count++;
                            var capturedProg = prog;
                            var capturedArgs = args;
                            var capturedFile = file;
                            Task.Delay(delaySec * 1000).ContinueWith(_ =>
                            {
                                try
                                {
                                    var openArgs = string.IsNullOrEmpty(capturedArgs)
                                        ? $"\"{capturedFile}\""
                                        : $"{capturedArgs} \"{capturedFile}\"";
                                    Process.Start(new ProcessStartInfo
                                    {
                                        FileName = capturedProg,
                                        Arguments = openArgs,
                                        UseShellExecute = true
                                    });
                                }
                                catch { }
                            });
                        }
                        else
                        {
                            var fullArgs = string.IsNullOrEmpty(args) ? $"\"{file}\"" : $"{args} \"{file}\"";
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = prog,
                                Arguments = fullArgs,
                                UseShellExecute = true
                            });
                            count++;
                        }
                    }
                    catch (Exception ex) { Log($"Assoc err: {rawValue} - {ex.Message}"); }
                }
            }
            catch (Exception ex) { Log($"Assoc per-file err: {ex.Message}"); }
        }
        return count;
    }

    private static (string prog, string args, int delaySec) ParseAssociationValue(string raw)
    {
        raw = raw.Trim();
        int delaySec = 0;

        int lastComma = raw.LastIndexOf(',');
        if (lastComma > 0 && int.TryParse(raw[(lastComma + 1)..].Trim(), out int d) && d >= 0)
        {
            delaySec = d;
            raw = raw[..lastComma].TrimEnd();
        }

        if (raw.StartsWith("\""))
        {
            int close = raw.IndexOf('"', 1);
            if (close > 0)
                return (raw[1..close], raw[(close + 1)..].TrimStart(), delaySec);
        }
        int sp = raw.IndexOf(' ');
        if (sp > 0)
            return (raw[..sp], raw[(sp + 1)..].TrimStart(), delaySec);
        return (raw, "", delaySec);
    }

    // ── Collapse ───────────────────────────────────────

    private void CancelCollapse() => _collapseCts?.Cancel();

    private void ScheduleCollapse(int delayMs)
    {
        CancelCollapse();
        _collapseCts = new CancellationTokenSource();
        var token = _collapseCts.Token;

        Action collapse = () =>
        {
            _dockShown = false;
            _filesDetected = false;
            _hoveredEntry = null;
            ShowIndicator();
        };

        if (delayMs <= 0)
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(collapse);
            return;
        }

        Task.Delay(delayMs, token).ContinueWith(_ =>
        {
            if (!token.IsCancellationRequested && !Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(collapse);
        }, TaskScheduler.Default);
    }

    // ── App list ────────────────────────────────────────

    private AppEntry? GetAppUnderCursor(Point ptRelativeToAppsList)
    {
        foreach (var entry in _appEntries)
        {
            if (AppsList.ItemContainerGenerator.ContainerFromItem(entry) is not FrameworkElement c)
                continue;
            var origin = c.TranslatePoint(new Point(0, 0), AppsList);
            if (new Rect(origin, new Size(c.ActualWidth, c.ActualHeight)).Contains(ptRelativeToAppsList))
                return entry;
        }
        return null;
    }

    private void HighlightAppUnderCursor(Point pt) => _appEntries.ToList()
        .ForEach(e => e.IsHighlighted = e == GetAppUnderCursor(pt));

    private void RefreshAppList()
    {
        _appEntries.Clear();
        foreach (var e in EnumerateApps()) _appEntries.Add(e);
        _listDirty = false;
        if (_dockShown)
            EmptyHint.Visibility = _appEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<AppEntry> EnumerateApps()
    {
        var entries = new List<AppEntry>();
        var usedPids = new HashSet<uint>();

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (hWnd == _hwnd) return true;
            if (!NativeMethods.IsWindowVisible(hWnd)) return true;

            long es = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE);
            if ((es & NativeMethods.WS_EX_TOOLWINDOW) != 0) return true;

            var sb = new System.Text.StringBuilder(256);
            NativeMethods.GetWindowText(hWnd, sb, sb.Capacity);
            string title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title)) return true;

            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0 || pid == 4 || usedPids.Contains(pid)) return true;
            usedPids.Add(pid);

            try
            {
                using var proc = Process.GetProcessById((int)pid);
                string? exePath = null;
                try { exePath = proc.MainModule?.FileName; }
                catch { return true; }
                if (string.IsNullOrEmpty(exePath)) return true;

                if (_config.ExcludeList.Contains(System.IO.Path.GetFileName(exePath)))
                    return true;

                var icon = GetIcon(exePath);
                if (icon == null) return true;

                entries.Add(new AppEntry { Hwnd = hWnd, Title = title, Icon = icon, ProcessId = pid });
            }
            catch { }
            return true;
        }, IntPtr.Zero);

        entries.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
        return entries;
    }

    private static ImageSource? GetIcon(string exePath)
    {
        try
        {
            var sh = new SHFILEINFO();
            NativeMethods.SHGetFileInfo(exePath, 0, ref sh, (uint)Marshal.SizeOf(sh),
                NativeMethods.SHGFI_ICON);
            if (sh.hIcon != IntPtr.Zero)
            {
                var img = Imaging.CreateBitmapSourceFromHIcon(sh.hIcon, Int32Rect.Empty,
                    System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                NativeMethods.DestroyIcon(sh.hIcon);
                return img;
            }
        }
        catch { }
        return null;
    }

    // ── Window activation ──────────────────────────────

    private static void RestoreAndActivateWindow(IntPtr hWnd)
    {
        if (!NativeMethods.IsWindow(hWnd)) return;

        if (NativeMethods.IsIconic(hWnd))
            NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_RESTORE);

        uint ft = NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(), IntPtr.Zero);
        uint tt = NativeMethods.GetWindowThreadProcessId(hWnd, IntPtr.Zero);
        uint ct = GetCurrentThreadId();
        bool att = false;

        if (ft != ct)
        {
            NativeMethods.AttachThreadInput(ft, ct, true);
            NativeMethods.AttachThreadInput(tt, ct, true);
            att = true;
        }

        NativeMethods.SetForegroundWindow(hWnd);
        NativeMethods.BringWindowToTop(hWnd);
        NativeMethods.ShowWindow(hWnd, NativeMethods.SW_SHOW);

        if (att)
        {
            NativeMethods.AttachThreadInput(ft, ct, false);
            NativeMethods.AttachThreadInput(tt, ct, false);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static void SendFilesToWindow(IntPtr hWnd, string[] files)
    {
        try
        {
            int ss = Marshal.SizeOf<DROPFILES>();
            int fs = 0;
            var fba = new List<byte[]>();
            foreach (var f in files)
            {
                var b = System.Text.Encoding.Unicode.GetBytes(f + '\0');
                fba.Add(b); fs += b.Length;
            }
            fs += 2;

            IntPtr hg = NativeMethods.GlobalAlloc(0x0042, (UIntPtr)(ss + fs));
            if (hg == IntPtr.Zero) return;

            IntPtr p = NativeMethods.GlobalLock(hg);
            if (p == IntPtr.Zero) { NativeMethods.GlobalFree(hg); return; }

            Marshal.StructureToPtr(new DROPFILES
            {
                pFiles = (uint)ss,
                pt = new POINT(),
                fNC = false,
                fWide = true
            }, p, false);

            IntPtr fp = IntPtr.Add(p, ss);
            foreach (var b in fba) { Marshal.Copy(b, 0, fp, b.Length); fp = IntPtr.Add(fp, b.Length); }
            Marshal.WriteInt16(fp, 0);

            NativeMethods.GlobalUnlock(hg);
            NativeMethods.PostMessage(hWnd, NativeMethods.WM_DROPFILES, hg, IntPtr.Zero);
        }
        catch { }
    }

    // ── Log ────────────────────────────────────────────

    private static void Log(string msg)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WindowDock.log"),
                $"{DateTime.Now:HH:mm:ss.fff} [{Environment.CurrentManagedThreadId}] {msg}\n");
        }
        catch { }
    }
}
