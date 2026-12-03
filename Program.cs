using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SpinCursor;

// 跟着移动方向转的鼠标指针：置顶、透明、点击穿透的分层窗口画一个箭头，
// 箭头尖端始终压在真实光标的热点上；系统的普通箭头换成全透明的，退出时还原。
static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--restore"))
        {
            SystemCursor.Restore();
            return;
        }

        // 调试：把截到的箭头存成 png 看看对不对
        var dump = args.FirstOrDefault(a => a.StartsWith("--dump-cursor="));
        if (dump != null)
        {
            // 主程序在跑时系统箭头是透明的，这里一还原就和它打架，直接拒绝
            using (var running = new Mutex(false, "SpinCursor.SingleInstance", out bool created))
                if (!created) { Environment.ExitCode = 2; return; }
            SystemCursor.Restore();
            var c = CursorImage.CaptureArrow();
            if (c == null) { Environment.ExitCode = 1; return; }
            c.Bitmap.Save(dump[14..], System.Drawing.Imaging.ImageFormat.Png);
            File.WriteAllText(dump[14..] + ".txt", $"{c.Bitmap.Width}x{c.Bitmap.Height} hot=({c.HotX},{c.HotY}) axis={c.Axis:F1} spread={c.EdgeSpread:F1}");
            return;
        }

        bool hide = !args.Contains("--no-hide");
        int exitAfter = args.Select(a => a.StartsWith("--exit-after=") && int.TryParse(a[13..], out var ms) ? ms : 0)
                            .FirstOrDefault(ms => ms > 0);

        using var mutex = new Mutex(true, "SpinCursor.SingleInstance", out bool first);
        if (!first) return;

        ApplicationConfiguration.Initialize();

        // 不管怎么退出都把系统光标还原
        Application.ApplicationExit += (_, _) => SystemCursor.Restore();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SystemCursor.Restore();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => SystemCursor.Restore();
        Application.ThreadException += (_, e) => { SystemCursor.Restore(); MessageBox.Show(e.Exception.ToString(), "SpinCursor"); Application.Exit(); };
        Microsoft.Win32.SystemEvents.SessionEnding += (_, _) => SystemCursor.Restore();

        using var overlay = new Overlay(hide);
        if (exitAfter > 0)
        {
            var t = new System.Windows.Forms.Timer { Interval = exitAfter };
            t.Tick += (_, _) => Application.Exit();
            t.Start();
        }
        Application.Run(overlay);
    }
}

sealed class Overlay : Form
{
    readonly float IdleAngle = -135f;     // 静止时箭头的朝向；用自己的指针时按图算
    const float MoveStart = 160f;         // px/s，超过算开始动
    const float MoveStop = 60f;           // px/s，低于算停了（滞回，免得在门槛附近来回切）
    const double IdleDelay = 0.30;        // 停下多久后回正
    const float SpringHz = 3.2f;          // 转向弹簧频率，越大越跟手
    static readonly bool FullRotate = false;       // true = 箭头尖整个对准移动方向；false = 按左右 / 上下切四个姿势
    const float SwitchSpeed = 150f;       // px/s，这个方向上的分速度超过它才切姿势
    readonly float Wing = 45f;            // 箭头两条边的夹角；用自己的指针时按图量

    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly NotifyIcon _tray;
    readonly HashSet<IntPtr> _arrowHandles = new();
    readonly object _sync = new();
    readonly float _scale;
    readonly int _size;
    readonly Native.Surface _surface;
    readonly CursorImage? _cursor; // 用户自己的箭头样式；截不到时退回画的飞镖箭头

    IntPtr _hwnd;
    Thread? _loop;
    volatile bool _stop;

    bool _hideSystem;
    Native.POINT _last;
    double _lastT, _lastMoveT;
    bool _moving;
    float _vx, _vy;
    float _angle, _angVel, _target;
    float _drawnAngle = float.NaN;
    bool _right, _down; // 当前姿势：横向往右了没有、纵向往下了没有
    Native.POINT _drawnPos;
    bool _shown;
    bool _systemLent; // 被盖住时临时把系统箭头还回去了

