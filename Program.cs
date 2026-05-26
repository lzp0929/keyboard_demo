using System;
using KeyboardDemo;
using KeyboardDemo.HID;

var listener = new HidTouchListener();
var detector = new ThumbArcDetector();

detector.ArcGestureDetected += (_, e) =>
{
    Console.WriteLine(
        $"[ArcGestureDetected] rect=({e.RectOrigin.X},{e.RectOrigin.Y}) w={e.KeyboardWidth} h={e.KeyboardHeight} " +
        $"center=({e.ArcCenter.X:F0},{e.ArcCenter.Y:F0}) span={e.ArcSpanDeg:F1}°");
    GestureNotifier.Notify(e.RectOrigin.X, e.RectOrigin.Y, e.KeyboardWidth, e.KeyboardHeight);
};

detector.Attach(listener);
listener.Start();

Console.WriteLine("=== KeyboardDemo Phase 3: 圆弧拟合检测 ===");
Console.WriteLine("用单指在屏幕上画约 90° 弧后抬起，将打印拟合结果。按 Enter 退出。");
Console.ReadLine();

detector.Detach();
listener.Stop();
Console.WriteLine("Stopped.");
