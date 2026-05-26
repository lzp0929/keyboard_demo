using System;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace KeyboardDemo
{
    internal static class GestureNotifier
    {
        private const string RegistryPath = @"Software\KeyboardDemo\KeyboardGesture";

        public static void Notify(int x, int y, int width, int height)
        {
            WriteRegistry(x, y, width, height);
            SendHotkey();
        }

        private static void WriteRegistry(int x, int y, int width, int height)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue("X",      x,      RegistryValueKind.DWord);
            key.SetValue("Y",      y,      RegistryValueKind.DWord);
            key.SetValue("Width",  width,  RegistryValueKind.DWord);
            key.SetValue("Height", height, RegistryValueKind.DWord);
        }

        private static unsafe void SendHotkey()
        {
            // Ctrl + Alt + E
            Span<INPUT> inputs = stackalloc INPUT[6];
            inputs[0] = Key(VIRTUAL_KEY.VK_CONTROL, 0);
            inputs[1] = Key(VIRTUAL_KEY.VK_MENU,    0);
            inputs[2] = Key(VIRTUAL_KEY.VK_E,       0);
            inputs[3] = Key(VIRTUAL_KEY.VK_E,       KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP);
            inputs[4] = Key(VIRTUAL_KEY.VK_MENU,    KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP);
            inputs[5] = Key(VIRTUAL_KEY.VK_CONTROL, KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP);

            PInvoke.SendInput(inputs, sizeof(INPUT));
        }

        private static INPUT Key(VIRTUAL_KEY vk, KEYBD_EVENT_FLAGS flags) => new()
        {
            type = INPUT_TYPE.INPUT_KEYBOARD,
            Anonymous = new INPUT._Anonymous_e__Union
            {
                ki = new KEYBDINPUT { wVk = vk, dwFlags = flags }
            }
        };
    }
}
