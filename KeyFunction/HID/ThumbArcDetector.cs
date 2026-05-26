// ThumbArcDetector.cs — Phase 3: 圆弧拟合与检测
//
// 状态机：
//   Idle     → 检测到 1 根活跃手指落下 → Recording
//   Recording → 手指抬起 → TryFitArc → 有效时触发 ArcGestureDetected
//   Recording → 活跃手指数 > 1 → Idle（取消）
//   Recording → 超过 MaxGestureMs → Idle（超时取消）
//
// 幽灵触点过滤：连续 GhostFrames 帧坐标偏移 < GhostMovePx 的触点视为幽灵，不计入活跃指数。

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace KeyboardDemo.HID
{
    internal sealed class ThumbArcDetector : IDisposable
    {
        // ---- 采集参数 ----
        private const int MaxGestureMs       = 2000;
        private const int MinGestureMs       = 150;
        private const int SampleIntervalMs   = 30;
        private const int GhostMovePx        = 5;
        private const int GhostStillMs       = 300; // 静止超过此时间视为幽灵触点
        private const int ContactTimeoutMs   = 500; // 超过此时间未出现则从历史中移除
        private const int EdgeDeadZonePx     = 30;  // OS 边缘手势触发带约 20px，保留 30px 死区
        private const double GestureEdgeZone  = 0.25; // 起点须在屏幕宽/高 25% 以内才开始录制
        private const int InactivityMs       = 200; // 静止超过此时间视为手指已抬起（兼容不发 tip-up 的设备）
        private const int InactivityMovePx   = 20;  // 静止判定阈值（大于 ghost 阈值，容忍设备抖动）
        private const int MaxFrameJumpPx     = 100; // 单帧位移超过此值视为硬件跳点，忽略本帧
        private const int BigJumpPx          = 400; // 单帧位移超过此值，有足够采样点时立即触发拟合（兼容下屏幽灵坐标）

        // ---- 拟合验证参数 ----
        private const int    MinPoints           = 6;
        private const int    MinRadiusPx         = 80;
        private const int    MaxRadiusPx         = 800;
        private const double MinArcDeg           = 30.0;
        private const double MaxArcDeg           = 150.0;
        private const double MaxFitErrorRatio    = 0.35;
        private const double KeyboardAspectRatio = 1.0 / 1.75;  // 高÷宽，长宽比 1.75:1
        private const int    DebounceMs          = 400;

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(nint hMonitor, int dpiType, out uint dpiX, out uint dpiY);

        public event EventHandler<ThumbArcEventArgs>? ArcGestureDetected;

        private HidTouchListener? _source;
        private System.Threading.Timer? _watchdog;

        // ---- 状态 ----
        private int  _state;
        private int  _trackedId;
        private long _startTick;
        private long _lastSampleTick;
        private long _lastDetectTick;
        private long _lastMoveTick;
        private (int X, int Y) _lastMovePos;
        private int  _consecutiveJumps;

        private readonly List<(int X, int Y, long T)> _points = new();

        // ---- 幽灵触点追踪 ----
        // lastMoveTick：最后一次位移 >= GhostMovePx 的时刻；lastSeenTick：最后出现的时刻
        private readonly Dictionary<int, (int x, int y, long lastMoveTick, long lastSeenTick)> _contactHistory = new();

        private readonly object _lock = new();

        public void Attach(HidTouchListener source)
        {
            _source = source;
            source.TouchFrame += OnTouchFrame;
            _watchdog = new System.Threading.Timer(WatchdogTick, null, 200, 200);
        }

        public void Detach()
        {
            _watchdog?.Dispose();
            _watchdog = null;
            if (_source != null)
            {
                _source.TouchFrame -= OnTouchFrame;
                _source = null;
            }
        }

        public void Dispose() => Detach();

        private void WatchdogTick(object? _)
        {
            lock (_lock)
            {
                if (_state != 1) return;
                long now = Environment.TickCount64;

                if (now - _startTick > MaxGestureMs)
                {
                    Console.WriteLine("[ThumbArcDetector] Watchdog: timeout, triggering fit.");
                    OnFingerUp(now);
                    return;
                }

                if (_points.Count >= MinPoints && now - _lastMoveTick > InactivityMs)
                {
                    Console.WriteLine($"[ThumbArcDetector] Watchdog: inactivity {now - _lastMoveTick}ms, triggering fit.");
                    OnFingerUp(now);
                }
            }
        }

        // -------------------------------------------------------------------------

        private void OnTouchFrame(object? sender, TouchFrameEventArgs e)
        {
            var active = FilterActiveContacts(e.Contacts);

            lock (_lock)
            {
                long now = Environment.TickCount64;

                switch (_state)
                {
                    case 0: // Idle
                        if (active.Count == 0)
                        {
                            // 有原始触摸帧但全被幽灵过滤掉了——配合 [TouchFilter] 日志排查
                            if (e.Contacts.Any(c => c.Down))
                                Console.WriteLine($"[ThumbArcDetector] Idle: {e.Contacts.Count(c => c.Down)} raw down contact(s) all ghost-filtered.");
                        }
                        else if (active.Count == 1)
                        {
                            var c = active[0];
                            if (IsOnScreenEdge(c.X, c.Y))
                            {
                                Console.WriteLine($"[ThumbArcDetector] Idle: id={c.Id} ({c.X},{c.Y}) on screen edge, skipped.");
                                break;
                            }
                            if (!IsNearScreenEdge(c.X, c.Y))
                            {
                                Console.WriteLine($"[ThumbArcDetector] Idle: id={c.Id} ({c.X},{c.Y}) too far from edge, skipped.");
                                break;
                            }
                            _trackedId      = c.Id;
                            _startTick      = now;
                            _lastSampleTick = now;
                            _lastMoveTick   = now;
                            _lastMovePos    = (c.X, c.Y);
                            _points.Clear();
                            _points.Add((c.X, c.Y, now));
                            _state = 1;
                            Console.WriteLine($"[ThumbArcDetector] Recording start id={c.Id} ({c.X},{c.Y})");
                        }
                        else
                        {
                            // 2+ 根手指同时在 Idle 状态，打印所有 ID，帮助判断幽灵触点是否混入
                            Console.WriteLine($"[ThumbArcDetector] Idle: {active.Count} contacts, not starting. [{string.Join(" ", active.Select(c => $"id={c.Id}({c.X},{c.Y})"))}]");
                        }
                        break;

                    case 1: // Recording
                        if (now - _startTick > MaxGestureMs)
                        {
                            Console.WriteLine("[ThumbArcDetector] Timeout, trying fit.");
                            OnFingerUp(now);
                            break;
                        }

                        if (active.Count > 1)
                        {
                            Console.WriteLine($"[ThumbArcDetector] Multi-finger ({active.Count}), cancelled. tracked={_trackedId} all=[{string.Join(" ", active.Select(c => $"id={c.Id}({c.X},{c.Y})"))}]");
                            Reset();
                            break;
                        }

                        bool found = false;
                        TouchContact tracked = default;
                        foreach (var c in active)
                            if (c.Id == _trackedId) { tracked = c; found = true; break; }

                        if (!found)
                        {
                            // 判断是真正抬手还是被幽灵过滤掉了
                            bool ghostFiltered = e.Contacts.Any(c => c.Down && c.Id == _trackedId);
                            Console.WriteLine($"[ThumbArcDetector] Tracked id={_trackedId} lost. ghostFiltered={ghostFiltered} active=[{string.Join(" ", active.Select(c => $"id={c.Id}"))}]");
                            OnFingerUp(now);
                            break;
                        }

                        // 更新静止检测
                        int moveDx = Math.Abs(tracked.X - _lastMovePos.X);
                        int moveDy = Math.Abs(tracked.Y - _lastMovePos.Y);
                        if (moveDx + moveDy > MaxFrameJumpPx)
                        {
                            _consecutiveJumps++;
                            int jumpPx = moveDx + moveDy;
                            Console.WriteLine($"[ThumbArcDetector] Jump {jumpPx}px, frame skipped (#{_consecutiveJumps}).");
                            if (_points.Count >= MinPoints &&
                                (_consecutiveJumps >= 3 || now - _lastMoveTick > InactivityMs || jumpPx > BigJumpPx))
                            {
                                Console.WriteLine($"[ThumbArcDetector] Lift detected (jumps={_consecutiveJumps} idle={now-_lastMoveTick}ms jump={jumpPx}px), triggering fit.");
                                OnFingerUp(now);
                            }
                            break;
                        }
                        _consecutiveJumps = 0;
                        if (moveDx + moveDy > InactivityMovePx)
                        {
                            _lastMoveTick = now;
                            _lastMovePos  = (tracked.X, tracked.Y);
                        }
                        else if (now - _lastMoveTick > InactivityMs && _points.Count >= MinPoints)
                        {
                            Console.WriteLine($"[ThumbArcDetector] Inactivity {now - _lastMoveTick}ms, triggering fit.");
                            OnFingerUp(now);
                            break;
                        }

                        // 每 ~10 帧打印一次移动量，帮助调试下屏静止检测
                        if (_points.Count % 10 == 1)
                            Console.WriteLine($"[ThumbArcDetector] dbg pos=({tracked.X},{tracked.Y}) move={moveDx+moveDy}px idle={now-_lastMoveTick}ms pts={_points.Count}");

                        if (now - _lastSampleTick >= SampleIntervalMs)
                        {
                            _points.Add((tracked.X, tracked.Y, now));
                            _lastSampleTick = now;
                        }
                        break;
                }
            }
        }

        private void OnFingerUp(long now)
        {
            long duration = now - _startTick;
            Console.WriteLine($"[ThumbArcDetector] Finger up. duration={duration}ms points={_points.Count}");

            if (duration < MinGestureMs || _points.Count < MinPoints)
            {
                Console.WriteLine($"[ThumbArcDetector] Too short, ignored. id={_trackedId} duration={duration}ms pts={_points.Count} <<< PHANTOM SUSPECT");
                Reset();
                return;
            }

            if (now - _lastDetectTick < DebounceMs)
            {
                Console.WriteLine("[ThumbArcDetector] Debounce, ignored.");
                Reset();
                return;
            }

            if (TryFitArc(_points, out var args))
            {
                _lastDetectTick = now;
                Console.WriteLine(
                    $"[ThumbArcDetector] ArcDetected radius={args!.KeyboardWidth} " +
                    $"center=({args.ArcCenter.X:F0},{args.ArcCenter.Y:F0}) " +
                    $"span={args.ArcSpanDeg:F1}° origin=({args.RectOrigin.X},{args.RectOrigin.Y}) inner=({args.InnerVertex.X},{args.InnerVertex.Y})");
                ArcGestureDetected?.Invoke(this, args);
            }
            else
            {
                Console.WriteLine("[ThumbArcDetector] Arc fit failed, ignored.");
            }

            Reset();
        }

        private void Reset()
        {
            _state            = 0;
            _trackedId        = 0;
            _consecutiveJumps = 0;
            _points.Clear();
        }

        // -------------------------------------------------------------------------
        // 圆弧拟合与验证
        // -------------------------------------------------------------------------

        private static unsafe bool TryFitArc(List<(int X, int Y, long T)> pts, out ThumbArcEventArgs? args)
        {
            args = null;

            // 裁掉头部静止簇：手指按下后短暂静止再滑动时，静止点会把圆半径拉到极大值。
            // 找到第一个离 pts[0] 超过 InactivityMovePx 的点，从那里开始拟合。
            int fitStart = 0;
            for (int i = 1; i < pts.Count; i++)
            {
                if (Math.Abs(pts[i].X - pts[0].X) + Math.Abs(pts[i].Y - pts[0].Y) > InactivityMovePx)
                {
                    fitStart = i;
                    break;
                }
            }
            var fitPts = fitStart > 0 ? pts.GetRange(fitStart, pts.Count - fitStart) : pts;
            if (fitPts.Count < MinPoints) return false;

            // 提前获取显示器信息，用于屏幕相对半径校验和键盘位置计算
            var startPt = pts[0];
            var hMon = PInvoke.MonitorFromPoint(new System.Drawing.Point(startPt.X, startPt.Y),
                                                MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
            MONITORINFO mi = new() { cbSize = (uint)sizeof(MONITORINFO) };
            PInvoke.GetMonitorInfo(hMon, &mi);
            int monW  = mi.rcMonitor.right  - mi.rcMonitor.left;
            int monH  = mi.rcMonitor.bottom - mi.rcMonitor.top;
            int workW = mi.rcWork.right  - mi.rcWork.left;
            int workH = mi.rcWork.bottom - mi.rcWork.top;

            // 取 10%/50%/90% 分位点做外接圆，避开头尾异常跳点
            var p1 = fitPts[Math.Max(0, (int)(fitPts.Count * 0.10))];
            var p2 = fitPts[(int)(fitPts.Count * 0.50)];
            var p3 = fitPts[Math.Min(fitPts.Count - 1, (int)(fitPts.Count * 0.90))];

            double ax = p2.X - p1.X, ay = p2.Y - p1.Y;
            double bx = p3.X - p1.X, by = p3.Y - p1.Y;
            double D  = 2.0 * (ax * by - ay * bx);
            if (Math.Abs(D) < 1e-6) return false; // 三点共线

            double a2 = ax * ax + ay * ay;
            double b2 = bx * bx + by * by;
            double cx = p1.X + (by * a2 - ay * b2) / D;
            double cy = p1.Y + (ax * b2 - bx * a2) / D;
            double R  = Math.Sqrt((cx - p1.X) * (cx - p1.X) + (cy - p1.Y) * (cy - p1.Y));

            // 1. 半径范围：用屏幕宽度的相对比例，自动适配不同 DPI / 分辨率
            //    minR ≈ 屏幕宽 5%，maxR ≈ 屏幕宽 50%
            int minR = monW / 20;
            int maxR = monW / 2;
            if (R < minR || R > maxR)
            {
                Console.WriteLine($"[ThumbArcDetector] Radius {R:F0}px out of range [{minR},{maxR}] (screen {monW}px wide).");
                return false;
            }

            // 2. P80 拟合误差
            var errRatios = new double[fitPts.Count];
            for (int i = 0; i < fitPts.Count; i++)
            {
                double dx = fitPts[i].X - cx, dy = fitPts[i].Y - cy;
                errRatios[i] = Math.Abs(Math.Sqrt(dx * dx + dy * dy) - R) / R;
            }
            Array.Sort(errRatios);
            int p80Idx = Math.Clamp((int)Math.Ceiling(fitPts.Count * 0.80) - 1, 0, errRatios.Length - 1);
            double p80 = errRatios[p80Idx];
            if (p80 > MaxFitErrorRatio)
            {
                Console.WriteLine($"[ThumbArcDetector] P80 fit error {p80:F3} > {MaxFitErrorRatio}.");
                return false;
            }

            // 3. 弧度范围（处理±π 跨越）
            double startAngle = Math.Atan2(p1.Y - cy, p1.X - cx);
            double endAngle   = Math.Atan2(p3.Y - cy, p3.X - cx);
            double span       = endAngle - startAngle;
            while (span >  Math.PI) span -= 2 * Math.PI;
            while (span < -Math.PI) span += 2 * Math.PI;
            double spanDeg = Math.Abs(span) * 180.0 / Math.PI;
            if (spanDeg < MinArcDeg || spanDeg > MaxArcDeg)
            {
                Console.WriteLine($"[ThumbArcDetector] Arc span {spanDeg:F1}° out of range [{MinArcDeg},{MaxArcDeg}].");
                return false;
            }

            // 4. 单调性：展开角度序列后 80% 以上相邻差同号
            var angles = new double[fitPts.Count];
            for (int i = 0; i < fitPts.Count; i++)
                angles[i] = Math.Atan2(fitPts[i].Y - cy, fitPts[i].X - cx);
            for (int i = 1; i < angles.Length; i++)
            {
                double d = angles[i] - angles[i - 1];
                while (d >  Math.PI) d -= 2 * Math.PI;
                while (d < -Math.PI) d += 2 * Math.PI;
                angles[i] = angles[i - 1] + d;
            }
            int posCount = 0, negCount = 0;
            for (int i = 1; i < angles.Length; i++)
            {
                double delta = angles[i] - angles[i - 1];
                if      (delta > 0) posCount++;
                else if (delta < 0) negCount++;
            }
            int totalDiffs = angles.Length - 1;
            int dominant   = Math.Max(posCount, negCount);
            if (totalDiffs > 0 && (double)dominant / totalDiffs < 0.80)
            {
                Console.WriteLine($"[ThumbArcDetector] Monotonicity fail: pos={posCount} neg={negCount}/{totalDiffs}.");
                return false;
            }

            // 5. 键盘位置：锚定在最近屏幕角落（显示器信息已在函数开头获取）
            bool rightHalf  = startPt.X > mi.rcMonitor.left + monW / 2.0;
            bool bottomHalf = startPt.Y > mi.rcMonitor.top  + monH / 2.0;

            // 坐标均为物理像素（PerMonitorV2），键盘物理宽度 = 弧线物理半径
            int keyW = (int)Math.Round(R);
            int keyH = (int)Math.Round(R * KeyboardAspectRatio);
            keyW = Math.Min(keyW, workW);
            keyH = Math.Min(keyH, workH);
            int fvX = rightHalf  ? mi.rcWork.right  - keyW : mi.rcWork.left;
            int fvY = bottomHalf ? mi.rcWork.bottom - keyH : mi.rcWork.top;

            // 防止矩形因半径过大或起点偏移而跨出当前屏幕工作区
            fvX = Math.Clamp(fvX, mi.rcWork.left, mi.rcWork.right  - keyW);
            fvY = Math.Clamp(fvY, mi.rcWork.top,  mi.rcWork.bottom - keyH);

            int ivX = rightHalf  ? fvX        : fvX + keyW;
            int ivY = bottomHalf ? fvY        : fvY + keyH;

            // 输出转为逻辑像素，供下游 DPI-unaware 键盘程序使用
            GetDpiForMonitor((nint)hMon.Value, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out uint _);
            double scale = dpiX / 96.0;
            int outX = (int)Math.Round(fvX / scale);
            int outY = (int)Math.Round(fvY / scale);
            int outW = (int)Math.Round(keyW / scale);
            int outH = (int)Math.Round(keyH / scale);

            args = new ThumbArcEventArgs
            {
                KeyboardWidth  = outW,
                KeyboardHeight = outH,
                RectOrigin     = (outX, outY),
                InnerVertex    = ((int)Math.Round(ivX / scale), (int)Math.Round(ivY / scale)),
                ArcCenter      = (cx, cy),
                ArcSpanDeg     = spanDeg,
            };
            return true;
        }

        // -------------------------------------------------------------------------
        // 屏幕边缘死区（避开 OS 边缘手势触发带）
        // -------------------------------------------------------------------------

        private static bool IsOnScreenEdge(int x, int y)
        {
            int vx = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
            int vy = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
            int vw = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
            int vh = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN);
            return x <= vx + EdgeDeadZonePx
                || x >= vx + vw - EdgeDeadZonePx
                || y <= vy + EdgeDeadZonePx
                || y >= vy + vh - EdgeDeadZonePx;
        }

        // 起点必须在当前显示器边缘 GestureEdgeZone 范围内才允许录制
        private static unsafe bool IsNearScreenEdge(int x, int y)
        {
            var hMon = PInvoke.MonitorFromPoint(new System.Drawing.Point(x, y),
                                                MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
            MONITORINFO mi = new() { cbSize = (uint)sizeof(MONITORINFO) };
            PInvoke.GetMonitorInfo(hMon, &mi);
            int monW  = mi.rcMonitor.right  - mi.rcMonitor.left;
            int monH  = mi.rcMonitor.bottom - mi.rcMonitor.top;
            int zoneX = (int)(monW * GestureEdgeZone);
            int zoneY = (int)(monH * GestureEdgeZone);
            return x <  mi.rcMonitor.left   + zoneX
                || x >= mi.rcMonitor.right  - zoneX
                || y <  mi.rcMonitor.top    + zoneY
                || y >= mi.rcMonitor.bottom - zoneY;
        }

        // -------------------------------------------------------------------------
        // 幽灵触点过滤
        // -------------------------------------------------------------------------

        private List<TouchContact> FilterActiveContacts(IReadOnlyList<TouchContact> contacts)
        {
            long now = Environment.TickCount64;

            foreach (var c in contacts)
            {
                if (!c.Down) continue;

                if (_contactHistory.TryGetValue(c.Id, out var hist))
                {
                    int moved = Math.Abs(c.X - hist.x) + Math.Abs(c.Y - hist.y);
                    long lastMoveTick = moved >= GhostMovePx ? now : hist.lastMoveTick;
                    _contactHistory[c.Id] = (c.X, c.Y, lastMoveTick, now);
                }
                else
                {
                    _contactHistory[c.Id] = (c.X, c.Y, now, now);
                }
            }

            // 明确抬手（Down=false）立即移除；超时未出现的延迟移除
            // 不再"本条消息缺席就删"，避免双屏消息交替时跨设备互相清掉对方触点
            foreach (var c in contacts)
                if (!c.Down) _contactHistory.Remove(c.Id);
            foreach (var id in _contactHistory.Keys.ToList())
                if (now - _contactHistory[id].lastSeenTick > ContactTimeoutMs)
                    _contactHistory.Remove(id);

            // 打印幽灵过滤情况
            foreach (var c in contacts)
            {
                if (!c.Down) continue;
                if (_contactHistory.TryGetValue(c.Id, out var h) && now - h.lastMoveTick >= GhostStillMs)
                    Console.WriteLine($"[TouchFilter] id={c.Id} ghost-filtered stillMs={now - h.lastMoveTick} pos=({c.X},{c.Y})");
            }

            return contacts
                .Where(c => c.Down
                    && _contactHistory.TryGetValue(c.Id, out var h)
                    && now - h.lastMoveTick < GhostStillMs)
                .GroupBy(c => c.Id)
                .Select(g => g.First())
                .ToList();
        }
    }
}
