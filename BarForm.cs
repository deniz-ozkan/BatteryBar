using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BatteryBar
{
    class BarForm : Form
    {
        const string RegApp = @"Software\BatteryBar";
        const string RegRun = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const int BtInterval = 30, LogiInterval = 60;   // seconds
        static readonly TimeSpan Keep = TimeSpan.FromMinutes(30);  // keep last value of a sleeping Logitech device
        static readonly TimeSpan Stale = TimeSpan.FromMinutes(5);  // dim values older than this

        readonly object lk = new object();
        Dictionary<string, DeviceBattery> devices = new Dictionary<string, DeviceBattery>();
        List<DeviceBattery> shown = new List<DeviceBattery>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile bool dataChanged = true, closing;
        System.Windows.Forms.Timer timer;
        ToolTip tip;
        ContextMenuStrip menu;
        ToolStripMenuItem autoItem, lockItem;
        bool locked;               // when true, left-drag does not move the widget
        Native.WinEventProc winEventProc, reorderProc;
        IntPtr winHook, reorderHook;

        // Logitech devices sleep and miss scheduled reads. When the mouse moves and we have no recent
        // Logitech reading, ask again shortly after (the device needs a moment to re-link to the receiver).
        long lastLogiOkTicks;                 // written by the worker thread
        DateTime lastWakeTrigger = DateTime.MinValue, pendingWakeAt = DateTime.MinValue;
        static readonly TimeSpan LogiFresh = TimeSpan.FromSeconds(90), WakeCooldown = TimeSpan.FromSeconds(15), WakeDelay = TimeSpan.FromSeconds(1.5);
        string lastState = "", tipText = "";

        // Distance in px from the anchored taskbar edge to the widget's matching edge.
        // Anchor end = right/bottom edge stays fixed (widget grows left/up); anchor start = left/top stays fixed.
        bool vertical, anchorStart;
        int offset = -1;
        int lastLen, lastSize;     // taskbar length and widget size along the taskbar axis, from the last render
        ToolStripMenuItem anchorStartItem, anchorEndItem;
        bool offsetLoaded;
        bool dragging; Point dragStart; int dragOffset;
        bool fullscreenHidden;

        public BarForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "BatteryBar";
            Size = new Size(1, 1);
            using (var k = Registry.CurrentUser.CreateSubKey(RegApp))
            {
                if (k.GetValue("Initialized") == null) { SetAutostart(true); k.SetValue("Initialized", 1); }
                locked = (int)k.GetValue("Locked", 0) != 0;
                anchorStart = (int)k.GetValue("AnchorStart", 0) != 0;
            }

            tip = new ToolTip { InitialDelay = 300, ShowAlways = true };
            menu = new ContextMenuStrip();
            menu.Items.Add("Refresh", null, delegate { wake.Set(); });
            lockItem = new ToolStripMenuItem("Lock position", null, delegate { SetLocked(!locked); });
            menu.Items.Add(lockItem);
            anchorStartItem = new ToolStripMenuItem("Top", null, delegate { SetAnchor(true); });
            anchorEndItem = new ToolStripMenuItem("Bottom", null, delegate { SetAnchor(false); });
            var anchorMenu = new ToolStripMenuItem("Anchor");
            anchorMenu.DropDownItems.Add(anchorStartItem);
            anchorMenu.DropDownItems.Add(anchorEndItem);
            menu.Items.Add(anchorMenu);
            menu.Items.Add("Reset position", null, delegate { offset = -1; SaveOffset(); lastState = ""; Render(); });
            autoItem = new ToolStripMenuItem("Start with Windows", null, delegate { SetAutostart(!IsAutostart()); });
            menu.Items.Add(autoItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { Close(); });
            menu.Opening += delegate
            {
                autoItem.Checked = IsAutostart();
                lockItem.Checked = locked;
                anchorStartItem.Text = vertical ? "Top" : "Left";
                anchorEndItem.Text = vertical ? "Bottom" : "Right";
                anchorStartItem.Checked = anchorStart;
                anchorEndItem.Checked = !anchorStart;
            };

            timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += delegate { Tick(); };

            var t = new Thread(Worker) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            t.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x8 | 0x8000000; // LAYERED | TOOLWINDOW | TOPMOST | NOACTIVATE
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            winEventProc = delegate { if (!fullscreenHidden) BringTop(); };
            winHook = Native.SetWinEventHook(3, 3, IntPtr.Zero, winEventProc, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND
            // The taskbar can raise itself above us (clicks, hover, flyouts) without a foreground change.
            // Watching z-order changes lets us re-raise immediately instead of on the next timer tick.
            // Only reacts when the taskbar is really above us, so it can't ping-pong with other topmost windows.
            reorderProc = delegate { if (!fullscreenHidden && TaskbarAboveUs()) BringTop(); };
            reorderHook = Native.SetWinEventHook(0x8004, 0x8004, IntPtr.Zero, reorderProc, 0, 0, 0x2); // EVENT_OBJECT_REORDER, skip own process
            UpdateMouseListener();
            timer.Start();
            Render();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Log("exit: " + e.CloseReason);
            timer.Stop();
            closing = true; wake.Set();
            if (winHook != IntPtr.Zero) Native.UnhookWinEvent(winHook);
            if (reorderHook != IntPtr.Zero) Native.UnhookWinEvent(reorderHook);
            base.OnFormClosed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_INPUT) OnMouseActivity();
            base.WndProc(ref m);
        }

        // Raw mouse input is only subscribed while the Logitech reading is old (device asleep / just woke).
        // While readings are fresh no mouse messages reach us at all, so normal mouse use costs nothing.
        bool mouseListening;
        void UpdateMouseListener()
        {
            bool need = DateTime.Now - new DateTime(Interlocked.Read(ref lastLogiOkTicks)) >= LogiFresh;
            if (need == mouseListening || !IsHandleCreated) return;
            var rid = new[] { new Native.RAWINPUTDEVICE {
                UsagePage = 1, Usage = 2,
                Flags = need ? Native.RIDEV_INPUTSINK : Native.RIDEV_REMOVE,
                Target = need ? Handle : IntPtr.Zero } };
            if (Native.RegisterRawInputDevices(rid, 1, Marshal.SizeOf(typeof(Native.RAWINPUTDEVICE)))) mouseListening = need;
        }

        void OnMouseActivity()
        {
            DateTime now = DateTime.Now;
            if (now - new DateTime(Interlocked.Read(ref lastLogiOkTicks)) < LogiFresh) return; // reading is recent
            if (now - lastWakeTrigger < WakeCooldown) return;
            lastWakeTrigger = now;
            pendingWakeAt = now + WakeDelay;   // picked up by Tick
        }

        bool TaskbarAboveUs()
        {
            if (!IsHandleCreated) return false;
            IntPtr tray = Native.FindWindowW("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return false;
            for (IntPtr h = Native.GetWindow(Handle, Native.GW_HWNDPREV); h != IntPtr.Zero; h = Native.GetWindow(h, Native.GW_HWNDPREV))
                if (h == tray) return true;
            return false;
        }

        // ---------------- data ----------------
        void Worker()
        {
            DateTime nextLogi = DateTime.MinValue;
            while (!closing)
            {
                try
                {
                    var fresh = new List<DeviceBattery>(BluetoothBatteries.Scan(null));
                    if (DateTime.Now >= nextLogi)
                    {
                        var logi = LogitechBatteries.Scan(null);
                        if (logi.Count > 0) Interlocked.Exchange(ref lastLogiOkTicks, DateTime.Now.Ticks);
                        fresh.AddRange(logi);
                        nextLogi = DateTime.Now.AddSeconds(LogiInterval);
                    }
                    lock (lk)
                    {
                        // Bluetooth list is authoritative each round; Logitech values survive while the device sleeps
                        foreach (var k in new List<string>(devices.Keys))
                            if (k.StartsWith("bt:") || DateTime.Now - devices[k].Updated > Keep) devices.Remove(k);
                        foreach (var d in fresh) devices[d.Key] = d;
                    }
                    dataChanged = true;
                }
                catch (Exception ex) { Log(ex.ToString()); }
                if (wake.WaitOne(TimeSpan.FromSeconds(BtInterval))) nextLogi = DateTime.MinValue;
            }
        }

        // %TEMP%\BatteryBar.log - start/exit reasons and unexpected errors. Reset when it passes 512 KB.
        internal static void Log(string s)
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), "BatteryBar.log");
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + s + Environment.NewLine);
            }
            catch { }
        }

        // ---------------- window placement ----------------
        // Self-update: when BatteryBar.exe is replaced on disk (a running exe can be renamed, then a new one
        // copied in its place), start the new file and exit. The new process inherits our launch context.
        static readonly string exePath = Application.ExecutablePath;   // fixed at startup; the file may be renamed later
        static readonly DateTime exeStamp = SafeStamp();
        DateTime nextExeCheck, seenStamp;
        static DateTime SafeStamp()
        {
            try { return File.Exists(exePath) ? File.GetLastWriteTimeUtc(exePath) : DateTime.MinValue; } catch { return DateTime.MinValue; }
        }

        // Returns true when the form has been closed for a restart.
        bool CheckForUpdatedExe()
        {
            if (DateTime.Now < nextExeCheck) return false;
            nextExeCheck = DateTime.Now.AddSeconds(5);
            DateTime now = SafeStamp();
            if (now == DateTime.MinValue || now == exeStamp) { seenStamp = DateTime.MinValue; return false; }
            if (now != seenStamp) { seenStamp = now; return false; }   // must be unchanged for one more check (copy finished)
            try
            {
                Log("exe changed on disk, restarting");
                System.Diagnostics.Process.Start(exePath, "--restarted");
                Close();
                return true;
            }
            catch (Exception ex) { Log("restart failed: " + ex.Message); return false; }
        }

        void Tick()
        {
            if (closing || IsDisposed || CheckForUpdatedExe()) return;
            if (pendingWakeAt != DateTime.MinValue && DateTime.Now >= pendingWakeAt)
            {
                pendingWakeAt = DateTime.MinValue;
                wake.Set();   // worker re-reads everything, Logitech included
            }
            UpdateMouseListener();
            fullscreenHidden = IsFullscreenForeground();
            if (fullscreenHidden) { if (Visible) Hide(); return; }
            if (!Visible) Show();
            BringTop();
            if (dataChanged)
            {
                dataChanged = false;
                lock (lk) shown = new List<DeviceBattery>(devices.Values);
                shown.Sort((a, b) => a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind) : string.Compare(a.Name, b.Name));
                var sb = new StringBuilder();
                foreach (var d in shown)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.AppendFormat("{0}: {1}%{2}", d.Name, d.Percent, d.Charging ? " (charging)" : "");
                    if (DateTime.Now - d.Updated > Stale) sb.AppendFormat("  · as of {0:HH:mm}", d.Updated);
                }
                string t = sb.Length == 0 ? "No connected devices" : sb.ToString();
                if (t != tipText) { tipText = t; tip.SetToolTip(this, t); }
            }
            Render();
        }

        void BringTop()
        {
            if (IsHandleCreated)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        static bool IsFullscreenForeground()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var sb = new StringBuilder(64);
            Native.GetClassNameW(fg, sb, 64);
            string cls = sb.ToString();
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return false;
            Native.RECT r;
            if (!Native.GetWindowRect(fg, out r)) return false;
            var s = Screen.FromHandle(fg).Bounds;
            return r.Left <= s.Left && r.Top <= s.Top && r.Right >= s.Right && r.Bottom >= s.Bottom;
        }

        static bool LightTheme()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                object v = k == null ? null : k.GetValue("SystemUsesLightTheme");
                return v is int && (int)v == 1;
            }
        }

        static string iconFontName;
        static string IconFont()
        {
            if (iconFontName == null)
            {
                iconFontName = "Segoe MDL2 Assets";
                using (var f = new InstalledFontCollection())
                    foreach (var ff in f.Families) if (ff.Name == "Segoe Fluent Icons") { iconFontName = ff.Name; break; }
            }
            return iconFontName;
        }

        static string Glyph(Kind k)
        {
            switch (k)
            {
                case Kind.Keyboard: return "";
                case Kind.Headset: return "";
                case Kind.Mouse: return "";
                default: return "";
            }
        }

        void Render()
        {
            if (!IsHandleCreated) return;
            IntPtr tray = Native.FindWindowW("Shell_TrayWnd", null);
            Native.RECT tb;
            if (tray == IntPtr.Zero || !Native.GetWindowRect(tray, out tb)) return;
            int tbW = tb.Right - tb.Left, tbH = tb.Bottom - tb.Top;
            var scr = Screen.FromHandle(tray).Bounds;
            // auto-hidden taskbar: almost nothing of it is on screen
            int visW = Math.Min(tb.Right, scr.Right) - Math.Max(tb.Left, scr.Left);
            int visH = Math.Min(tb.Bottom, scr.Bottom) - Math.Max(tb.Top, scr.Top);
            if (tbW <= 0 || tbH <= 0 || visW < 8 || visH < 8) { if (Visible) Hide(); return; }

            bool v = tbH > tbW;
            if (v != vertical || !offsetLoaded) { vertical = v; LoadOffset(); }

            float scale = Native.GetDpiForWindow(Handle) / 96f;
            bool light = LightTheme();
            var sbState = new StringBuilder();
            sbState.Append(tb.Left).Append(',').Append(tb.Top).Append(',').Append(tb.Right).Append(',').Append(tb.Bottom)
                .Append('|').Append(scale).Append('|').Append(light).Append('|').Append(offset).Append(anchorStart);
            foreach (var d in shown) sbState.Append('|').Append(d.Kind).Append(d.Percent).Append(d.Charging).Append(DateTime.Now - d.Updated > Stale);
            string state = sbState.ToString();
            if (state == lastState) return;
            lastState = state;

            Color fg = light ? Color.FromArgb(255, 26, 26, 26) : Color.FromArgb(255, 255, 255, 255);
            Color low = light ? Color.FromArgb(255, 196, 43, 28) : Color.FromArgb(255, 255, 110, 100);
            Color chg = light ? Color.FromArgb(255, 16, 124, 16) : Color.FromArgb(255, 108, 203, 95);

            var items = new List<DeviceBattery>(shown);
            using (var iconFont = new Font(IconFont(), 15f * scale, GraphicsUnit.Pixel))
            using (var textFont = new Font("Segoe UI", (vertical ? 11.5f : 12.5f) * scale, GraphicsUnit.Pixel))
            using (var boltFont = new Font(IconFont(), 10f * scale, GraphicsUnit.Pixel))
            using (var mbmp = new Bitmap(1, 1))
            using (var mg = Graphics.FromImage(mbmp))
            {
                mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                var fmt = StringFormat.GenericTypographic;
                float ih = iconFont.GetHeight(mg), th = textFont.GetHeight(mg), bh = boltFont.GetHeight(mg);
                float pad = 6 * scale, gapIcon = 4 * scale, gapItem = (vertical ? 10 : 12) * scale;

                var iw = new float[items.Count]; var tw = new float[items.Count]; float bw = mg.MeasureString("", boltFont, PointF.Empty, fmt).Width;
                for (int i = 0; i < items.Count; i++)
                {
                    iw[i] = mg.MeasureString(Glyph(items[i].Kind), iconFont, PointF.Empty, fmt).Width;
                    tw[i] = mg.MeasureString(items[i].Percent + "%", textFont, PointF.Empty, fmt).Width;
                }
                float emptyW = mg.MeasureString("", iconFont, PointF.Empty, fmt).Width;

                int W, H;
                if (vertical)
                {
                    W = tbW;
                    float h = pad;
                    if (items.Count == 0) h += ih + gapItem;
                    for (int i = 0; i < items.Count; i++) h += ih + 1 * scale + th + gapItem;
                    H = Math.Max(1, (int)Math.Ceiling(h - gapItem + pad));
                }
                else
                {
                    H = tbH;
                    float w = pad;
                    if (items.Count == 0) w += emptyW + gapItem;
                    for (int i = 0; i < items.Count; i++) w += iw[i] + gapIcon + tw[i] + (items[i].Charging ? bw : 0) + gapItem;
                    W = Math.Max(1, (int)Math.Ceiling(w - gapItem + pad));
                }

                // Default position: next to the notification area (clock), otherwise a fixed distance from the end.
                if (offset < 0)
                {
                    IntPtr notify = Native.FindWindowExW(tray, IntPtr.Zero, "TrayNotifyWnd", null);
                    Native.RECT nr = new Native.RECT();
                    bool ok = notify != IntPtr.Zero && Native.GetWindowRect(notify, out nr) && nr.Right - nr.Left > 8 && nr.Bottom - nr.Top > 8;
                    if (ok && vertical) offset = tb.Bottom - nr.Top + (int)(4 * scale);
                    else if (ok) offset = tb.Right - nr.Left + (int)(4 * scale);
                    else offset = (int)((vertical ? 220 : 300) * scale);
                    if (anchorStart) offset = (vertical ? tbH - H : tbW - W) - offset; // same spot, measured from the start edge
                }
                int x = vertical ? tb.Left : (anchorStart ? tb.Left + offset : tb.Right - offset - W);
                int y = vertical ? (anchorStart ? tb.Top + offset : tb.Bottom - offset - H) : tb.Top;
                lastLen = vertical ? tbH : tbW;
                lastSize = vertical ? H : W;

                using (var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.FromArgb(1, 0, 0, 0)); // nearly invisible, but catches the mouse
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float cx = pad, cy = pad;
                        if (items.Count == 0)
                        {
                            using (var b = new SolidBrush(Color.FromArgb(120, fg)))
                                g.DrawString("", iconFont, b, vertical ? (W - emptyW) / 2f : cx, vertical ? cy : (H - ih) / 2f + scale, fmt);
                        }
                        for (int i = 0; i < items.Count; i++)
                        {
                            var d = items[i];
                            Color c = d.Percent <= 20 && !d.Charging ? low : fg;
                            if (DateTime.Now - d.Updated > Stale) c = Color.FromArgb(130, c);
                            using (var b = new SolidBrush(c))
                            using (var cb = new SolidBrush(chg))
                            {
                                string txt = d.Percent + "%";
                                if (vertical)
                                {
                                    // icon on top (green while charging), percentage below
                                    g.DrawString(Glyph(d.Kind), iconFont, d.Charging ? cb : b, (W - iw[i]) / 2f, cy, fmt);
                                    cy += ih + 1 * scale;
                                    g.DrawString(txt, textFont, b, (W - tw[i]) / 2f, cy, fmt);
                                    cy += th + gapItem;
                                }
                                else
                                {
                                    g.DrawString(Glyph(d.Kind), iconFont, b, cx, (H - ih) / 2f + scale, fmt);
                                    cx += iw[i] + gapIcon;
                                    g.DrawString(txt, textFont, b, cx, (H - th) / 2f, fmt);
                                    cx += tw[i];
                                    if (d.Charging) { g.DrawString("", boltFont, cb, cx, (H - bh) / 2f + scale, fmt); cx += bw; }
                                    cx += gapItem;
                                }
                            }
                        }
                    }
                    Apply(bmp, x, y);
                }
            }
        }

        void Apply(Bitmap bmp, int x, int y)
        {
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr memDc = Native.CreateCompatibleDC(screenDc);
            IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = Native.SelectObject(memDc, hBmp);
            try
            {
                var size = new Native.SIZE(bmp.Width, bmp.Height);
                var src = new Native.POINT(0, 0);
                var dst = new Native.POINT(x, y);
                var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
            }
            finally
            {
                Native.SelectObject(memDc, old);
                Native.DeleteObject(hBmp);
                Native.DeleteDC(memDc);
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // ---------------- mouse: left-drag moves along the taskbar, right-click opens the menu ----------------
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && !locked) { dragging = true; dragStart = Cursor.Position; dragOffset = offset; Capture = true; }
            else if (e.Button == MouseButtons.Right) { Native.SetForegroundWindow(Handle); menu.Show(Cursor.Position); }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            int delta = vertical ? Cursor.Position.Y - dragStart.Y : Cursor.Position.X - dragStart.X;
            offset = Math.Max(0, anchorStart ? dragOffset + delta : dragOffset - delta);
            Render();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragging) { dragging = false; Capture = false; SaveOffset(); }
        }

        void SetLocked(bool on)
        {
            locked = on;
            using (var k = Registry.CurrentUser.CreateSubKey(RegApp)) k.SetValue("Locked", on ? 1 : 0);
        }

        // Switching the anchor keeps the widget where it is; only the edge that stays fixed changes.
        void SetAnchor(bool start)
        {
            if (start == anchorStart) return;
            if (offset >= 0 && lastLen > 0) offset = Math.Max(0, lastLen - offset - lastSize);
            anchorStart = start;
            using (var k = Registry.CurrentUser.CreateSubKey(RegApp)) k.SetValue("AnchorStart", start ? 1 : 0);
            SaveOffset();
            lastState = "";
            Render();
        }

        string OffsetName { get { return (vertical ? "OffsetV" : "Offset") + (anchorStart ? "Start" : ""); } }

        void LoadOffset()
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RegApp)) offset = (int)k.GetValue(OffsetName, -1);
            offsetLoaded = true;
        }

        void SaveOffset()
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RegApp))
            {
                if (offset < 0) k.DeleteValue(OffsetName, false); else k.SetValue(OffsetName, offset);
            }
        }

        // ---------------- autostart ----------------
        static bool IsAutostart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RegRun))
                return k != null && k.GetValue("BatteryBar") != null;
        }

        static void SetAutostart(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RegRun))
            {
                if (on) k.SetValue("BatteryBar", "\"" + exePath + "\"");
                else k.DeleteValue("BatteryBar", false);
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--probe")
            {
                var lines = new List<string>();
                Action<string> log = s => lines.Add(s);
                try
                {
                    foreach (var d in BluetoothBatteries.Scan(log)) lines.Add("=> " + d.Kind + " " + d.Name + " " + d.Percent + "%");
                    foreach (var d in LogitechBatteries.Scan(log)) lines.Add("=> " + d.Kind + " " + d.Name + " " + d.Percent + "%" + (d.Charging ? " charging" : ""));
                    IntPtr tray = Native.FindWindowW("Shell_TrayWnd", null);
                    Native.RECT r; Native.GetWindowRect(tray, out r);
                    lines.Add(string.Format("Taskbar {0},{1},{2},{3}", r.Left, r.Top, r.Right, r.Bottom));
                    IntPtr n = Native.FindWindowExW(tray, IntPtr.Zero, "TrayNotifyWnd", null);
                    if (n != IntPtr.Zero) { Native.GetWindowRect(n, out r); lines.Add(string.Format("TrayNotify {0},{1},{2},{3}", r.Left, r.Top, r.Right, r.Bottom)); }
                }
                catch (Exception ex) { lines.Add(ex.ToString()); }
                File.WriteAllLines(args[1], lines.ToArray());
                return;
            }

            // After a self-update the old instance is still shutting down, so the new one waits for the mutex.
            bool restarted = args.Length >= 1 && args[0] == "--restarted";
            using (var m = new Mutex(false, "Local\\BatteryBar_SingleInstance"))
            {
                bool owned;
                try { owned = m.WaitOne(restarted ? 10000 : 0); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned) return;
                // Unexpected UI-thread errors are logged and the widget keeps running; anything fatal is logged before exit.
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => BarForm.Log("ui error: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => BarForm.Log("fatal: " + e.ExceptionObject);
                BarForm.Log("start pid=" + System.Diagnostics.Process.GetCurrentProcess().Id + " v" + Application.ProductVersion);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new BarForm());
            }
        }
    }
}
