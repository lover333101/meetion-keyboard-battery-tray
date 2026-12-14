using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Meetion & MX Battery Tray")]
[assembly: AssemblyDescription("Live Windows tray battery indicator for Meetion MT-MK12 (2.4GHz HID) and Logitech MX Master 4 (Bluetooth LE)")]
[assembly: AssemblyProduct("Meetion & MX Battery Tray")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace KeyboardBatteryTray
{
    internal enum KeyboardConnectionState
    {
        Online,
        Sleeping,
        WiredCharging,
        DongleDisconnected
    }

    internal enum MouseConnectionState
    {
        Connected,
        Disconnected,
        NotFound
    }

    internal enum TrayIconMode
    {
        AutoLowest = 0,
        KeyboardOnly = 1,
        MouseOnly = 2
    }

    internal struct BatteryReading
    {
        public KeyboardConnectionState State;
        public int Percentage; // 0..100, or -1 if unknown
        public DateTime Timestamp;
    }

    internal struct MouseReading
    {
        public MouseConnectionState State;
        public string Name;
        public int Percentage; // 0..100, or -1 if unknown
        public DateTime Timestamp;
    }

    internal static class NativeHid
    {
        private const ushort VID_MEETION = 0x3151;
        private const ushort PID_WIRELESS = 0x4011;
        private const ushort PID_WIRED = 0x4015;
        private const ushort USAGE_PAGE_VENDOR = 0xFFFF;
        private const ushort USAGE_CONTROL = 0x0002;

        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDD_ATTRIBUTES
        {
            public uint Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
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

        [DllImport("hid.dll", SetLastError = true)]
        private static extern void HidD_GetHidGuid(out Guid hidGuid);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetAttributes(IntPtr hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_SetFeature(IntPtr hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetFeature(IntPtr hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static BatteryReading ReadBattery()
        {
            string wirelessPath = null;
            bool wiredPresent = false;

            Guid hidGuid;
            HidD_GetHidGuid(out hidGuid);
            IntPtr devInfo = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (devInfo == INVALID_HANDLE_VALUE)
            {
                return new BatteryReading { State = KeyboardConnectionState.DongleDisconnected, Percentage = -1, Timestamp = DateTime.Now };
            }

            try
            {
                SP_DEVICE_INTERFACE_DATA ifData = new SP_DEVICE_INTERFACE_DATA();
                ifData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));

                uint idx = 0;
                while (SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, idx, ref ifData))
                {
                    idx++;
                    uint reqSize;
                    SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, IntPtr.Zero, 0, out reqSize, IntPtr.Zero);
                    if (reqSize == 0) continue;

                    IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                    try
                    {
                        Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, detailBuf, reqSize, out reqSize, IntPtr.Zero))
                            continue;

                        string path = Marshal.PtrToStringUni(new IntPtr(detailBuf.ToInt64() + 4));
                        if (string.IsNullOrEmpty(path) || path.IndexOf("vid_3151", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        IntPtr hProbe = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                        if (hProbe == INVALID_HANDLE_VALUE) continue;

                        try
                        {
                            HIDD_ATTRIBUTES attr = new HIDD_ATTRIBUTES();
                            attr.Size = (uint)Marshal.SizeOf(typeof(HIDD_ATTRIBUTES));
                            if (!HidD_GetAttributes(hProbe, ref attr) || attr.VendorID != VID_MEETION)
                                continue;

                            if (attr.ProductID == PID_WIRED)
                            {
                                wiredPresent = true;
                            }
                            else if (attr.ProductID == PID_WIRELESS)
                            {
                                IntPtr ppd;
                                if (HidD_GetPreparsedData(hProbe, out ppd))
                                {
                                    try
                                    {
                                        HIDP_CAPS caps;
                                        if (HidP_GetCaps(ppd, out caps) >= 0 &&
                                            caps.UsagePage == USAGE_PAGE_VENDOR &&
                                            caps.Usage == USAGE_CONTROL &&
                                            caps.FeatureReportByteLength == 65)
                                        {
                                            wirelessPath = path;
                                        }
                                    }
                                    finally
                                    {
                                        HidD_FreePreparsedData(ppd);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            CloseHandle(hProbe);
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

            if (wirelessPath != null)
            {
                BatteryReading? wirelessReading = QueryWirelessDongle(wirelessPath);
                if (wirelessReading.HasValue)
                {
                    if (wirelessReading.Value.State == KeyboardConnectionState.Online)
                        return wirelessReading.Value;

                    if (wiredPresent)
                    {
                        return new BatteryReading
                        {
                            State = KeyboardConnectionState.WiredCharging,
                            Percentage = wirelessReading.Value.Percentage,
                            Timestamp = DateTime.Now
                        };
                    }
                    return wirelessReading.Value;
                }
            }

            if (wiredPresent)
            {
                return new BatteryReading
                {
                    State = KeyboardConnectionState.WiredCharging,
                    Percentage = -1,
                    Timestamp = DateTime.Now
                };
            }

            return new BatteryReading
            {
                State = KeyboardConnectionState.DongleDisconnected,
                Percentage = -1,
                Timestamp = DateTime.Now
            };
        }

        private static BatteryReading? QueryWirelessDongle(string path)
        {
            IntPtr h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == INVALID_HANDLE_VALUE) return null;

            try
            {
                // RongYuan 2.4GHz dongle status command: 0xF7 with Bit7 checksum (0xFF - 0xF7 = 0x08) at byte 8
                byte[] sendBuf = new byte[65];
                sendBuf[0] = 0x00;
                sendBuf[1] = 0xF7;
                sendBuf[8] = 0x08;

                if (!HidD_SetFeature(h, sendBuf, 65))
                    return null;

                Thread.Sleep(45);

                byte[] recvBuf = new byte[65];
                recvBuf[0] = 0x00;
                if (!HidD_GetFeature(h, recvBuf, 65))
                    return null;

                // Response payload (offset +1 for Report ID at index 0):
                // [1] = indicator flags
                // [2] = keyboard battery percentage (0..100)
                // [3] = mouse battery percentage
                // [4] = keyboard online flag (0 = online, non-zero = offline/sleeping)
                int pct = recvBuf[2];
                bool online = (recvBuf[4] == 0) && (pct > 0 && pct <= 100);

                if (online)
                {
                    return new BatteryReading
                    {
                        State = KeyboardConnectionState.Online,
                        Percentage = pct,
                        Timestamp = DateTime.Now
                    };
                }

                return new BatteryReading
                {
                    State = KeyboardConnectionState.Sleeping,
                    Percentage = (pct > 0 && pct <= 100) ? pct : -1,
                    Timestamp = DateTime.Now
                };
            }
            finally
            {
                CloseHandle(h);
            }
        }
    }

    internal static class NativeBluetoothMouse
    {
        private const uint DIGCF_PRESENT = 0x00000002;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        private static readonly Guid GUID_DEVCLASS_BLUETOOTH = new Guid("E0CBF06C-CD8B-4647-BB8A-263B43F0F974");

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new DEVPROPKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        private static readonly DEVPROPKEY DEVPKEY_Bluetooth_Battery = new DEVPROPKEY
        {
            fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"),
            pid = 2
        };

        private static readonly DEVPROPKEY DEVPKEY_Device_Connected = new DEVPROPKEY
        {
            fmtid = new Guid("83DA6326-97A6-4088-9453-A1923F573B29"),
            pid = 15
        };

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceProperty(
            IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData,
            ref DEVPROPKEY propertyKey,
            out uint propertyType,
            byte[] propertyBuffer,
            uint propertyBufferSize,
            out uint requiredSize,
            uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        public static MouseReading ReadMxMouse()
        {
            Guid btClass = GUID_DEVCLASS_BLUETOOTH;
            IntPtr devInfo = SetupDiGetClassDevs(ref btClass, null, IntPtr.Zero, DIGCF_PRESENT);
            if (devInfo == INVALID_HANDLE_VALUE)
            {
                return new MouseReading { State = MouseConnectionState.NotFound, Name = "MX Master 4", Percentage = -1, Timestamp = DateTime.Now };
            }

            try
            {
                SP_DEVINFO_DATA devData = new SP_DEVINFO_DATA();
                devData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));

                MouseReading? fallback = null;
                uint idx = 0;
                while (SetupDiEnumDeviceInfo(devInfo, idx, ref devData))
                {
                    idx++;
                    string friendlyName = GetStringProperty(devInfo, ref devData, DEVPKEY_Device_FriendlyName);
                    if (string.IsNullOrEmpty(friendlyName)) continue;

                    bool isMx = friendlyName.IndexOf("MX Master", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                friendlyName.IndexOf("MX Anywhere", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                friendlyName.IndexOf("MX Vertical", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                friendlyName.IndexOf("MX Ergo", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (!isMx) continue;

                    byte? battery = GetByteProperty(devInfo, ref devData, DEVPKEY_Bluetooth_Battery);
                    bool? connected = GetBoolProperty(devInfo, ref devData, DEVPKEY_Device_Connected);

                    int pct = (battery.HasValue && battery.Value <= 100) ? battery.Value : -1;
                    bool isOnline = connected.HasValue ? connected.Value : (pct >= 0);

                    MouseReading candidate = new MouseReading
                    {
                        Name = friendlyName.Trim(),
                        Percentage = pct,
                        State = isOnline ? MouseConnectionState.Connected : MouseConnectionState.Disconnected,
                        Timestamp = DateTime.Now
                    };

                    if (isOnline && pct >= 0)
                        return candidate;

                    if (!fallback.HasValue || (pct >= 0 && fallback.Value.Percentage < 0))
                        fallback = candidate;
                }

                if (fallback.HasValue)
                    return fallback.Value;
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfo);
            }

            return new MouseReading
            {
                State = MouseConnectionState.NotFound,
                Name = "MX Master 4",
                Percentage = -1,
                Timestamp = DateTime.Now
            };
        }

        private static string GetStringProperty(IntPtr devInfo, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
        {
            uint propType, reqSize;
            SetupDiGetDeviceProperty(devInfo, ref devData, ref key, out propType, null, 0, out reqSize, 0);
            if (reqSize == 0 || reqSize > 2048) return null;

            byte[] buf = new byte[reqSize];
            if (!SetupDiGetDeviceProperty(devInfo, ref devData, ref key, out propType, buf, reqSize, out reqSize, 0))
                return null;

            return System.Text.Encoding.Unicode.GetString(buf).TrimEnd('\0');
        }

        private static byte? GetByteProperty(IntPtr devInfo, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
        {
            uint propType, reqSize;
            byte[] buf = new byte[4];
            if (!SetupDiGetDeviceProperty(devInfo, ref devData, ref key, out propType, buf, (uint)buf.Length, out reqSize, 0))
                return null;

            if (reqSize >= 1) return buf[0];
            return null;
        }

        private static bool? GetBoolProperty(IntPtr devInfo, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
        {
            uint propType, reqSize;
            byte[] buf = new byte[4];
            if (!SetupDiGetDeviceProperty(devInfo, ref devData, ref key, out propType, buf, (uint)buf.Length, out reqSize, 0))
                return null;

            if (reqSize >= 1) return buf[0] != 0;
            return null;
        }
    }

    internal static class TrayIconRenderer
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        private const int SM_CXSMICON = 49;

        public static bool IsLightTaskbar()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("SystemUsesLightTheme");
                        if (val is int) return ((int)val) == 1;
                    }
                }
            }
            catch { }
            return false;
        }

        public static Color GetLevelAccent(int pct, bool online, bool wiredCharging, bool lightTaskbar)
        {
            if (wiredCharging) return Color.FromArgb(56, 189, 248);
            if (!online || pct < 0 || pct > 100)
                return lightTaskbar ? Color.FromArgb(130, 130, 136) : Color.FromArgb(135, 135, 142);
            if (pct <= 20) return Color.FromArgb(248, 113, 113);
            if (pct <= 45) return Color.FromArgb(251, 191, 36);
            return Color.FromArgb(52, 211, 153);
        }

        public static Icon CreateDualBatteryIcon(
            int kbPct, KeyboardConnectionState kbState,
            int mxPct, MouseConnectionState mxState,
            TrayIconMode mode,
            out IntPtr rawHandle)
        {
            int size = GetSystemMetrics(SM_CXSMICON);
            if (size < 16) size = 16;
            if (size > 64) size = 32;

            using (Bitmap bmp = RenderDualBitmap(size, kbPct, kbState, mxPct, mxState, mode, IsLightTaskbar()))
            {
                rawHandle = bmp.GetHicon();
                return Icon.FromHandle(rawHandle);
            }
        }

        public static Bitmap RenderDualBitmap(
            int size,
            int kbPct, KeyboardConnectionState kbState,
            int mxPct, MouseConnectionState mxState,
            TrayIconMode mode,
            bool lightTaskbar)
        {
            Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                bool kbHasNum = kbPct >= 0 && kbPct <= 100 && kbState != KeyboardConnectionState.DongleDisconnected;
                bool kbOnline = kbState == KeyboardConnectionState.Online;
                bool kbWired = kbState == KeyboardConnectionState.WiredCharging;

                bool mxHasNum = mxPct >= 0 && mxPct <= 100 && mxState != MouseConnectionState.NotFound;
                bool mxOnline = mxState == MouseConnectionState.Connected;

                // Determine the headline number & its visual state
                int displayPct = -1;
                bool displayDimmed = false;
                bool displayWiredOnly = false;

                if (mode == TrayIconMode.KeyboardOnly)
                {
                    displayPct = kbHasNum ? kbPct : -1;
                    displayDimmed = !kbOnline && !kbWired;
                    displayWiredOnly = kbWired && !kbHasNum;
                }
                else if (mode == TrayIconMode.MouseOnly)
                {
                    displayPct = mxHasNum ? mxPct : -1;
                    displayDimmed = !mxOnline;
                }
                else // AutoLowest
                {
                    if (kbOnline && kbHasNum && mxOnline && mxHasNum)
                    {
                        displayPct = Math.Min(kbPct, mxPct);
                        displayDimmed = false;
                    }
                    else if (kbOnline && kbHasNum)
                    {
                        displayPct = kbPct;
                        displayDimmed = false;
                    }
                    else if (mxOnline && mxHasNum)
                    {
                        displayPct = mxPct;
                        displayDimmed = false;
                    }
                    else if (kbWired && !kbHasNum)
                    {
                        displayWiredOnly = true;
                    }
                    else if (kbHasNum && mxHasNum)
                    {
                        displayPct = Math.Min(kbPct, mxPct);
                        displayDimmed = true;
                    }
                    else if (kbHasNum)
                    {
                        displayPct = kbPct;
                        displayDimmed = true;
                    }
                    else if (mxHasNum)
                    {
                        displayPct = mxPct;
                        displayDimmed = true;
                    }
                    else
                    {
                        displayDimmed = true;
                    }
                }

                string text;
                if (displayWiredOnly) text = "USB";
                else if (displayPct >= 0) text = displayPct.ToString();
                else text = "--";

                Color textColor;
                if (displayDimmed)
                {
                    textColor = lightTaskbar ? Color.FromArgb(115, 115, 120) : Color.FromArgb(165, 165, 170);
                }
                else if (displayPct >= 0 && displayPct <= 20)
                {
                    textColor = Color.FromArgb(252, 165, 165);
                }
                else
                {
                    textColor = lightTaskbar ? Color.FromArgb(24, 24, 27) : Color.FromArgb(250, 250, 250);
                }

                bool showDualBars = (mode == TrayIconMode.AutoLowest) && (mxState != MouseConnectionState.NotFound);

                float fontSize;
                string fontName;
                if (text.Length >= 3)
                {
                    fontName = HasFont("Bahnschrift Condensed") ? "Bahnschrift Condensed" : "Arial Narrow";
                    fontSize = showDualBars ? (size * 0.50f) : (size * 0.56f);
                }
                else
                {
                    fontName = HasFont("Bahnschrift SemiCondensed") ? "Bahnschrift SemiCondensed" : "Segoe UI";
                    fontSize = showDualBars ? (size * 0.52f) : (size * 0.57f);
                }

                using (Font font = new Font(fontName, fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (SolidBrush textBrush = new SolidBrush(textColor))
                using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap | StringFormatFlags.NoClip))
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    float textH = showDualBars ? (size * 0.62f) : (size * 0.74f);
                    RectangleF textRect = new RectangleF(-1f, -0.5f, size + 2f, textH);
                    g.DrawString(text, font, textBrush, textRect, sf);
                }

                float barMarginX = Math.Max(1f, size * 0.08f);
                float barWidth = size - (barMarginX * 2f);
                Color railColor = lightTaskbar
                    ? Color.FromArgb(55, 0, 0, 0)
                    : Color.FromArgb(65, 255, 255, 255);

                if (showDualBars)
                {
                    // Two ultra-crisp stacked pill bars: Top = Keyboard (MT-MK12), Bottom = Mouse (MX Master 4)
                    float barH = Math.Max(2.2f, (float)Math.Round(size * 0.125f));
                    float gap = Math.Max(1.5f, (float)Math.Round(size * 0.08f));
                    float bottomY = size - barH - Math.Max(0.5f, size * 0.03f);
                    float topY = bottomY - gap - barH;

                    Color kbAccent = GetLevelAccent(kbPct, kbOnline, kbWired, lightTaskbar);
                    float kbRatio = kbWired ? (kbHasNum ? Math.Max(0.15f, kbPct / 100f) : 1f) : (kbHasNum ? Math.Max(0.12f, kbPct / 100f) : 0f);
                    DrawBar(g, barMarginX, topY, barWidth, barH, railColor, kbAccent, kbRatio);

                    Color mxAccent = GetLevelAccent(mxPct, mxOnline, false, lightTaskbar);
                    float mxRatio = mxHasNum ? Math.Max(0.12f, mxPct / 100f) : 0f;
                    DrawBar(g, barMarginX, bottomY, barWidth, barH, railColor, mxAccent, mxRatio);
                }
                else
                {
                    float barH = Math.Max(3f, (float)Math.Round(size * 0.16f));
                    float barY = size - barH - Math.Max(1f, size * 0.06f);
                    bool useMouse = (mode == TrayIconMode.MouseOnly);
                    Color accent = useMouse
                        ? GetLevelAccent(mxPct, mxOnline, false, lightTaskbar)
                        : GetLevelAccent(kbPct, kbOnline, kbWired, lightTaskbar);
                    float ratio = useMouse
                        ? (mxHasNum ? Math.Max(0.12f, mxPct / 100f) : 0f)
                        : (kbWired ? (kbHasNum ? Math.Max(0.15f, kbPct / 100f) : 1f) : (kbHasNum ? Math.Max(0.12f, kbPct / 100f) : 0f));
                    DrawBar(g, barMarginX, barY, barWidth, barH, railColor, accent, ratio);
                }
            }
            return bmp;
        }

        private static void DrawBar(Graphics g, float x, float y, float w, float h, Color railColor, Color fillColor, float ratio)
        {
            float r = h / 2f;
            using (GraphicsPath railPath = RoundedRect(x, y, w, h, r))
            using (SolidBrush railBrush = new SolidBrush(railColor))
            {
                g.FillPath(railBrush, railPath);
            }

            if (ratio > 0f)
            {
                float fillW = Math.Max(h, Math.Min(w, w * ratio));
                using (GraphicsPath fillPath = RoundedRect(x, y, fillW, h, r))
                using (SolidBrush fillBrush = new SolidBrush(fillColor))
                {
                    g.FillPath(fillBrush, fillPath);
                }
            }
        }

        public static void ReleaseIcon(Icon icon, IntPtr rawHandle)
        {
            if (icon != null) icon.Dispose();
            if (rawHandle != IntPtr.Zero) DestroyIcon(rawHandle);
        }

        private static bool HasFont(string familyName)
        {
            try
            {
                using (FontFamily ff = new FontFamily(familyName))
                {
                    return ff != null;
                }
            }
            catch
            {
                return false;
            }
        }

        private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
        {
            GraphicsPath path = new GraphicsPath();
            float d = Math.Min(r * 2f, Math.Min(w, h));
            if (d <= 0.5f)
            {
                path.AddRectangle(new RectangleF(x, y, w, h));
                return path;
            }
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class BatteryFlyoutForm : Form
    {
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly Action _onRefresh;
        private readonly Button _refreshBtn;
        private readonly float _scale;

        private int _kbPercent = -1;
        private KeyboardConnectionState _kbState = KeyboardConnectionState.DongleDisconnected;
        private string _mxName = "MX Master 4";
        private int _mxPercent = -1;
        private MouseConnectionState _mxState = MouseConnectionState.NotFound;
        private DateTime _updatedAt = DateTime.Now;

        private int S(float v) { return (int)Math.Round(v * _scale); }

        public BatteryFlyoutForm(Action onRefresh, float overrideScale = 0f)
        {
            _onRefresh = onRefresh;
            if (overrideScale > 0f)
            {
                _scale = overrideScale;
            }
            else
            {
                using (Graphics g = CreateGraphics())
                {
                    _scale = g.DpiX / 96f;
                }
            }
            if (_scale < 1f) _scale = 1f;

            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(S(286), S(198));

            bool light = TrayIconRenderer.IsLightTaskbar();
            BackColor = light ? Color.FromArgb(248, 248, 250) : Color.FromArgb(30, 30, 34);
            Color fgMain = light ? Color.FromArgb(24, 24, 27) : Color.FromArgb(245, 245, 247);
            Color btnBg = light ? Color.FromArgb(234, 234, 240) : Color.FromArgb(46, 46, 52);

            _refreshBtn = new Button
            {
                Text = "تحديث",
                FlatStyle = FlatStyle.Flat,
                BackColor = btnBg,
                ForeColor = fgMain,
                Font = new Font("Segoe UI", 8.2f, FontStyle.Regular),
                Size = new Size(S(56), S(24)),
                Location = new Point(S(16), S(162)),
                Cursor = Cursors.Hand,
                TabStop = false
            };
            _refreshBtn.FlatAppearance.BorderSize = 0;
            _refreshBtn.FlatAppearance.MouseOverBackColor = light ? Color.FromArgb(222, 222, 230) : Color.FromArgb(62, 62, 70);
            _refreshBtn.Click += (s, e) => _onRefresh();
            Controls.Add(_refreshBtn);

            Deactivate += (s, e) => Hide();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int pref = DWMWCP_ROUND;
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
                int dark = TrayIconRenderer.IsLightTaskbar() ? 0 : 1;
                DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            }
            catch { }
        }

        public void UpdateData(
            int kbPercent, KeyboardConnectionState kbState,
            string mxName, int mxPercent, MouseConnectionState mxState,
            DateTime updatedAt)
        {
            _kbPercent = kbPercent;
            _kbState = kbState;
            _mxName = string.IsNullOrEmpty(mxName) ? "MX Master 4" : mxName;
            _mxPercent = mxPercent;
            _mxState = mxState;
            _updatedAt = updatedAt;
            Invalidate();
        }

        public void RenderToGraphics(Graphics g, bool light)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color bg = light ? Color.FromArgb(248, 248, 250) : Color.FromArgb(30, 30, 34);
            Color fgMain = light ? Color.FromArgb(24, 24, 27) : Color.FromArgb(245, 245, 247);
            Color fgMuted = light ? Color.FromArgb(100, 100, 108) : Color.FromArgb(158, 158, 168);
            Color railBg = light ? Color.FromArgb(224, 224, 230) : Color.FromArgb(54, 54, 60);
            Color divider = light ? Color.FromArgb(228, 228, 234) : Color.FromArgb(48, 48, 54);
            Color border = light ? Color.FromArgb(215, 215, 222) : Color.FromArgb(60, 60, 66);

            g.Clear(bg);
            using (Pen bp = new Pen(border, 1f))
            {
                g.DrawRectangle(bp, 0, 0, Width - 1, Height - 1);
            }

            // Device 1: Meetion MT-MK12
            bool kbHasPct = _kbPercent >= 0 && _kbPercent <= 100 && _kbState != KeyboardConnectionState.DongleDisconnected;
            string kbPctText = kbHasPct ? (_kbPercent + "%") : (_kbState == KeyboardConnectionState.WiredCharging ? "سلكي" : "--");
            string kbStatus;
            switch (_kbState)
            {
                case KeyboardConnectionState.Online: kbStatus = "متصل • 2.4GHz"; break;
                case KeyboardConnectionState.Sleeping: kbStatus = "وضع السكون — آخر قراءة"; break;
                case KeyboardConnectionState.WiredCharging: kbStatus = "موصول بالسلك (شحن)"; break;
                default: kbStatus = "الدونغل غير موصول"; break;
            }
            Color kbFill = TrayIconRenderer.GetLevelAccent(
                _kbPercent,
                _kbState == KeyboardConnectionState.Online,
                _kbState == KeyboardConnectionState.WiredCharging,
                light);
            float kbRatio = kbHasPct ? (_kbPercent / 100f) : (_kbState == KeyboardConnectionState.WiredCharging ? 1f : 0f);

            DrawDeviceRow(g, S(14), "كيبورد Meetion MT-MK12", kbStatus, kbPctText, kbFill, kbRatio, fgMain, fgMuted, railBg);

            // Subtle divider
            using (Pen dp = new Pen(divider, 1f))
            {
                g.DrawLine(dp, S(16), S(82), Width - S(16), S(82));
            }

            // Device 2: MX Master 4
            bool mxHasPct = _mxPercent >= 0 && _mxPercent <= 100 && _mxState != MouseConnectionState.NotFound;
            string mxPctText = mxHasPct ? (_mxPercent + "%") : "--";
            string mxStatus;
            switch (_mxState)
            {
                case MouseConnectionState.Connected: mxStatus = "متصل • Bluetooth"; break;
                case MouseConnectionState.Disconnected: mxStatus = "غير متصل — آخر قراءة"; break;
                default: mxStatus = "غير مقترن / غير متصل"; break;
            }
            Color mxFill = TrayIconRenderer.GetLevelAccent(
                _mxPercent,
                _mxState == MouseConnectionState.Connected,
                false,
                light);
            float mxRatio = mxHasPct ? (_mxPercent / 100f) : 0f;

            DrawDeviceRow(g, S(92), "ماوس " + _mxName, mxStatus, mxPctText, mxFill, mxRatio, fgMain, fgMuted, railBg);

            // Footer timestamp (right-aligned)
            using (StringFormat rtlRight = new StringFormat(StringFormatFlags.DirectionRightToLeft))
            using (Font fFoot = new Font("Segoe UI", 8f, FontStyle.Regular))
            using (SolidBrush bMuted = new SolidBrush(fgMuted))
            {
                rtlRight.Alignment = StringAlignment.Near;
                rtlRight.LineAlignment = StringAlignment.Center;
                g.DrawString("آخر تحديث  •  " + _updatedAt.ToString("h:mm tt"), fFoot, bMuted,
                    new RectangleF(S(80), S(162), Width - S(96), S(24)), rtlRight);
            }
        }

        private void DrawDeviceRow(
            Graphics g, int topY, string title, string subtitle, string pctText,
            Color fillColor, float ratio, Color fgMain, Color fgMuted, Color railBg)
        {
            using (StringFormat rtlRight = new StringFormat(StringFormatFlags.DirectionRightToLeft))
            using (StringFormat ltrLeft = new StringFormat(StringFormatFlags.NoWrap))
            using (Font fTitle = new Font("Segoe UI Semibold", 9.3f, FontStyle.Bold))
            using (Font fSub = new Font("Segoe UI", 8f, FontStyle.Regular))
            using (Font fPct = new Font("Segoe UI Semibold", 14.5f, FontStyle.Bold))
            using (SolidBrush bMain = new SolidBrush(fgMain))
            using (SolidBrush bMuted = new SolidBrush(fgMuted))
            {
                rtlRight.Alignment = StringAlignment.Near;
                rtlRight.LineAlignment = StringAlignment.Near;
                ltrLeft.Alignment = StringAlignment.Near;
                ltrLeft.LineAlignment = StringAlignment.Center;

                // Right side: device title + connection subtitle
                g.DrawString(title, fTitle, bMain, new RectangleF(S(94), topY, Width - S(110), S(20)), rtlRight);
                g.DrawString(subtitle, fSub, bMuted, new RectangleF(S(94), topY + S(20), Width - S(110), S(18)), rtlRight);

                // Left side: crisp percentage (fits 100% cleanly without wrapping)
                g.DrawString(pctText, fPct, bMain, new RectangleF(S(16), topY + S(2), S(78), S(34)), ltrLeft);
            }

            // Rounded progress bar
            float barX = S(16);
            float barY = topY + S(44);
            float barW = Width - S(32);
            float barH = S(6);
            float r = barH / 2f;

            using (GraphicsPath railPath = MakeRoundedRect(barX, barY, barW, barH, r))
            using (SolidBrush railBrush = new SolidBrush(railBg))
            {
                g.FillPath(railBrush, railPath);
            }

            if (ratio > 0f)
            {
                float fw = Math.Max(barH, Math.Min(barW, barW * ratio));
                using (GraphicsPath fillPath = MakeRoundedRect(barX, barY, fw, barH, r))
                using (SolidBrush fillBrush = new SolidBrush(fillColor))
                {
                    g.FillPath(fillBrush, fillPath);
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            RenderToGraphics(e.Graphics, TrayIconRenderer.IsLightTaskbar());
        }

        private static GraphicsPath MakeRoundedRect(float x, float y, float w, float h, float r)
        {
            GraphicsPath path = new GraphicsPath();
            float d = Math.Min(r * 2f, Math.Min(w, h));
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public void ShowNearCursor()
        {
            Point cursor = Cursor.Position;
            Rectangle work = Screen.FromPoint(cursor).WorkingArea;
            int x = cursor.X - (Width / 2);
            if (x + Width > work.Right - S(10)) x = work.Right - Width - S(10);
            if (x < work.Left + S(10)) x = work.Left + S(10);
            int y = work.Bottom - Height - S(10);
            Location = new Point(x, y);
            Show();
            Activate();
        }
    }

    internal sealed class TrayAppContext : ApplicationContext
    {
        private const string StartupRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupValueName = "MeetionKeyboardBattery";
        private const string AppStateRegKey = @"Software\MeetionKeyboardBattery";

        private readonly NotifyIcon _notifyIcon;
        private readonly System.Windows.Forms.Timer _pollTimer;
        private System.Windows.Forms.Timer _pinTimer;
        private int _pinAttempts;

        private readonly ToolStripMenuItem _kbStatusItem;
        private readonly ToolStripMenuItem _mxStatusItem;
        private readonly ToolStripMenuItem _modeAutoItem;
        private readonly ToolStripMenuItem _modeKbItem;
        private readonly ToolStripMenuItem _modeMxItem;
        private readonly ToolStripMenuItem _startupItem;
        private readonly BatteryFlyoutForm _flyout;

        private Icon _currentIcon;
        private IntPtr _currentIconHandle = IntPtr.Zero;

        private int _kbLastPct = -1;
        private KeyboardConnectionState _kbState = KeyboardConnectionState.DongleDisconnected;
        private bool _kbWarned20;
        private bool _kbWarned10;

        private string _mxName = "MX Master 4";
        private int _mxLastPct = -1;
        private MouseConnectionState _mxState = MouseConnectionState.NotFound;
        private bool _mxWarned20;
        private bool _mxWarned10;

        private TrayIconMode _iconMode;
        private DateTime _lastUpdated = DateTime.Now;

        public TrayAppContext()
        {
            _iconMode = LoadIconMode();
            _flyout = new BatteryFlyoutForm(() => RefreshAll(true));

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.RightToLeft = RightToLeft.Yes;

            _kbStatusItem = new ToolStripMenuItem("كيبورد Meetion: جاري القراءة...");
            _kbStatusItem.Enabled = false;

            _mxStatusItem = new ToolStripMenuItem("ماوس MX Master 4: جاري القراءة...");
            _mxStatusItem.Enabled = false;

            ToolStripMenuItem refreshItem = new ToolStripMenuItem("تحديث الآن");
            refreshItem.Click += (s, e) => RefreshAll(true);

            ToolStripMenuItem modeMenu = new ToolStripMenuItem("أيقونة الشريط");
            _modeAutoItem = new ToolStripMenuItem("تلقائي (الأقل شحناً + شريطين)");
            _modeKbItem = new ToolStripMenuItem("الكيبورد فقط");
            _modeMxItem = new ToolStripMenuItem("الماوس فقط");
            _modeAutoItem.Click += (s, e) => SetIconMode(TrayIconMode.AutoLowest);
            _modeKbItem.Click += (s, e) => SetIconMode(TrayIconMode.KeyboardOnly);
            _modeMxItem.Click += (s, e) => SetIconMode(TrayIconMode.MouseOnly);
            modeMenu.DropDownItems.Add(_modeAutoItem);
            modeMenu.DropDownItems.Add(_modeKbItem);
            modeMenu.DropDownItems.Add(_modeMxItem);
            SyncModeChecks();

            _startupItem = new ToolStripMenuItem("تشغيل تلقائي مع ويندوز");
            _startupItem.CheckOnClick = true;
            _startupItem.Checked = IsStartupEnabled();
            _startupItem.Click += (s, e) => SetStartup(_startupItem.Checked);

            ToolStripMenuItem exitItem = new ToolStripMenuItem("إغلاق");
            exitItem.Click += (s, e) => ExitThread();

            menu.Items.Add(_kbStatusItem);
            menu.Items.Add(_mxStatusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(refreshItem);
            menu.Items.Add(modeMenu);
            menu.Items.Add(_startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            _notifyIcon = new NotifyIcon
            {
                ContextMenuStrip = menu,
                Text = "Meetion & MX Battery"
            };

            _notifyIcon.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    if (_flyout.Visible)
                    {
                        _flyout.Hide();
                    }
                    else
                    {
                        RefreshAll(false);
                        _flyout.UpdateData(_kbLastPct, _kbState, _mxName, _mxLastPct, _mxState, _lastUpdated);
                        _flyout.ShowNearCursor();
                    }
                }
            };

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = 60 * 1000; // Every 60 seconds
            _pollTimer.Tick += (s, e) => RefreshAll(false);
            _pollTimer.Start();

            RefreshAll(false);
            _notifyIcon.Visible = true;
            ScheduleAutoPinIfFirstRun();
        }

        private void SetIconMode(TrayIconMode mode)
        {
            _iconMode = mode;
            SaveIconMode(mode);
            SyncModeChecks();
            UpdateTrayVisuals();
        }

        private void SyncModeChecks()
        {
            _modeAutoItem.Checked = (_iconMode == TrayIconMode.AutoLowest);
            _modeKbItem.Checked = (_iconMode == TrayIconMode.KeyboardOnly);
            _modeMxItem.Checked = (_iconMode == TrayIconMode.MouseOnly);
        }

        private static TrayIconMode LoadIconMode()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(AppStateRegKey, false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("IconMode");
                        if (v is int && Enum.IsDefined(typeof(TrayIconMode), (int)v))
                            return (TrayIconMode)(int)v;
                    }
                }
            }
            catch { }
            return TrayIconMode.AutoLowest;
        }

        private static void SaveIconMode(TrayIconMode mode)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(AppStateRegKey))
                {
                    if (k != null) k.SetValue("IconMode", (int)mode, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        private void ScheduleAutoPinIfFirstRun()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(AppStateRegKey, false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("AutoPinned");
                        if (v is int && ((int)v) == 1) return;
                    }
                }
            }
            catch { }

            _pinAttempts = 0;
            _pinTimer = new System.Windows.Forms.Timer();
            _pinTimer.Interval = 800;
            _pinTimer.Tick += (s, e) =>
            {
                _pinAttempts++;
                if (TryPromoteOwnTrayIcon() || _pinAttempts >= 15)
                {
                    _pinTimer.Stop();
                    _pinTimer.Dispose();
                    _pinTimer = null;
                }
            };
            _pinTimer.Start();
        }

        private static bool TryPromoteOwnTrayIcon()
        {
            try
            {
                string exeName = Path.GetFileName(Assembly.GetExecutingAssembly().Location);
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", false))
                {
                    if (root == null) return false;
                    foreach (string subName in root.GetSubKeyNames())
                    {
                        using (RegistryKey sub = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings\" + subName, true))
                        {
                            if (sub == null) continue;
                            string exePath = sub.GetValue("ExecutablePath") as string;
                            if (!string.IsNullOrEmpty(exePath) &&
                                exePath.EndsWith("\\" + exeName, StringComparison.OrdinalIgnoreCase))
                            {
                                sub.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                                using (RegistryKey stateKey = Registry.CurrentUser.CreateSubKey(AppStateRegKey))
                                {
                                    if (stateKey != null)
                                        stateKey.SetValue("AutoPinned", 1, RegistryValueKind.DWord);
                                }
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                RefreshAll(false);
            }
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General)
            {
                UpdateTrayVisuals();
            }
        }

        private void RefreshAll(bool updateFlyoutIfOpen)
        {
            BatteryReading kb = NativeHid.ReadBattery();
            MouseReading mx = NativeBluetoothMouse.ReadMxMouse();

            _kbState = kb.State;
            if (kb.Percentage >= 0 && kb.Percentage <= 100)
            {
                _kbLastPct = kb.Percentage;
                CheckLowAlert("كيبورد Meetion", kb.Percentage, kb.State == KeyboardConnectionState.Online, ref _kbWarned20, ref _kbWarned10);
            }

            _mxState = mx.State;
            if (!string.IsNullOrEmpty(mx.Name)) _mxName = mx.Name;
            if (mx.Percentage >= 0 && mx.Percentage <= 100)
            {
                _mxLastPct = mx.Percentage;
                CheckLowAlert("ماوس " + _mxName, mx.Percentage, mx.State == MouseConnectionState.Connected, ref _mxWarned20, ref _mxWarned10);
            }

            _lastUpdated = DateTime.Now;
            UpdateTrayVisuals();

            if (updateFlyoutIfOpen && _flyout.Visible)
            {
                _flyout.UpdateData(_kbLastPct, _kbState, _mxName, _mxLastPct, _mxState, _lastUpdated);
            }
        }

        private void CheckLowAlert(string deviceLabel, int pct, bool isOnline, ref bool warned20, ref bool warned10)
        {
            if (pct > 25)
            {
                warned20 = false;
                warned10 = false;
                return;
            }
            if (!isOnline) return;

            if (pct <= 10 && !warned10)
            {
                warned10 = true;
                warned20 = true;
                _notifyIcon.ShowBalloonTip(4000, "البطارية منخفضة جداً", "بطارية " + deviceLabel + " وصلت إلى " + pct + "%", ToolTipIcon.Warning);
            }
            else if (pct <= 20 && !warned20)
            {
                warned20 = true;
                _notifyIcon.ShowBalloonTip(4000, "البطارية منخفضة", "بطارية " + deviceLabel + " وصلت إلى " + pct + "%", ToolTipIcon.Info);
            }
        }

        private void UpdateTrayVisuals()
        {
            int kbDisp = (_kbState == KeyboardConnectionState.DongleDisconnected) ? -1 : _kbLastPct;
            int mxDisp = (_mxState == MouseConnectionState.NotFound) ? -1 : _mxLastPct;

            IntPtr newHandle;
            Icon newIcon = TrayIconRenderer.CreateDualBatteryIcon(kbDisp, _kbState, mxDisp, _mxState, _iconMode, out newHandle);
            _notifyIcon.Icon = newIcon;

            TrayIconRenderer.ReleaseIcon(_currentIcon, _currentIconHandle);
            _currentIcon = newIcon;
            _currentIconHandle = newHandle;

            string kbTip = FormatShortKb(kbDisp, _kbState);
            string mxTip = FormatShortMx(_mxName, mxDisp, _mxState);
            string tip = (_mxState == MouseConnectionState.NotFound) ? kbTip : (kbTip + "\n" + mxTip);
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            _notifyIcon.Text = tip;

            _kbStatusItem.Text = FormatArabicKb(kbDisp, _kbState);
            _mxStatusItem.Text = FormatArabicMx(_mxName, mxDisp, _mxState);
        }

        private static string FormatShortKb(int pct, KeyboardConnectionState st)
        {
            if (st == KeyboardConnectionState.Online && pct >= 0) return "MT-MK12: " + pct + "%";
            if (st == KeyboardConnectionState.WiredCharging) return pct >= 0 ? ("MT-MK12: " + pct + "% (USB)") : "MT-MK12: USB";
            if (st == KeyboardConnectionState.Sleeping) return pct >= 0 ? ("MT-MK12: " + pct + "% (Sleep)") : "MT-MK12: Sleep";
            return "MT-MK12: Offline";
        }

        private static string FormatShortMx(string name, int pct, MouseConnectionState st)
        {
            if (st == MouseConnectionState.Connected && pct >= 0) return name + ": " + pct + "%";
            if (st == MouseConnectionState.Disconnected && pct >= 0) return name + ": " + pct + "% (Off)";
            return name + ": Offline";
        }

        private static string FormatArabicKb(int pct, KeyboardConnectionState st)
        {
            if (st == KeyboardConnectionState.Online && pct >= 0) return "كيبورد MT-MK12: " + pct + "% (متصل)";
            if (st == KeyboardConnectionState.WiredCharging) return "كيبورد MT-MK12: موصول بالسلك";
            if (st == KeyboardConnectionState.Sleeping) return pct >= 0 ? ("كيبورد MT-MK12: " + pct + "% (سكون)") : "كيبورد MT-MK12: بوضع السكون";
            return "كيبورد MT-MK12: الدونغل غير موصول";
        }

        private static string FormatArabicMx(string name, int pct, MouseConnectionState st)
        {
            if (st == MouseConnectionState.Connected && pct >= 0) return "ماوس " + name + ": " + pct + "% (متصل)";
            if (st == MouseConnectionState.Disconnected && pct >= 0) return "ماوس " + name + ": " + pct + "% (غير متصل)";
            return "ماوس " + name + ": غير متصل";
        }

        public static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupRegKey, false))
                {
                    return key != null && key.GetValue(StartupValueName) != null;
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SetStartup(bool enable)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupRegKey, true))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        string exePath = Assembly.GetExecutingAssembly().Location;
                        key.SetValue(StartupValueName, "\"" + exePath + "\"");
                    }
                    else
                    {
                        key.DeleteValue(StartupValueName, false);
                    }
                }
            }
            catch { }
        }

        protected override void ExitThreadCore()
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _pollTimer.Stop();
            _pollTimer.Dispose();
            if (_pinTimer != null)
            {
                _pinTimer.Stop();
                _pinTimer.Dispose();
                _pinTimer = null;
            }
            _flyout.Dispose();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            TrayIconRenderer.ReleaseIcon(_currentIcon, _currentIconHandle);
            _currentIcon = null;
            _currentIconHandle = IntPtr.Zero;
            base.ExitThreadCore();
        }
    }

    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [STAThread]
        private static void Main(string[] args)
        {
            try { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }

            if (args.Length >= 2 && args[0] == "--test-read")
            {
                BatteryReading kb = NativeHid.ReadBattery();
                MouseReading mx = NativeBluetoothMouse.ReadMxMouse();
                string report =
                    "KB|" + kb.State + "|" + kb.Percentage + Environment.NewLine +
                    "MX|" + mx.Name + "|" + mx.State + "|" + mx.Percentage + Environment.NewLine;
                File.WriteAllText(args[1], report);
                return;
            }

            if (args.Length >= 2 && args[0] == "--preview")
            {
                string outDir = args[1];
                Directory.CreateDirectory(outDir);

                // 1. Dual-bar tray icon states preview
                var cases = new[]
                {
                    Tuple.Create(100, KeyboardConnectionState.Online, 100, MouseConnectionState.Connected),
                    Tuple.Create(82,  KeyboardConnectionState.Online, 64,  MouseConnectionState.Connected),
                    Tuple.Create(75,  KeyboardConnectionState.Online, 32,  MouseConnectionState.Connected),
                    Tuple.Create(14,  KeyboardConnectionState.Online, 88,  MouseConnectionState.Connected),
                    Tuple.Create(60,  KeyboardConnectionState.Sleeping, 90, MouseConnectionState.Disconnected)
                };

                using (Bitmap sheet = new Bitmap(cases.Length * 44 + 16, 56))
                using (Graphics g = Graphics.FromImage(sheet))
                {
                    g.Clear(Color.FromArgb(31, 31, 31));
                    for (int i = 0; i < cases.Length; i++)
                    {
                        var c = cases[i];
                        using (Bitmap iconBmp = TrayIconRenderer.RenderDualBitmap(24, c.Item1, c.Item2, c.Item3, c.Item4, TrayIconMode.AutoLowest, false))
                        {
                            g.DrawImage(iconBmp, 16 + i * 44, 16);
                        }
                    }
                    sheet.Save(Path.Combine(outDir, "tray_preview.png"), System.Drawing.Imaging.ImageFormat.Png);
                }

                // 2. Flyout preview at 150% DPI
                using (BatteryFlyoutForm flyout = new BatteryFlyoutForm(() => { }, 1.5f))
                {
                    flyout.UpdateData(98, KeyboardConnectionState.Online, "MX Master 4", 100, MouseConnectionState.Connected, DateTime.Now);
                    using (Bitmap fbmp = new Bitmap(flyout.Width, flyout.Height))
                    using (Graphics fg = Graphics.FromImage(fbmp))
                    {
                        flyout.RenderToGraphics(fg, false);
                        fbmp.Save(Path.Combine(outDir, "flyout_preview.png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                return;
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\MeetionKeyboardBatteryTrayMutex", out createdNew))
            {
                if (!createdNew) return;

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayAppContext());
            }
        }
    }
}
