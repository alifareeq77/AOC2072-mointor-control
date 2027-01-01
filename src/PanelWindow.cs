using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace MonitorControl
{
    class Preset
    {
        public readonly string Name;
        public readonly int Percent;

        public Preset(string name, int percent)
        {
            Name = name;
            Percent = percent;
        }
    }

    // The popover that opens from the tray icon.
    class PanelWindow : Window
    {
        public static readonly Preset[] Presets =
        {
            new Preset("Night", 10),
            new Preset("Evening", 30),
            new Preset("Day", 60),
            new Preset("Max", 100),
        };

        // How long a switch may take before the monitor's own answer is believed over the request.
        const int SwitchSettleMs = 700, SwitchRetryMs = 400, SwitchTimeoutMs = 6000;
        const int ReloadIntervalMs = 10000;

        static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        readonly FrameworkElement root;
        readonly TranslateTransform rootShift = new TranslateTransform();
        readonly TextBlock monitorName, brightnessText, contrastText, inputText, statusText, confirmText;
        readonly Button monitorButton;
        readonly FrameworkElement monitorChevron;
        readonly Border segIndicator, confirmPanel, shadowCard;
        readonly Grid segGrid;
        readonly CheckBox loginSwitch;
        readonly PillSlider brightness, contrast;
        readonly List<Button> presetButtons = new List<Button>();
        readonly List<Button> inputButtons = new List<Button>();
        readonly DispatcherTimer pollTimer, reloadTimer;

        List<DdcMonitor> monitors = new List<DdcMonitor>();
        // "picked" is the user's own choice from the menu, which is never changed automatically.
        DdcMonitor current, picked;
        bool brightnessKnown, contrastKnown;
        int currentInput = -1;
        int confirmTarget = -1;
        bool polling;
        bool reloading, reloadAgain;
        DateTime lastReload = DateTime.MinValue;
        int failedPolls;
        // Changes with every switch, so replies to reads that began before it are ignored.
        volatile int inputEpoch;
        bool switching;
        int switchedFrom = -1;
        bool syncingLogin;
        bool anchoredBottom = true;
        bool shuttingDown;
        DateTime hiddenAt = DateTime.MinValue;

        // Slider writes: the newest value wins, and only one write runs at a time.
        readonly object writeLock = new object();
        int? wantBrightness, wantContrast;
        bool writerBusy;
        int writeEpoch;

        public event EventHandler QuitRequested;
        public event EventHandler InputChanged;

        public int CurrentInput { get { return currentInput; } }

        bool CanControl { get { return current != null && !current.BuiltIn; } }

        public PanelWindow()
        {
            Title = "Monitor Control";
            Width = 400;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            UseLayoutRounding = true;

            using (var stream = Program.OpenResource("MainWindow.xaml"))
                root = (FrameworkElement)XamlReader.Load(stream);
            root.RenderTransform = rootShift;
            Content = root;

            monitorName = Find<TextBlock>("MonitorName");
            monitorButton = Find<Button>("MonitorButton");
            monitorChevron = Find<FrameworkElement>("MonitorChevron");
            brightnessText = Find<TextBlock>("BrightnessText");
            contrastText = Find<TextBlock>("ContrastText");
            inputText = Find<TextBlock>("InputText");
            statusText = Find<TextBlock>("StatusText");
            confirmText = Find<TextBlock>("ConfirmText");
            segIndicator = Find<Border>("SegIndicator");
            confirmPanel = Find<Border>("ConfirmPanel");
            shadowCard = Find<Border>("ShadowCard");
            segGrid = Find<Grid>("SegGrid");
            loginSwitch = Find<CheckBox>("LoginSwitch");

            brightness = new PillSlider { StrokeIcon = Icons.Sun };
            contrast = new PillSlider { StrokeIcon = Icons.ContrastRing, FillIcon = Icons.ContrastHalf };
            Find<ContentControl>("BrightnessHost").Content = brightness;
            Find<ContentControl>("ContrastHost").Content = contrast;
            brightness.ValueChanged += (s, e) => { QueueWrite(DdcMonitor.Brightness, brightness.Value); UpdateLabels(); };
            contrast.ValueChanged += (s, e) => { QueueWrite(DdcMonitor.Contrast, contrast.Value); UpdateLabels(); };

            var chipStyle = (Style)root.FindResource("Chip");
            var presetGrid = Find<UniformGrid>("PresetGrid");
            foreach (var p in Presets)
            {
                var preset = p;
                var b = new Button { Content = p.Name, Style = chipStyle, Margin = new Thickness(3, 0, 3, 0) };
                b.Click += (s, e) => ApplyPreset(preset.Percent);
                presetButtons.Add(b);
                presetGrid.Children.Add(b);
            }

            var segStyle = (Style)root.FindResource("Segment");
            var segButtons = Find<UniformGrid>("SegButtons");
            foreach (var src in DdcMonitor.Inputs)
            {
                int code = src.Code;
                var b = new Button { Content = src.Name, Style = segStyle };
                b.Click += (s, e) => RequestInput(code);
                inputButtons.Add(b);
                segButtons.Children.Add(b);
            }
            segGrid.SizeChanged += (s, e) => PositionIndicator(false);

            Find<Button>("ConfirmCancel").Click += (s, e) => HideConfirm();
            Find<Button>("ConfirmOk").Click += (s, e) => { int code = confirmTarget; HideConfirm(); DoSwitch(code); };
            Find<Button>("CloseButton").Click += (s, e) => HidePanel();
            Find<Button>("QuitButton").Click += (s, e) => { if (QuitRequested != null) QuitRequested(this, EventArgs.Empty); };
            monitorButton.Click += (s, e) => ShowMonitorMenu();

            loginSwitch.Checked += (s, e) => { if (!syncingLogin) LoginItem.Set(true); };
            loginSwitch.Unchecked += (s, e) => { if (!syncingLogin) LoginItem.Set(false); };
            SyncLogin();

            Deactivated += (s, e) => HidePanel();
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) HidePanel(); };
            SizeChanged += (s, e) => { if (IsVisible) Reposition(); };

            // Picks up input changes made elsewhere, e.g. with the monitor's own buttons.
            pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            pollTimer.Tick += (s, e) => PollInput();

            // Windows reports one display change as several events; wait for them to end.
            reloadTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            reloadTimer.Tick += (s, e) => { reloadTimer.Stop(); ReloadMonitors(); };

            ApplyTheme();
            SetStatus(null, false);
            ReloadMonitors();
        }

        T Find<T>(string name) where T : class
        {
            return (T)root.FindName(name);
        }

        // ---- Showing and hiding ----

        public void ShowPanel()
        {
            if (IsVisible)
            {
                Activate();
                return;
            }
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            FitHeight();
            Show();
            UpdateLayout();
            Reposition();
            Activate();

            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
            rootShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(anchoredBottom ? 10 : -10, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
            pollTimer.Start();
            if (CanControl) RefreshValues();
            else if (!reloading) ReloadMonitors();
        }

        public void HidePanel()
        {
            if (!IsVisible) return;
            pollTimer.Stop();
            HideConfirm();
            Hide();
            hiddenAt = DateTime.Now;
        }

        public void TogglePanel()
        {
            // Clicking the tray icon deactivates (and so hides) the panel first; don't reopen it.
            if (IsVisible) HidePanel();
            else if ((DateTime.Now - hiddenAt).TotalMilliseconds > 300) ShowPanel();
        }

        // Makes the window tall enough for the confirmation from the start. Resizing and moving it
        // when the confirmation opens makes the whole panel jump; the spare space is transparent.
        void FitHeight()
        {
            confirmText.Text = ConfirmMessage("DisplayPort");
            confirmPanel.Visibility = Visibility.Visible;
            root.Measure(new Size(Width, double.PositiveInfinity));
            Height = Math.Ceiling(root.DesiredSize.Height);
            confirmPanel.Visibility = Visibility.Collapsed;
        }

        // Next to the tray: bottom-right, or top-right when the taskbar is at the top.
        void Reposition()
        {
            var wa = SystemParameters.WorkArea;
            anchoredBottom = wa.Top <= 0;
            root.VerticalAlignment = anchoredBottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            Left = wa.Right - ActualWidth + 6;
            Top = anchoredBottom ? wa.Bottom - ActualHeight + 6 : wa.Top - 6;
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // Alt+F4 only hides the panel; the app keeps running in the tray.
            if (!shuttingDown)
            {
                e.Cancel = true;
                HidePanel();
            }
            base.OnClosing(e);
        }

        public void Shutdown()
        {
            shuttingDown = true;
            pollTimer.Stop();
            reloadTimer.Stop();
            foreach (var m in monitors) m.Release();
            Close();
        }

        public void ApplyTheme()
        {
            bool dark = Theme.IsDark();
            Theme.Apply(Resources, dark);
            var shadow = shadowCard.Effect as DropShadowEffect;
            if (shadow != null) shadow.Opacity = dark ? 0.55 : 0.2;
            brightness.InvalidateVisual();
            contrast.InvalidateVisual();
        }

        // ---- Monitors ----

        // Called when displays change or the PC wakes up.
        public void ScheduleReload()
        {
            if (shuttingDown) return;
            reloadTimer.Stop();
            reloadTimer.Start();
        }

        void ReloadAfterFailure()
        {
            if ((DateTime.UtcNow - lastReload).TotalMilliseconds > ReloadIntervalMs) ReloadMonitors();
        }

        void ReloadMonitors()
        {
            if (reloading)
            {
                reloadAgain = true;
                return;
            }
            reloading = true;
            lastReload = DateTime.UtcNow;
            var known = monitors;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<DdcMonitor> found = null;
                try { found = DdcMonitor.Refresh(known); }
                catch (Exception ex) { Program.Log(ex); }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    reloading = false;
                    if (shuttingDown) return;
                    if (found != null) SetMonitors(found);
                    if (!reloadAgain) return;
                    reloadAgain = false;
                    ReloadMonitors();
                }));
            });
        }

        void SetMonitors(List<DdcMonitor> found)
        {
            monitors = found;
            failedPolls = 0;
            monitorChevron.Visibility = monitors.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            monitorButton.IsHitTestVisible = monitors.Count > 1;

            // On a laptop the built-in screen usually comes first; prefer one that can be controlled.
            DdcMonitor best = null;
            foreach (var m in monitors) if (best == null || m.Score > best.Score) best = m;
            if (!monitors.Contains(picked)) picked = null;
            bool keep = current != null && monitors.Contains(current) &&
                (current == picked || switching || current.Score >= best.Score);
            SetCurrent(keep ? current : best);
        }

        void SetCurrent(DdcMonitor m)
        {
            if (m != current)
            {
                current = m;
                brightnessKnown = contrastKnown = false;
                ForgetInput();
            }
            monitorName.Text = m != null ? m.Name : "No monitor found";
            brightness.IsEnabled = contrast.IsEnabled = segGrid.IsEnabled = CanControl;
            brightness.Opacity = contrast.Opacity = segGrid.Opacity = CanControl ? 1 : 0.4;
            foreach (var b in presetButtons)
            {
                b.IsEnabled = CanControl;
                b.Opacity = CanControl ? 1 : 0.4;
            }
            UpdateLabels();
            if (m == null) SetStatus("No monitor with DDC/CI was found.", true);
            else if (m.BuiltIn) SetStatus("Connect a monitor: built-in screens won't work.", true);
            else RefreshValues();
        }

        void ForgetInput()
        {
            inputEpoch++;
            switching = false;
            HideConfirm();
            SetCurrentInput(-1, false);
        }

        void ShowMonitorMenu()
        {
            var menu = new ContextMenu { PlacementTarget = monitorButton, Placement = PlacementMode.Bottom };
            foreach (var m in monitors)
            {
                var monitor = m;
                var item = new MenuItem { Header = m.Name, IsCheckable = true, IsChecked = m == current };
                item.Click += (s, e) => SelectMonitor(monitor);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        void SelectMonitor(DdcMonitor m)
        {
            picked = m;
            SetCurrent(m);
        }

        // Reads everything off the UI thread; DDC/CI replies take tens of milliseconds each.
        void RefreshValues()
        {
            var m = current;
            if (m == null) return;
            int inputAtStart = inputEpoch, writesAtStart = writeEpoch;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int b, bMax, c, cMax, input, iMax;
                bool okB = m.TryGet(DdcMonitor.Brightness, out b, out bMax);
                bool okC = m.TryGet(DdcMonitor.Contrast, out c, out cMax);
                bool okI = m.TryGet(DdcMonitor.Input, out input, out iMax);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (m != current) return;
                    bool idle = !writerBusy && writesAtStart == writeEpoch;
                    if (okB && idle && !brightness.IsDragging)
                    {
                        brightness.Maximum = bMax > 0 ? bMax : 100;
                        brightness.SetLevel(b, true);
                        brightnessKnown = true;
                    }
                    if (okC && idle && !contrast.IsDragging)
                    {
                        contrast.Maximum = cMax > 0 ? cMax : 100;
                        contrast.SetLevel(c, true);
                        contrastKnown = true;
                    }
                    // Some monitors put extra data in the high byte; the input code is the low byte.
                    if (okI && !switching && inputAtStart == inputEpoch) SetCurrentInput(input & 0xFF, true);
                    UpdateLabels();
                    if (okB || okC) SetStatus(null, false);
                    else
                    {
                        SetStatus("No reply. Turn on DDC/CI in the monitor's menu.", true);
                        ReloadAfterFailure();
                    }
                }));
            });
        }

        public void PollInput()
        {
            var m = current;
            if (!CanControl || polling || switching || writerBusy) return;
            polling = true;
            int inputAtStart = inputEpoch;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int input, max;
                bool ok = m.TryGet(DdcMonitor.Input, out input, out max);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    polling = false;
                    if (m != current || switching || inputAtStart != inputEpoch) return;
                    if (ok)
                    {
                        failedPolls = 0;
                        SetCurrentInput(input & 0xFF, true);
                    }
                    // Reads often fail while another input is showing; keep the last known value,
                    // but get a new handle in case the old one died.
                    else if (++failedPolls >= 2) ReloadAfterFailure();
                }));
            });
        }

        // ---- Brightness and contrast ----

        public void ApplyPreset(int percent)
        {
            if (!CanControl) return;
            int v = (int)Math.Round(percent * brightness.Maximum / 100.0);
            brightness.SetLevel(v, true);
            QueueWrite(DdcMonitor.Brightness, v);
            UpdateLabels();
        }

        void QueueWrite(byte code, int value)
        {
            var m = current;
            if (m == null) return;
            writeEpoch++;
            if (code == DdcMonitor.Brightness) brightnessKnown = true;
            else contrastKnown = true;
            lock (writeLock)
            {
                if (code == DdcMonitor.Brightness) wantBrightness = value;
                else wantContrast = value;
                if (writerBusy) return;
                writerBusy = true;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                while (true)
                {
                    int? b, c;
                    lock (writeLock)
                    {
                        b = wantBrightness;
                        c = wantContrast;
                        wantBrightness = wantContrast = null;
                        if (b == null && c == null)
                        {
                            writerBusy = false;
                            return;
                        }
                    }
                    bool ok = true;
                    if (b.HasValue) ok &= m.Set(DdcMonitor.Brightness, b.Value);
                    if (c.HasValue) ok &= m.Set(DdcMonitor.Contrast, c.Value);
                    if (!ok) Dispatcher.BeginInvoke(new Action(() => SetStatus("The monitor didn't accept the change.", true)));
                }
            });
        }

        void UpdateLabels()
        {
            brightnessText.Text = brightnessKnown ? Percent(brightness) + "%" : "";
            contrastText.Text = contrastKnown ? Percent(contrast) + "%" : "";
            for (int i = 0; i < Presets.Length; i++)
                presetButtons[i].Tag = brightnessKnown && Percent(brightness) == Presets[i].Percent ? "selected" : null;
        }

        static int Percent(PillSlider s)
        {
            return (int)Math.Round(s.Value * 100.0 / s.Maximum);
        }

        // ---- Input source ----

        public void RequestInput(int code)
        {
            if (!CanControl || code == currentInput) return;
            // Leaving the input this PC is on blanks the screen for this PC, so ask first.
            ShowPanel();
            confirmTarget = code;
            confirmText.Text = ConfirmMessage(DdcMonitor.InputName(code));
            confirmPanel.Visibility = Visibility.Visible;
        }

        static string ConfirmMessage(string input)
        {
            return "Switch to " + input + "? Unless this PC is connected there, its picture will go dark " +
                "until the monitor is switched back.";
        }

        void HideConfirm()
        {
            confirmPanel.Visibility = Visibility.Collapsed;
            confirmTarget = -1;
        }

        void DoSwitch(int code)
        {
            var m = current;
            if (m == null || code < 0) return;
            if (!switching) switchedFrom = currentInput;
            switching = true;
            int epoch = ++inputEpoch;
            SetStatus(null, false);
            SetCurrentInput(code, true);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool sent = m.Set(DdcMonitor.Input, code);
                int actual = -1;
                // The monitor keeps reporting the old input, or nothing at all, while it changes over.
                var clock = Stopwatch.StartNew();
                if (sent) Thread.Sleep(SwitchSettleMs);
                while (sent && epoch == inputEpoch)
                {
                    int input, max;
                    actual = m.TryGet(DdcMonitor.Input, out input, out max) ? input & 0xFF : -1;
                    if (actual == code || clock.ElapsedMilliseconds > SwitchTimeoutMs) break;
                    Thread.Sleep(SwitchRetryMs);
                }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // A newer switch or another monitor took over.
                    if (epoch != inputEpoch) return;
                    inputEpoch++;
                    switching = false;
                    if (!sent)
                    {
                        SetCurrentInput(switchedFrom, true);
                        SetStatus("The monitor didn't accept the input change.", true);
                    }
                    else if (actual >= 0 && actual != code)
                    {
                        SetCurrentInput(actual, true);
                        SetStatus("No switch: check the device on " + DdcMonitor.InputName(code) + ".", true);
                    }
                    // No answer at all usually means it switched and stopped listening to this PC.
                    else SetCurrentInput(code, true);
                }));
            });
        }

        void SetCurrentInput(int code, bool animate)
        {
            inputText.Text = switching ? "Switching..." : code < 0 ? "" : DdcMonitor.InputName(code);
            if (code == currentInput) return;
            currentInput = code;
            PositionIndicator(animate);
            if (InputChanged != null) InputChanged(this, EventArgs.Empty);
        }

        void PositionIndicator(bool animate)
        {
            int index = Array.FindIndex(DdcMonitor.Inputs, i => i.Code == currentInput);
            for (int i = 0; i < inputButtons.Count; i++)
                inputButtons[i].FontWeight = i == index ? FontWeights.SemiBold : FontWeights.Normal;
            if (index < 0 || segGrid.ActualWidth <= 0)
            {
                segIndicator.Visibility = Visibility.Hidden;
                return;
            }

            double width = segGrid.ActualWidth / inputButtons.Count;
            segIndicator.Width = width;
            var shift = (TranslateTransform)segIndicator.RenderTransform;
            // Don't slide in from the left edge the first time it appears.
            bool slide = animate && segIndicator.Visibility == Visibility.Visible;
            segIndicator.Visibility = Visibility.Visible;
            if (slide)
                shift.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(index * width, TimeSpan.FromMilliseconds(240)) { EasingFunction = EaseOut });
            else
            {
                shift.BeginAnimation(TranslateTransform.XProperty, null);
                shift.X = index * width;
            }
        }

        // ---- Settings and status ----

        public void SyncLogin()
        {
            syncingLogin = true;
            loginSwitch.IsChecked = LoginItem.IsEnabled();
            syncingLogin = false;
        }

        void SetStatus(string text, bool error)
        {
            statusText.Text = text ?? "Monitor Control " + Program.Version;
            statusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "TextSecondary");
        }
    }
}