    public Overlay(bool hideSystem)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;

        _scale = Native.GetDpiForSystem() / 96f;

        // 先还原一次（上次被强杀的话箭头还是透明的），再把系统当前的箭头截下来
        SystemCursor.Restore();
        _cursor = CursorImage.CaptureArrow();
        if (_cursor != null)
        {
            // 绕热点转，画布要装得下以热点为圆心、到最远角的那个圆
            var b = _cursor.Bitmap;
            float r = new[] { (0, 0), (b.Width, 0), (0, b.Height), (b.Width, b.Height) }
                .Max(c => MathF.Sqrt(MathF.Pow(c.Item1 - _cursor.HotX, 2) + MathF.Pow(c.Item2 - _cursor.HotY, 2)));
            _size = 2 * ((int)MathF.Ceiling(r) + 3);
            IdleAngle = _cursor.Axis;
            Wing = _cursor.EdgeSpread;
        }
        else
        {
            _size = 2 * (int)Math.Ceiling(40 * _scale);
        }
        _angle = _target = IdleAngle;
        _surface = new Native.Surface(_size);
        Size = new Size(_size, _size);

        _arrowHandles.Add(Native.LoadCursor(IntPtr.Zero, Native.IDC_ARROW));

        var menu = new ContextMenuStrip();
        var toggle = new ToolStripMenuItem("隐藏系统箭头") { CheckOnClick = true, Checked = hideSystem };
        toggle.CheckedChanged += (_, _) => SetHideSystem(toggle.Checked);
        menu.Items.Add(toggle);
        menu.Items.Add("退出", null, (_, _) => Application.Exit());
        _tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "SpinCursor", ContextMenuStrip = menu, Visible = true };

        SetHideSystem(hideSystem);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW
                        | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            return cp;
        }
    }

    // 渲染放在单独线程，用 DwmFlush 卡着屏幕合成的节奏走，一帧画一次；
    // WinForms 的 Timer 精度只有 15.6ms，跟刷新率对不齐，看着会一顿一顿
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _hwnd = Handle;
        Native.GetCursorPos(out _last);
        _lastT = _clock.Elapsed.TotalSeconds;
        _loop = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "SpinCursor.Render" };
        _loop.Start();
    }

    void Loop()
    {
        while (!_stop)
        {
            if (Native.DwmFlush() != 0) Thread.Sleep(8); // DWM 不可用时退回固定间隔
            if (_stop) break;
            lock (_sync) Tick();
        }
    }

    void SetHideSystem(bool hide)
    {
        lock (_sync)
        {
            _hideSystem = hide;
            _systemLent = false;
            if (hide) SystemCursor.HideArrow(); else SystemCursor.Restore();
            // SetSystemCursor 只换内容不换句柄，这里再取一次保险
            _arrowHandles.Add(Native.LoadCursor(IntPtr.Zero, Native.IDC_ARROW));
        }
    }

    void Tick()
    {
        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(now - _lastT, 1e-3, 0.05);
        _lastT = now;

        Native.GetCursorPos(out var p);

        // 平滑速度，避免一两个像素的抖动让箭头乱晃
        float ivx = (p.X - _last.X) / dt, ivy = (p.Y - _last.Y) / dt;
        _last = p;
        float k = 1f - MathF.Exp(-dt / 0.06f);
        _vx += (ivx - _vx) * k;
        _vy += (ivy - _vy) * k;

        float speed = MathF.Sqrt(_vx * _vx + _vy * _vy);
        if (_moving = _moving ? speed > MoveStop : speed > MoveStart)
        {
            if (FullRotate)
            {
                _target = MathF.Atan2(_vy, _vx) * 180f / MathF.PI;
            }
            else
            {
                // 横向、纵向各记一个状态，只在这个方向的分速度够大、且占了一定比例时才切；
                // 没在这个方向上动就保持原来的，所以纯往右走 = 右 + 上（默认）
                if (MathF.Abs(_vx) > SwitchSpeed && MathF.Abs(_vx) > 0.35f * speed) _right = _vx > 0;
                if (MathF.Abs(_vy) > SwitchSpeed && MathF.Abs(_vy) > 0.35f * speed) _down = _vy > 0;
                _target = IdleAngle + Pose(_right, _down);
            }
            _lastMoveT = now;
        }
        else if (now - _lastMoveT > IdleDelay)
        {
            _target = IdleAngle;
            _right = _down = false;
        }

        // 临界阻尼弹簧：起步和收尾都是缓的，不会像线性插值那样一开始就猛甩
        float w0 = 2f * MathF.PI * SpringHz;
        float diff = ((_target - _angle) % 360f + 540f) % 360f - 180f; // 走最短的那一边
        _angVel += (w0 * w0 * diff - 2f * w0 * _angVel) * dt;
        _angle += _angVel * dt;
        _angle = (_angle % 360f + 360f) % 360f;

        // 后弹出的置顶窗口（右键菜单、托盘弹窗等）会压在上面，每帧抢回最上层
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_TOPMOST_ONLY);

        // 开始菜单、搜索、通知中心、Alt+Tab 在更高的层，普通程序压不过；
        // 鼠标在这些窗口上时把系统箭头还回来，不然那里就没光标了
        bool covered = IsCoveredAt(p);
        if (_hideSystem)
        {
            if (covered && !_systemLent) { SystemCursor.Restore(); _systemLent = true; }
            else if (!covered && _systemLent) { SystemCursor.HideArrow(); _systemLent = false; }
        }

        bool visible = !covered && ShouldShow();
        if (!visible)
        {
            if (_shown) { Native.ShowWindowAsync(_hwnd, Native.SW_HIDE); _shown = false; }
            return;
        }

        if (!_shown || p.X != _drawnPos.X || p.Y != _drawnPos.Y || float.IsNaN(_drawnAngle) || MathF.Abs(_angle - _drawnAngle) > 0.1f)
        {
            Render(p);
            _drawnPos = p;
            _drawnAngle = _angle;
        }
        if (!_shown) { Native.ShowWindowAsync(_hwnd, Native.SW_SHOWNOACTIVATE); _shown = true; }
    }

    static readonly HashSet<string> ShellBandClasses = new(StringComparer.Ordinal)
    {
        "Windows.UI.Core.CoreWindow",          // 开始菜单、搜索、通知中心
        "XamlExplorerHostIslandWindow",        // Alt+Tab、任务视图、部分任务栏弹窗
        "TopLevelWindowForOverflowXamlIsland", // 托盘溢出区
        "Shell_InputSwitchTopLevelWindow",     // 输入法切换
    };

    // 鼠标下的顶层窗口在我们上面（抢完置顶还在上面）就算被盖住
    bool IsCoveredAt(Native.POINT p)
    {
        var hit = Native.WindowFromPoint(p); // 点击穿透的窗口会被跳过，拿到的不会是自己
        if (hit == IntPtr.Zero) return false;
        var root = Native.GetAncestor(hit, Native.GA_ROOT);
        if (root == IntPtr.Zero || root == _hwnd) return false;

        if (ShellBandClasses.Contains(Native.ClassName(root))) return true;

        var h = Native.GetWindow(_hwnd, Native.GW_HWNDPREV);
        for (int i = 0; h != IntPtr.Zero && i < 2000; i++, h = Native.GetWindow(h, Native.GW_HWNDPREV))
            if (h == root) return true;
        return false;
    }

    // 只在系统正显示普通箭头时出现；输入框的 I 形、拖拽的双向箭头、游戏隐藏光标时都让开
    bool ShouldShow()
    {
        var ci = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref ci)) return false;
        if ((ci.flags & Native.CURSOR_SHOWING) == 0) return false;
        return _arrowHandles.Contains(ci.hCursor);
    }

    void Render(Native.POINT p)
    {
        if (_cursor != null)
        {
            using var g = Graphics.FromImage(_surface.Bitmap);
            g.Clear(Color.Transparent);
            // 原图本来就指向左上，静止时不转；接近静止时吸附到 0，保证像素对齐不发虚
            float rot = ((_angle - IdleAngle) % 360f + 540f) % 360f - 180f;
            if (MathF.Abs(rot) > 0.3f)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
            }
            else
            {
                rot = 0;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
            }
            g.TranslateTransform(_size / 2, _size / 2);
            g.RotateTransform(rot);
            g.DrawImage(_cursor.Bitmap, -_cursor.HotX, -_cursor.HotY, _cursor.Bitmap.Width, _cursor.Bitmap.Height);
        }
        else using (var g = Graphics.FromImage(_surface.Bitmap))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var path = ArrowPath();

            // 阴影：屏幕坐标系里往右下偏一点
            g.TranslateTransform(_size / 2f + 1.2f * _scale, _size / 2f + 2f * _scale);
            g.RotateTransform(_angle);
            g.ScaleTransform(_scale, _scale);
            using (var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                g.FillPath(shadow, path);

            g.ResetTransform();
            g.TranslateTransform(_size / 2f, _size / 2f);
            g.RotateTransform(_angle);
            g.ScaleTransform(_scale, _scale);
            using (var fill = new SolidBrush(Color.FromArgb(255, 28, 28, 30)))
                g.FillPath(fill, path);
            using (var pen = new Pen(Color.White, 1.6f) { LineJoin = LineJoin.Round })
                g.DrawPath(pen, path);
        }

        _surface.Present(_hwnd, p.X - _size / 2, p.Y - _size / 2);
    }

    // 四个姿势转多少度（顺时针为正），每个姿势都有一条边是竖直的：
    //   左上 0：原样，左边竖直            右上 +Wing：右边那条斜边转到竖直
    //   右下 180：倒过来，竖边朝上        左下 180+Wing：斜边转到竖直朝上
    float Pose(bool right, bool down) => (right, down) switch
    {
        (false, false) => 0f,
        (true, false) => Wing,
        (true, true) => 180f,
        (false, true) => 180f + Wing,
    };

    // 尖端在原点，朝 +x 方向
    static GraphicsPath ArrowPath()
    {
        var path = new GraphicsPath();
        path.AddPolygon(new PointF[]
        {
            new(0, 0),
            new(-21, -9.5f),
            new(-15.5f, 0),
            new(-21, 9.5f),
        });
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop = true;
            _loop?.Join(500);
            _tray.Visible = false;
            _tray.Dispose();
            _surface.Dispose();
            _cursor?.Bitmap.Dispose();
        }
        base.Dispose(disposing);
    }
}

