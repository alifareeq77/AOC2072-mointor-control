using System;
using System.Collections.Generic;
using System.Management;
using System.Threading;

namespace MonitorControl
{
    class InputSource
    {
        public readonly string Name;
        public readonly int Code;

        public InputSource(string name, int code)
        {
            Name = name;
            Code = code;
        }
    }

    // One physical monitor, controlled over DDC/CI (VESA MCCS codes).
    class DdcMonitor
    {
        public const byte Brightness = 0x10;
        public const byte Contrast = 0x12;
        public const byte Input = 0x60;

        // Standard MCCS input codes. Monitors that lack a port just ignore that code.
        public static readonly InputSource[] Inputs =
        {
            new InputSource("HDMI 1", 0x11),
            new InputSource("HDMI 2", 0x12),
            new InputSource("DisplayPort", 0x0F),
            new InputSource("VGA", 0x01),
        };

        // PNP manufacturer IDs from the EDID, for a readable brand name.
        static readonly Dictionary<string, string> Brands = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "AOC", "AOC" }, { "DEL", "Dell" }, { "GSM", "LG" }, { "SAM", "Samsung" }, { "ACR", "Acer" },
            { "AUS", "ASUS" }, { "BNQ", "BenQ" }, { "HWP", "HP" }, { "HPN", "HP" }, { "LEN", "Lenovo" },
            { "MSI", "MSI" }, { "PHL", "Philips" }, { "VSC", "ViewSonic" }, { "GBT", "Gigabyte" }, { "SNY", "Sony" },
        };

        public IntPtr Handle;
        public string Name;
        // Identifies the same monitor again after Windows re-detects it.
        public string Key;
        // Whether it has ever answered over DDC/CI.
        public bool Responds;
        bool internalPanel;
        bool released;

        // A laptop's own screen, which has no DDC/CI.
        public bool BuiltIn { get { return internalPanel && !Responds; } }

        // The higher, the more likely it can be controlled.
        public int Score { get { return (Responds ? 2 : 0) + (internalPanel ? 0 : 1); } }

        // Background polling and slider writes must not talk to the monitor at the same time.
        readonly object sync = new object();

        public override string ToString() { return Name; }

        public static string InputName(int code)
        {
            foreach (var i in Inputs) if (i.Code == code) return i.Name;
            return "Input 0x" + code.ToString("X2");
        }

        public bool TryGet(byte code, out int current, out int max)
        {
            lock (sync)
            {
                uint cur, mx;
                // DDC/CI is flaky on some monitors; retry a couple of times.
                for (int i = 0; i < 3; i++)
                {
                    if (released) break;
                    if (Native.GetVCPFeatureAndVCPFeatureReply(Handle, code, IntPtr.Zero, out cur, out mx))
                    {
                        current = (int)cur;
                        max = (int)mx;
                        return true;
                    }
                    Thread.Sleep(40);
                }
                current = 0;
                max = 100;
                return false;
            }
        }

        public bool Set(byte code, int value)
        {
            lock (sync)
            {
                for (int i = 0; i < 3 && !released; i++)
                {
                    if (Native.SetVCPFeature(Handle, code, (uint)value)) return true;
                    Thread.Sleep(40);
                }
                return false;
            }
        }

        public void Release()
        {
            lock (sync)
            {
                if (released) return;
                released = true;
                Native.DestroyPhysicalMonitor(Handle);
            }
        }

        // Takes over a newly opened handle for the same monitor.
        void Adopt(DdcMonitor fresh)
        {
            lock (sync)
            {
                if (!released) Native.DestroyPhysicalMonitor(Handle);
                Handle = fresh.Handle;
                Name = fresh.Name;
                internalPanel = fresh.internalPanel;
                Responds |= fresh.Responds;
                released = false;
            }
        }

        // Handles stop working when a monitor is disconnected or re-detected, which switching inputs
        // can cause. Opens new ones, keeping the existing object for each monitor that is still there.
        public static List<DdcMonitor> Refresh(List<DdcMonitor> known)
        {
            var result = new List<DdcMonitor>();
            foreach (var fresh in Enumerate())
            {
                var same = known.Find(m => m.Key == fresh.Key && !result.Contains(m));
                if (same != null) same.Adopt(fresh);
                result.Add(same ?? fresh);
            }
            foreach (var m in known) if (!result.Contains(m)) m.Release();
            return result;
        }

        public static List<DdcMonitor> Enumerate()
        {
            var names = FriendlyNames();
            var panels = InternalPanels();
            var list = new List<DdcMonitor>();
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, hdc, rect, data) =>
            {
                uint count;
                if (!Native.GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out count) || count == 0) return true;
                var physical = new Native.PHYSICAL_MONITOR[count];
                if (!Native.GetPhysicalMonitorsFromHMONITOR(hMon, count, physical)) return true;

                // More than one when the desktop is duplicated, e.g. on a laptop screen and a monitor.
                var ids = MonitorIds(hMon);
                var group = new List<DdcMonitor>();
                for (int i = 0; i < physical.Length; i++)
                {
                    string id = i < ids.Count ? ids[i] : null, friendly = null;
                    // "MONITOR\AOC2702\{...}\0001" -> "AOC2702"
                    var parts = (id ?? "").Split('\\');
                    string code = parts.Length > 1 ? parts[1] : "";
                    names.TryGetValue(code, out friendly);
                    bool panel = panels.Contains(code);
                    if (friendly == null && panel) friendly = "Built-in display";
                    string description = physical[i].Description;
                    var m = new DdcMonitor
                    {
                        Handle = physical[i].Handle,
                        Name = friendly ?? (string.IsNullOrEmpty(description) ? "Display" : description),
                        Key = id,
                        internalPanel = panel,
                    };
                    int current, max;
                    m.Responds = m.TryGet(Brightness, out current, out max);
                    group.Add(m);
                }

                // Windows doesn't promise the same order for handles and names. A laptop screen never
                // answers, so if "it" did and the monitor didn't, their names are the wrong way round.
                var wrongPanel = group.Find(m => m.Responds && m.internalPanel);
                var wrongMonitor = group.Find(m => !m.Responds && !m.internalPanel);
                if (wrongPanel != null && wrongMonitor != null) SwapIdentity(wrongPanel, wrongMonitor);
                list.AddRange(group);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        static void SwapIdentity(DdcMonitor a, DdcMonitor b)
        {
            string name = a.Name, key = a.Key;
            bool panel = a.internalPanel;
            a.Name = b.Name;
            a.Key = b.Key;
            a.internalPanel = b.internalPanel;
            b.Name = name;
            b.Key = key;
            b.internalPanel = panel;
        }

        // The device IDs of the active monitors that show this part of the desktop.
        static List<string> MonitorIds(IntPtr hMon)
        {
            var ids = new List<string>();
            var info = new Native.MONITORINFOEX();
            info.Size = System.Runtime.InteropServices.Marshal.SizeOf(info);
            if (!Native.GetMonitorInfo(hMon, ref info)) return ids;
            for (uint i = 0; ; i++)
            {
                var dd = new Native.DISPLAY_DEVICE();
                dd.Size = System.Runtime.InteropServices.Marshal.SizeOf(dd);
                if (!Native.EnumDisplayDevices(info.Device, i, ref dd, 0)) return ids;
                const int Active = 1;
                if ((dd.StateFlags & Active) != 0) ids.Add(dd.DeviceID);
            }
        }

        // Monitor codes of screens built into the PC.
        static HashSet<string> InternalPanels()
        {
            var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorConnectionParams"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        var parts = ((string)mo["InstanceName"]).Split('\\');
                        // D3DKMDT_VIDEO_OUTPUT_TECHNOLOGY: LVDS, embedded DisplayPort, embedded UDI, internal.
                        uint type = Convert.ToUInt32(mo["VideoOutputTechnology"]);
                        if (parts.Length > 1 && (type == 6 || type == 11 || type == 13 || type == 0x80000000)) codes.Add(parts[1]);
                    }
                }
            }
            catch (ManagementException) { }
            return codes;
        }

        // The EDID model name ("AOC 27G2G3") from WMI, keyed by the monitor code.
        static Dictionary<string, string> FriendlyNames()
        {
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorID"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        var parts = ((string)mo["InstanceName"]).Split('\\');
                        if (parts.Length < 2) continue;
                        string maker = Decode(mo["ManufacturerName"] as ushort[]);
                        string model = Decode(mo["UserFriendlyName"] as ushort[]);
                        if (model.Length == 0) continue;
                        string brand;
                        if (!Brands.TryGetValue(maker, out brand)) brand = maker;
                        names[parts[1]] = brand.Length == 0 || model.StartsWith(brand, StringComparison.OrdinalIgnoreCase)
                            ? model
                            : brand + " " + model;
                    }
                }
            }
            catch (ManagementException) { }
            return names;
        }

        static string Decode(ushort[] chars)
        {
            if (chars == null) return "";
            var sb = new System.Text.StringBuilder();
            foreach (var c in chars)
            {
                if (c == 0) break;
                sb.Append((char)c);
            }
            return sb.ToString().Trim();
        }
    }
}
