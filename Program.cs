using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Meetion Keyboard Battery")]
[assembly: AssemblyDescription("Live battery indicator for Meetion 2.4GHz Wireless Keyboard")]
[assembly: AssemblyProduct("Meetion Keyboard Battery")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace KeyboardBatteryTray
{
    internal enum KeyboardConnectionState
    {
        Online,
        Sleeping,
        WiredCharging,
        DongleDisconnected
    }

    internal struct BatteryReading
    {
        public KeyboardConnectionState State;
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

        public static Icon CreateBatteryIcon(int displayPercent, KeyboardConnectionState state, out IntPtr rawHandle)
        {
            int size = GetSystemMetrics(SM_CXSMICON);
            if (size < 16) size = 16;
            if (size > 64) size = 32;

            using (Bitmap bmp = RenderBitmap(size, displayPercent, state, IsLightTaskbar()))
            {
                rawHandle = bmp.GetHicon();
                return Icon.FromHandle(rawHandle);
            }
        }

        public static Bitmap RenderBitmap(int size, int displayPercent, KeyboardConnectionState state, bool lightTaskbar)
        {
            Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                bool hasNumber = displayPercent >= 0 && displayPercent <= 100;
                bool isDimmed = (state == KeyboardConnectionState.Sleeping || state == KeyboardConnectionState.DongleDisconnected);

                Color accent;
                if (state == KeyboardConnectionState.WiredCharging)
                {
                    accent = Color.FromArgb(56, 189, 248); // Sky blue when wired/charging
                }
                else if (!hasNumber || isDimmed)
                {
                    accent = lightTaskbar ? Color.FromArgb(130, 130, 136) : Color.FromArgb(142, 142, 147);
                }
                else if (displayPercent <= 20)
                {
                    accent = Color.FromArgb(248, 113, 113); // Soft red
                }
                else if (displayPercent <= 45)
                {
                    accent = Color.FromArgb(251, 191, 36); // Warm amber
                }
                else
                {
                    accent = Color.FromArgb(52, 211, 153); // Calm emerald
                }

                Color textColor;
                if (isDimmed)
                {
                    textColor = lightTaskbar ? Color.FromArgb(115, 115, 120) : Color.FromArgb(165, 165, 170);
                }
                else if (hasNumber && displayPercent <= 20 && state == KeyboardConnectionState.Online)
                {
                    textColor = Color.FromArgb(252, 165, 165);
                }
                else
                {
                    textColor = lightTaskbar ? Color.FromArgb(24, 24, 27) : Color.FromArgb(250, 250, 250);
                }

                string text;
                if (state == KeyboardConnectionState.WiredCharging && !hasNumber)
                    text = "USB";
                else if (hasNumber)
                    text = displayPercent.ToString();
                else
                    text = "--";

                // Choose crisp condensed font for 3 chars ("100" / "USB") and regular semibold for 1-2 chars
                float fontSize;
                string fontName;
                if (text.Length >= 3)
                {
                    fontName = HasFont("Bahnschrift Condensed") ? "Bahnschrift Condensed" : "Arial Narrow";
                    fontSize = size * 0.56f;
                }
                else
                {
                    fontName = HasFont("Bahnschrift SemiCondensed") ? "Bahnschrift SemiCondensed" : "Segoe UI";
                    fontSize = size * 0.57f;
                }

                using (Font font = new Font(fontName, fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (SolidBrush textBrush = new SolidBrush(textColor))
                using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap | StringFormatFlags.NoClip))
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    RectangleF textRect = new RectangleF(-1f, 0f, size + 2f, size * 0.74f);
                    g.DrawString(text, font, textBrush, textRect, sf);
                }

                // Bottom sleek battery gauge bar
                float barMarginX = Math.Max(1f, size * 0.08f);
                float barHeight = Math.Max(3f, (float)Math.Round(size * 0.16f));
                float barY = size - barHeight - Math.Max(1f, size * 0.06f);
                float barWidth = size - (barMarginX * 2f);
                float radius = barHeight / 2f;

                Color railColor = lightTaskbar
                    ? Color.FromArgb(55, 0, 0, 0)
                    : Color.FromArgb(65, 255, 255, 255);

                using (GraphicsPath railPath = RoundedRect(barMarginX, barY, barWidth, barHeight, radius))
                using (SolidBrush railBrush = new SolidBrush(railColor))
                {
                    g.FillPath(railBrush, railPath);
                }

                float fillRatio = 0f;
                if (state == KeyboardConnectionState.WiredCharging)
                    fillRatio = hasNumber ? Math.Max(0.15f, displayPercent / 100f) : 1.0f;
                else if (hasNumber)
                    fillRatio = Math.Max(0.12f, displayPercent / 100f);

                if (fillRatio > 0f)
                {
                    float fillW = Math.Max(barHeight, barWidth * fillRatio);
                    using (GraphicsPath fillPath = RoundedRect(barMarginX, barY, fillW, barHeight, radius))
                    using (SolidBrush fillBrush = new SolidBrush(accent))
                    {
                        g.FillPath(fillBrush, fillPath);
                    }
                }
            }
            return bmp;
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
        private int _displayPercent = -1;
        private KeyboardConnectionState _state = KeyboardConnectionState.DongleDisconnected;
        private DateTime _updatedAt = DateTime.Now;
        private readonly float _scale;

        private int S(float v) { return (int)Math.Round(v * _scale); }

        public BatteryFlyoutForm(Action onRefresh)
        {
            _onRefresh = onRefresh;
            using (Graphics g = CreateGraphics())
            {
                _scale = g.DpiX / 96f;
            }
            if (_scale < 1f) _scale = 1f;

            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(S(244), S(124));

            bool light = TrayIconRenderer.IsLightTaskbar();
            BackColor = light ? Color.FromArgb(248, 248, 250) : Color.FromArgb(32, 32, 34);
            Color fgMain = light ? Color.FromArgb(24, 24, 27) : Color.FromArgb(245, 245, 247);
            Color btnBg = light ? Color.FromArgb(234, 234, 240) : Color.FromArgb(48, 48, 54);

            _refreshBtn = new Button
            {
                Text = "تحديث",
                FlatStyle = FlatStyle.Flat,
                BackColor = btnBg,
                ForeColor = fgMain,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Regular),
                Size = new Size(S(58), S(26)),
                Location = new Point(S(16), S(38)),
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

        public void UpdateData(int displayPercent, KeyboardConnectionState state, DateTime updatedAt)
        {
            _displayPercent = displayPercent;
            _state = state;
            _updatedAt = updatedAt;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            bool light = TrayIconRenderer.IsLightTaskbar();
            Color fgMain = light ? Color.FromArgb(24, 24, 27) : Color.FromArgb(245, 245, 247);
            Color fgMuted = light ? Color.FromArgb(100, 100, 108) : Color.FromArgb(160, 160, 168);
            Color railBg = light ? Color.FromArgb(224, 224, 230) : Color.FromArgb(56, 56, 62);
            Color border = light ? Color.FromArgb(215, 215, 222) : Color.FromArgb(62, 62, 68);

            using (Pen bp = new Pen(border, 1f))
            {
                g.DrawRectangle(bp, 0, 0, Width - 1, Height - 1);
            }

            bool hasPct = _displayPercent >= 0 && _displayPercent <= 100;
            string pctText = hasPct ? (_displayPercent + "%") : (_state == KeyboardConnectionState.WiredCharging ? "سلكي" : "--");

            Color fillColor = Color.FromArgb(52, 211, 153);
            if (_state == KeyboardConnectionState.WiredCharging) fillColor = Color.FromArgb(56, 189, 248);
            else if (!hasPct || _state != KeyboardConnectionState.Online) fillColor = Color.FromArgb(142, 142, 147);
            else if (_displayPercent <= 20) fillColor = Color.FromArgb(248, 113, 113);
            else if (_displayPercent <= 45) fillColor = Color.FromArgb(251, 191, 36);

            string stateText;
            switch (_state)
            {
                case KeyboardConnectionState.Online:
                    stateText = "متصل (2.4GHz)";
                    break;
                case KeyboardConnectionState.Sleeping:
                    stateText = "بوضع السكون — آخر قراءة";
                    break;
                case KeyboardConnectionState.WiredCharging:
                    stateText = "موصول بالسلك (شحن)";
                    break;
                default:
                    stateText = "الدونغل غير موصول";
                    break;
            }
            string footerText = stateText + "  •  " + _updatedAt.ToString("h:mm tt");

            using (StringFormat rtlRight = new StringFormat(StringFormatFlags.DirectionRightToLeft))
            {
                rtlRight.Alignment = StringAlignment.Near;
                rtlRight.LineAlignment = StringAlignment.Near;

                using (Font fTitle = new Font("Segoe UI", 9f, FontStyle.Regular))
                using (SolidBrush bMuted = new SolidBrush(fgMuted))
                {
                    g.DrawString("كيبورد Meetion", fTitle, bMuted, new RectangleF(S(16), S(14), Width - S(32), S(20)), rtlRight);
                }

                using (Font fPct = new Font("Segoe UI Semibold", 20f, FontStyle.Bold))
                using (SolidBrush bMain = new SolidBrush(fgMain))
                {
                    g.DrawString(pctText, fPct, bMain, new RectangleF(S(82), S(32), Width - S(98), S(38)), rtlRight);
                }

                // Rounded progress bar
                float barX = S(16);
                float barY = S(78);
                float barW = Width - S(32);
                float barH = S(7);
                float r = barH / 2f;

                using (GraphicsPath railPath = MakeRoundedRect(barX, barY, barW, barH, r))
                using (SolidBrush railBrush = new SolidBrush(railBg))
                {
                    g.FillPath(railBrush, railPath);
                }

                float ratio = hasPct ? (_displayPercent / 100f) : (_state == KeyboardConnectionState.WiredCharging ? 1f : 0f);
                if (ratio > 0f)
                {
                    float fw = Math.Max(barH, barW * ratio);
                    using (GraphicsPath fillPath = MakeRoundedRect(barX, barY, fw, barH, r))
                    using (SolidBrush fillBrush = new SolidBrush(fillColor))
                    {
                        g.FillPath(fillBrush, fillPath);
                    }
                }

                using (Font fFoot = new Font("Segoe UI", 8.2f, FontStyle.Regular))
                using (SolidBrush bMuted = new SolidBrush(fgMuted))
                {
                    g.DrawString(footerText, fFoot, bMuted, new RectangleF(S(16), S(95), Width - S(32), S(20)), rtlRight);
                }
            }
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
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _startupItem;
        private readonly BatteryFlyoutForm _flyout;

        private Icon _currentIcon;
        private IntPtr _currentIconHandle = IntPtr.Zero;
        private int _lastKnownPercent = -1;
        private KeyboardConnectionState _lastState = KeyboardConnectionState.DongleDisconnected;
        private DateTime _lastUpdated = DateTime.Now;
        private bool _warned20;
        private bool _warned10;

        public TrayAppContext()
        {
            _flyout = new BatteryFlyoutForm(() => RefreshBattery(true));

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.RightToLeft = RightToLeft.Yes;

            _statusItem = new ToolStripMenuItem("كيبورد Meetion: جاري القراءة...");
            _statusItem.Enabled = false;

            ToolStripMenuItem refreshItem = new ToolStripMenuItem("تحديث الآن");
            refreshItem.Click += (s, e) => RefreshBattery(true);

            _startupItem = new ToolStripMenuItem("تشغيل تلقائي مع ويندوز");
            _startupItem.CheckOnClick = true;
            _startupItem.Checked = IsStartupEnabled();
            _startupItem.Click += (s, e) => SetStartup(_startupItem.Checked);

            ToolStripMenuItem exitItem = new ToolStripMenuItem("إغلاق");
            exitItem.Click += (s, e) => ExitThread();

            menu.Items.Add(_statusItem);
            menu.Items.Add(refreshItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_startupItem);
            menu.Items.Add(exitItem);

            _notifyIcon = new NotifyIcon
            {
                ContextMenuStrip = menu,
                Text = "Meetion Keyboard Battery"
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
                        RefreshBattery(false);
                        _flyout.UpdateData(_lastKnownPercent, _lastState, _lastUpdated);
                        _flyout.ShowNearCursor();
                    }
                }
            };

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = 60 * 1000; // Every 60 seconds
            _pollTimer.Tick += (s, e) => RefreshBattery(false);
            _pollTimer.Start();

            RefreshBattery(false);
            _notifyIcon.Visible = true;
            ScheduleAutoPinIfFirstRun();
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
                RefreshBattery(false);
            }
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General)
            {
                UpdateTrayVisuals();
            }
        }

        private void RefreshBattery(bool updateFlyoutIfOpen)
        {
            BatteryReading reading = NativeHid.ReadBattery();
            _lastState = reading.State;
            _lastUpdated = reading.Timestamp;

            if (reading.Percentage >= 0 && reading.Percentage <= 100)
            {
                _lastKnownPercent = reading.Percentage;

                if (reading.Percentage > 25)
                {
                    _warned20 = false;
                    _warned10 = false;
                }
                else if (reading.State == KeyboardConnectionState.Online)
                {
                    if (reading.Percentage <= 10 && !_warned10)
                    {
                        _warned10 = true;
                        _warned20 = true;
                        _notifyIcon.ShowBalloonTip(4000, "بطارية الكيبورد منخفضة جداً", "بطارية كيبورد Meetion وصلت إلى " + reading.Percentage + "%", ToolTipIcon.Warning);
                    }
                    else if (reading.Percentage <= 20 && !_warned20)
                    {
                        _warned20 = true;
                        _notifyIcon.ShowBalloonTip(4000, "بطارية الكيبورد منخفضة", "بطارية كيبورد Meetion وصلت إلى " + reading.Percentage + "%", ToolTipIcon.Info);
                    }
                }
            }

            UpdateTrayVisuals();

            if (updateFlyoutIfOpen && _flyout.Visible)
            {
                _flyout.UpdateData(_lastKnownPercent, _lastState, _lastUpdated);
            }
        }

        private void UpdateTrayVisuals()
        {
            int displayPct = (_lastState == KeyboardConnectionState.DongleDisconnected) ? -1 : _lastKnownPercent;

            IntPtr newHandle;
            Icon newIcon = TrayIconRenderer.CreateBatteryIcon(displayPct, _lastState, out newHandle);
            _notifyIcon.Icon = newIcon;

            TrayIconRenderer.ReleaseIcon(_currentIcon, _currentIconHandle);
            _currentIcon = newIcon;
            _currentIconHandle = newHandle;

            string tip;
            string menuText;
            if (_lastState == KeyboardConnectionState.Online && displayPct >= 0)
            {
                tip = "Meetion Keyboard: " + displayPct + "%";
                menuText = "كيبورد Meetion: " + displayPct + "% (متصل)";
            }
            else if (_lastState == KeyboardConnectionState.WiredCharging)
            {
                tip = displayPct >= 0 ? ("Meetion Keyboard: " + displayPct + "% (Wired)") : "Meetion Keyboard: Wired / Charging";
                menuText = "كيبورد Meetion: موصول بالسلك";
            }
            else if (_lastState == KeyboardConnectionState.Sleeping)
            {
                tip = displayPct >= 0 ? ("Meetion Keyboard: " + displayPct + "% (Sleeping)") : "Meetion Keyboard: Sleeping";
                menuText = displayPct >= 0 ? ("كيبورد Meetion: " + displayPct + "% (سكون)") : "كيبورد Meetion: بوضع السكون";
            }
            else
            {
                tip = "Meetion Keyboard: Disconnected";
                menuText = "كيبورد Meetion: الدونغل غير موصول";
            }

            if (tip.Length > 63) tip = tip.Substring(0, 63);
            _notifyIcon.Text = tip;
            _statusItem.Text = menuText;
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
                BatteryReading r = NativeHid.ReadBattery();
                File.WriteAllText(args[1], r.State + "|" + r.Percentage + "|" + r.Timestamp.ToString("O"));
                return;
            }

            // Preview helper mode: --preview <outputDir> renders sample icons for visual inspection
            if (args.Length >= 2 && args[0] == "--preview")
            {
                string outDir = args[1];
                Directory.CreateDirectory(outDir);
                int[] samples = new[] { 100, 78, 35, 15, -1 };
                using (Bitmap sheet = new Bitmap(samples.Length * 44 + 16, 56))
                using (Graphics g = Graphics.FromImage(sheet))
                {
                    g.Clear(Color.FromArgb(31, 31, 31));
                    for (int i = 0; i < samples.Length; i++)
                    {
                        KeyboardConnectionState st = samples[i] < 0 ? KeyboardConnectionState.Sleeping : KeyboardConnectionState.Online;
                        using (Bitmap iconBmp = TrayIconRenderer.RenderBitmap(24, samples[i], st, false))
                        {
                            g.DrawImage(iconBmp, 16 + i * 44, 16);
                        }
                    }
                    sheet.Save(Path.Combine(outDir, "tray_preview.png"), System.Drawing.Imaging.ImageFormat.Png);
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
