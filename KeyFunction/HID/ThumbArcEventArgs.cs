using System;

namespace KeyboardDemo.HID
{
    internal sealed class ThumbArcEventArgs : EventArgs
    {
        /// <summary>键盘宽度，等于圆弧半径（像素）。</summary>
        public int KeyboardWidth  { get; init; }
        /// <summary>键盘高度 = Width × KeyboardAspectRatio。</summary>
        public int KeyboardHeight { get; init; }
        /// <summary>键盘矩形的窗口左上角坐标（屏幕坐标，即 CreateWindowEx 传入的 x/y）。</summary>
        public (int X, int Y) RectOrigin { get; init; }
        /// <summary>键盘矩形中不贴屏幕边缘的那个顶点（屏幕坐标）。</summary>
        public (int X, int Y) InnerVertex { get; init; }
        /// <summary>拟合圆弧的圆心（屏幕坐标，约等于键盘锚定角）。</summary>
        public (double X, double Y) ArcCenter { get; init; }
        /// <summary>圆弧扫过的角度（度）。</summary>
        public double ArcSpanDeg { get; init; }
    }
}
