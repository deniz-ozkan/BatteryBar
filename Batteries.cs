using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace BatteryBar
{
    // Declaration order is the display order (top-to-bottom / left-to-right).
    enum Kind { Mouse, Keyboard, Headset, Other }

    class DeviceBattery
    {
        public string Key;
        public string Name;
        public Kind Kind;
        public int Percent;
        public bool Charging;
        public DateTime Updated;
    }

    // ------------------------------------------------------------------
    // Bluetooth (BLE + classic): Windows stores battery % in a PnP property
    // ------------------------------------------------------------------
    static class BluetoothBatteries
    {
        static Native.DEVPROPKEY BatteryKey = new Native.DEVPROPKEY("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2);
        static Native.DEVPROPKEY ConnectedKey = new Native.DEVPROPKEY("83DA6326-97A6-4088-9453-A1923F573B29", 15);
        static Native.DEVPROPKEY ContainerKey = new Native.DEVPROPKEY("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C", 2);
        static Native.DEVPROPKEY FriendlyKey = new Native.DEVPROPKEY("A45C254E-DF1C-4EFD-8020-67D146A850E0", 14);
        static Native.DEVPROPKEY ClassKey = new Native.DEVPROPKEY("A45C254E-DF1C-4EFD-8020-67D146A850E0", 9);

        class Node { public string Id, Friendly, Class; public Guid Container; public int Battery = -1; public int Connected = -1; }

        static byte[] GetProp(IntPtr set, ref Native.SP_DEVINFO_DATA d, Native.DEVPROPKEY key)
        {
            uint type, req;
            byte[] buf = new byte[512];
            if (!Native.SetupDiGetDevicePropertyW(set, ref d, ref key, out type, buf, (uint)buf.Length, out req, 0)) return null;
            byte[] r = new byte[req];
            Array.Copy(buf, r, (int)req);
            return r;
        }

        static string Str(byte[] b) { return b == null ? null : Encoding.Unicode.GetString(b).TrimEnd('\0'); }

        public static List<DeviceBattery> Scan(Action<string> log)
        {
            var nodes = new List<Node>();
            IntPtr set = Native.SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, Native.DIGCF_ALLCLASSES | Native.DIGCF_PRESENT);
            try
            {
                var d = new Native.SP_DEVINFO_DATA();
                d.cbSize = Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA));
                for (uint i = 0; Native.SetupDiEnumDeviceInfo(set, i, ref d); i++)
                {
                    var sb = new StringBuilder(512);
                    int req;
                    if (!Native.SetupDiGetDeviceInstanceIdW(set, ref d, sb, sb.Capacity, out req)) continue;
                    var n = new Node();
                    n.Id = sb.ToString();
                    var c = GetProp(set, ref d, ContainerKey);
                    if (c == null || c.Length != 16) continue;
                    n.Container = new Guid(c);
                    n.Friendly = Str(GetProp(set, ref d, FriendlyKey));
                    n.Class = Str(GetProp(set, ref d, ClassKey)) ?? "";
                    var b = GetProp(set, ref d, BatteryKey);
                    if (b != null && b.Length >= 1) n.Battery = b[0];
                    var cn = GetProp(set, ref d, ConnectedKey);
                    if (cn != null && cn.Length >= 1) n.Connected = cn[0] != 0 ? 1 : 0;
                    nodes.Add(n);
                }
            }
            finally { Native.SetupDiDestroyDeviceInfoList(set); }

            var byContainer = new Dictionary<Guid, List<Node>>();
            foreach (var n in nodes)
            {
                List<Node> l;
                if (!byContainer.TryGetValue(n.Container, out l)) { l = new List<Node>(); byContainer[n.Container] = l; }
                l.Add(n);
            }

            var result = new List<DeviceBattery>();
            foreach (var kv in byContainer)
            {
                Node main = null; int battery = -1;
                foreach (var n in kv.Value)
                {
                    string id = n.Id.ToUpperInvariant();
                    if (id.StartsWith("BTHLE\\DEV_") || id.StartsWith("BTHENUM\\DEV_")) main = n;
                    if (n.Battery >= 0 && (battery < 0 || n == main)) battery = n.Battery;
                }
                if (main == null || battery < 0) continue;
                if (log != null) log(string.Format("BT  {0,-30} battery={1,3}% connected={2}", main.Friendly, battery, main.Connected));
                if (main.Connected == 0) continue;

                Kind kind = Kind.Other;
                foreach (var n in kv.Value)
                {
                    string cls = n.Class.ToLowerInvariant();
                    if (cls == "keyboard") { kind = Kind.Keyboard; break; }
                    if (cls == "mouse") kind = Kind.Mouse;
                    else if ((cls == "media" || cls == "audioendpoint") && kind == Kind.Other) kind = Kind.Headset;
                }
                var db = new DeviceBattery();
                db.Key = "bt:" + kv.Key;
                db.Name = main.Friendly ?? "Bluetooth";
                db.Kind = kind;
                db.Percent = battery;
                db.Updated = DateTime.Now;
                result.Add(db);
            }
            return result;
        }
    }

    // ------------------------------------------------------------------
    // Logitech receiver (Bolt / Unifying): HID++ 2.0 over the vendor collection
    // ------------------------------------------------------------------
    class HidPP : IDisposable
    {
        // Software id goes into every request and is echoed back. Other apps (Options+, G HUB) talk to the same
        // receiver, so a random id per request keeps their replies from being mistaken for ours.
        static readonly Random rnd = new Random();
        SafeFileHandle h;
        IntPtr ev;
        public readonly string Path;

        HidPP(string path, SafeFileHandle handle)
        {
            Path = path; h = handle;
            ev = Native.CreateEventW(IntPtr.Zero, true, false, null);
        }

        public void Dispose()
        {
            if (h != null) h.Dispose();
            if (ev != IntPtr.Zero) Native.CloseHandle(ev);
            ev = IntPtr.Zero;
        }

        // Logitech HID interfaces with usage page 0xFF00, usage 0x02 (20-byte "long" HID++ reports)
        public static List<HidPP> OpenAll(Action<string> log)
        {
            var list = new List<HidPP>();
            Guid hidGuid;
            Native.HidD_GetHidGuid(out hidGuid);
            IntPtr set = Native.SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
            try
            {
                var ifd = new Native.SP_DEVICE_INTERFACE_DATA();
                ifd.cbSize = Marshal.SizeOf(typeof(Native.SP_DEVICE_INTERFACE_DATA));
                for (uint i = 0; Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref ifd); i++)
                {
                    int req;
                    Native.SetupDiGetDeviceInterfaceDetailW(set, ref ifd, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    IntPtr detail = Marshal.AllocHGlobal(req);
                    string path;
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!Native.SetupDiGetDeviceInterfaceDetailW(set, ref ifd, detail, req, out req, IntPtr.Zero)) continue;
                        path = Marshal.PtrToStringUni(detail + 4);
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                    if (path.ToLowerInvariant().IndexOf("vid_046d") < 0) continue;

                    var handle = Native.CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                    if (handle.IsInvalid) continue;
                    IntPtr pp;
                    Native.HIDP_CAPS caps = new Native.HIDP_CAPS();
                    bool ok = false;
                    if (Native.HidD_GetPreparsedData(handle, out pp))
                    {
                        Native.HidP_GetCaps(pp, out caps);
                        Native.HidD_FreePreparsedData(pp);
                        ok = caps.UsagePage == 0xFF00 && caps.Usage == 0x02 && caps.OutputReportByteLength == 20;
                    }
                    if (!ok) { handle.Dispose(); continue; }
                    if (log != null) log("HID " + path);
                    list.Add(new HidPP(path, handle));
                }
            }
            finally { Native.SetupDiDestroyDeviceInfoList(set); }
            return list;
        }

        byte[] Io(bool write, byte[] data, int len, int timeout)
        {
            IntPtr buf = Marshal.AllocHGlobal(len);
            IntPtr ov = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
            try
            {
                var o = new NativeOverlapped();
                o.EventHandle = ev;
                Marshal.StructureToPtr(o, ov, false);
                Native.ResetEvent(ev);
                if (write) Marshal.Copy(data, 0, buf, len);
                bool ok = write ? Native.WriteFile(h, buf, len, IntPtr.Zero, ov) : Native.ReadFile(h, buf, len, IntPtr.Zero, ov);
                if (!ok && Marshal.GetLastWin32Error() != 997) return null; // ERROR_IO_PENDING
                uint n;
                if (Native.WaitForSingleObject(ev, timeout) != 0)
                {
                    Native.CancelIoEx(h, ov);
                    Native.GetOverlappedResult(h, ov, out n, true);
                    return null;
                }
                if (!Native.GetOverlappedResult(h, ov, out n, false)) return null;
                var res = new byte[n];
                Marshal.Copy(buf, res, 0, (int)n);
                return res;
            }
            finally { Marshal.FreeHGlobal(buf); Marshal.FreeHGlobal(ov); }
        }

        public byte[] Request(byte dev, byte feat, byte fn, byte[] p, int timeout)
        {
            var b = new byte[20];
            byte sw;
            lock (rnd) sw = (byte)rnd.Next(2, 16);
            b[0] = 0x11; b[1] = dev; b[2] = feat; b[3] = (byte)((fn << 4) | sw);
            if (p != null) Array.Copy(p, 0, b, 4, Math.Min(p.Length, 16));
            if (Io(true, b, 20, 500) == null) return null;
            int deadline = Environment.TickCount + timeout;
            while (true)
            {
                int left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                var r = Io(false, null, 20, left);
                if (r == null) return null;
                if (r.Length < 20 || r[0] != 0x11 || r[1] != dev) continue;
                if (r[2] == 0xFF && r[3] == feat && r[4] == b[3]) return null; // HID++ 2.0 error
                if (r[2] == feat && r[3] == b[3])
                {
                    var res = new byte[16];
                    Array.Copy(r, 4, res, 0, 16);
                    return res;
                }
            }
        }

        // Returns the feature's index, 0 if the device doesn't support it, or -1 if the device never answered
        // (empty slot or asleep). Only trusts two matching answers, so a stray reply can't poison the cache;
        // a device that is just waking up often misses the first request, hence the retries.
        public int FeatureIndex(byte dev, ushort feature)
        {
            var p = new byte[] { (byte)(feature >> 8), (byte)feature };
            int last = -1, misses = 0;
            bool answered = false;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var r = Request(dev, 0, 0, p, 800);
                if (r == null) { if (++misses >= 2) return answered ? 0 : -1; continue; }
                answered = true;
                if (r[0] == 0) return 0;                                 // feature not supported
                if (r[0] == last) return r[0];
                last = r[0];
            }
            return 0;
        }
    }

    static class LogitechBatteries
    {
        // Battery features, in order of preference:
        //   0x1004 UNIFIED_BATTERY  - percentage (MX series, newer G series)
        //   0x1000 BATTERY_STATUS   - percentage (older devices)
        //   0x1001 BATTERY_VOLTAGE  - millivolts only (many G / Lightspeed devices, e.g. G915); % is estimated
        enum Source { Unified, Status, Voltage }
        class Info { public string Name; public Kind Kind; public Source Source; public byte Idx; }

        const byte Wired = 0xFF;    // device index of a device connected directly by USB (no receiver)
        static Dictionary<string, Info> cache = new Dictionary<string, Info>();
        static Dictionary<string, DateTime> wiredMiss = new Dictionary<string, DateTime>(); // interfaces where index 0xFF didn't answer

        // Li-ion discharge curve used to turn BATTERY_VOLTAGE millivolts into a percentage
        // (same reference points Solaar uses for Logitech devices), linearly interpolated.
        static readonly int[,] VoltCurve = {
            { 4186, 100 }, { 4067, 90 }, { 3989, 80 }, { 3922, 70 }, { 3859, 60 }, { 3811, 50 }, { 3778, 40 },
            { 3751, 30 }, { 3717, 20 }, { 3671, 10 }, { 3646, 5 }, { 3579, 2 }, { 3500, 0 } };

        internal static int VoltageToPercent(int mv)
        {
            if (mv >= VoltCurve[0, 0]) return 100;
            for (int i = 1; i < VoltCurve.GetLength(0); i++)
            {
                if (mv < VoltCurve[i, 0]) continue;
                int v0 = VoltCurve[i, 0], v1 = VoltCurve[i - 1, 0], p0 = VoltCurve[i, 1], p1 = VoltCurve[i - 1, 1];
                return p0 + (int)Math.Round((mv - v0) * (double)(p1 - p0) / (v1 - v0));
            }
            return 0;
        }

        static string DevName(byte dev) { return dev == Wired ? "wired" : "dev" + dev; }

        // answered = false means nothing replied at all (empty slot or device asleep).
        static Info Probe(HidPP hid, byte dev, Action<string> log, out bool answered)
        {
            answered = false;
            int uni = hid.FeatureIndex(dev, 0x1004);
            if (uni < 0) return null;                       // no reply: don't ask anything else
            answered = true;
            int status = uni == 0 ? hid.FeatureIndex(dev, 0x1000) : 0;
            int volt = uni == 0 && status <= 0 ? hid.FeatureIndex(dev, 0x1001) : 0;
            if (log != null) log(string.Format("LOGI {0} features: 1004(unified)={1} 1000(status)={2} 1001(voltage)={3}",
                DevName(dev), uni, Math.Max(status, 0), Math.Max(volt, 0)));

            var info = new Info { Kind = Kind.Other, Name = "Logitech" };
            if (uni > 0) { info.Source = Source.Unified; info.Idx = (byte)uni; }
            else if (status > 0) { info.Source = Source.Status; info.Idx = (byte)status; }
            else if (volt > 0) { info.Source = Source.Voltage; info.Idx = (byte)volt; }
            else return null;                               // device present but reports no battery

            int nameIdx = hid.FeatureIndex(dev, 0x0005);
            if (nameIdx > 0)
            {
                byte ni = (byte)nameIdx;
                var cnt = hid.Request(dev, ni, 0, null, 400);
                if (cnt != null)
                {
                    var sb = new StringBuilder();
                    while (sb.Length < cnt[0])
                    {
                        var part = hid.Request(dev, ni, 1, new byte[] { (byte)sb.Length }, 400);
                        if (part == null) break;
                        int take = Math.Min(16, cnt[0] - sb.Length);
                        sb.Append(Encoding.ASCII.GetString(part, 0, take));
                    }
                    if (sb.Length > 0) info.Name = sb.ToString().TrimEnd('\0');
                }
                var t = hid.Request(dev, ni, 2, null, 400);
                if (t != null)
                {
                    if (t[0] == 0 || t[0] == 2) info.Kind = Kind.Keyboard;
                    else if (t[0] >= 3 && t[0] <= 5) info.Kind = Kind.Mouse;
                    else if (t[0] == 8) info.Kind = Kind.Headset;
                }
            }
            return info;
        }

        static bool Read(HidPP hid, byte dev, Info info, Action<string> log, out int pct, out bool charging)
        {
            pct = -1; charging = false;
            for (int attempt = 0; attempt < 2; attempt++) // a just-woken device often misses the first request
            {
                if (info.Source == Source.Unified)
                {
                    var r = hid.Request(dev, info.Idx, 1, null, 500);
                    if (r == null || r[0] > 100 || r[2] > 7 || (r[1] & (r[1] - 1)) != 0 || r[1] > 8) continue;
                    pct = r[0];
                    if (pct == 0) // device only reports coarse levels
                        pct = (r[1] & 8) != 0 ? 100 : (r[1] & 4) != 0 ? 50 : (r[1] & 2) != 0 ? 20 : (r[1] & 1) != 0 ? 5 : -1;
                    charging = r[2] == 1 || r[2] == 2;
                }
                else if (info.Source == Source.Status)
                {
                    var r = hid.Request(dev, info.Idx, 0, null, 500);
                    if (r == null || r[0] > 100) continue;
                    pct = r[0];
                    charging = r[2] >= 1 && r[2] <= 2;
                }
                else
                {
                    // getBatteryInfo: [0..1] millivolts (big-endian), [2] flags; bit 7 = external power / charging
                    var r = hid.Request(dev, info.Idx, 0, null, 500);
                    if (r == null) continue;
                    int mv = (r[0] << 8) | r[1];
                    if (mv < 3000 || mv > 4500) continue;  // implausible for a Li-ion cell
                    pct = VoltageToPercent(mv);
                    charging = (r[2] & 0x80) != 0;
                    if (log != null) log(string.Format("LOGI {0} voltage={1} mV flags=0x{2:X2}", DevName(dev), mv, r[2]));
                }
                if (pct >= 0) return true;
            }
            return false;
        }

        public static List<DeviceBattery> Scan(Action<string> log)
        {
            var result = new List<DeviceBattery>();
            var hids = HidPP.OpenAll(log);
            try
            {
                foreach (var hid in hids)
                {
                    bool anyAnswer = false;
                    // Receiver slots 1-6; then index 0xFF for a device plugged in by cable, only if no slot answered.
                    // A wired-index miss is remembered for 10 minutes so idle receivers don't pay for it every scan.
                    var slots = new List<byte> { 1, 2, 3, 4, 5, 6, Wired };
                    foreach (byte dev in slots)
                    {
                        if (dev == Wired)
                        {
                            DateTime missAt;
                            if (anyAnswer || (wiredMiss.TryGetValue(hid.Path, out missAt) && DateTime.Now - missAt < TimeSpan.FromMinutes(10))) continue;
                        }
                        string key = "logi:" + hid.Path + "#" + dev;
                        Info info;
                        if (!cache.TryGetValue(key, out info) || info == null)
                        {
                            bool answered;
                            info = Probe(hid, dev, log, out answered);
                            if (answered) anyAnswer = true;
                            else if (dev == Wired) wiredMiss[hid.Path] = DateTime.Now;
                            if (info == null)
                            {
                                if (log != null) log(string.Format("LOGI {0} {1}", DevName(dev), answered ? "has no battery feature" : "no answer"));
                                continue;
                            }
                            if (info.Kind != Kind.Other) cache[key] = info; // incomplete probe (device asleep) -> retry next round
                        }
                        else anyAnswer = true;

                        int pct; bool charging;
                        Read(hid, dev, info, log, out pct, out charging);
                        if (log != null) log(string.Format("LOGI {0} {1,-24} battery={2}% charging={3} source={4}", DevName(dev), info.Name, pct, charging, info.Source));
                        if (pct < 0) continue;
                        result.Add(new DeviceBattery { Key = key, Name = info.Name, Kind = info.Kind, Percent = pct, Charging = charging, Updated = DateTime.Now });
                    }
                }
            }
            finally { foreach (var h in hids) h.Dispose(); }
            return result;
        }
    }
}
