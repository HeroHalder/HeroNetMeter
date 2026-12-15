using System;
using System.Linq;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace HeroNetMeter
{
    public partial class MainWindow : Window
    {
        private const double MaxSpeedKBps = 2.0 * 1024.0 * 1024.0;
        private const double TaskbarPadding = 5.0;

        private const int GWLP_HWNDPARENT = -8;
        private const int GWL_EXSTYLE = -20;

        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOPMOST = 0x00000008;

        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;

        private const int OBJID_WINDOW = 0;

        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint EVENT_SYSTEM_MENUPOPUPSTART = 0x0006;
        private const uint EVENT_SYSTEM_MENUPOPUPEND = 0x0007;
        private const uint EVENT_OBJECT_SHOW = 0x8002;

        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private DispatcherTimer? _networkTimer;
        private DispatcherTimer? _positionTimer;
        private DispatcherTimer? _animationTimer;
        private DispatcherTimer? _aggressiveTimer;
        private DispatcherTimer? _aggressiveCooldownTimer;

        private IntPtr _hwnd;
        private IntPtr _ownerTaskbar;
        private HwndSource? _hwndSource;
        private IntPtr _systemEventHook;
        private IntPtr _objectShowHook;

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        private WinEventDelegate? _winEventCallback;

        private long _lastDownload;
        private long _lastUpload;

        private double _downloadSpeed;
        private double _uploadSpeed;

        private double _currentAngle;
        private double _targetAngle;

        private bool _closing;
        private bool _hasPosition;
        private bool _isAggressiveMode;

        private int _lastX;
        private int _lastY;

        private Line? _needle;
        private Polygon? _needleTip;

        private readonly Brush _neutralBrush =
            new SolidColorBrush(Color.FromRgb(55, 65, 81));

        private readonly Brush _redBrush =
            new SolidColorBrush(Color.FromRgb(239, 68, 68));

        private readonly Brush _yellowBrush =
            new SolidColorBrush(Color.FromRgb(234, 179, 8));

        private readonly Brush _greenBrush =
            new SolidColorBrush(Color.FromRgb(34, 197, 94));

        private readonly Brush _centerBrush =
            new SolidColorBrush(Color.FromRgb(255, 255, 255));

        public MainWindow()
        {
            InitializeComponent();

            Loaded += MainWindow_Loaded;
            SourceInitialized += MainWindow_SourceInitialized;
            Closed += MainWindow_Closed;
        }

        // ----------------------------------------------------
        // WINDOW MANAGEMENT & ADAPTIVE TOPMOST
        // ----------------------------------------------------

        private void MainWindow_SourceInitialized(
            object? sender,
            EventArgs e)
        {
            _hwnd = new WindowInteropHelper(this).Handle;

            _hwndSource = HwndSource.FromHwnd(_hwnd);

            if (_hwndSource != null)
                _hwndSource.AddHook(WindowProc);

            ConfigureWindow();
            BindOwnerToTaskbar();
            InitializeAdaptiveTimers();
            HookShellEvents();
            RestoreMeter();
        }

        private void InitializeAdaptiveTimers()
        {
            _aggressiveTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _aggressiveTimer.Tick += (_, _) =>
            {
                if (_closing || !_isAggressiveMode)
                {
                    _aggressiveTimer?.Stop();
                    return;
                }

                RestoreMeter();
            };

            _aggressiveCooldownTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(2000)
            };
            _aggressiveCooldownTimer.Tick += (_, _) => ExitAggressiveMode();
        }

        private void HookShellEvents()
        {
            _winEventCallback = OnWinEvent;

            _systemEventHook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_MENUPOPUPEND,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                WINEVENT_OUTOFCONTEXT |
                WINEVENT_SKIPOWNPROCESS);

            _objectShowHook = SetWinEventHook(
                EVENT_OBJECT_SHOW,
                EVENT_OBJECT_SHOW,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                WINEVENT_OUTOFCONTEXT |
                WINEVENT_SKIPOWNPROCESS);
        }

        private void OnWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (_closing || _hwnd == IntPtr.Zero || hwnd == _hwnd)
                return;

            if (eventType == EVENT_OBJECT_SHOW && idObject != OBJID_WINDOW)
                return;

            if (eventType == EVENT_SYSTEM_FOREGROUND ||
                eventType == EVENT_SYSTEM_MENUPOPUPSTART ||
                eventType == EVENT_SYSTEM_MENUPOPUPEND ||
                eventType == EVENT_OBJECT_SHOW)
            {
                Dispatcher.BeginInvoke(
                    DispatcherPriority.Normal,
                    new Action(EnterAggressiveMode));
            }
        }

        private void EnterAggressiveMode()
        {
            if (_closing || _hwnd == IntPtr.Zero)
                return;

            _isAggressiveMode = true;
            RestoreMeter();

            if (_aggressiveTimer != null && !_aggressiveTimer.IsEnabled)
                _aggressiveTimer.Start();

            _aggressiveCooldownTimer?.Stop();
            _aggressiveCooldownTimer?.Start();
        }

        private void ExitAggressiveMode()
        {
            _aggressiveCooldownTimer?.Stop();
            _aggressiveTimer?.Stop();
            _isAggressiveMode = false;
        }

        private IntPtr WindowProc(
            IntPtr hwnd,
            int msg,
            IntPtr wParam,
            IntPtr lParam,
            ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }

            return IntPtr.Zero;
        }

        private void ConfigureWindow()
        {
            if (_hwnd == IntPtr.Zero)
                return;

            long style = GetWindowLongValue(_hwnd, GWL_EXSTYLE);
            style |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            SetWindowLongValue(_hwnd, GWL_EXSTYLE, style);

            Topmost = true;
        }

        private void BindOwnerToTaskbar()
        {
            if (_closing || _hwnd == IntPtr.Zero)
                return;

            IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
            if (taskbar == IntPtr.Zero || taskbar == _ownerTaskbar)
                return;

            SetWindowLongValue(_hwnd, GWLP_HWNDPARENT, taskbar.ToInt64());
            _ownerTaskbar = taskbar;
        }

        private void RestoreMeter()
        {
            if (_closing || _hwnd == IntPtr.Zero)
                return;

            BindOwnerToTaskbar();

            SetWindowPos(
                _hwnd,
                HWND_TOPMOST,
                0, 0, 0, 0,
                SWP_NOMOVE |
                SWP_NOSIZE |
                SWP_NOACTIVATE |
                SWP_SHOWWINDOW);
        }

        // ----------------------------------------------------
        // INITIALIZATION
        // ----------------------------------------------------

        private void MainWindow_Loaded(
            object sender,
            RoutedEventArgs e)
        {
            DrawMeter();

            GetNetworkTotals(
                out _lastDownload,
                out _lastUpload);

            _networkTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };

            _networkTimer.Tick += (_, _) => UpdateNetwork();
            _networkTimer.Start();

            _positionTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(700)
            };

            _positionTimer.Tick += (_, _) =>
            {
                PositionWidget();

                if (!_isAggressiveMode)
                {
                    RestoreMeter();
                }
            };

            _positionTimer.Start();

            _animationTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };

            _animationTimer.Tick += (_, _) => AnimateNeedle();
            _animationTimer.Start();

            PositionWidget();
            EnterAggressiveMode();
        }

        // ----------------------------------------------------
        // SMART TASKBAR POSITIONING
        // ----------------------------------------------------

        private void PositionWidget()
        {
            if (_hwnd == IntPtr.Zero || _closing)
                return;

            try
            {
                IntPtr taskbar = FindWindow("Shell_TrayWnd", null);

                if (taskbar == IntPtr.Zero)
                    return;

                if (!GetWindowRect(taskbar, out RECT taskbarRect))
                    return;

                double taskLeft = taskbarRect.Left;
                double taskRight = taskbarRect.Right;
                double taskTop = taskbarRect.Top;
                double taskBottom = taskbarRect.Bottom;

                double taskWidth = taskRight - taskLeft;
                double taskHeight = taskBottom - taskTop;

                if (taskWidth <= 0 || taskHeight <= 0)
                    return;

                if (taskWidth <= taskHeight)
                    return;

                double dpiScale = 1.0;

                PresentationSource? source =
                    PresentationSource.FromVisual(this);

                if (source?.CompositionTarget != null)
                {
                    dpiScale =
                        source.CompositionTarget.TransformToDevice.M11;
                }

                double meterWidth = ActualWidth * dpiScale;
                double meterHeight = ActualHeight * dpiScale;

                if (meterWidth <= 0 || meterHeight <= 0)
                    return;

                AutomationElement root =
                    AutomationElement.FromHandle(taskbar);

                AutomationElementCollection elements =
                    root.FindAll(
                        TreeScope.Descendants,
                        System.Windows.Automation.Condition.TrueCondition);

                List<Rect> obstacles = new List<Rect>();

                Rect? startBounds = null;

                foreach (AutomationElement element in elements)
                {
                    try
                    {
                        ControlType type =
                            element.Current.ControlType;

                        if (type != ControlType.Button &&
                            type != ControlType.ListItem)
                            continue;

                        Rect bounds =
                            element.Current.BoundingRectangle;

                        if (bounds.IsEmpty ||
                            bounds.Width <= 0 ||
                            bounds.Height <= 0)
                            continue;

                        if (bounds.Right <= taskLeft ||
                            bounds.Left >= taskRight ||
                            bounds.Bottom <= taskTop ||
                            bounds.Top >= taskBottom)
                            continue;

                        if (bounds.Width > taskWidth * 0.35)
                            continue;

                        if (bounds.Height > taskHeight * 2)
                            continue;

                        obstacles.Add(bounds);

                        string id =
                            element.Current.AutomationId ?? "";

                        string name =
                            element.Current.Name ?? "";

                        if (id.Equals(
                                "StartButton",
                                StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(
                                "Start",
                                StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(
                                "Start button",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            startBounds = bounds;
                        }
                    }
                    catch
                    {
                        // Ignore unavailable UI Automation elements.
                    }
                }

                if (obstacles.Count == 0)
                    return;

                List<(double Left, double Right)> intervals =
                    obstacles
                        .Select(r => (
                            Left: Math.Max(
                                taskLeft,
                                r.Left - TaskbarPadding),
                            Right: Math.Min(
                                taskRight,
                                r.Right + TaskbarPadding)))
                        .Where(r => r.Right > r.Left)
                        .OrderBy(r => r.Left)
                        .ToList();

                List<(double Left, double Right)> merged =
                    new List<(double Left, double Right)>();

                foreach (var interval in intervals)
                {
                    if (merged.Count == 0)
                    {
                        merged.Add(interval);
                        continue;
                    }

                    var last = merged[merged.Count - 1];

                    if (interval.Left <= last.Right)
                    {
                        merged[merged.Count - 1] =
                            (last.Left,
                             Math.Max(last.Right, interval.Right));
                    }
                    else
                    {
                        merged.Add(interval);
                    }
                }

                Rect start;

                if (startBounds.HasValue)
                {
                    start = startBounds.Value;
                }
                else
                {
                    start = obstacles
                        .OrderBy(r => r.Left)
                        .First();
                }

                List<(double Left, double Right)> gaps =
                    new List<(double Left, double Right)>();

                double cursor = taskLeft + TaskbarPadding;

                foreach (var interval in merged)
                {
                    double gapEnd = interval.Left;

                    if (gapEnd - cursor >= meterWidth + TaskbarPadding)
                    {
                        gaps.Add((cursor, gapEnd));
                    }

                    cursor = Math.Max(cursor, interval.Right);
                }

                double finalEnd = taskRight - TaskbarPadding;

                if (finalEnd - cursor >= meterWidth + TaskbarPadding)
                {
                    gaps.Add((cursor, finalEnd));
                }

                if (gaps.Count == 0)
                    return;

                // PRIORITY 1: Gap before Start.

                var beforeStart = gaps
                    .Where(g => g.Right <= start.Left + 1 &&
                                g.Right - g.Left >= meterWidth)
                    .OrderByDescending(g => g.Right)
                    .FirstOrDefault();

                bool foundGap = false;
                double bestX = 0;

                if (beforeStart.Right > beforeStart.Left)
                {
                    bestX = beforeStart.Right - meterWidth;
                    foundGap = true;
                }

                // PRIORITY 2: Gap after Start.

                if (!foundGap)
                {
                    var afterStart = gaps
                        .Where(g => g.Left >= start.Right - 1 &&
                                    g.Right - g.Left >= meterWidth)
                        .OrderBy(g => g.Left)
                        .FirstOrDefault();

                    if (afterStart.Right > afterStart.Left)
                    {
                        bestX = afterStart.Left;
                        foundGap = true;
                    }
                }

                if (!foundGap)
                    return;

                int x = (int)Math.Round(bestX);

                int y = (int)Math.Round(
                    taskTop +
                    (taskHeight - meterHeight) / 2.0);

                if (_hasPosition &&
                    x == _lastX &&
                    y == _lastY)
                {
                    return;
                }

                bool moved = SetWindowPos(
                    _hwnd,
                    HWND_TOPMOST,
                    x, y, 0, 0,
                    SWP_NOSIZE |
                    SWP_NOACTIVATE |
                    SWP_SHOWWINDOW);

                if (moved)
                {
                    _lastX = x;
                    _lastY = y;
                    _hasPosition = true;
                }
            }
            catch
            {
                // Keep the last valid position.
            }
        }

        // ----------------------------------------------------
        // GAUGE DRAWING
        // ----------------------------------------------------

        private void DrawMeter()
        {
            MeterCanvas.Children.Clear();

            DrawArc(_neutralBrush, 2.5);

            _needle = new Line
            {
                X1 = 22,
                Y1 = 22,
                X2 = 22,
                Y2 = 8,
                Stroke = GetSpeedBrush(0),
                StrokeThickness = 2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Tag = "Needle"
            };

            MeterCanvas.Children.Add(_needle);

            _needleTip = new Polygon
            {
                Fill = GetSpeedBrush(0),
                Points = new PointCollection(),
                Tag = "NeedleTip"
            };

            MeterCanvas.Children.Add(_needleTip);

            var center = new Ellipse
            {
                Width = 5,
                Height = 5,
                Fill = _centerBrush
            };

            Canvas.SetLeft(center, 19.5);
            Canvas.SetTop(center, 19.5);

            MeterCanvas.Children.Add(center);

            DrawActiveArc();
            UpdateNeedleGeometry();
        }

        private void DrawArc(Brush brush, double thickness)
        {
            const double centerX = 22;
            const double centerY = 22;
            const double radius = 17;

            for (int angle = 135; angle < 405; angle += 5)
            {
                Point p1 = GetPoint(
                    centerX, centerY, radius, angle);

                Point p2 = GetPoint(
                    centerX, centerY, radius, angle + 5);

                var line = new Line
                {
                    X1 = p1.X,
                    Y1 = p1.Y,
                    X2 = p2.X,
                    Y2 = p2.Y,
                    Stroke = brush,
                    StrokeThickness = thickness,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };

                MeterCanvas.Children.Add(line);
            }
        }

        private Point GetPoint(
            double centerX,
            double centerY,
            double radius,
            double angle)
        {
            double radians = angle * Math.PI / 180.0;

            return new Point(
                centerX + radius * Math.Cos(radians),
                centerY + radius * Math.Sin(radians));
        }

        // ----------------------------------------------------
        // SPEED COLOR LOGIC
        // ----------------------------------------------------

        private Brush GetSpeedBrush(double speedKBps)
        {
            if (speedKBps < 100)
                return _redBrush;

            if (speedKBps < 1024)
                return _yellowBrush;

            return _greenBrush;
        }

        private void UpdateLed(Ellipse led, double speedKBps)
        {
            led.Fill = GetSpeedBrush(speedKBps);
        }

        // ----------------------------------------------------
        // COMBINED SPEED GAUGE
        // ----------------------------------------------------

        private double GetCombinedSpeed()
        {
            return _downloadSpeed + _uploadSpeed;
        }

        private double SpeedToProgress(double speedKBps)
        {
            double progress =
                Math.Log10(1.0 + Math.Max(0, speedKBps)) /
                Math.Log10(1.0 + MaxSpeedKBps);

            return Math.Clamp(progress, 0.0, 1.0);
        }

        private void DrawActiveArc()
        {
            var oldLines = MeterCanvas.Children
                .OfType<Line>()
                .Where(line => line.Tag?.ToString() == "ActiveArc")
                .ToList();

            foreach (Line line in oldLines)
                MeterCanvas.Children.Remove(line);

            double combinedSpeed = GetCombinedSpeed();

            double progress = SpeedToProgress(combinedSpeed);

            Brush activeBrush = GetSpeedBrush(combinedSpeed);

            int endAngle = 135 + (int)(270 * progress);

            int needleIndex = _needle != null
                ? MeterCanvas.Children.IndexOf(_needle)
                : MeterCanvas.Children.Count;

            for (int angle = 135; angle < endAngle; angle += 5)
            {
                int nextAngle = Math.Min(angle + 5, endAngle);

                Point p1 = GetPoint(22, 22, 17, angle);
                Point p2 = GetPoint(22, 22, 17, nextAngle);

                var line = new Line
                {
                    X1 = p1.X,
                    Y1 = p1.Y,
                    X2 = p2.X,
                    Y2 = p2.Y,
                    Stroke = activeBrush,
                    StrokeThickness = 2.5,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Tag = "ActiveArc"
                };

                if (needleIndex >= 0)
                    MeterCanvas.Children.Insert(needleIndex++, line);
                else
                    MeterCanvas.Children.Add(line);
            }

            if (_needle != null)
                _needle.Stroke = activeBrush;

            if (_needleTip != null)
                _needleTip.Fill = activeBrush;
        }

        // ----------------------------------------------------
        // NEEDLE ANIMATION
        // ----------------------------------------------------

        private void AnimateNeedle()
        {
            double difference = _targetAngle - _currentAngle;

            if (Math.Abs(difference) < 0.5)
                _currentAngle = _targetAngle;
            else
                _currentAngle += difference * 0.18;

            UpdateNeedleGeometry();
        }

        private void UpdateNeedleGeometry()
        {
            if (_needle == null || _needleTip == null)
                return;

            double angle = 135 + _currentAngle;

            double radians = angle * Math.PI / 180.0;

            Point tip = GetPoint(22, 22, 15.5, angle);
            Point basePoint = GetPoint(22, 22, 11.5, angle);

            double perpendicularX = -Math.Sin(radians);
            double perpendicularY = Math.Cos(radians);

            Point left = new Point(
                basePoint.X + perpendicularX * 2.0,
                basePoint.Y + perpendicularY * 2.0);

            Point right = new Point(
                basePoint.X - perpendicularX * 2.0,
                basePoint.Y - perpendicularY * 2.0);

            _needle.X1 = 22;
            _needle.Y1 = 22;
            _needle.X2 = basePoint.X;
            _needle.Y2 = basePoint.Y;

            _needleTip.Points = new PointCollection
            {
                tip,
                left,
                right
            };
        }

        // ----------------------------------------------------
        // NETWORK SPEED
        // ----------------------------------------------------

        private void UpdateNetwork()
        {
            GetNetworkTotals(
                out long currentDownload,
                out long currentUpload);

            double downloadBytes =
                Math.Max(0, currentDownload - _lastDownload);

            double uploadBytes =
                Math.Max(0, currentUpload - _lastUpload);

            _downloadSpeed = downloadBytes / 1024.0 / 0.5;
            _uploadSpeed = uploadBytes / 1024.0 / 0.5;

            _lastDownload = currentDownload;
            _lastUpload = currentUpload;

            DownloadText.Text = FormatSpeed(_downloadSpeed);
            UploadText.Text = FormatSpeed(_uploadSpeed);

            UpdateLed(DownloadLed, _downloadSpeed);
            UpdateLed(UploadLed, _uploadSpeed);

            double combinedSpeed = GetCombinedSpeed();

            _targetAngle =
                SpeedToProgress(combinedSpeed) * 270.0;

            DrawActiveArc();
        }

        private void GetNetworkTotals(
            out long download,
            out long upload)
        {
            download = 0;
            upload = 0;

            foreach (NetworkInterface network in
                     NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (network.OperationalStatus != OperationalStatus.Up)
                        continue;

                    if (network.NetworkInterfaceType ==
                            NetworkInterfaceType.Loopback ||
                        network.NetworkInterfaceType ==
                            NetworkInterfaceType.Tunnel)
                        continue;

                    IPv4InterfaceStatistics stats =
                        network.GetIPv4Statistics();

                    download += stats.BytesReceived;
                    upload += stats.BytesSent;
                }
                catch
                {
                    // Ignore unavailable network interfaces.
                }
            }
        }

        private string FormatSpeed(double speedKBps)
        {
            if (speedKBps >= 1024.0 * 1024.0)
                return $"{speedKBps / 1024.0 / 1024.0:0.00} GB/s";

            if (speedKBps >= 1024.0)
                return $"{speedKBps / 1024.0:0.00} MB/s";

            return $"{speedKBps:0.00} KB/s";
        }

        // ----------------------------------------------------
        // CLEANUP
        // ----------------------------------------------------

        private void MainWindow_Closed(
            object? sender,
            EventArgs e)
        {
            _closing = true;

            _networkTimer?.Stop();
            _positionTimer?.Stop();
            _animationTimer?.Stop();
            _aggressiveTimer?.Stop();
            _aggressiveCooldownTimer?.Stop();

            if (_systemEventHook != IntPtr.Zero)
            {
                UnhookWinEvent(_systemEventHook);
                _systemEventHook = IntPtr.Zero;
            }

            if (_objectShowHook != IntPtr.Zero)
            {
                UnhookWinEvent(_objectShowHook);
                _objectShowHook = IntPtr.Zero;
            }

            _winEventCallback = null;

            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WindowProc);
                _hwndSource = null;
            }
        }

        // ----------------------------------------------------
        // WINDOWS API
        // ----------------------------------------------------

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(
            IntPtr hWnd,
            out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr FindWindow(
            string lpClassName,
            string? lpWindowName);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(
            IntPtr hWnd,
            int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong32(
            IntPtr hWnd,
            int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr64(
            IntPtr hWnd,
            int nIndex,
            IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong32(
            IntPtr hWnd,
            int nIndex,
            int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess,
            uint idThread,
            uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWinEvent(
            IntPtr hWinEventHook);

        private long GetWindowLongValue(
            IntPtr hwnd,
            int index)
        {
            if (IntPtr.Size == 8)
                return GetWindowLongPtr64(hwnd, index).ToInt64();

            return GetWindowLong32(hwnd, index);
        }

        private void SetWindowLongValue(
            IntPtr hwnd,
            int index,
            long value)
        {
            if (IntPtr.Size == 8)
                SetWindowLongPtr64(hwnd, index, new IntPtr(value));
            else
                SetWindowLong32(hwnd, index, (int)value);
        }
    }
}