// 系统当前箭头的图像和热点（跟着用户的指针方案和大小设置走；动画光标只取第一帧）
sealed class CursorImage
{
    public required Bitmap Bitmap { get; init; }
    public int HotX { get; init; }
    public int HotY { get; init; }

    // 箭头两条边的夹角（度）。左边那条按竖直算，量右边那条斜边：
    // 逐行取最右的不透明像素，在斜边那一段（右缘一路往右扩的行）上拟合斜率
    public float EdgeSpread
    {
        get
        {
            var rows = new List<(int y, int x)>();
            for (int y = 0; y < Bitmap.Height; y++)
                for (int x = Bitmap.Width - 1; x >= 0; x--)
                    if (Bitmap.GetPixel(x, y).A >= 250) { rows.Add((y, x)); break; } // 半透明的是阴影，不算
            if (rows.Count < 6) return 45f;

            // 从顶上往下，右缘还在变宽的那一段就是斜边；跳过最上面几行尖端的圆角
            int end = 0;
            for (int i = 1; i < rows.Count; i++) if (rows[i].x > rows[end].x) end = i;
            var seg = rows.Skip(2).Take(Math.Max(end - 2, 0)).ToList();
            if (seg.Count < 4) return 45f;

            double my = seg.Average(r => r.y), mx = seg.Average(r => r.x);
            double num = seg.Sum(r => (r.y - my) * (r.x - mx)), den = seg.Sum(r => (r.y - my) * (r.y - my));
            double slope = num / den; // 每往下一行右缘往右几格
            return (float)Math.Clamp(Math.Atan(slope) * 180 / Math.PI, 20, 70); // 与竖直方向的夹角
        }
    }

