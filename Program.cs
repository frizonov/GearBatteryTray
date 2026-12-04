using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

[assembly: AssemblyTitle("MouseBatteryTray")]
[assembly: AssemblyDescription("Windows system tray battery monitor for 8K wireless mice (VID 373B) and Bluetooth peripherals")]
[assembly: AssemblyVersion("3.0.0.0")]

namespace MouseBatteryTray
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\MouseBatteryTray_VID373B_Mutex", out createdNew))
            {
                if (!createdNew)
                    return;

                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayAppContext());
            }
        }
    }

    enum IconStyle
    {
        Capsule = 0,
        Vertical = 1,
        Number = 2,
        Circle = 3
    }

    enum DeviceKind
    {
        Mouse,
        Headphones,
        Keyboard,
        Gamepad,
        Other
    }

    sealed class DeviceReading
    {
        public string Id;
        public string Name;
        public DeviceKind Kind;
        public int Percentage;
        public bool IsCharging;
        public int VoltageMv;
        public bool IsOnline;
        public string Detail;
    }

    sealed class DeviceState
    {
        public string Id;
        public string Name;
        public DeviceKind Kind;
        public int? LastPercentage;
        public bool LastCharging;
        public int LastVoltageMv;
        public bool IsOnline;
        public bool LowBatteryNotified;
        public string Detail;

        public DateTime? LastChargeTime;
        public DateTime LastChargeSavedAt = DateTime.MinValue;

        // Active-usage discharge tracking for remaining time estimation
        public DateTime? LastActiveSampleTime;
        public double ActiveDischargeSeconds;
        public int? SessionStartPct;
        public double? DrainPctPerHour;
        public DateTime DrainSavedAt = DateTime.MinValue;

        public string KindIcon
        {
            get
            {
                switch (Kind)
                {
                    case DeviceKind.Mouse: return "🖱";
                    case DeviceKind.Headphones: return "🎧";
                    case DeviceKind.Keyboard: return "⌨";
                    case DeviceKind.Gamepad: return "🎮";
                    default: return "🔋";
                }
            }
        }

        public string ShortLabel
        {
            get
            {
                if (!string.IsNullOrEmpty(Name))
                    return Name;
                switch (Kind)
                {
                    case DeviceKind.Mouse: return "Мышь";
                    case DeviceKind.Headphones: return "Наушники";
                    case DeviceKind.Keyboard: return "Клавиатура";
                    case DeviceKind.Gamepad: return "Геймпад";
                    default: return "Устройство";
                }
            }
        }

        public string FormatRemainingTime()
        {
            if (LastCharging || !LastPercentage.HasValue || !DrainPctPerHour.HasValue || DrainPctPerHour.Value <= 0.05)
                return null;

            double hours = LastPercentage.Value / DrainPctPerHour.Value;
            if (hours > 24 * 60) // cap unrealistic >60 days
                return null;

            if (hours < 1.0)
            {
                int mins = Math.Max(1, (int)Math.Round(hours * 60));
                return "~" + mins + "м";
            }
            if (hours < 24.0)
            {
                int h = (int)Math.Floor(hours);
                int m = (int)Math.Round((hours - h) * 60);
                if (m == 60) { h++; m = 0; }
                return m > 0 ? string.Format("~{0}ч {1}м", h, m) : string.Format("~{0}ч", h);
            }
            int d = (int)Math.Floor(hours / 24.0);
            int remH = (int)Math.Round(hours - d * 24.0);
            if (remH == 24) { d++; remH = 0; }
            return remH > 0 ? string.Format("~{0}д {1}ч", d, remH) : string.Format("~{0}д", d);
        }
    }

    static class TrayPagesDecoder
    {
        static readonly int[] Sizes = { 32, 40, 48, 56, 64, 80, 96, 128 };
        const int EntryCount = 16 * 8 * 7;
        static readonly byte[] PagesData = LoadPagesData();

        static byte[] LoadPagesData()
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("tray.pages"))
            {
                if (s == null) return null;
                byte[] buf = new byte[s.Length];
                int read = 0;
                while (read < buf.Length)
                {
                    int r = s.Read(buf, read, buf.Length - read);
                    if (r <= 0) break;
                    read += r;
                }
                return buf;
            }
        }

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("shcore.dll")]
        static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [StructLayout(LayoutKind.Sequential)]
        struct POINT
        {
            public int x;
            public int y;
        }

        public static int GetDesiredSize()
        {
            uint dx = 96, dy = 96;
            try
            {
                IntPtr mon = MonitorFromPoint(new POINT { x = 0, y = 0 }, 1);
                if (GetDpiForMonitor(mon, 0, out dx, out dy) != 0)
                    dx = 96;
            }
            catch
            {
                dx = 96;
            }
            return (int)((dx * 32 + 48) / 96);
        }

        public static Bitmap Render(int? value, bool charging, IconStyle style, bool darkTaskbar, int desiredSize)
        {
            if (PagesData == null || PagesData.Length <= EntryCount * 8)
                return null;

            int pct = value.HasValue ? Math.Max(0, Math.Min(100, value.Value)) + 1 : 0;
            int s = (int)style;

            int bestIdx = 0;
            int bestDiff = int.MaxValue;
            for (int i = 0; i < Sizes.Length; i++)
            {
                int diff = Math.Abs(Sizes[i] - desiredSize);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIdx = i;
                }
            }
            int n = Sizes[bestIdx];

            int group = s * 4 + (darkTaskbar ? 1 : 0) * 2 + (charging ? 1 : 0);
            int slot = (group * 8 + bestIdx) * 7 + pct / 16;

            int dataOff = EntryCount * 8 + BitConverter.ToInt32(PagesData, slot * 8);
            int dataLen = BitConverter.ToInt32(PagesData, slot * 8 + 4);
            if (dataOff < 0 || dataLen <= 0 || dataOff + dataLen > PagesData.Length)
                return null;

            using (var ms = new MemoryStream(PagesData, dataOff, dataLen, false))
            {
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                BitmapSource frame = decoder.Frames[0];
                if (frame.Format != System.Windows.Media.PixelFormats.Pbgra32)
                    frame = new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Pbgra32, null, 0);

                int col = pct % 4;
                int row = (pct % 16) / 4;
                var crop = new CroppedBitmap(frame, new System.Windows.Int32Rect(col * n, row * n, n, n));

                int stride = n * 4;
                byte[] pixels = new byte[stride * n];
                crop.CopyPixels(pixels, stride, 0);

                var bmp = new Bitmap(n, n, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                var bd = bmp.LockBits(new Rectangle(0, 0, n, n), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try
                {
                    Marshal.Copy(pixels, 0, bd.Scan0, pixels.Length);
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
                return bmp;
            }
        }
    }

    class TrayAppContext : ApplicationContext
    {
        const string AppName = "MouseBatteryTray";
        const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string SettingsRegPath = @"Software\MouseBatteryTray";
        const string DevicesRegPath = @"Software\MouseBatteryTray\Devices";
        const string PersonalizeRegPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        const int PollIntervalMs = 30000;

        readonly Dictionary<string, DeviceState> _devices = new Dictionary<string, DeviceState>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _deviceOrder = new List<string>();
        readonly Dictionary<string, NotifyIcon> _extraIcons = new Dictionary<string, NotifyIcon>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Icon> _iconHandles = new Dictionary<string, Icon>(StringComparer.OrdinalIgnoreCase);

        readonly NotifyIcon _mainTrayIcon;
        readonly ContextMenuStrip _menu;
        readonly ToolStripMenuItem _autostartItem;
        readonly ToolStripMenuItem _separateIconsItem;
        readonly ToolStripMenuItem _styleNumberItem;
        readonly ToolStripMenuItem _styleCapsuleItem;
        readonly ToolStripMenuItem _styleVerticalItem;
        readonly ToolStripMenuItem _styleCircleItem;
        readonly System.Windows.Forms.Timer _pollTimer;
        readonly Control _uiInvoker;

        BatteryFlyoutForm _flyout;
        IconStyle _iconStyle;
        bool _separateIcons;
        string _pinnedDeviceId;
        bool _polling;

        public TrayAppContext()
        {
            _uiInvoker = new Control();
            var unusedHandle = _uiInvoker.Handle;

            _iconStyle = LoadIconStyle();
            _separateIcons = LoadBoolSetting("SeparateIcons", false);
            _pinnedDeviceId = LoadStringSetting("PinnedDeviceId", null);

            _menu = new ContextMenuStrip();
            _autostartItem = new ToolStripMenuItem("Автозапуск с Windows", null, ToggleAutostart)
            {
                Checked = IsAutostartEnabled()
            };
            _separateIconsItem = new ToolStripMenuItem("Отдельная иконка на устройство", null, ToggleSeparateIcons)
            {
                Checked = _separateIcons
            };

            _styleNumberItem = new ToolStripMenuItem("Число", null, (s, e) => SetIconStyle(IconStyle.Number));
            _styleCapsuleItem = new ToolStripMenuItem("Капсула", null, (s, e) => SetIconStyle(IconStyle.Capsule));
            _styleVerticalItem = new ToolStripMenuItem("Вертикальная шкала", null, (s, e) => SetIconStyle(IconStyle.Vertical));
            _styleCircleItem = new ToolStripMenuItem("Кольцо", null, (s, e) => SetIconStyle(IconStyle.Circle));
            UpdateStyleMenuChecks();

            _mainTrayIcon = new NotifyIcon
            {
                Visible = true,
                ContextMenuStrip = _menu,
                Text = "Заряд устройств: поиск..."
            };
            _mainTrayIcon.MouseClick += OnTrayMouseClick;
            _mainTrayIcon.DoubleClick += (s, e) => PollAsync();

            RebuildMenuAndIcons();

            _pollTimer = new System.Windows.Forms.Timer { Interval = PollIntervalMs };
            _pollTimer.Tick += (s, e) => PollAsync();
            _pollTimer.Start();

            AirPodsBleReader.Start();
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            PollAsync();
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
                PollAsync();
        }

        void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General && _uiInvoker.IsHandleCreated && !_uiInvoker.IsDisposed)
            {
                _uiInvoker.BeginInvoke((Action)(() => RebuildMenuAndIcons()));
            }
        }

        void OnTrayMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
                ToggleFlyout();
        }

        void ToggleFlyout()
        {
            if (_flyout != null && !_flyout.IsDisposed && _flyout.Visible)
            {
                _flyout.Hide();
                return;
            }

            if (_flyout == null || _flyout.IsDisposed)
            {
                _flyout = new BatteryFlyoutForm(
                    onRefresh: () => PollAsync(),
                    onPinDevice: id =>
                    {
                        _pinnedDeviceId = id;
                        SaveStringSetting("PinnedDeviceId", id);
                        RebuildMenuAndIcons();
                    },
                    onToggleSeparate: () => ToggleSeparateIcons(this, EventArgs.Empty),
                    onToggleAutostart: () => ToggleAutostart(this, EventArgs.Empty),
                    onExit: () => ExitApp(this, EventArgs.Empty)
                );
            }

            RefreshFlyoutIfVisible(true);
        }

        void RefreshFlyoutIfVisible(bool showNow)
        {
            if (_flyout == null || _flyout.IsDisposed)
                return;
            if (!showNow && !_flyout.Visible)
                return;

            var list = new List<DeviceState>(_deviceOrder.Count);
            foreach (var id in _deviceOrder)
                list.Add(_devices[id]);

            var main = SelectMainDevice();
            _flyout.UpdateData(list, main != null ? main.Id : null, _separateIcons, _autostartItem.Checked, IsDarkTaskbar());
            if (showNow)
                _flyout.ShowNearTray();
        }

        void SetIconStyle(IconStyle style)
        {
            _iconStyle = style;
            SaveIntSetting("IconStyle", (int)style);
            UpdateStyleMenuChecks();
            RebuildMenuAndIcons();
        }

        void ToggleSeparateIcons(object sender, EventArgs e)
        {
            _separateIcons = !_separateIcons;
            _separateIconsItem.Checked = _separateIcons;
            SaveIntSetting("SeparateIcons", _separateIcons ? 1 : 0);
            RebuildMenuAndIcons();
        }

        void UpdateStyleMenuChecks()
        {
            _styleNumberItem.Checked = _iconStyle == IconStyle.Number;
            _styleCapsuleItem.Checked = _iconStyle == IconStyle.Capsule;
            _styleVerticalItem.Checked = _iconStyle == IconStyle.Vertical;
            _styleCircleItem.Checked = _iconStyle == IconStyle.Circle;
        }

        void PollAsync()
        {
            if (_polling) return;
            _polling = true;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var readings = new List<DeviceReading>();
                try
                {
                    var hidDevices = HidBatteryReader.QueryAllHidDevices();
                    readings.AddRange(hidDevices);
                }
                catch { }

                try
                {
                    var btDevices = WindowsBatteryReader.QueryBluetoothAndHidDevices();
                    readings.AddRange(btDevices);
                }
                catch { }

                try
                {
                    var airpods = AirPodsBleReader.GetReading(WindowsBatteryReader.ConnectedAppleDeviceName);
                    if (airpods != null)
                        readings.Add(airpods);
                }
                catch { }

                ApplyReadingsOnUiThread(readings);
            });
        }

        void ApplyReadingsOnUiThread(List<DeviceReading> readings)
        {
            Action apply = () =>
            {
                _polling = false;
                var now = DateTime.Now;
                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var r in readings)
                {
                    seenIds.Add(r.Id);
                    DeviceState st;
                    if (!_devices.TryGetValue(r.Id, out st))
                    {
                        st = new DeviceState
                        {
                            Id = r.Id,
                            Name = r.Name,
                            Kind = r.Kind
                        };
                        LoadDeviceState(st);
                        _devices[r.Id] = st;
                        _deviceOrder.Add(r.Id);
                    }
                    else if (!string.IsNullOrEmpty(r.Name))
                    {
                        st.Name = r.Name;
                    }

                    st.IsOnline = r.IsOnline;
                    st.Detail = r.Detail;
                    if (r.IsOnline)
                    {
                        UpdateDrainAndCharge(st, r.Percentage, r.IsCharging, r.VoltageMv, now);

                        if (r.IsCharging || r.Percentage > 25)
                        {
                            st.LowBatteryNotified = false;
                        }
                        else if (r.Percentage <= 20 && !st.LowBatteryNotified)
                        {
                            st.LowBatteryNotified = true;
                            _mainTrayIcon.ShowBalloonTip(4000, "Низкий заряд: " + st.ShortLabel,
                                string.Format("Осталось {0}%{1}. Пора зарядить.",
                                    r.Percentage,
                                    st.FormatRemainingTime() != null ? " (" + st.FormatRemainingTime() + ")" : ""),
                                ToolTipIcon.Warning);
                        }
                    }
                }

                // Mark unseen devices offline (keep last percentage)
                foreach (var kv in _devices)
                {
                    if (!seenIds.Contains(kv.Key))
                    {
                        kv.Value.IsOnline = false;
                        kv.Value.LastActiveSampleTime = null;
                    }
                }

                RebuildMenuAndIcons();
            };

            if (_uiInvoker.IsHandleCreated && !_uiInvoker.IsDisposed)
                _uiInvoker.BeginInvoke(apply);
            else
                apply();
        }

        [DllImport("user32.dll")]
        static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        static uint GetUserIdleMs()
        {
            var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
            if (!GetLastInputInfo(ref lii))
                return 0;
            return unchecked((uint)Environment.TickCount - lii.dwTime);
        }

        static void UpdateDrainAndCharge(DeviceState st, int pct, bool charging, int mv, DateTime now)
        {
            bool jumpedUp = st.LastPercentage.HasValue && (pct - st.LastPercentage.Value >= 10);
            if (charging || jumpedUp)
            {
                st.LastChargeTime = now;
                if ((now - st.LastChargeSavedAt).TotalSeconds >= 60)
                {
                    st.LastChargeSavedAt = now;
                    SaveDeviceField(st.Id, "LastChargeTicks", now.Ticks);
                }

                st.LastActiveSampleTime = now;
                st.ActiveDischargeSeconds = 0;
                st.SessionStartPct = pct;
            }
            else
            {
                bool userActive = true;
                if (st.Kind == DeviceKind.Mouse || st.Kind == DeviceKind.Keyboard)
                    userActive = GetUserIdleMs() < 60000;

                if (st.LastActiveSampleTime.HasValue && userActive)
                {
                    double dt = (now - st.LastActiveSampleTime.Value).TotalSeconds;
                    if (dt > 0 && dt <= 90)
                        st.ActiveDischargeSeconds += dt;
                }
                st.LastActiveSampleTime = now;

                if (!st.SessionStartPct.HasValue || pct > st.SessionStartPct.Value)
                {
                    st.ActiveDischargeSeconds = 0;
                    st.SessionStartPct = pct;
                }
                else
                {
                    int drop = st.SessionStartPct.Value - pct;
                    double activeHours = st.ActiveDischargeSeconds / 3600.0;
                    if (drop >= 2 && activeHours >= (10.0 / 60.0))
                    {
                        double measuredRate = drop / activeHours;
                        if (measuredRate > 0.05 && measuredRate < 200.0)
                        {
                            if (st.DrainPctPerHour.HasValue)
                                st.DrainPctPerHour = st.DrainPctPerHour.Value * 0.4 + measuredRate * 0.6;
                            else
                                st.DrainPctPerHour = measuredRate;

                            if ((now - st.DrainSavedAt).TotalMinutes >= 5)
                            {
                                st.DrainSavedAt = now;
                                SaveDeviceField(st.Id, "ActiveDrainRate", st.DrainPctPerHour.Value.ToString("R", CultureInfo.InvariantCulture));
                            }
                        }
                    }
                }
            }

            st.LastPercentage = pct;
            st.LastCharging = charging;
            st.LastVoltageMv = mv;
        }

        DeviceState SelectMainDevice()
        {
            if (_deviceOrder.Count == 0)
                return null;

            if (!string.IsNullOrEmpty(_pinnedDeviceId) && _devices.ContainsKey(_pinnedDeviceId))
                return _devices[_pinnedDeviceId];

            DeviceState best = null;
            foreach (var id in _deviceOrder)
            {
                var st = _devices[id];
                if (best == null) { best = st; continue; }
                if (st.IsOnline && !best.IsOnline) { best = st; continue; }
                if (st.IsOnline == best.IsOnline)
                {
                    int a = st.LastPercentage ?? 999;
                    int b = best.LastPercentage ?? 999;
                    if (a < b) best = st;
                }
            }
            return best;
        }

        void RebuildMenuAndIcons()
        {
            bool darkTaskbar = IsDarkTaskbar();
            int desiredSize = TrayPagesDecoder.GetDesiredSize();

            // Rebuild context menu
            _menu.Items.Clear();
            if (_deviceOrder.Count == 0)
            {
                _menu.Items.Add(new ToolStripMenuItem("Устройства: поиск (нет связи)") { Enabled = false });
            }
            else
            {
                foreach (var id in _deviceOrder)
                {
                    var st = _devices[id];
                    string line = FormatDeviceMenuLine(st);
                    var devItem = new ToolStripMenuItem(line);
                    if (!_separateIcons && _deviceOrder.Count > 1)
                    {
                        string capturedId = st.Id;
                        devItem.Checked = (SelectMainDevice() == st);
                        devItem.Click += (s, e) =>
                        {
                            _pinnedDeviceId = capturedId;
                            SaveStringSetting("PinnedDeviceId", capturedId);
                            RebuildMenuAndIcons();
                        };
                    }
                    else
                    {
                        devItem.Enabled = false;
                    }
                    _menu.Items.Add(devItem);

                    string chargeInfo = st.LastChargeTime.HasValue
                        ? st.LastChargeTime.Value.ToString("dd.MM.yyyy HH:mm")
                        : "нет данных";
                    var subInfo = new ToolStripMenuItem("   ↳ Последняя зарядка: " + chargeInfo) { Enabled = false };
                    _menu.Items.Add(subInfo);
                }
            }

            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem("Обновить сейчас", null, (s, e) => PollAsync()));

            var styleMenu = new ToolStripMenuItem("Стиль иконки");
            styleMenu.DropDownItems.Add(_styleNumberItem);
            styleMenu.DropDownItems.Add(_styleCapsuleItem);
            styleMenu.DropDownItems.Add(_styleVerticalItem);
            styleMenu.DropDownItems.Add(_styleCircleItem);
            _menu.Items.Add(styleMenu);

            _menu.Items.Add(_separateIconsItem);
            _menu.Items.Add(_autostartItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem("Выход", null, ExitApp));

            // Update tray icons
            if (!_separateIcons || _deviceOrder.Count <= 1)
            {
                DisposeExtraIcons();
                var main = SelectMainDevice();
                SetIconGraphic(_mainTrayIcon, "__main__",
                    main != null ? main.LastPercentage : null,
                    main != null && main.LastCharging,
                    darkTaskbar, desiredSize);
                _mainTrayIcon.Text = BuildMainTooltip();
                _mainTrayIcon.Visible = true;
            }
            else
            {
                // One icon per device: main icon shows first device, extra icons show the rest
                var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _deviceOrder.Count; i++)
                {
                    var st = _devices[_deviceOrder[i]];
                    NotifyIcon ni;
                    if (i == 0)
                    {
                        ni = _mainTrayIcon;
                    }
                    else
                    {
                        activeIds.Add(st.Id);
                        if (!_extraIcons.TryGetValue(st.Id, out ni))
                        {
                            ni = new NotifyIcon { Visible = true, ContextMenuStrip = _menu };
                            ni.MouseClick += OnTrayMouseClick;
                            ni.DoubleClick += (s, e) => PollAsync();
                            _extraIcons[st.Id] = ni;
                        }
                    }

                    SetIconGraphic(ni, st.Id, st.LastPercentage, st.LastCharging, darkTaskbar, desiredSize);
                    ni.Text = BuildSingleDeviceTooltip(st);
                }

                // Remove stale extra icons
                var toRemove = new List<string>();
                foreach (var kv in _extraIcons)
                {
                    if (!activeIds.Contains(kv.Key))
                        toRemove.Add(kv.Key);
                }
                foreach (var id in toRemove)
                {
                    _extraIcons[id].Visible = false;
                    _extraIcons[id].Dispose();
                    _extraIcons.Remove(id);
                }
            }

            RefreshFlyoutIfVisible(false);
        }

        void DisposeExtraIcons()
        {
            foreach (var kv in _extraIcons)
            {
                kv.Value.Visible = false;
                kv.Value.Dispose();
            }
            _extraIcons.Clear();
        }

        static string FormatDeviceMenuLine(DeviceState st)
        {
            string pctStr = st.LastPercentage.HasValue ? (st.LastPercentage.Value + "%") : "--%";
            string rem = st.FormatRemainingTime();
            string extra = "";
            if (!st.IsOnline && st.LastPercentage.HasValue)
                extra = " · спит";
            else if (st.LastCharging)
                extra = " · зарядка";
            else if (rem != null)
                extra = " · " + rem;

            if (st.LastVoltageMv > 0)
                extra += string.Format(" ({0:F2} В)", st.LastVoltageMv / 1000.0);
            else if (!string.IsNullOrEmpty(st.Detail))
                extra += " (" + st.Detail + ")";

            return string.Format("{0} {1}: {2}{3}", st.KindIcon, st.ShortLabel, pctStr, extra);
        }

        static string BuildSingleDeviceTooltip(DeviceState st)
        {
            string pctStr = st.LastPercentage.HasValue ? (st.LastPercentage.Value + "%") : "--%";
            string rem = st.FormatRemainingTime();
            string state = st.LastCharging ? " ⚡" : (!st.IsOnline && st.LastPercentage.HasValue ? " (спит)" : "");
            string remPart = rem != null ? (" · " + rem) : "";
            string detailPart = !string.IsNullOrEmpty(st.Detail) ? (" " + st.Detail) : "";
            string chargeStr = st.LastChargeTime.HasValue ? st.LastChargeTime.Value.ToString("dd.MM HH:mm") : "—";

            string tip = string.Format("{0} {1}: {2}{3}{4}{5}\nЗаряд: {6}",
                st.KindIcon, st.ShortLabel, pctStr, state, detailPart, remPart, chargeStr);
            return tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        string BuildMainTooltip()
        {
            if (_deviceOrder.Count == 0)
                return "Беспроводные устройства: нет связи";

            if (_deviceOrder.Count == 1)
                return BuildSingleDeviceTooltip(_devices[_deviceOrder[0]]);

            var sb = new StringBuilder();
            for (int i = 0; i < _deviceOrder.Count; i++)
            {
                var st = _devices[_deviceOrder[i]];
                string pctStr = st.LastPercentage.HasValue ? (st.LastPercentage.Value + "%") : "--";
                string rem = st.FormatRemainingTime();
                string line = string.Format("{0} {1}: {2}{3}",
                    st.KindIcon,
                    ShortenName(st.ShortLabel, 14),
                    pctStr,
                    st.LastCharging ? "⚡" : (rem != null ? " " + rem : ""));
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
                if (sb.Length >= 60) break;
            }
            string res = sb.ToString();
            return res.Length > 63 ? res.Substring(0, 63) : res;
        }

        static string ShortenName(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return s;
            return s.Substring(0, maxLen - 1) + "…";
        }

        void SetIconGraphic(NotifyIcon ni, string key, int? pct, bool charging, bool darkTaskbar, int desiredSize)
        {
            using (var bmp = TrayPagesDecoder.Render(pct, charging, _iconStyle, darkTaskbar, desiredSize))
            {
                if (bmp == null) return;
                IntPtr hIcon = CreateArgbHicon(bmp);
                try
                {
                    using (var temp = Icon.FromHandle(hIcon))
                    {
                        var cloned = (Icon)temp.Clone();
                        Icon old;
                        _iconHandles.TryGetValue(key, out old);
                        _iconHandles[key] = cloned;
                        ni.Icon = cloned;
                        if (old != null) old.Dispose();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        static bool IsDarkTaskbar()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(PersonalizeRegPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("SystemUsesLightTheme") ?? key.GetValue("AppsUseLightTheme");
                        if (val is int)
                            return (int)val == 0;
                    }
                }
            }
            catch { }
            return true;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        static extern bool DestroyIcon(IntPtr handle);

        [DllImport("user32.dll")]
        static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint cPlanes, uint cBitsPerPel, IntPtr lpvBits);

        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

        [StructLayout(LayoutKind.Sequential)]
        struct ICONINFO
        {
            public bool fIcon;
            public int xHotspot;
            public int yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFO
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public short biPlanes;
            public short biBitCount;
            public int biCompression;
            public int biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public int biClrUsed;
            public int biClrImportant;
        }

        static IntPtr CreateArgbHicon(Bitmap bmp)
        {
            int w = bmp.Width;
            int h = bmp.Height;

            var bmi = new BITMAPINFO
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFO)),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };

            IntPtr bits;
            IntPtr hbmColor = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out bits, IntPtr.Zero, 0);
            IntPtr hbmMask = CreateBitmap(w, h, 1, 1, IntPtr.Zero);

            try
            {
                var rect = new Rectangle(0, 0, w, h);
                var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try
                {
                    int bytes = Math.Abs(data.Stride) * h;
                    byte[] buf = new byte[bytes];
                    Marshal.Copy(data.Scan0, buf, 0, bytes);
                    Marshal.Copy(buf, 0, bits, bytes);
                }
                finally
                {
                    bmp.UnlockBits(data);
                }

                var ii = new ICONINFO
                {
                    fIcon = true,
                    hbmMask = hbmMask,
                    hbmColor = hbmColor
                };
                return CreateIconIndirect(ref ii);
            }
            finally
            {
                if (hbmColor != IntPtr.Zero) DeleteObject(hbmColor);
                if (hbmMask != IntPtr.Zero) DeleteObject(hbmMask);
            }
        }

        static IconStyle LoadIconStyle()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsRegPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("IconStyle");
                        if (val is int && Enum.IsDefined(typeof(IconStyle), (int)val))
                            return (IconStyle)(int)val;
                    }
                }
            }
            catch { }
            return IconStyle.Number;
        }

        static bool LoadBoolSetting(string name, bool def)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsRegPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue(name);
                        if (val is int) return (int)val != 0;
                    }
                }
            }
            catch { }
            return def;
        }

        static string LoadStringSetting(string name, string def)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsRegPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue(name);
                        if (val is string) return (string)val;
                    }
                }
            }
            catch { }
            return def;
        }

        static void SaveIntSetting(string name, int val)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(SettingsRegPath))
                {
                    if (key != null) key.SetValue(name, val, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        static void SaveStringSetting(string name, string val)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(SettingsRegPath))
                {
                    if (key != null) key.SetValue(name, val ?? "", RegistryValueKind.String);
                }
            }
            catch { }
        }

        static string SanitizeRegKey(string id)
        {
            var sb = new StringBuilder(id.Length);
            foreach (char c in id)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            return sb.ToString();
        }

        static void LoadDeviceState(DeviceState st)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(DevicesRegPath + "\\" + SanitizeRegKey(st.Id), false))
                {
                    if (key == null) return;
                    object ticks = key.GetValue("LastChargeTicks");
                    if (ticks is long && (long)ticks > 0)
                        st.LastChargeTime = new DateTime((long)ticks, DateTimeKind.Local);

                    object rateObj = key.GetValue("ActiveDrainRate");
                    double rate;
                    if (rateObj is string && double.TryParse((string)rateObj, NumberStyles.Float, CultureInfo.InvariantCulture, out rate) && rate > 0.05)
                        st.DrainPctPerHour = rate;
                }
            }
            catch { }
        }

        static void SaveDeviceField(string id, string field, object value)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(DevicesRegPath + "\\" + SanitizeRegKey(id)))
                {
                    if (key == null) return;
                    if (value is long)
                        key.SetValue(field, value, RegistryValueKind.QWord);
                    else
                        key.SetValue(field, value.ToString(), RegistryValueKind.String);
                }
            }
            catch { }
        }

        bool IsAutostartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, false))
                {
                    return key != null && key.GetValue(AppName) != null;
                }
            }
            catch
            {
                return false;
            }
        }

        void ToggleAutostart(object sender, EventArgs e)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, true))
                {
                    if (key == null) return;
                    if (_autostartItem.Checked)
                    {
                        key.DeleteValue(AppName, false);
                        _autostartItem.Checked = false;
                    }
                    else
                    {
                        key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
                        _autostartItem.Checked = true;
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось изменить автозапуск: " + ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void ExitApp(object sender, EventArgs e)
        {
            AirPodsBleReader.Stop();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _pollTimer.Stop();
            if (_flyout != null && !_flyout.IsDisposed)
            {
                _flyout.Close();
                _flyout.Dispose();
            }
            _mainTrayIcon.Visible = false;
            _mainTrayIcon.Dispose();
            DisposeExtraIcons();
            foreach (var kv in _iconHandles)
                if (kv.Value != null) kv.Value.Dispose();
            _iconHandles.Clear();
            _uiInvoker.Dispose();
            Application.Exit();
        }
    }

    static class HidBatteryReader
    {
        [DllImport("hid.dll", SetLastError = true)]
        static extern void HidD_GetHidGuid(out Guid hidGuid);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

        [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool HidD_GetProductString(SafeFileHandle hidDeviceObject, StringBuilder buffer, uint bufferLength);

        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

        [StructLayout(LayoutKind.Sequential)]
        struct HIDD_ATTRIBUTES
        {
            public uint Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        const uint DIGCF_PRESENT = 0x02;
        const uint DIGCF_DEVICEINTERFACE = 0x10;
        const uint FILE_SHARE_READ = 1;
        const uint FILE_SHARE_WRITE = 2;
        const uint OPEN_EXISTING = 3;
        const uint GENERIC_READ = 0x80000000;
        const uint GENERIC_WRITE = 0x40000000;
        const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        static readonly ushort[] CompxVids = { 0x373B, 0x3710, 0x3554, 0x1D57 };

        public static List<DeviceReading> QueryAllHidDevices()
        {
            var results = new List<DeviceReading>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Guid hidGuid;
            HidD_GetHidGuid(out hidGuid);
            IntPtr devInfo = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (devInfo == new IntPtr(-1))
                return results;

            bool compxDonglePresent = false;
            string compxFallbackId = null;
            string compxFallbackName = null;

            try
            {
                uint idx = 0;
                var ifData = new SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA))
                };

                while (SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, idx++, ref ifData))
                {
                    uint reqSize = 0;
                    SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, IntPtr.Zero, 0, out reqSize, IntPtr.Zero);
                    if (reqSize == 0) continue;

                    IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                    try
                    {
                        Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, detailBuf, reqSize, out reqSize, IntPtr.Zero))
                            continue;

                        string path = Marshal.PtrToStringAuto(IntPtr.Add(detailBuf, 4));
                        if (string.IsNullOrEmpty(path))
                            continue;

                        bool isCompx = false;
                        foreach (ushort vid in CompxVids)
                        {
                            if (path.IndexOf("vid_" + vid.ToString("x4"), StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                isCompx = true;
                                break;
                            }
                        }
                        bool isLogitech = path.IndexOf("vid_046d", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool isRazer = path.IndexOf("vid_1532", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (!isCompx && !isLogitech && !isRazer)
                            continue;

                        using (var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero))
                        {
                            if (h.IsInvalid)
                                continue;

                            var attr = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf(typeof(HIDD_ATTRIBUTES)) };
                            if (!HidD_GetAttributes(h, ref attr))
                                continue;

                            IntPtr ppd;
                            if (!HidD_GetPreparsedData(h, out ppd))
                                continue;

                            HIDP_CAPS caps;
                            try { HidP_GetCaps(ppd, out caps); }
                            finally { HidD_FreePreparsedData(ppd); }

                            var prodBuf = new StringBuilder(128);
                            string prodName = HidD_GetProductString(h, prodBuf, 128) ? prodBuf.ToString().Trim() : null;

                            if (isCompx)
                            {
                                compxDonglePresent = true;
                                compxFallbackId = "HID_" + attr.VendorID.ToString("X4") + "_MOUSE";
                                compxFallbackName = !string.IsNullOrEmpty(prodName) ? prodName : "Мышь 2.4G / 8K";

                                if (caps.UsagePage == 0xFF02 && caps.OutputReportByteLength >= 17 && caps.InputReportByteLength >= 17)
                                {
                                    var r = TryReadCompx(h, caps, attr.VendorID, prodName);
                                    if (r != null && seenIds.Add(r.Id))
                                        results.Add(r);
                                }
                            }
                            else if (isLogitech && caps.UsagePage == 0xFF00 && caps.OutputReportByteLength >= 20 && caps.InputReportByteLength >= 20)
                            {
                                TryReadLogitechHidPP(h, caps, attr.ProductID, prodName, results, seenIds);
                            }
                            else if (isRazer && caps.FeatureReportByteLength >= 91)
                            {
                                var r = TryReadRazer(h, caps, attr.ProductID, prodName);
                                if (r != null && seenIds.Add(r.Id))
                                    results.Add(r);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailBuf);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfo);
            }

            if (compxDonglePresent && compxFallbackId != null && !seenIds.Contains(compxFallbackId))
            {
                results.Add(new DeviceReading
                {
                    Id = compxFallbackId,
                    Name = compxFallbackName,
                    Kind = DeviceKind.Mouse,
                    IsOnline = false
                });
            }

            return results;
        }

        static DeviceReading TryReadCompx(SafeFileHandle h, HIDP_CAPS caps, ushort vid, string prodName)
        {
            using (var fs = new FileStream(h, FileAccess.ReadWrite, caps.InputReportByteLength, true))
            {
                byte[] req = new byte[caps.OutputReportByteLength];
                req[0] = 0x08;
                req[1] = 0x04;
                req[16] = 0x49;

                byte[] resp = new byte[caps.InputReportByteLength];
                var ar = fs.BeginRead(resp, 0, resp.Length, null, null);

                fs.Write(req, 0, req.Length);
                fs.Flush();

                if (!ar.AsyncWaitHandle.WaitOne(1200))
                    return null;

                int n = fs.EndRead(ar);
                if (n >= 10 && resp[0] == 0x08 && resp[1] == 0x04)
                {
                    int pct = resp[6];
                    if (pct < 0 || pct > 100)
                        return null;

                    return new DeviceReading
                    {
                        Id = "HID_" + vid.ToString("X4") + "_MOUSE",
                        Name = !string.IsNullOrEmpty(prodName) ? prodName : (vid == 0x373B ? "Мышь 8K" : "Мышь 2.4G"),
                        Kind = DeviceKind.Mouse,
                        Percentage = pct,
                        IsCharging = resp[7] == 1,
                        VoltageMv = (resp[8] << 8) | resp[9],
                        IsOnline = true
                    };
                }
            }
            return null;
        }

        static void TryReadLogitechHidPP(SafeFileHandle h, HIDP_CAPS caps, ushort pid, string prodName, List<DeviceReading> results, HashSet<string> seenIds)
        {
            try
            {
                using (var fs = new FileStream(h, FileAccess.ReadWrite, caps.InputReportByteLength, true))
                {
                    byte[] devIndices = { 0xFF, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 };
                    foreach (byte devIdx in devIndices)
                    {
                        // Query UNIFIED_BATTERY (0x1004) then BATTERY_STATUS (0x1000)
                        int featUnified = HidPpGetFeatureIndex(fs, caps, devIdx, 0x1004);
                        if (featUnified > 0)
                        {
                            byte[] resp = HidPpCommand(fs, caps, devIdx, (byte)featUnified, 0x1A, 0, 0);
                            if (resp != null && resp[4] <= 100)
                            {
                                string id = "LOGI_" + pid.ToString("X4") + "_" + devIdx;
                                if (seenIds.Add(id))
                                {
                                    bool chg = resp[6] == 1 || resp[6] == 2 || resp[6] == 3;
                                    results.Add(new DeviceReading
                                    {
                                        Id = id,
                                        Name = !string.IsNullOrEmpty(prodName) ? prodName : "Logitech",
                                        Kind = DeviceKind.Mouse,
                                        Percentage = resp[4],
                                        IsCharging = chg,
                                        IsOnline = true
                                    });
                                }
                                continue;
                            }
                        }

                        int featLegacy = HidPpGetFeatureIndex(fs, caps, devIdx, 0x1000);
                        if (featLegacy > 0)
                        {
                            byte[] resp = HidPpCommand(fs, caps, devIdx, (byte)featLegacy, 0x0A, 0, 0);
                            if (resp != null && resp[4] <= 100)
                            {
                                string id = "LOGI_" + pid.ToString("X4") + "_" + devIdx;
                                if (seenIds.Add(id))
                                {
                                    bool chg = resp[6] == 1 || resp[6] == 2;
                                    results.Add(new DeviceReading
                                    {
                                        Id = id,
                                        Name = !string.IsNullOrEmpty(prodName) ? prodName : "Logitech",
                                        Kind = DeviceKind.Mouse,
                                        Percentage = resp[4],
                                        IsCharging = chg,
                                        IsOnline = true
                                    });
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        static int HidPpGetFeatureIndex(FileStream fs, HIDP_CAPS caps, byte devIdx, ushort featureId)
        {
            byte[] resp = HidPpCommand(fs, caps, devIdx, 0x00, 0x0A, (byte)(featureId >> 8), (byte)(featureId & 0xFF));
            if (resp != null && resp.Length >= 5 && resp[4] != 0)
                return resp[4];
            return 0;
        }

        static byte[] HidPpCommand(FileStream fs, HIDP_CAPS caps, byte devIdx, byte featIdx, byte funcSwId, byte p0, byte p1)
        {
            byte[] req = new byte[caps.OutputReportByteLength];
            req[0] = 0x11;
            req[1] = devIdx;
            req[2] = featIdx;
            req[3] = funcSwId;
            req[4] = p0;
            req[5] = p1;

            byte[] resp = new byte[caps.InputReportByteLength];
            var ar = fs.BeginRead(resp, 0, resp.Length, null, null);
            fs.Write(req, 0, req.Length);
            fs.Flush();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 250)
            {
                int rem = Math.Max(1, 250 - (int)sw.ElapsedMilliseconds);
                if (!ar.AsyncWaitHandle.WaitOne(rem))
                    return null;

                int n = fs.EndRead(ar);
                if (n >= 7 && resp[0] == 0x11 && resp[1] == devIdx && resp[2] == featIdx && (resp[3] & 0x0F) == (funcSwId & 0x0F))
                    return resp;
                if (n >= 7 && resp[0] == 0x11 && resp[1] == devIdx && resp[2] == 0xFF) // HID++ error
                    return null;

                ar = fs.BeginRead(resp, 0, resp.Length, null, null);
            }
            return null;
        }

        static DeviceReading TryReadRazer(SafeFileHandle h, HIDP_CAPS caps, ushort pid, string prodName)
        {
            try
            {
                byte[] req = new byte[91];
                req[0] = 0x00;
                req[2] = 0x1F;
                req[6] = 0x02;
                req[7] = 0x07;
                req[8] = 0x80; // Get battery
                req[89] = RazerCrc(req);

                if (!HidD_SetFeature(h, req, req.Length))
                    return null;

                Thread.Sleep(45);
                byte[] resp = new byte[91];
                resp[0] = 0x00;
                if (!HidD_GetFeature(h, resp, resp.Length) || resp[1] != 0x02)
                    return null;

                int pct = (int)Math.Round(resp[10] * 100.0 / 255.0);
                if (pct < 0 || pct > 100)
                    return null;

                bool charging = false;
                byte[] chgReq = new byte[91];
                chgReq[0] = 0x00;
                chgReq[2] = 0x1F;
                chgReq[6] = 0x02;
                chgReq[7] = 0x07;
                chgReq[8] = 0x84; // Get charging state
                chgReq[89] = RazerCrc(chgReq);
                if (HidD_SetFeature(h, chgReq, chgReq.Length))
                {
                    Thread.Sleep(45);
                    byte[] chgResp = new byte[91];
                    chgResp[0] = 0x00;
                    if (HidD_GetFeature(h, chgResp, chgResp.Length) && chgResp[1] == 0x02)
                        charging = chgResp[10] == 1;
                }

                return new DeviceReading
                {
                    Id = "RAZER_" + pid.ToString("X4"),
                    Name = !string.IsNullOrEmpty(prodName) ? prodName : "Razer",
                    Kind = DeviceKind.Mouse,
                    Percentage = pct,
                    IsCharging = charging,
                    IsOnline = true
                };
            }
            catch
            {
                return null;
            }
        }

        static byte RazerCrc(byte[] buf)
        {
            byte crc = 0;
            for (int i = 3; i < 89; i++)
                crc ^= buf[i];
            return crc;
        }
    }

    static class WindowsBatteryReader
    {
        [StructLayout(LayoutKind.Sequential)]
        struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SetupDiGetDeviceProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, ref DEVPROPKEY propertyKey, out uint propertyType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize, uint flags);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, StringBuilder deviceInstanceId, int deviceInstanceIdSize, out int requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        const uint DIGCF_PRESENT = 0x02;
        const uint DIGCF_ALLCLASSES = 0x04;

        // DEVPKEY_Device_BatteryPlus = {104EA319-6EE2-4701-BD47-8DDBF425BBE5}, pid 2
        static readonly DEVPROPKEY DEVPKEY_Battery = new DEVPROPKEY
        {
            fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"),
            pid = 2
        };

        // DEVPKEY_Device_FriendlyName = {A45C254E-DF1C-4EFD-8020-67D146A850E0}, pid 14
        static readonly DEVPROPKEY DEVPKEY_FriendlyName = new DEVPROPKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        // DEVPKEY_Device_DeviceDesc = {A45C254E-DF1C-4EFD-8020-67D146A850E0}, pid 2
        static readonly DEVPROPKEY DEVPKEY_DeviceDesc = new DEVPROPKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 2
        };

        // DEVPKEY_Device_ContainerId = {8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C}, pid 2
        static readonly DEVPROPKEY DEVPKEY_ContainerId = new DEVPROPKEY
        {
            fmtid = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"),
            pid = 2
        };

        public static string ConnectedAppleDeviceName { get; private set; }

        public static List<DeviceReading> QueryBluetoothAndHidDevices()
        {
            ConnectedAppleDeviceName = null;
            var result = new List<DeviceReading>();
            var seenContainers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IntPtr devInfo = SetupDiGetClassDevs(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (devInfo == new IntPtr(-1))
                return result;

            try
            {
                uint idx = 0;
                var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA)) };
                var idBuf = new StringBuilder(512);

                while (SetupDiEnumDeviceInfo(devInfo, idx++, ref devData))
                {
                    int req;
                    idBuf.Clear();
                    if (!SetupDiGetDeviceInstanceId(devInfo, ref devData, idBuf, idBuf.Capacity, out req))
                        continue;

                    string instId = idBuf.ToString();

                    if (instId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase)
                        && instId.IndexOf("VID&0001004c", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        string appleName = ReadStringProp(devInfo, ref devData, DEVPKEY_FriendlyName)
                                        ?? ReadStringProp(devInfo, ref devData, DEVPKEY_DeviceDesc);
                        if (!string.IsNullOrEmpty(appleName) && appleName.IndexOf("AirPods", StringComparison.OrdinalIgnoreCase) >= 0)
                            ConnectedAppleDeviceName = CleanDeviceName(appleName);
                    }

                    byte? bat = ReadByteProp(devInfo, ref devData, DEVPKEY_Battery);
                    if (!bat.HasValue || bat.Value > 100)
                        continue;
                    // Filter to Bluetooth / Bluetooth LE / HID wireless peripherals (skip internal ACPI batteries)
                    bool isBtOrHid = instId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase)
                                  || instId.StartsWith("BTHLE\\", StringComparison.OrdinalIgnoreCase)
                                  || instId.StartsWith("BTHLEDEVICE\\", StringComparison.OrdinalIgnoreCase)
                                  || instId.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase);
                    if (!isBtOrHid)
                        continue;

                    string containerKey = ReadGuidProp(devInfo, ref devData, DEVPKEY_ContainerId) ?? instId;
                    if (!seenContainers.Add(containerKey))
                        continue;

                    string name = ReadStringProp(devInfo, ref devData, DEVPKEY_FriendlyName)
                               ?? ReadStringProp(devInfo, ref devData, DEVPKEY_DeviceDesc)
                               ?? "Беспроводное устройство";

                    // Clean generic Windows suffixes like " Hands-Free AG Audio" or " Avrcp Transport"
                    name = CleanDeviceName(name);

                    result.Add(new DeviceReading
                    {
                        Id = "PNP_" + containerKey,
                        Name = name,
                        Kind = ClassifyDevice(name, devData.ClassGuid),
                        Percentage = bat.Value,
                        IsCharging = false,
                        IsOnline = true
                    });
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfo);
            }

            return result;
        }

        static string CleanDeviceName(string name)
        {
            string[] prefixes = { "Транспорт AVRCP ", "Головной телефон ", "Наушники " };
            foreach (var p in prefixes)
            {
                if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase) && name.Length > p.Length + 2)
                    name = name.Substring(p.Length);
            }
            string[] suffixes = { " Hands-Free AG Audio", " Hands-Free AG", " Hands-Free", " Stereo", " Avrcp Transport" };
            foreach (var s in suffixes)
            {
                int idx = name.IndexOf(s, StringComparison.OrdinalIgnoreCase);
                if (idx > 2)
                    name = name.Substring(0, idx);
            }
            return name.Trim();
        }

        static DeviceKind ClassifyDevice(string name, Guid classGuid)
        {
            string lower = (name ?? "").ToLowerInvariant();
            if (lower.Contains("mouse") || lower.Contains("мышь"))
                return DeviceKind.Mouse;
            if (lower.Contains("keyboard") || lower.Contains("клавиатур") || lower.Contains("keychron") || lower.Contains("nuphy"))
                return DeviceKind.Keyboard;
            if (lower.Contains("head") || lower.Contains("pods") || lower.Contains("buds") || lower.Contains("audio")
                || lower.Contains("wh-") || lower.Contains("wf-") || lower.Contains("sony") || lower.Contains("jbl")
                || lower.Contains("airpods") || lower.Contains("наушник") || lower.Contains("гарнитур"))
                return DeviceKind.Headphones;
            if (lower.Contains("xbox") || lower.Contains("dualsense") || lower.Contains("dualshock") || lower.Contains("controller") || lower.Contains("gamepad"))
                return DeviceKind.Gamepad;

            // Mouse class GUID {4d36e96f-e325-11ce-bfc1-08002be10318}
            if (classGuid == new Guid("4d36e96f-e325-11ce-bfc1-08002be10318"))
                return DeviceKind.Mouse;
            // Keyboard class GUID {4d36e96b-e325-11ce-bfc1-08002be10318}
            if (classGuid == new Guid("4d36e96b-e325-11ce-bfc1-08002be10318"))
                return DeviceKind.Keyboard;
            // AudioEndpoint / Media
            if (classGuid == new Guid("c166523c-fe0c-4a94-a586-f1a80cfbbf3e") || classGuid == new Guid("4d36e96c-e325-11ce-bfc1-08002be10318"))
                return DeviceKind.Headphones;

            return DeviceKind.Other;
        }

        static byte? ReadByteProp(IntPtr devInfo, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
        {
            uint type, req;
            byte[] buf = new byte[16];
            if (SetupDiGetDeviceProperty(devInfo, ref devData, ref key, out type, buf, (uint)buf.Length, out req, 0) && req >= 1)
                return buf[0];
            return null;
        }

        static string ReadStringProp(IntPtr devInfo, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
        {
            uint type, req;
            byte[] buf = new byte[512];
            if (SetupDiGetDeviceProperty(devInfo, ref devData, ref key, out type, buf, (uint)buf.Length, out req, 0) && req >= 2)
                return Encoding.Unicode.GetString(buf, 0, (int)req).TrimEnd('\0');
            return null;
        }

        static string ReadGuidProp(IntPtr devInfo, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
        {
            uint type, req;
            byte[] buf = new byte[16];
            if (SetupDiGetDeviceProperty(devInfo, ref devData, ref key, out type, buf, 16, out req, 0) && req == 16)
                return new Guid(buf).ToString("N");
            return null;
        }
    }

    static class AirPodsBleReader
    {
        static readonly object LockObj = new object();
        static BluetoothLEAdvertisementWatcher _watcher;
        static DateTime _lastSeen = DateTime.MinValue;
        static short _bestRssi = short.MinValue;
        static DateTime _bestRssiTime = DateTime.MinValue;
        static int _leftPct = -1;
        static int _rightPct = -1;
        static int _casePct = -1;
        static bool _leftCharging;
        static bool _rightCharging;
        static bool _caseCharging;
        static string _modelName = "AirPods";

        public static void Start()
        {
            try
            {
                if (_watcher != null) return;
                _watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Passive
                };
                _watcher.AdvertisementFilter.Advertisement.ManufacturerData.Add(
                    new BluetoothLEManufacturerData { CompanyId = 0x004C });
                _watcher.Received += OnAdvertisementReceived;
                _watcher.Start();
            }
            catch { }
        }

        public static void Stop()
        {
            try
            {
                if (_watcher != null)
                {
                    _watcher.Stop();
                    _watcher.Received -= OnAdvertisementReceived;
                    _watcher = null;
                }
            }
            catch { }
        }

        static void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            try
            {
                if (args.RawSignalStrengthInDBm < -68)
                    return;

                foreach (var md in args.Advertisement.ManufacturerData)
                {
                    if (md.CompanyId != 0x004C || md.Data.Length < 8)
                        continue;

                    byte[] data = new byte[md.Data.Length];
                    DataReader.FromBuffer(md.Data).ReadBytes(data);
                    if (data[0] != 0x07)
                        continue;

                    bool flip = (data[5] & 0x20) == 0;
                    int leftRaw = flip ? (data[6] & 0x0F) : ((data[6] >> 4) & 0x0F);
                    int rightRaw = flip ? ((data[6] >> 4) & 0x0F) : (data[6] & 0x0F);
                    int caseRaw = data[7] & 0x0F;
                    int chg = (data[7] >> 4) & 0x0F;

                    int lp = leftRaw <= 10 ? leftRaw * 10 : -1;
                    int rp = rightRaw <= 10 ? rightRaw * 10 : -1;
                    int cp = caseRaw <= 10 ? caseRaw * 10 : -1;
                    if (lp < 0 && rp < 0 && cp < 0)
                        continue;

                    bool rChg = (chg & 0x01) != 0;
                    bool lChg = (chg & 0x02) != 0;
                    if (!flip) { bool tmp = rChg; rChg = lChg; lChg = tmp; }
                    bool cChg = (chg & 0x04) != 0;

                    lock (LockObj)
                    {
                        var now = DateTime.UtcNow;
                        if ((now - _bestRssiTime).TotalSeconds > 15 || args.RawSignalStrengthInDBm >= _bestRssi - 6)
                        {
                            _bestRssi = args.RawSignalStrengthInDBm;
                            _bestRssiTime = now;
                            _lastSeen = now;
                            _leftPct = lp;
                            _rightPct = rp;
                            _casePct = cp;
                            _leftCharging = lChg;
                            _rightCharging = rChg;
                            _caseCharging = cChg;
                            _modelName = DecodeModel(data[3], data[4]);
                        }
                    }
                }
            }
            catch { }
        }

        static string DecodeModel(byte b3, byte b4)
        {
            if (b4 == 0x20)
            {
                switch (b3)
                {
                    case 0x02: return "AirPods";
                    case 0x0F: return "AirPods 2";
                    case 0x13: return "AirPods 3";
                    case 0x19: return "AirPods 4";
                    case 0x1B: return "AirPods 4 ANC";
                    case 0x0E: return "AirPods Pro";
                    case 0x14:
                    case 0x24: return "AirPods Pro 2";
                    case 0x0A: return "AirPods Max";
                }
            }
            return "AirPods";
        }

        public static DeviceReading GetReading(string windowsName)
        {
            lock (LockObj)
            {
                if ((DateTime.UtcNow - _lastSeen).TotalMinutes > 3)
                    return null;

                int mainPct;
                if (_leftPct >= 0 && _rightPct >= 0)
                    mainPct = Math.Min(_leftPct, _rightPct);
                else if (_leftPct >= 0)
                    mainPct = _leftPct;
                else if (_rightPct >= 0)
                    mainPct = _rightPct;
                else if (_casePct >= 0)
                    mainPct = _casePct;
                else
                    return null;

                var parts = new List<string>();
                if (_leftPct >= 0) parts.Add("L:" + _leftPct + "%");
                if (_rightPct >= 0) parts.Add("R:" + _rightPct + "%");
                if (_casePct >= 0) parts.Add("Кейс:" + _casePct + "%");

                bool charging = (_leftPct >= 0 && _leftCharging)
                             || (_rightPct >= 0 && _rightCharging)
                             || (_leftPct < 0 && _rightPct < 0 && _caseCharging);

                return new DeviceReading
                {
                    Id = "BLE_AIRPODS",
                    Name = !string.IsNullOrEmpty(windowsName) ? windowsName : _modelName,
                    Kind = DeviceKind.Headphones,
                    Percentage = mainPct,
                    IsCharging = charging,
                    IsOnline = true,
                    Detail = string.Join(" ", parts.ToArray())
                };
            }
        }
    }

    sealed class BatteryFlyoutForm : Form
    {
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        readonly Action _onRefresh;
        readonly Action<string> _onPinDevice;
        readonly Action _onToggleSeparate;
        readonly Action _onToggleAutostart;
        readonly Action _onExit;

        readonly Label _titleLabel;
        readonly Button _refreshBtn;
        readonly FlowLayoutPanel _cardsPanel;
        readonly CheckBox _chkSeparate;
        readonly CheckBox _chkAutostart;
        readonly Button _exitBtn;
        readonly Panel _footerPanel;

        bool _suppressEvents;
        bool _dark = true;

        public BatteryFlyoutForm(
            Action onRefresh,
            Action<string> onPinDevice,
            Action onToggleSeparate,
            Action onToggleAutostart,
            Action onExit)
        {
            _onRefresh = onRefresh;
            _onPinDevice = onPinDevice;
            _onToggleSeparate = onToggleSeparate;
            _onToggleAutostart = onToggleAutostart;
            _onExit = onExit;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Width = 340;
            Height = 260;
            Padding = new Padding(12);
            DoubleBuffered = true;

            _titleLabel = new Label
            {
                Text = "Беспроводные устройства",
                Font = new Font("Segoe UI Semibold", 10.5f, FontStyle.Regular),
                AutoSize = true,
                Location = new Point(14, 12)
            };

            _refreshBtn = new Button
            {
                Text = "↻",
                Font = new Font("Segoe UI", 11f, FontStyle.Regular),
                FlatStyle = FlatStyle.Flat,
                Size = new Size(30, 26),
                Location = new Point(Width - 42, 9),
                Cursor = Cursors.Hand,
                TabStop = false
            };
            _refreshBtn.FlatAppearance.BorderSize = 0;
            _refreshBtn.Click += (s, e) => _onRefresh();

            _cardsPanel = new FlowLayoutPanel
            {
                Location = new Point(12, 44),
                Width = Width - 24,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true
            };

            _footerPanel = new Panel
            {
                Height = 40,
                Dock = DockStyle.Bottom
            };

            _chkSeparate = new CheckBox
            {
                Text = "Иконка на каждое",
                Font = new Font("Segoe UI", 8.5f),
                AutoSize = true,
                Location = new Point(0, 11),
                Cursor = Cursors.Hand
            };
            _chkSeparate.CheckedChanged += (s, e) => { if (!_suppressEvents) _onToggleSeparate(); };

            _chkAutostart = new CheckBox
            {
                Text = "Автозапуск",
                Font = new Font("Segoe UI", 8.5f),
                AutoSize = true,
                Location = new Point(138, 11),
                Cursor = Cursors.Hand
            };
            _chkAutostart.CheckedChanged += (s, e) => { if (!_suppressEvents) _onToggleAutostart(); };

            _exitBtn = new Button
            {
                Text = "Выход",
                Font = new Font("Segoe UI", 8.5f),
                FlatStyle = FlatStyle.Flat,
                Size = new Size(64, 24),
                Location = new Point(_footerPanel.ClientSize.Width - 64, 8),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Cursor = Cursors.Hand,
                TabStop = false
            };
            _exitBtn.FlatAppearance.BorderSize = 0;
            _exitBtn.Click += (s, e) => _onExit();

            _footerPanel.Controls.Add(_chkSeparate);
            _footerPanel.Controls.Add(_chkAutostart);
            _footerPanel.Controls.Add(_exitBtn);

            Controls.Add(_titleLabel);
            Controls.Add(_refreshBtn);
            Controls.Add(_cardsPanel);
            Controls.Add(_footerPanel);

            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
            Deactivate += (s, e) => Hide();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int pref = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
            }
            catch { }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var borderColor = _dark ? Color.FromArgb(62, 62, 68) : Color.FromArgb(215, 215, 220);
            using (var pen = new Pen(borderColor, 1))
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        public void UpdateData(List<DeviceState> devices, string pinnedId, bool separateIcons, bool autostart, bool dark)
        {
            _dark = dark;
            Color bg = dark ? Color.FromArgb(32, 32, 36) : Color.FromArgb(245, 245, 248);
            Color fg = dark ? Color.FromArgb(245, 245, 245) : Color.FromArgb(24, 24, 28);
            Color subFg = dark ? Color.FromArgb(170, 170, 178) : Color.FromArgb(100, 100, 110);
            Color cardBg = dark ? Color.FromArgb(44, 44, 50) : Color.White;
            Color btnBg = dark ? Color.FromArgb(54, 54, 62) : Color.FromArgb(228, 228, 234);

            BackColor = bg;
            ForeColor = fg;
            _titleLabel.ForeColor = fg;
            _refreshBtn.BackColor = bg;
            _refreshBtn.ForeColor = fg;
            _footerPanel.BackColor = bg;
            _chkSeparate.ForeColor = subFg;
            _chkAutostart.ForeColor = subFg;
            _exitBtn.BackColor = btnBg;
            _exitBtn.ForeColor = fg;

            _suppressEvents = true;
            _chkSeparate.Checked = separateIcons;
            _chkAutostart.Checked = autostart;
            _suppressEvents = false;

            _cardsPanel.SuspendLayout();
            _cardsPanel.Controls.Clear();

            if (devices.Count == 0)
            {
                var empty = new Label
                {
                    Text = "Устройства не найдены.\nУбедитесь, что приёмник подключён или Bluetooth включён.",
                    ForeColor = subFg,
                    Font = new Font("Segoe UI", 9.5f),
                    Size = new Size(_cardsPanel.Width - 6, 56),
                    TextAlign = ContentAlignment.MiddleCenter
                };
                _cardsPanel.Controls.Add(empty);
            }
            else
            {
                foreach (var st in devices)
                {
                    _cardsPanel.Controls.Add(CreateDeviceCard(st, !separateIcons && st.Id == pinnedId, cardBg, fg, subFg, dark));
                }
            }

            _cardsPanel.ResumeLayout();

            int cardsHeight = 0;
            foreach (Control c in _cardsPanel.Controls)
                cardsHeight += c.Height + c.Margin.Vertical;

            int desiredPanelH = Math.Min(360, Math.Max(66, cardsHeight + 4));
            _cardsPanel.Height = desiredPanelH;
            Height = 44 + desiredPanelH + _footerPanel.Height + 6;
            Invalidate();
        }

        Control CreateDeviceCard(DeviceState st, bool isPinned, Color cardBg, Color fg, Color subFg, bool dark)
        {
            var card = new Panel
            {
                Width = _cardsPanel.Width - 6,
                Height = 76,
                BackColor = cardBg,
                Margin = new Padding(0, 0, 0, 8),
                Cursor = Cursors.Hand
            };

            string pinMark = isPinned ? " • на иконке" : "";
            var nameLbl = new Label
            {
                Text = st.KindIcon + "  " + st.ShortLabel + pinMark,
                Font = new Font("Segoe UI Semibold", 9.5f),
                ForeColor = fg,
                Location = new Point(10, 8),
                Size = new Size(210, 20),
                AutoEllipsis = true
            };

            int? pct = st.LastPercentage;
            Color pctColor = fg;
            if (!pct.HasValue || !st.IsOnline)
                pctColor = subFg;
            else if (st.LastCharging)
                pctColor = dark ? Color.FromArgb(90, 235, 135) : Color.FromArgb(16, 145, 65);
            else if (pct.Value <= 15)
                pctColor = Color.FromArgb(245, 80, 80);
            else if (pct.Value <= 25)
                pctColor = Color.FromArgb(240, 175, 45);

            var pctLbl = new Label
            {
                Text = pct.HasValue ? (pct.Value + "%" + (st.LastCharging ? " ⚡" : "")) : "--%",
                Font = new Font("Segoe UI Semibold", 12f),
                ForeColor = pctColor,
                Location = new Point(card.Width - 90, 6),
                Size = new Size(78, 24),
                TextAlign = ContentAlignment.MiddleRight
            };

            // Progress bar drawn in Paint
            card.Paint += (s, e) =>
            {
                var trackRect = new Rectangle(10, 34, card.Width - 20, 6);
                Color trackCol = dark ? Color.FromArgb(65, 65, 74) : Color.FromArgb(225, 225, 232);
                using (var br = new SolidBrush(trackCol))
                    e.Graphics.FillRectangle(br, trackRect);

                if (pct.HasValue && pct.Value > 0)
                {
                    int w = (int)Math.Round(trackRect.Width * Math.Max(0, Math.Min(100, pct.Value)) / 100.0);
                    if (w < 2) w = 2;
                    Color fillCol = st.LastCharging ? Color.FromArgb(75, 215, 120)
                                  : pct.Value <= 15 ? Color.FromArgb(240, 75, 75)
                                  : pct.Value <= 25 ? Color.FromArgb(240, 175, 45)
                                  : Color.FromArgb(70, 170, 250);
                    using (var br = new SolidBrush(fillCol))
                        e.Graphics.FillRectangle(br, trackRect.X, trackRect.Y, w, trackRect.Height);
                }
            };

            var infoParts = new List<string>();
            if (!st.IsOnline && pct.HasValue) infoParts.Add("спит");
            if (!string.IsNullOrEmpty(st.Detail)) infoParts.Add(st.Detail);
            else if (st.LastVoltageMv > 0) infoParts.Add(string.Format("{0:F2} В", st.LastVoltageMv / 1000.0));
            string rem = st.FormatRemainingTime();
            if (rem != null) infoParts.Add("осталось " + rem);

            var infoLbl = new Label
            {
                Text = infoParts.Count > 0 ? string.Join(" · ", infoParts.ToArray()) : "на связи",
                Font = new Font("Segoe UI", 8f),
                ForeColor = subFg,
                Location = new Point(10, 44),
                Size = new Size(card.Width - 20, 15),
                AutoEllipsis = true
            };

            string chargeStr = st.LastChargeTime.HasValue
                ? st.LastChargeTime.Value.ToString("dd.MM.yyyy HH:mm")
                : "нет данных";
            var chargeLbl = new Label
            {
                Text = "Последняя зарядка: " + chargeStr,
                Font = new Font("Segoe UI", 8f),
                ForeColor = subFg,
                Location = new Point(10, 58),
                Size = new Size(card.Width - 20, 15),
                AutoEllipsis = true
            };

            EventHandler clickHandler = (s, e) => _onPinDevice(st.Id);
            card.Click += clickHandler;
            nameLbl.Click += clickHandler;
            pctLbl.Click += clickHandler;
            infoLbl.Click += clickHandler;
            chargeLbl.Click += clickHandler;

            card.Controls.Add(nameLbl);
            card.Controls.Add(pctLbl);
            card.Controls.Add(infoLbl);
            card.Controls.Add(chargeLbl);
            return card;
        }

        public void ShowNearTray()
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - 12, wa.Bottom - Height - 12);
            Show();
            Activate();
        }
    }
}
