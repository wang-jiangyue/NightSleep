using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("NightSleep 强制版")]
[assembly: System.Reflection.AssemblyProduct("NightSleep 强制版")]
[assembly: System.Reflection.AssemblyDescription("夜间锁机强制版：到点锁屏，到点解除，界面不可修改")]
[assembly: System.Reflection.AssemblyVersion("2.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("2.0.0.0")]

// 强制版：锁屏时段只写在 src/nightsleep.ps1 的 $Windows 里（编进 exe 的引擎资源）。
// 界面只读取并显示，不提供任何修改入口。
internal static class Paths
{
    public static readonly string InstallDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NightSleep");

    public static readonly string EnginePath = Path.Combine(InstallDir, "nightsleep.ps1");

    public static readonly string PowerShell =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                     @"System32\WindowsPowerShell\v1.0\powershell.exe");
}

internal sealed class TimeWindow
{
    public int Start;
    public int End;

    public string StartText { get { return Fmt(Start); } }
    public string EndText { get { return Fmt(End); } }

    public bool CrossesMidnight { get { return End <= Start; } }

    public static string Fmt(int minutes)
    {
        minutes = ((minutes % 1440) + 1440) % 1440;
        return (minutes / 60).ToString("00", CultureInfo.InvariantCulture) + ":" +
               (minutes % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    public static int Parse(string hhmm)
    {
        var parts = hhmm.Trim().Split(':');
        if (parts.Length != 2) throw new FormatException("时间格式应为 HH:mm");
        int h = int.Parse(parts[0], CultureInfo.InvariantCulture);
        int m = int.Parse(parts[1], CultureInfo.InvariantCulture);
        if (h < 0 || h > 23 || m < 0 || m > 59) throw new FormatException("时间超出范围");
        return h * 60 + m;
    }

    public string Summary()
    {
        string tail = End <= Start ? "次日" : "";
        return StartText + " - " + tail + EndText;
    }
}

internal sealed class Config
{
    public List<TimeWindow> Windows = new List<TimeWindow>();

    // 唯一来源：内置引擎里写死的 $Windows。这里只解析出来显示。
    public static Config Forced()
    {
        var c = new Config();
        try
        {
            string text = App.EngineText();
            var rx = new Regex(@"Start\s*=\s*'(\d{1,2}:\d{2})'\s*;\s*End\s*=\s*'(\d{1,2}:\d{2})'", RegexOptions.IgnoreCase);
            foreach (Match m in rx.Matches(text))
                c.Windows.Add(new TimeWindow { Start = TimeWindow.Parse(m.Groups[1].Value), End = TimeWindow.Parse(m.Groups[2].Value) });
        }
        catch { }
        if (c.Windows.Count == 0)
        {
            c.Windows.Add(new TimeWindow { Start = 13 * 60, End = 14 * 60 });
            c.Windows.Add(new TimeWindow { Start = 22 * 60, End = 6 * 60 });
        }
        return c;
    }

    public DateTime? EndAt(DateTime now)
    {
        DateTime? best = null;
        foreach (var w in Windows)
        {
            DateTime startToday = now.Date.AddMinutes(w.Start);
            DateTime endToday = now.Date.AddMinutes(w.End);
            DateTime? end = null;
            if (w.Start < w.End)
            {
                if (now >= startToday && now < endToday) end = endToday;
            }
            else
            {
                if (now < endToday) end = endToday;
                else if (now >= startToday) end = endToday.AddDays(1);
            }
            if (end.HasValue && (!best.HasValue || end.Value < best.Value)) best = end;
        }
        return best;
    }

    public DateTime NextStart(DateTime now)
    {
        DateTime best = DateTime.MaxValue;
        foreach (var w in Windows)
        {
            DateTime t = now.Date.AddMinutes(w.Start);
            if (t <= now) t = t.AddDays(1);
            if (t < best) best = t;
        }
        return best;
    }
}

internal static class App
{
    public static int RunQuiet(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using (var p = Process.Start(psi))
        {
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode;
        }
    }

    public static string EngineText()
    {
        using (Stream s = typeof(App).Assembly.GetManifestResourceStream("NightSleep.engine"))
        {
            if (s == null) throw new InvalidOperationException("内置引擎缺失");
            using (var r = new StreamReader(s, Encoding.UTF8, true))
                return r.ReadToEnd();
        }
    }

    // 唯一会改系统的代码路径：由安装程序调用一次，把写死时段的引擎释放到 ProgramData 并注册计划任务。
    public static int Apply()
    {
        try
        {
            string engine = EngineText();
            Directory.CreateDirectory(Paths.InstallDir);
            File.WriteAllText(Paths.EnginePath, engine, new UTF8Encoding(true));
            int rc = RunQuiet(Paths.PowerShell,
                "-NoProfile -ExecutionPolicy Bypass -File \"" + Paths.EnginePath + "\" -Mode install");
            return rc == 0 ? 0 : 2;
        }
        catch
        {
            return 3;
        }
    }

    public static bool TasksInstalled()
    {
        string schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        return RunQuiet(schtasks, "/query /tn NightSleep_Patrol") == 0;
    }

    public static bool LockRunning()
    {
        try
        {
            string pidFile = Path.Combine(Paths.InstallDir, "lock.pid");
            if (!File.Exists(pidFile)) return false;
            int id;
            if (!int.TryParse(File.ReadAllText(pidFile).Trim(), out id)) return false;
            Process.GetProcessById(id);
            return true;
        }
        catch { return false; }
    }
}

internal static class Ui
{
    public static float S = 1f;

    public static int P(float v) { return (int)Math.Round(v * S); }

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2f;
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static Color A(int alpha, Color c) { return Color.FromArgb(alpha, c.R, c.G, c.B); }

    public static Color A(int alpha, int r, int g, int b) { return Color.FromArgb(alpha, r, g, b); }

    public static readonly Color Ink = Color.FromArgb(26, 33, 47);
    public static readonly Color Sub = Color.FromArgb(94, 104, 124);
    public static readonly Color Accent = Color.FromArgb(46, 107, 230);
    public static readonly Color Ok = Color.FromArgb(16, 150, 103);
    public static readonly Color Bad = Color.FromArgb(212, 82, 78);

    public static Font F(float pt, FontStyle style)
    {
        return new Font("Microsoft YaHei UI", pt, style, GraphicsUnit.Point);
    }

    public static Font Num(float pt, FontStyle style)
    {
        return new Font("Segoe UI Semibold", pt, style, GraphicsUnit.Point);
    }

    public static void Text(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags extra)
    {
        TextRenderer.DrawText(g, s, f, r, c,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | extra);
    }
}

internal sealed class MainForm : Form
{
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr rgn, bool redraw);

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;

    private readonly Config _cfg = Config.Forced();

    private Rectangle _cardList, _cardStatus;
    private Rectangle _btnRefresh, _btnExit, _btnX;

    private int _hoverBtn = -1;
    private int _pressBtn = -1;
    private bool _hoverClose;

    private string _statusMain = "";
    private string _statusSub1 = "";
    private string _statusSub2 = "";
    private bool _statusLocked;
    private string _msg = "";
    private Color _msgColor = Ui.Sub;

    public MainForm()
    {
        Text = "NightSleep 强制版";
        try
        {
            using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("NightSleep.icon"))
                if (s != null) Icon = new Icon(s, new Size(256, 256));
        }
        catch { }
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.AllPaintingInWmPaint, true);
        BackColor = Color.White;
        KeyPreview = true;

        var timer = new Timer { Interval = 8000 };
        timer.Tick += delegate { RefreshStatus(); };
        timer.Start();

        Shown += delegate
        {
            Ui.S = CreateGraphics().DpiX / 96f;
            LayoutUi();
            RefreshStatus();
        };
    }

    private void LayoutUi()
    {
        Ui.S = CreateGraphics().DpiX / 96f;
        int w = Ui.P(560);
        int n = Math.Max(1, _cfg.Windows.Count);

        _cardList = new Rectangle(Ui.P(20), Ui.P(72), Ui.P(520), Ui.P(48 + n * 52));
        _cardStatus = new Rectangle(Ui.P(20), _cardList.Bottom + Ui.P(14), Ui.P(520), Ui.P(124));

        _btnRefresh = new Rectangle(Ui.P(20), _cardStatus.Bottom + Ui.P(16), Ui.P(150), Ui.P(44));
        _btnExit = new Rectangle(Ui.P(182), _cardStatus.Bottom + Ui.P(16), Ui.P(150), Ui.P(44));
        _btnX = new Rectangle(w - Ui.P(48), Ui.P(16), Ui.P(28), Ui.P(28));

        int h = _btnRefresh.Bottom + Ui.P(36);
        ClientSize = new Size(w, h);

        var rgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, Ui.P(18), Ui.P(18));
        SetWindowRgn(Handle, rgn, true);
    }

    private void RefreshStatus()
    {
        DateTime now = DateTime.Now;
        DateTime? end = _cfg.EndAt(now);
        if (end.HasValue)
        {
            _statusMain = "锁屏中 · " + end.Value.ToString("HH:mm") + " 解除";
            _statusLocked = true;
        }
        else
        {
            _statusMain = "当前不在时段内 · " + _cfg.NextStart(now).ToString("MM-dd HH:mm") + " 锁屏";
            _statusLocked = false;
        }
        _statusSub1 = "锁定进程 " + (App.LockRunning() ? "运行中" : "未运行") +
                      "　·　计划任务 " + (App.TasksInstalled() ? "已安装" : "未安装");
        _statusSub2 = "安装位置 " + Paths.InstallDir;
        Invalidate();
    }

    private void Flash(string msg, Color c)
    {
        _msg = msg;
        _msgColor = c;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        PaintBackdrop(g);
        PaintTitle(g);
        PaintCard(g, _cardList, Color.FromArgb(120, 170, 215));
        PaintCard(g, _cardStatus, Color.FromArgb(140, 200, 180));
        PaintWindows(g);
        PaintStatus(g);
        PaintButtons(g);
        PaintFooter(g);
    }

    private void PaintBackdrop(Graphics g)
    {
        var r = ClientRectangle;
        using (var br = new LinearGradientBrush(r, Color.FromArgb(247, 249, 255), Color.FromArgb(227, 234, 248), 90f))
            g.FillRectangle(br, r);

        Glow(g, Ui.P(40), Ui.P(20), Ui.P(300), Ui.A(125, 148, 192, 255));
        Glow(g, Ui.P(550), Ui.P(0), Ui.P(280), Ui.A(108, 255, 205, 158));
        Glow(g, Ui.P(10), ClientSize.Height - Ui.P(10), Ui.P(300), Ui.A(98, 146, 226, 198));
        Glow(g, Ui.P(570), ClientSize.Height - Ui.P(10), Ui.P(280), Ui.A(88, 198, 178, 255));
    }

    private static void Glow(Graphics g, int cx, int cy, int radius, Color c)
    {
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(cx - radius, cy - radius, radius * 2, radius * 2);
            using (var br = new PathGradientBrush(path))
            {
                br.CenterColor = c;
                br.SurroundColors = new[] { Color.FromArgb(0, c) };
                br.FocusScales = new PointF(0.2f, 0.2f);
                g.FillPath(br, path);
            }
        }
    }

    private void PaintCard(Graphics g, Rectangle r, Color tint)
    {
        using (var shadowPath = Ui.Round(new RectangleF(r.X, r.Y + Ui.P(5), r.Width, r.Height), Ui.P(22)))
        using (var pen = new Pen(Color.FromArgb(15, tint), Ui.P(7)))
            g.DrawPath(pen, shadowPath);

        using (var path = Ui.Round(r, Ui.P(22)))
        {
            using (var br = new LinearGradientBrush(r, Ui.A(240, 255, 255, 255), Ui.A(178, 255, 255, 255), 90f))
                g.FillPath(br, path);
            using (var pen = new Pen(Ui.A(175, 255, 255, 255), 1.3f))
                g.DrawPath(pen, path);
            using (var hi = new Pen(Ui.A(248, 255, 255, 255), 1.9f))
                g.DrawLine(hi, r.X + Ui.P(22), r.Y + 1.7f, r.Right - Ui.P(22), r.Y + 1.7f);
        }
    }

    private void PaintTitle(Graphics g)
    {
        // 月牙标
        var mark = new Rectangle(Ui.P(24), Ui.P(18), Ui.P(26), Ui.P(26));
        using (var path = Ui.Round(mark, Ui.P(9)))
        {
            using (var br = new LinearGradientBrush(mark, Color.FromArgb(96, 150, 250), Color.FromArgb(44, 96, 210), 90f))
                g.FillPath(br, path);
            using (var pen = new Pen(Ui.A(230, 255, 255, 255), 1.2f)) g.DrawPath(pen, path);
        }
        using (var moon = new SolidBrush(Color.White))
        {
            g.FillEllipse(moon, Ui.P(30), Ui.P(23), Ui.P(12), Ui.P(12));
            using (var cut = new SolidBrush(Color.FromArgb(96, 150, 250)))
                g.FillEllipse(cut, Ui.P(34), Ui.P(22), Ui.P(11), Ui.P(11));
        }

        using (var f = Ui.F(15f, FontStyle.Bold))
            Ui.Text(g, "NightSleep", f, new Rectangle(Ui.P(60), Ui.P(14), Ui.P(150), Ui.P(30)), Ui.Ink, 0);
        using (var f = Ui.F(8.6f, FontStyle.Regular))
            Ui.Text(g, "到点就没得玩 · 时段已锁定", f, new Rectangle(Ui.P(61), Ui.P(42), Ui.P(300), Ui.P(18)), Ui.Sub, 0);

        // 「强制版」徽标
        var badge = new Rectangle(Ui.P(174), Ui.P(19), Ui.P(56), Ui.P(21));
        using (var path = Ui.Round(badge, badge.Height / 2f))
        using (var br = new SolidBrush(Ui.Accent))
            g.FillPath(br, path);
        using (var f = Ui.F(8.4f, FontStyle.Bold))
            TextRenderer.DrawText(g, "强制版", f, badge, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        var c = _btnX;
        using (var path = Ui.Round(c, c.Height / 2f))
        {
            using (var br = new SolidBrush(Color.FromArgb(_hoverClose ? 210 : 120, 255, 255, 255)))
                g.FillPath(br, path);
            using (var pen = new Pen(Ui.A(150, 255, 255, 255), 1.1f)) g.DrawPath(pen, path);
        }
        using (var f = Ui.F(11f, FontStyle.Regular))
            TextRenderer.DrawText(g, "×", f, c, _hoverClose ? Ui.Bad : Ui.Sub,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    private void DrawTimeChip(Graphics g, Rectangle r, string text)
    {
        using (var path = Ui.Round(r, r.Height * 0.26f))
        {
            using (var br = new LinearGradientBrush(r, Ui.A(250, 255, 255, 255), Ui.A(200, 255, 255, 255), 90f))
                g.FillPath(br, path);
            using (var pen = new Pen(Ui.A(215, 255, 255, 255), 1.2f))
                g.DrawPath(pen, path);
            using (var hi = new Pen(Ui.A(245, 255, 255, 255), 1.2f))
                g.DrawLine(hi, r.X + 12, r.Y + 1.1f, r.Right - 12, r.Y + 1.1f);
        }
        using (var nf = Ui.Num(13f, FontStyle.Bold))
            TextRenderer.DrawText(g, text, nf, r, Ui.Ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    // 只读展示：时段、开始/结束时间、是否跨天，全部画出来，没有输入控件。
    private void PaintWindows(Graphics g)
    {
        using (var f = Ui.F(9.4f, FontStyle.Bold))
            Ui.Text(g, "锁屏时段", f, new Rectangle(Ui.P(34), _cardList.Y + Ui.P(8), Ui.P(160), Ui.P(22)), Ui.Ink, 0);
        using (var f = Ui.F(8.4f, FontStyle.Regular))
            Ui.Text(g, "固定时段 · 不可修改", f,
                new Rectangle(_cardList.Right - Ui.P(226), _cardList.Y + Ui.P(8), Ui.P(206), Ui.P(22)),
                Ui.A(150, 92, 102, 124), TextFormatFlags.Right);

        for (int i = 0; i < _cfg.Windows.Count; i++)
        {
            var w = _cfg.Windows[i];
            int top = _cardList.Y + Ui.P(36) + i * Ui.P(52);

            DrawTimeChip(g, new Rectangle(Ui.P(38), top + Ui.P(7), Ui.P(94), Ui.P(38)), w.StartText);
            using (var f = Ui.F(10f, FontStyle.Regular))
                TextRenderer.DrawText(g, "→", f, new Rectangle(Ui.P(136), top + Ui.P(7), Ui.P(32), Ui.P(38)), Ui.Sub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            DrawTimeChip(g, new Rectangle(Ui.P(168), top + Ui.P(7), Ui.P(94), Ui.P(38)), w.EndText);

            if (w.CrossesMidnight)
            {
                var chip = new Rectangle(Ui.P(270), top + Ui.P(15), Ui.P(42), Ui.P(22));
                using (var path = Ui.Round(chip, chip.Height / 2f))
                using (var br = new SolidBrush(Ui.A(28, Ui.Accent)))
                    g.FillPath(br, path);
                using (var f = Ui.F(8.2f, FontStyle.Bold))
                    TextRenderer.DrawText(g, "次日", f, chip, Ui.Accent,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            using (var f = Ui.F(8.8f, FontStyle.Regular))
                Ui.Text(g, "每天", f, new Rectangle(Ui.P(430), top + Ui.P(7), Ui.P(92), Ui.P(38)),
                    Ui.A(160, 92, 102, 124), TextFormatFlags.Right);

            if (i < _cfg.Windows.Count - 1)
            {
                using (var pen = new Pen(Ui.A(30, 70, 90, 130), 1f))
                    g.DrawLine(pen, Ui.P(38), top + Ui.P(52), Ui.P(516), top + Ui.P(52));
            }
        }
    }

    private void PaintStatus(Graphics g)
    {
        var c = _statusLocked ? Ui.Bad : Ui.Ok;
        int cx = _cardStatus.X + Ui.P(26), cy = _cardStatus.Y + Ui.P(32);

        using (var big = new GraphicsPath())
        {
            big.AddEllipse(cx - Ui.P(16), cy - Ui.P(16), Ui.P(32), Ui.P(32));
            using (var br = new PathGradientBrush(big))
            {
                br.CenterColor = Ui.A(46, c);
                br.SurroundColors = new[] { Ui.A(0, c) };
                g.FillPath(br, big);
            }
        }
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(cx - Ui.P(5), cy - Ui.P(5), Ui.P(10), Ui.P(10));
            using (var br = new SolidBrush(c)) g.FillPath(br, path);
        }

        using (var f = Ui.F(12.5f, FontStyle.Bold))
            Ui.Text(g, _statusMain, f, new Rectangle(_cardStatus.X + Ui.P(44), _cardStatus.Y + Ui.P(16), Ui.P(452), Ui.P(32)), c, 0);
        using (var f = Ui.F(8.8f, FontStyle.Regular))
        {
            Ui.Text(g, _statusSub1, f, new Rectangle(_cardStatus.X + Ui.P(20), _cardStatus.Y + Ui.P(54), Ui.P(480), Ui.P(22)), Ui.Sub, 0);
            Ui.Text(g, _statusSub2, f, new Rectangle(_cardStatus.X + Ui.P(20), _cardStatus.Y + Ui.P(78), Ui.P(480), Ui.P(22)), Ui.Sub, 0);
        }
    }

    private void PaintButtons(Graphics g)
    {
        DrawButton(g, _btnRefresh, "刷新状态", true, _hoverBtn == 0, _pressBtn == 0);
        DrawButton(g, _btnExit, "关闭", false, _hoverBtn == 1, _pressBtn == 1);
    }

    private void DrawButton(Graphics g, Rectangle r, string label, bool primary, bool hover, bool pressed)
    {
        float radius = r.Height * 0.42f;
        using (var path = Ui.Round(r, radius))
        {
            if (primary)
            {
                Color top = Color.FromArgb(72, 128, 242);
                Color bot = Color.FromArgb(34, 86, 200);
                if (pressed) { top = Color.FromArgb(40, 82, 180); bot = Color.FromArgb(26, 62, 148); }
                else if (hover) { top = Color.FromArgb(86, 142, 250); bot = Color.FromArgb(42, 98, 212); }

                using (var sh = Ui.Round(new RectangleF(r.X, r.Y + Ui.P(4), r.Width, r.Height), radius))
                using (var pen = new Pen(Color.FromArgb(34, 40, 90, 200), Ui.P(6)))
                    g.DrawPath(pen, sh);

                using (var br = new LinearGradientBrush(r, top, bot, 90f))
                    g.FillPath(br, path);
                using (var pen = new Pen(Ui.A(70, 255, 255, 255), 1.2f)) g.DrawPath(pen, path);
                using (var hi = new Pen(Ui.A(140, 255, 255, 255), 1.4f))
                    g.DrawLine(hi, r.X + radius, r.Y + 1.6f, r.Right - radius, r.Y + 1.6f);
            }
            else
            {
                int a = pressed ? 130 : (hover ? 220 : 175);
                using (var br = new LinearGradientBrush(r, Ui.A(a, 255, 255, 255), Ui.A(Math.Max(0, a - 60), 255, 255, 255), 90f))
                    g.FillPath(br, path);
                using (var pen = new Pen(Ui.A(hover ? 250 : 205, 255, 255, 255), 1.2f)) g.DrawPath(pen, path);
            }
        }

        using (var f = Ui.F(9.6f, FontStyle.Regular))
        {
            TextRenderer.DrawText(g, label, f, r, primary ? Color.White : Ui.Ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }

    private void PaintFooter(Graphics g)
    {
        using (var f = Ui.F(8.6f, FontStyle.Regular))
        {
            string text = _msg.Length > 0 ? _msg : "强制版：时段写死在程序里，界面只能查看，无法修改。";
            Ui.Text(g, text, f, new Rectangle(Ui.P(22), _btnRefresh.Bottom + Ui.P(10), Ui.P(520), Ui.P(22)), _msgColor, 0);
        }
    }

    private int HitButton(Point p)
    {
        if (_btnRefresh.Contains(p)) return 0;
        if (_btnExit.Contains(p)) return 1;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int btn = HitButton(e.Location);
        bool close = _btnX.Contains(e.Location);
        if (btn != _hoverBtn || close != _hoverClose)
        {
            _hoverBtn = btn;
            _hoverClose = close;
            Cursor = (btn >= 0 || close) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        int btn = HitButton(e.Location);
        if (btn >= 0) { _pressBtn = btn; Invalidate(); return; }
        if (_btnX.Contains(e.Location)) { Close(); return; }
        if (e.Y < Ui.P(60)) DragWindow();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_pressBtn < 0) return;
        int btn = _pressBtn;
        _pressBtn = -1;
        Invalidate();

        if (HitButton(e.Location) != btn) return;
        if (btn == 0) { RefreshStatus(); Flash("已刷新", Ui.Sub); }
        else if (btn == 1) Close();
    }

    private void DragWindow()
    {
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) Close();
    }
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            // 只保留安装程序使用的内部开关；没有任何“改时段”的命令行入口。
            if (args.Length > 0 && args[0] == "--apply") return App.Apply();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }
        catch
        {
            return 1;
        }
    }
}