    // 箭头的指向（度）：从图形重心指向热点。普通箭头左边是竖的，实际朝向比 -135° 更偏上
    public float Axis
    {
        get
        {
            double sx = 0, sy = 0, sw = 0;
            for (int y = 0; y < Bitmap.Height; y++)
                for (int x = 0; x < Bitmap.Width; x++)
                {
                    int a = Bitmap.GetPixel(x, y).A;
                    sx += a * (x + 0.5); sy += a * (y + 0.5); sw += a;
                }
            if (sw == 0) return -135f;
            return (float)(Math.Atan2(HotY - sy / sw, HotX - sx / sw) * 180 / Math.PI);
        }
    }

    public static CursorImage? CaptureArrow()
    {
        var h = Native.CopyIcon(Native.LoadCursor(IntPtr.Zero, Native.IDC_ARROW));
        if (h == IntPtr.Zero) return null;
        try
        {
            if (!Native.GetIconInfo(h, out var info)) return null;
            try
            {
                var bmp = Extract(info);
                return bmp == null || IsBlank(bmp) ? null : new CursorImage { Bitmap = bmp, HotX = info.xHotspot, HotY = info.yHotspot };
            }
            finally
            {
                if (info.hbmMask != IntPtr.Zero) Native.DeleteObjectPublic(info.hbmMask);
                if (info.hbmColor != IntPtr.Zero) Native.DeleteObjectPublic(info.hbmColor);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            Native.DestroyIcon(h);
        }
    }

    // 按光标原始尺寸取像素（Icon.ToBitmap 会按图标默认大小重采样，热点就对不上了）
    static Bitmap? Extract(Native.ICONINFO info)
    {
        var (w, mh) = Native.BitmapSize(info.hbmMask);
        if (w <= 0 || mh <= 0) return null;
        bool mono = info.hbmColor == IntPtr.Zero;
        int h = mono ? mh / 2 : mh;
        var mask = Native.ReadBitmap32(info.hbmMask, w, mh);
        var color = mono ? null : Native.ReadBitmap32(info.hbmColor, w, h);
        bool hasAlpha = color != null && color.Any(c => (c >> 24) != 0);

        var px = new int[w * h];
        for (int i = 0; i < w * h; i++)
        {
            bool and = (mask[i] & 0xFFFFFF) != 0;
            if (color != null)
            {
                int c = color[i];
                px[i] = hasAlpha ? c : (and ? 0 : c | unchecked((int)0xFF000000));
            }
            else
            {
                bool xor = (mask[i + w * h] & 0xFFFFFF) != 0;
                // 单色光标：AND=1 XOR=0 透明，AND=0 时 XOR 决定黑白，AND=1 XOR=1 是反色，按黑色画
                px[i] = and && !xor ? 0 : (!and && xor ? unchecked((int)0xFFFFFFFF) : unchecked((int)0xFF000000));
            }
        }

        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
        for (int y = 0; y < h; y++) Marshal.Copy(px, y * w, data.Scan0 + y * data.Stride, w);
        bmp.UnlockBits(data);
        return bmp;
    }

    static bool IsBlank(Bitmap b)
    {
        for (int y = 0; y < b.Height; y++)
            for (int x = 0; x < b.Width; x++)
                if (b.GetPixel(x, y).A > 0) return false;
        return true;
    }
}

static class SystemCursor
{
    public static void HideArrow()
    {
        // 32x32 全透明：AND 掩码全 1，XOR 掩码全 0
        var and = Enumerable.Repeat((byte)0xFF, 128).ToArray();
        var xor = new byte[128];
        var blank = Native.CreateCursor(Native.GetModuleHandle(null), 0, 0, 32, 32, and, xor);
        if (blank == IntPtr.Zero) return;
        Native.SetSystemCursor(blank, Native.OCR_NORMAL); // 系统接管并销毁这个句柄
    }

