// HidTouchListener.cs — 改编自 ImmersiveAiPen，namespace 改为 KeyboardDemo.HID
//
// 创建 message-only 隐藏窗口，通过 WM_INPUT (RIDEV_INPUTSINK) 接收触摸 HID 原始帧。
// 数据流：WM_INPUT → GetRawInputData → HidP 解析多指接触点 → TouchFrame 事件

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Devices.HumanInterfaceDevice;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input;
using Windows.Win32.UI.WindowsAndMessaging;

namespace KeyboardDemo.HID
{
    internal sealed class HidTouchListener : IDisposable
    {
        private const ushort HID_USAGE_PAGE_DIGITIZER = 0x0D;
        private const ushort HID_USAGE_TOUCH_SCREEN   = 0x04;
        private const ushort HID_USAGE_PAGE_GENERIC   = 0x01;

        private const ushort USAGE_TIP_SWITCH    = 0x42;
        private const ushort USAGE_CONTACT_ID    = 0x51;
        private const ushort USAGE_X             = 0x30;
        private const ushort USAGE_Y             = 0x31;

        private const uint RIDI_PREPARSEDDATA = 0x20000005;
        private const uint RID_INPUT          = 0x10000003;

        public event EventHandler<TouchFrameEventArgs>? TouchFrame;

        private Thread?  _thread;
        private HWND     _hwnd;
        private WNDPROC? _wndProcDelegate;
        private volatile bool _stopping;

        private readonly Dictionary<HANDLE, nint> _preparsedCache = new();
        private readonly Dictionary<nint, (int left, int top, int w, int h)> _deviceDisplayRectCache = new();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetPointerDeviceRects(
            nint device,
            out Windows.Win32.Foundation.RECT pointerDeviceRect,
            out Windows.Win32.Foundation.RECT displayRect);

        public void Start()
        {
            if (_thread != null) return;
            _stopping = false;
            _thread = new Thread(MessageLoop) { IsBackground = true, Name = "HidTouchListener" };
            _thread.Start();
        }

        public void Stop()
        {
            _stopping = true;
            if (_hwnd != HWND.Null)
                PInvoke.PostMessage(_hwnd, PInvoke.WM_CLOSE, 0, 0);
            _thread?.Join(2000);
            _thread = null;
        }

        public void Dispose() => Stop();

        // -------------------------------------------------------------------------
        // Background message loop
        // -------------------------------------------------------------------------

        private unsafe void MessageLoop()
        {
            _wndProcDelegate = WndProc;
            var hInstSafe = PInvoke.GetModuleHandle((string?)null);
            var hInst = new HINSTANCE(hInstSafe.DangerousGetHandle());

            const string ClassName = "KeyboardDemo_Touch";
            fixed (char* className = ClassName + "\0")
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize        = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc   = _wndProcDelegate,
                    hInstance     = hInst,
                    lpszClassName = className,
                };
                PInvoke.RegisterClassEx(wc);

                _hwnd = PInvoke.CreateWindowEx(
                    0,
                    ClassName,
                    (string?)null,
                    0,
                    0, 0, 0, 0,
                    new HWND(new nint(-3)), // HWND_MESSAGE
                    null,
                    hInstSafe,
                    null);
            }

            if (_hwnd == HWND.Null)
            {
                Console.Error.WriteLine("[HidTouchListener] CreateWindowEx failed");
                return;
            }

            RegisterTouchInput();
            Console.WriteLine("[HidTouchListener] Started, listening for touch input.");

