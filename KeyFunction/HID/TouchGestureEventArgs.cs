using System;
using System.Collections.Generic;

namespace KeyboardDemo.HID
{
    internal readonly struct TouchContact
    {
        public int  Id   { get; init; }
        public int  X    { get; init; }
        public int  Y    { get; init; }
        public bool Down { get; init; }
    }

    internal sealed class TouchFrameEventArgs : EventArgs
    {
        public IReadOnlyList<TouchContact> Contacts { get; }
        public TouchFrameEventArgs(IReadOnlyList<TouchContact> contacts) => Contacts = contacts;
    }
}