    public static void Restore() => Native.SystemParametersInfo(Native.SPI_SETCURSORS, 0, IntPtr.Zero, 0);
}

static class Native
{
    public const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
                     WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOPMOST = 0x8;
    public const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
    public const int CURSOR_SHOWING = 1;
    public const int IDC_ARROW = 32512;
    public const uint OCR_NORMAL = 32512;
    public const uint SPI_SETCURSORS = 0x0057;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)]
    public struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT ptScreenPos; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_TOPMOST_ONLY = 0x0001 | 0x0002 | 0x0010 | 0x0200 | 0x4000; // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER | ASYNCWINDOWPOS
    public const uint GW_HWNDPREV = 3, GA_ROOT = 2;

    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder sb, int max);

    public static string ClassName(IntPtr hWnd)
    {
        var sb = new System.Text.StringBuilder(256);
        return GetClassName(hWnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] public static extern IntPtr CopyIcon(IntPtr h);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetIconInfo(IntPtr h, out ICONINFO info);
    public static bool DeleteObjectPublic(IntPtr h) => DeleteObject(h);

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public short bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int size, out BITMAP bm);
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, int[] bits, ref BITMAPINFOHEADER bi, uint usage);

    public static (int W, int H) BitmapSize(IntPtr hbm)
        => GetObject(hbm, Marshal.SizeOf<BITMAP>(), out var bm) > 0 ? (bm.bmWidth, bm.bmHeight) : (0, 0);

    // 读成自上而下的 32 位 BGRA（单色位图读出来是 0x000000 / 0xFFFFFF）
    public static int[] ReadBitmap32(IntPtr hbm, int w, int h)
    {
        var bits = new int[w * h];
        var bi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        IntPtr dc = GetDC(IntPtr.Zero);
        try { GetDIBits(dc, hbm, 0, (uint)h, bits, ref bi, 0); }
        finally { ReleaseDC(IntPtr.Zero, dc); }
        return bits;
    }

    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] public static extern IntPtr LoadCursor(IntPtr hInstance, int id);
    [DllImport("user32.dll")] public static extern IntPtr CreateCursor(IntPtr hInst, int xHot, int yHot, int w, int h, byte[] and, byte[] xor);
    [DllImport("user32.dll")] public static extern bool SetSystemCursor(IntPtr hcur, uint id);
    [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, IntPtr pv, uint winIni);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr hWnd, int cmd);
    [DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [DllImport("user32.dll")] public static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hDC);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr h);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("user32.dll")]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();

    // 常驻的 32 位预乘 alpha DIB：GDI+ 直接画进去，UpdateLayeredWindow 直接贴，
    // 不用每帧 GetHbitmap 复制一份位图
    public sealed class Surface : IDisposable
    {
        readonly IntPtr _screen, _mem, _dib, _old;
        readonly int _size;
        public Bitmap Bitmap { get; }

        public Surface(int size)
        {
            _size = size;
            _screen = GetDC(IntPtr.Zero);
            _mem = CreateCompatibleDC(_screen);
            var bi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = size, biHeight = -size, // 负数 = 自上而下
                biPlanes = 1, biBitCount = 32,
            };
            _dib = CreateDIBSection(_mem, ref bi, 0, out var bits, IntPtr.Zero, 0);
            _old = SelectObject(_mem, _dib);
            Bitmap = new Bitmap(size, size, size * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, bits);
        }

        public void Present(IntPtr hwnd, int x, int y)
        {
            GdiFlush();
            var dst = new POINT { X = x, Y = y };
            var sz = new SIZE { cx = _size, cy = _size };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(hwnd, _screen, ref dst, ref sz, _mem, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }

        public void Dispose()
        {
            Bitmap.Dispose();
            SelectObject(_mem, _old);
            DeleteObject(_dib);
            DeleteDC(_mem);
            ReleaseDC(IntPtr.Zero, _screen);
        }
    }
}
