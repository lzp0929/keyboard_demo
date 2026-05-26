using System;
using System.Threading;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace KeyboardDemo
{
    internal static class KeyboardPreviewWindow
    {
        private const uint  HoldMs  = 3000;
        private const nuint TimerId = 1;

        private static readonly uint FillColor = Rgb(0x42, 0x85, 0xF4); // 蓝

        private static readonly WNDPROC WndProcDelegate = WndProc;

        public static void Show(int x, int y, int width, int height)
        {
            var t = new Thread(() => RunWindow(x, y, width, height))
            {
                IsBackground = true,
                Name = "KeyboardPreview"
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        private static unsafe void RunWindow(int x, int y, int width, int height)
        {
            const string ClassName = "KeyboardPreviewWnd";

            var hInstSafe = PInvoke.GetModuleHandle((string?)null);
            var hInst     = new HINSTANCE(hInstSafe.DangerousGetHandle());

            // 把填充色挂在窗口类上，Windows 自动用它刷背景，无需手动调 FillRect
            var fillBrush = PInvoke.CreateSolidBrush(new COLORREF(FillColor));

            fixed (char* cls = ClassName + "\0")
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize        = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc   = WndProcDelegate,
                    hInstance     = hInst,
                    hbrBackground = fillBrush,
                    lpszClassName = cls,
                };
                PInvoke.RegisterClassEx(wc);
            }

            var hwnd = PInvoke.CreateWindowEx(
                WINDOW_EX_STYLE.WS_EX_LAYERED
                    | WINDOW_EX_STYLE.WS_EX_TRANSPARENT
                    | WINDOW_EX_STYLE.WS_EX_TOPMOST
                    | WINDOW_EX_STYLE.WS_EX_NOACTIVATE
                    | WINDOW_EX_STYLE.WS_EX_TOOLWINDOW,
                ClassName, "",
                WINDOW_STYLE.WS_POPUP,
                x, y, width, height,
                HWND.Null, null, hInstSafe, null);

            if (hwnd == HWND.Null) return;

            // 整窗 70% 不透明
            PInvoke.SetLayeredWindowAttributes(hwnd, new COLORREF(0), 180, LAYERED_WINDOW_ATTRIBUTES_FLAGS.LWA_ALPHA);
            PInvoke.ShowWindow(hwnd, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
            PInvoke.SetWindowPos(hwnd, new HWND((nint)(-1)), 0, 0, 0, 0,
                SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
            PInvoke.SetTimer(hwnd, TimerId, HoldMs, null);

            while (PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0) > 0)
            {
                PInvoke.TranslateMessage(msg);
                PInvoke.DispatchMessage(msg);
            }

            PInvoke.DeleteObject(new HGDIOBJ(fillBrush.Value));
        }

        private static LRESULT WndProc(HWND hwnd, uint msg, WPARAM wp, LPARAM lp)
        {
            if (msg == PInvoke.WM_TIMER)
            {
                PInvoke.KillTimer(hwnd, TimerId);
                PInvoke.DestroyWindow(hwnd);
                return new LRESULT(0);
            }

            if (msg == PInvoke.WM_DESTROY)
            {
                PInvoke.PostQuitMessage(0);
                return new LRESULT(0);
            }

            return PInvoke.DefWindowProc(hwnd, msg, wp, lp);
        }

        private static uint Rgb(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));
    }
}