            while (!_stopping && PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0) > 0)
            {
                PInvoke.TranslateMessage(msg);
                PInvoke.DispatchMessage(msg);
            }

            FreePreparsedCache();
        }

        private unsafe void RegisterTouchInput()
        {
            var rid = new RAWINPUTDEVICE
            {
                usUsagePage = HID_USAGE_PAGE_DIGITIZER,
                usUsage     = HID_USAGE_TOUCH_SCREEN,
                dwFlags     = RAWINPUTDEVICE_FLAGS.RIDEV_INPUTSINK,
                hwndTarget  = _hwnd,
            };
            PInvoke.RegisterRawInputDevices(MemoryMarshal.CreateReadOnlySpan(ref rid, 1), (uint)sizeof(RAWINPUTDEVICE));
        }

        // -------------------------------------------------------------------------
        // WndProc
        // -------------------------------------------------------------------------

        private unsafe LRESULT WndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
        {
            const uint WM_INPUT = 0x00FF;
            if (msg == WM_INPUT)
            {
                HandleRawInput(lParam);
                return new LRESULT(0);
            }
            return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
        }

        private unsafe void HandleRawInput(LPARAM lParam)
        {
            var hRaw = new HRAWINPUT(lParam);
            uint size = 0;
            PInvoke.GetRawInputData(hRaw, (RAW_INPUT_DATA_COMMAND_FLAGS)RID_INPUT, null, ref size, (uint)sizeof(RAWINPUTHEADER));
            if (size == 0 || size > 4096) return;

            byte* buf = stackalloc byte[(int)size];
            var bufSpan = new Span<byte>(buf, (int)size);
            if (PInvoke.GetRawInputData(hRaw, (RAW_INPUT_DATA_COMMAND_FLAGS)RID_INPUT, bufSpan, ref size, (uint)sizeof(RAWINPUTHEADER)) == uint.MaxValue) return;

            var raw = (RAWINPUT*)buf;
            if (raw->header.dwType != 2u) return; // RIM_TYPEHID = 2

            nint preparsed = GetPreparsedData(raw->header.hDevice);
            if (preparsed == 0) return;

            uint reportLen   = raw->data.hid.dwSizeHid;
            uint reportCount = raw->data.hid.dwCount;
            if (reportLen == 0 || reportCount == 0) return;

            byte* reportPtr = (byte*)Unsafe.AsPointer(ref raw->data.hid.bRawData);

            var contacts = ParseContacts(preparsed, raw->header.hDevice, reportPtr, reportLen, reportCount);
            if (contacts.Count > 0)
                TouchFrame?.Invoke(this, new TouchFrameEventArgs(contacts));
        }

        // -------------------------------------------------------------------------
        // HidP contact parsing
        // -------------------------------------------------------------------------

        private unsafe List<TouchContact> ParseContacts(
            nint preparsed, HANDLE hDevice, byte* reportBytes, uint reportLen, uint reportCount)
        {
            var result = new List<TouchContact>(10);
            var preparsedHandle = new PHIDP_PREPARSED_DATA(preparsed);

            HIDP_CAPS caps;
            if (PInvoke.HidP_GetCaps(preparsedHandle, out caps).Value < 0)
                return result;

            ushort numValCaps = caps.NumberInputValueCaps;
            if (numValCaps == 0) return result;

            var valCaps = new HIDP_VALUE_CAPS[numValCaps];
            PInvoke.HidP_GetValueCaps(HIDP_REPORT_TYPE.HidP_Input, valCaps.AsSpan(), ref numValCaps, preparsedHandle);

            var (dispLeft, dispTop, dispW, dispH) = GetDeviceDisplayRect(hDevice);

            var logMaxXMap = new Dictionary<ushort, int>();
            var logMaxYMap = new Dictionary<ushort, int>();
            foreach (var vc in valCaps)
            {
                if (vc.UsagePage != HID_USAGE_PAGE_GENERIC) continue;
                if (vc.Anonymous.NotRange.Usage == USAGE_X && vc.LogicalMax > 0)
                    logMaxXMap[vc.LinkCollection] = vc.LogicalMax;
                if (vc.Anonymous.NotRange.Usage == USAGE_Y && vc.LogicalMax > 0)
                    logMaxYMap[vc.LinkCollection] = vc.LogicalMax;
            }

            var linkCollections = new HashSet<ushort>();
            foreach (var vc in valCaps)
                if (vc.UsagePage == HID_USAGE_PAGE_DIGITIZER || vc.UsagePage == HID_USAGE_PAGE_GENERIC)
                    linkCollections.Add(vc.LinkCollection);

            foreach (ushort lc in linkCollections)
            {
                uint x = 0, y = 0, contactId = 0;
                PInvoke.HidP_GetUsageValue(HIDP_REPORT_TYPE.HidP_Input, HID_USAGE_PAGE_GENERIC, lc,
                    USAGE_X, out x, preparsedHandle, reportBytes, reportLen);
                PInvoke.HidP_GetUsageValue(HIDP_REPORT_TYPE.HidP_Input, HID_USAGE_PAGE_GENERIC, lc,
                    USAGE_Y, out y, preparsedHandle, reportBytes, reportLen);
                PInvoke.HidP_GetUsageValue(HIDP_REPORT_TYPE.HidP_Input, HID_USAGE_PAGE_DIGITIZER, lc,
                    USAGE_CONTACT_ID, out contactId, preparsedHandle, reportBytes, reportLen);

                ushort[] usageList = new ushort[16];
                uint usageLen = (uint)usageList.Length;
                bool tipDown = false;
                var tipResult = PInvoke.HidP_GetUsages(HIDP_REPORT_TYPE.HidP_Input,
                    HID_USAGE_PAGE_DIGITIZER, lc, usageList.AsSpan(), ref usageLen,
                    preparsedHandle, reportBytes, reportLen);
                if (tipResult.Value >= 0)
                    for (uint ui = 0; ui < usageLen; ui++)
                        if (usageList[ui] == USAGE_TIP_SWITCH) { tipDown = true; break; }

                int rawX = (int)x, rawY = (int)y;
                int scaledX, scaledY;
                if (logMaxXMap.TryGetValue(lc, out int maxX) && maxX > 0 && dispW > 0)
                    scaledX = (int)Math.Clamp(dispLeft + (long)rawX * dispW / maxX, dispLeft, dispLeft + dispW - 1);
                else
                    scaledX = Math.Clamp(rawX, dispLeft, dispLeft + Math.Max(dispW - 1, 0));
                if (logMaxYMap.TryGetValue(lc, out int maxY) && maxY > 0 && dispH > 0)
                    scaledY = (int)Math.Clamp(dispTop + (long)rawY * dispH / maxY, dispTop, dispTop + dispH - 1);
                else
                    scaledY = Math.Clamp(rawY, dispTop, dispTop + Math.Max(dispH - 1, 0));
                //Console.WriteLine($"[HID] id={contactId} ({scaledX},{scaledY}) down={tipDown}");
                result.Add(new TouchContact
                {
                    Id   = (int)contactId,
                    X    = scaledX,
                    Y    = scaledY,
                    Down = tipDown,
                });
            }

            return result;
        }

        // -------------------------------------------------------------------------
        // Device display rect cache
        // -------------------------------------------------------------------------

        private unsafe (int left, int top, int w, int h) GetDeviceDisplayRect(HANDLE hDevice)
        {
            nint key = (nint)hDevice.Value;
            if (_deviceDisplayRectCache.TryGetValue(key, out var cached)) return cached;

            (int left, int top, int w, int h) rect;
            if (GetPointerDeviceRects(key, out _, out var dRect))
            {
                rect = (dRect.left, dRect.top, dRect.right - dRect.left, dRect.bottom - dRect.top);
            }
            else
            {
                int vx = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
                int vy = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
                int vw = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
                int vh = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN);
                rect = (vx, vy, vw, vh);
                Console.Error.WriteLine($"[HidTouchListener] GetPointerDeviceRects failed err={Marshal.GetLastWin32Error()}, using virtual screen as fallback");
            }

            _deviceDisplayRectCache[key] = rect;
            Console.WriteLine($"[HidTouchListener] Device 0x{key:X} → displayRect ({rect.left},{rect.top},{rect.w},{rect.h})");
            return rect;
        }

        // -------------------------------------------------------------------------
        // Preparsed data cache
        // -------------------------------------------------------------------------

        private unsafe nint GetPreparsedData(HANDLE hDevice)
        {
            if (_preparsedCache.TryGetValue(hDevice, out nint cached)) return cached;

            uint dataSize = 0;
            using var safeDevice = new SafeFileHandle((nint)hDevice.Value, false);
            PInvoke.GetRawInputDeviceInfo(safeDevice, (RAW_INPUT_DEVICE_INFO_COMMAND)RIDI_PREPARSEDDATA, default, ref dataSize);
            if (dataSize == 0) return 0;

            nint buf = Marshal.AllocHGlobal((int)dataSize);
            var dataSpan = new Span<byte>((void*)buf, (int)dataSize);
            if (PInvoke.GetRawInputDeviceInfo(safeDevice, (RAW_INPUT_DEVICE_INFO_COMMAND)RIDI_PREPARSEDDATA, dataSpan, ref dataSize) == uint.MaxValue)
            {
                Marshal.FreeHGlobal(buf);
                return 0;
            }

            _preparsedCache[hDevice] = buf;
            return buf;
        }

        private void FreePreparsedCache()
        {
            foreach (var ptr in _preparsedCache.Values)
                Marshal.FreeHGlobal(ptr);
            _preparsedCache.Clear();
        }
    }
}
