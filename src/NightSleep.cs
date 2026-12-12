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

[assembly: System.Reflection.AssemblyTitle("NightSleep")]
[assembly: System.Reflection.AssemblyProduct("NightSleep")]
[assembly: System.Reflection.AssemblyDescription("夜间锁机：到点锁屏，到点解除")]
[assembly: System.Reflection.AssemblyVersion("1.1.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.1.0.0")]

internal static class Paths
{
    public static readonly string InstallDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NightSleep");

    public static readonly string EnginePath = Path.Combine(InstallDir, "nightsleep.ps1");

    public static readonly string LocalDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NightSleep");

    public static readonly string ConfigPath = Path.Combine(LocalDir, "config.json");

    public static readonly string ResultPath = Path.Combine(LocalDir, "last-result.txt");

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

    public static Config Default()
    {
        var c = new Config();
        c.Windows.Add(new TimeWindow { Start = 13 * 60, End = 15 * 60 });
        c.Windows.Add(new TimeWindow { Start = 22 * 60, End = 7 * 60 });
        return c;
    }

    public static Config Load()
    {
        try
        {
            if (!File.Exists(Paths.ConfigPath)) return Default();
            string text = File.ReadAllText(Paths.ConfigPath, Encoding.UTF8);
            var rx = new Regex("\"start\"\\s*:\\s*\"(\\d{1,2}:\\d{2})\"\\s*,\\s*\"end\"\\s*:\\s*\"(\\d{1,2}:\\d{2})\"");
            var list = new List<TimeWindow>();
            foreach (Match m in rx.Matches(text))
                list.Add(new TimeWindow { Start = TimeWindow.Parse(m.Groups[1].Value), End = TimeWindow.Parse(m.Groups[2].Value) });
            if (list.Count == 0) return Default();
            return new Config { Windows = list };
        }
        catch
        {
            return Default();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Paths.LocalDir);
        var sb = new StringBuilder();
        sb.Append("{\r\n  \"windows\": [\r\n");
        for (int i = 0; i < Windows.Count; i++)
        {
            sb.Append("    { \"start\": \"").Append(Windows[i].StartText)
              .Append("\", \"end\": \"").Append(Windows[i].EndText).Append("\" }");
            if (i < Windows.Count - 1) sb.Append(',');
            sb.Append("\r\n");
        }
        sb.Append("  ]\r\n}\r\n");
        File.WriteAllText(Paths.ConfigPath, sb.ToString(), new UTF8Encoding(false));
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

    public string Summary()
    {
        var parts = new List<string>();
        foreach (var w in Windows) parts.Add(w.Summary());
        return string.Join("，", parts.ToArray());
    }

    public static string PatchEngine(string text, Config cfg)
    {
        var sb = new StringBuilder("$Windows = @(");
        foreach (var w in cfg.Windows)
            sb.Append("\r\n    @{ Start = '").Append(w.StartText).Append("'; End = '").Append(w.EndText).Append("' }");
        sb.Append("\r\n)");
        string block = sb.ToString();
        var rx = new Regex(@"(?ms)^\$Windows\s*=\s*@\(.*?^\)");
        if (!rx.IsMatch(text)) throw new InvalidOperationException("引擎里找不到 $Windows 配置块");
        return rx.Replace(text, m => block, 1);
    }
}

internal static class App
{
    public static bool IsAdmin()
    {
        var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        var p = new System.Security.Principal.WindowsPrincipal(id);
        return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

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

    public static void WriteResult(string text)
    {
        try { Console.Error.WriteLine("[NightSleep] " + text); } catch { }
        bool ok = false;
        try
        {
            Directory.CreateDirectory(Paths.LocalDir);
            File.WriteAllText(Paths.ResultPath, text, new UTF8Encoding(false));
            ok = true;
        }
        catch { }
        if (!ok)
        {
            try { File.WriteAllText(ExeDirResult, text, new UTF8Encoding(false)); } catch { }
        }
    }

    private static string ExeDirResult
    {
        get
        {
            try { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "last-result.txt"); }
            catch { return Path.Combine(Paths.InstallDir, "last-result.txt"); }
        }
    }

    public static string ReadResult()
    {
        try
        {
            if (File.Exists(Paths.ResultPath))
            {
                string s = File.ReadAllText(Paths.ResultPath, Encoding.UTF8);
                if (s.Length > 0) return s;
            }
        }
        catch { }
        try
        {
            if (File.Exists(ExeDirResult)) return File.ReadAllText(ExeDirResult, Encoding.UTF8);
        }
        catch { }
        return "";
    }

    public static bool CanWriteInstall()
    {
        try
        {
            Directory.CreateDirectory(Paths.InstallDir);
            string probe = Path.Combine(Paths.InstallDir, "write-test.tmp");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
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

    public static int Apply()
    {
        try
        {
            Config cfg = Config.Load();
            string engine = Config.PatchEngine(EngineText(), cfg);
            Directory.CreateDirectory(Paths.InstallDir);
            File.WriteAllText(Paths.EnginePath, engine, new UTF8Encoding(true));
            int rc = RunQuiet(Paths.PowerShell,
                "-NoProfile -ExecutionPolicy Bypass -File \"" + Paths.EnginePath + "\" -Mode install");
            WriteResult(rc == 0 ? "OK" : "安装失败（退出码 " + rc + "）");
            return rc == 0 ? 0 : 2;
        }
        catch (UnauthorizedAccessException)
        {
            WriteResult("写不进 " + Paths.InstallDir + "：被文件沙箱或权限拦住了。把 NightSleep.exe 复制到桌面再双击运行。");
            return 3;
        }
        catch (Exception ex)
        {
            WriteResult("保存失败：" + ex.Message);
            return 3;
        }
    }

    public static int Uninstall()
    {
        try
        {
            if (!File.Exists(Paths.EnginePath)) { WriteResult("OK"); return 0; }
            int rc = RunQuiet(Paths.PowerShell,
                "-NoProfile -ExecutionPolicy Bypass -File \"" + Paths.EnginePath + "\" -Mode uninstall");
            WriteResult(rc == 0 ? "OK" : "停止失败（退出码 " + rc + "）");
            return rc == 0 ? 0 : 2;
        }
        catch (Exception ex)
        {
            WriteResult("停止失败：" + ex.Message);
            return 3;
        }
    }

    public static bool RunElevated(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath, args);
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (var p = Process.Start(psi))
            {
                p.WaitForExit();
                return p.ExitCode == 0;
            }
        }
        catch
        {
            return false;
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

internal sealed class TimeBox : Control
{
    private int _minutes;

    public event EventHandler ValueChanged;

    public TimeBox()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable |
                 ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(249, 251, 255);
        TabStop = true;
        Cursor = Cursors.SizeNS;
    }

    public int Minutes
    {
        get { return _minutes; }
        set
        {
            int v = ((value % 1440) + 1440) % 1440;
            if (v == _minutes) return;
            _minutes = v;
            Invalidate();
            if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }
    }

    public string Text24 { get { return TimeWindow.Fmt(_minutes); } }

    public void Nudge(int delta) { Minutes = _minutes + delta; }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        Focus();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left)
        {
            int half = Width / 2;
            if (e.X < half) Nudge(60);
            else Nudge((ModifierKeys & Keys.Shift) == Keys.Shift ? 5 : 1);
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        int step = ((ModifierKeys & Keys.Shift) == Keys.Shift) ? 60 : 1;
        Nudge(e.Delta > 0 ? step : -step);
        if (e is HandledMouseEventArgs) ((HandledMouseEventArgs)e).Handled = true;
    }

    protected override bool IsInputKey(Keys keyData)
    {
        if (keyData == Keys.Up || keyData == Keys.Down ||
            keyData == Keys.PageUp || keyData == Keys.PageDown) return true;
        return base.IsInputKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int step = e.Shift ? 5 : 1;
        if (e.KeyCode == Keys.Up) { Nudge(step); e.Handled = true; }
        else if (e.KeyCode == Keys.Down) { Nudge(-step); e.Handled = true; }
        else if (e.KeyCode == Keys.PageUp) { Nudge(60); e.Handled = true; }
        else if (e.KeyCode == Keys.PageDown) { Nudge(-60); e.Handled = true; }
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(1f, 1f, Width - 3f, Height - 3f);
        bool focus = Focused;

        using (var path = Ui.Round(r, Math.Max(4f, Height * 0.26f)))
        {
            using (var br = new LinearGradientBrush(new RectangleF(0, 0, Width, Height),
                       Ui.A(250, 255, 255, 255), Ui.A(200, 255, 255, 255), 90f))
                g.FillPath(br, path);

            using (var pen = new Pen(focus ? Ui.Accent : Ui.A(215, 255, 255, 255), focus ? 1.8f : 1.2f))
                g.DrawPath(pen, path);

            using (var hi = new Pen(Ui.A(245, 255, 255, 255), 1.2f))
                g.DrawLine(hi, r.X + 10, r.Y + 1.1f, r.Right - 10, r.Y + 1.1f);
        }

        using (var nf = Ui.Num(13f, FontStyle.Bold))
        {
            TextRenderer.DrawText(g, Text24, nf, new Rectangle(0, 0, Width, Height), Ui.Ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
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

    private const int MaxWindows = 8;

    private Config _cfg = Config.Load();

    private readonly List<TimeWindow> _rows = new List<TimeWindow>();
    private readonly List<TimeBox> _startBoxes = new List<TimeBox>();
    private readonly List<TimeBox> _endBoxes = new List<TimeBox>();

    private Rectangle _viewport;
    private int _scroll;
    private int _rowH;

    private Rectangle _cardList, _cardStatus;
    private Rectangle _btnSave, _btnStop, _btnRefresh, _btnAdd, _btnClose;

    private int _hoverBtn = -1;
    private int _pressBtn = -1;
    private bool _hoverClose;
    private int _hoverDel = -1;
    private int _hoverRow = -1;

    private string _statusMain = "";
    private string _statusSub1 = "";
    private string _statusSub2 = "";
    private bool _statusLocked;
    private string _msg = "";
    private Color _msgColor = Ui.Sub;
    private bool _busy;
    private bool _blocked;

    public MainForm()
    {
        Text = "NightSleep";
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
            ReloadRows();
            RefreshStatus();
            _blocked = App.IsAdmin() && !App.CanWriteInstall();
            if (_blocked) Flash("保存会被拦：当前运行位置受限，把 exe 复制到桌面再双击运行。", Ui.Bad);
        };
    }

    private void LayoutUi()
    {
        int w = Ui.P(560), h = Ui.P(580);
        ClientSize = new Size(w, h);

        var rgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, Ui.P(18), Ui.P(18));
        SetWindowRgn(Handle, rgn, true);

        _cardList = new Rectangle(Ui.P(20), Ui.P(72), Ui.P(520), Ui.P(252));
        _cardStatus = new Rectangle(Ui.P(20), Ui.P(340), Ui.P(520), Ui.P(124));
        _viewport = new Rectangle(Ui.P(28), Ui.P(112), Ui.P(504), Ui.P(164));

        _btnClose = new Rectangle(w - Ui.P(48), Ui.P(16), Ui.P(28), Ui.P(28));
        _btnAdd = new Rectangle(Ui.P(28), Ui.P(284), Ui.P(120), Ui.P(28));
        _btnSave = new Rectangle(Ui.P(20), Ui.P(474), Ui.P(160), Ui.P(44));
        _btnStop = new Rectangle(Ui.P(192), Ui.P(474), Ui.P(132), Ui.P(44));
        _btnRefresh = new Rectangle(Ui.P(336), Ui.P(474), Ui.P(104), Ui.P(44));

        _rowH = Ui.P(52);
        if (_rows.Count > 0) RebuildBoxes();
    }

    private void ReloadRows()
    {
        _rows.Clear();
        foreach (var w in _cfg.Windows) _rows.Add(new TimeWindow { Start = w.Start, End = w.End });
        RebuildBoxes();
    }

    private void RebuildBoxes()
    {
        foreach (var b in _startBoxes) { Controls.Remove(b); b.Dispose(); }
        foreach (var b in _endBoxes) { Controls.Remove(b); b.Dispose(); }
        _startBoxes.Clear();
        _endBoxes.Clear();

        SuspendLayout();
        for (int i = 0; i < _rows.Count; i++)
        {
            var sb = new TimeBox { Minutes = _rows[i].Start };
            var eb = new TimeBox { Minutes = _rows[i].End };
            sb.ValueChanged += delegate { CollectBoxes(); };
            eb.ValueChanged += delegate { CollectBoxes(); };
            _startBoxes.Add(sb);
            _endBoxes.Add(eb);
            Controls.Add(sb);
            Controls.Add(eb);
        }
        ResumeLayout();

        _scroll = Math.Min(_scroll, MaxScroll);
        SyncRows();
    }

    private void CollectBoxes()
    {
        int n = Math.Min(_rows.Count, Math.Min(_startBoxes.Count, _endBoxes.Count));
        for (int i = 0; i < n; i++)
        {
            _rows[i].Start = _startBoxes[i].Minutes;
            _rows[i].End = _endBoxes[i].Minutes;
        }
        Invalidate();
    }

    private void SyncRows()
    {
        for (int i = 0; i < _startBoxes.Count; i++)
        {
            int top = -_scroll + i * _rowH;
            _startBoxes[i].Bounds = StartRect(top);
            _endBoxes[i].Bounds = EndRect(top);
            bool vis = top >= 0 && top + _rowH <= _viewport.Height;
            _startBoxes[i].Visible = vis;
            _endBoxes[i].Visible = vis;
        }
        Invalidate();
    }

    private Rectangle StartRect(int top) { return new Rectangle(_viewport.X + Ui.P(10), _viewport.Y + top + Ui.P(7), Ui.P(94), Ui.P(38)); }

    private Rectangle EndRect(int top) { return new Rectangle(_viewport.X + Ui.P(150), _viewport.Y + top + Ui.P(7), Ui.P(94), Ui.P(38)); }

    private Rectangle DelRect(int top) { return new Rectangle(_viewport.Right - Ui.P(48), _viewport.Y + top + Ui.P(7), Ui.P(36), Ui.P(36)); }

    private int VisibleRows { get { return Math.Max(1, _viewport.Height / _rowH); } }

    private int MaxScroll { get { return Math.Max(0, (_rows.Count - VisibleRows) * _rowH); } }

    private void ScrollBy(int dy)
    {
        if (MaxScroll <= 0) return;
        int step = dy > 0 ? _rowH : -_rowH;
        _scroll = Math.Max(0, Math.Min(MaxScroll, _scroll + step));
        SyncRows();
    }

    private void TrackListMouse(Point p)
    {
        int row = -1;
        int del = -1;
        if (_viewport.Contains(p))
        {
            int idx = (p.Y - _viewport.Y + _scroll) / _rowH;
            if (idx >= 0 && idx < _rows.Count)
            {
                row = idx;
                int top = -_scroll + idx * _rowH;
                if (DelRect(top).Contains(p)) del = idx;
            }
        }
        bool ch = false;
        if (del != _hoverDel) { _hoverDel = del; ch = true; }
        if (row != _hoverRow) { _hoverRow = row; ch = true; }
        if (ch) Invalidate();
    }

    private void ListClick(Point p)
    {
        int idx = (p.Y - _viewport.Y + _scroll) / _rowH;
        if (idx < 0 || idx >= _rows.Count) return;
        int top = -_scroll + idx * _rowH;
        if (DelRect(top).Contains(p)) DeleteRow(idx);
    }

    private void AddRow()
    {
        if (_busy) return;
        if (_rows.Count >= MaxWindows) { Flash("最多 " + MaxWindows + " 个时段", Ui.Bad); return; }
        int end = _rows.Count > 0 ? _rows[_rows.Count - 1].End : 12 * 60;
        _rows.Add(new TimeWindow { Start = (end + 60) % 1440, End = (end + 120) % 1440 });
        RebuildBoxes();
        _scroll = MaxScroll;
        SyncRows();
        Flash("已添加一个时段，改好时间后点保存", Ui.Sub);
    }

    private void DeleteRow(int i)
    {
        if (_busy) return;
        if (_rows.Count <= 1) { Flash("至少保留一个时段", Ui.Bad); return; }
        _rows.RemoveAt(i);
        _hoverDel = -1;
        RebuildBoxes();
        Flash("已删除一个时段，点保存才生效", Ui.Sub);
    }

    private void SaveAll()
    {
        if (_busy) return;
        CollectBoxes();
        if (_rows.Count == 0) { Flash("至少保留一个时段", Ui.Bad); return; }
        if (_blocked)
        {
            Flash("当前运行位置受限制，写不进 C:\\ProgramData\\NightSleep。把 NightSleep.exe 复制到桌面再双击运行。", Ui.Bad);
            return;
        }

        var cfg = new Config();
        foreach (var w in _rows) cfg.Windows.Add(new TimeWindow { Start = w.Start, End = w.End });
        try { cfg.Save(); }
        catch (Exception ex) { Flash("写入配置失败：" + ex.Message, Ui.Bad); return; }

        _busy = true;
        Flash("正在应用…", Ui.Sub);
        Application.DoEvents();

        App.WriteResult("");
        bool ok = App.IsAdmin() ? App.Apply() == 0 : App.RunElevated("--apply");
        _busy = false;

        if (ok)
        {
            _cfg = cfg;
            Flash("已保存并生效：" + cfg.Summary(), Ui.Ok);
        }
        else
        {
            string msg = App.ReadResult();
            if (string.IsNullOrEmpty(msg) || msg == "OK")
                msg = "保存失败：写不进 C:\\ProgramData\\NightSleep，或管理员授权被取消。把 exe 复制到桌面再试。";
            Flash(msg, Ui.Bad);
        }
        RefreshStatus();
    }

    private void StopLock()
    {
        if (_busy) return;
        if (MessageBox.Show(this, "停止锁定并删除计划任务？\r\n程序和配置会保留，下次保存即恢复。", "NightSleep",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        _busy = true;
        Flash("正在解除…", Ui.Sub);
        Application.DoEvents();
        App.WriteResult("");
        bool ok = App.IsAdmin() ? App.Uninstall() == 0 : App.RunElevated("--uninstall");
        _busy = false;
        if (ok) Flash("已停止并解除", Ui.Ok);
        else
        {
            string msg = App.ReadResult();
            Flash(string.IsNullOrEmpty(msg) ? "可能取消了管理员授权" : msg, Ui.Bad);
        }
        RefreshStatus();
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
        PaintRows(g);
        PaintListChrome(g);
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
        Glow(g, Ui.P(10), Ui.P(560), Ui.P(300), Ui.A(98, 146, 226, 198));
        Glow(g, Ui.P(570), Ui.P(590), Ui.P(280), Ui.A(88, 198, 178, 255));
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
            Ui.Text(g, "NightSleep", f, new Rectangle(Ui.P(60), Ui.P(14), Ui.P(240), Ui.P(30)), Ui.Ink, 0);
        using (var f = Ui.F(8.6f, FontStyle.Regular))
            Ui.Text(g, "到点就没得玩", f, new Rectangle(Ui.P(61), Ui.P(42), Ui.P(240), Ui.P(18)), Ui.Sub, 0);

        var c = _btnClose;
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

    private void PaintListChrome(Graphics g)
    {
        using (var f = Ui.F(9.4f, FontStyle.Bold))
            Ui.Text(g, "锁屏时段", f, new Rectangle(Ui.P(34), Ui.P(86), Ui.P(160), Ui.P(22)), Ui.Ink, 0);
        using (var f = Ui.F(8.4f, FontStyle.Regular))
            Ui.Text(g, "滚轮 / ↑↓ 调时间，左半边点一下加一小时", f,
                new Rectangle(Ui.P(200), Ui.P(86), Ui.P(326), Ui.P(22)), Ui.A(150, 92, 102, 124),
                TextFormatFlags.Right);

        using (var path = Ui.Round(_btnAdd, _btnAdd.Height / 2f))
        {
            using (var br = new SolidBrush(Ui.A(_hoverAdd ? 210 : 150, 255, 255, 255))) g.FillPath(br, path);
            using (var pen = new Pen(Ui.A(200, 255, 255, 255), 1.1f)) g.DrawPath(pen, path);
        }
        using (var f = Ui.F(8.4f, FontStyle.Regular))
            Ui.Text(g, "＋ 添加时段", f,
                new Rectangle(_btnAdd.X, _btnAdd.Y, _btnAdd.Width, _btnAdd.Height),
                _hoverAdd ? Ui.Ink : Ui.A(190, 60, 70, 96),
                TextFormatFlags.HorizontalCenter);

        if (MaxScroll > 0)
        {
            int trackX = _viewport.Right - Ui.P(9);
            int trackY = _viewport.Top + Ui.P(8);
            int trackH = _viewport.Height - Ui.P(16);
            using (var pen = new Pen(Ui.A(38, 60, 80, 120), Ui.P(3)))
                g.DrawLine(pen, trackX, trackY, trackX, trackY + trackH);
            float ratio = (float)_viewport.Height / (_rows.Count * _rowH);
            int thumbH = Math.Max(Ui.P(26), (int)(trackH * ratio));
            int thumbY = trackY + (int)((trackH - thumbH) * ((float)_scroll / MaxScroll));
            using (var pen = new Pen(Ui.A(105, 70, 90, 130), Ui.P(3)))
                g.DrawLine(pen, trackX, thumbY + Ui.P(2), trackX, thumbY + thumbH - Ui.P(2));
        }
    }

    private bool _hoverAdd;

    private void PaintRows(Graphics g)
    {
        var state = g.Save();
        using (var clip = Ui.Round(_viewport, Ui.P(14)))
            g.SetClip(clip, System.Drawing.Drawing2D.CombineMode.Intersect);

        for (int i = 0; i < _rows.Count; i++)
        {
            int top = -_scroll + i * _rowH;
            if (top < 0 || top + _rowH > _viewport.Height) continue;
            int y = _viewport.Y + top;
            var row = new Rectangle(_viewport.X + Ui.P(2), y + Ui.P(2), _viewport.Width - Ui.P(6), _rowH - Ui.P(4));

            if (i == _hoverRow)
            {
                using (var path = Ui.Round(row, Ui.P(12)))
                using (var br = new SolidBrush(Ui.A(120, 255, 255, 255)))
                    g.FillPath(br, path);
            }

            using (var f = Ui.F(9.2f, FontStyle.Regular))
                TextRenderer.DrawText(g, "到", f,
                    new Rectangle(_viewport.X + Ui.P(110), y + Ui.P(7), Ui.P(34), Ui.P(38)), Ui.Sub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            var del = DelRect(top);
            bool hov = i == _hoverDel;
            using (var path = Ui.Round(del, del.Height / 2f))
            {
                using (var br = new SolidBrush(hov ? Ui.A(235, 208, 74, 70) : Ui.A(150, 226, 232, 244)))
                    g.FillPath(br, path);
                using (var pen = new Pen(hov ? Ui.A(0, 255, 255, 255) : Ui.A(190, 255, 255, 255), 1.1f))
                    g.DrawPath(pen, path);
            }
            using (var f = Ui.F(12f, FontStyle.Regular))
                TextRenderer.DrawText(g, "×", f, del, hov ? Color.White : Ui.A(185, 58, 70, 94),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            if (i < _rows.Count - 1)
            {
                using (var pen = new Pen(Ui.A(30, 70, 90, 130), 1f))
                    g.DrawLine(pen, row.X + Ui.P(16), row.Bottom, row.Right - Ui.P(66), row.Bottom);
            }
        }

        g.Restore(state);
    }

    private void PaintButtons(Graphics g)
    {
        DrawButton(g, _btnSave, "保存并生效", true, _hoverBtn == 0, _pressBtn == 0);
        DrawButton(g, _btnStop, "停止并解除", false, _hoverBtn == 1, _pressBtn == 1);
        DrawButton(g, _btnRefresh, "刷新", false, _hoverBtn == 2, _pressBtn == 2);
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

    private void PaintStatus(Graphics g)
    {
        var c = _statusLocked ? Ui.Bad : Ui.Ok;
        int cx = Ui.P(46), cy = Ui.P(372);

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
            Ui.Text(g, _statusMain, f, new Rectangle(Ui.P(64), Ui.P(356), Ui.P(440), Ui.P(32)), c, 0);
        using (var f = Ui.F(8.8f, FontStyle.Regular))
        {
            Ui.Text(g, _statusSub1, f, new Rectangle(Ui.P(40), Ui.P(394), Ui.P(470), Ui.P(22)), Ui.Sub, 0);
            Ui.Text(g, _statusSub2, f, new Rectangle(Ui.P(40), Ui.P(418), Ui.P(470), Ui.P(22)), Ui.Sub, 0);
        }
    }

    private void PaintFooter(Graphics g)
    {
        using (var f = Ui.F(8.6f, FontStyle.Regular))
        {
            string text = _msg.Length > 0 ? _msg : "保存后立即生效，不用重新安装";
            Ui.Text(g, text, f, new Rectangle(Ui.P(22), Ui.P(530), Ui.P(516), Ui.P(22)), _msgColor, 0);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int btn = -1;
        if (_btnSave.Contains(e.Location)) btn = 0;
        else if (_btnStop.Contains(e.Location)) btn = 1;
        else if (_btnRefresh.Contains(e.Location)) btn = 2;

        bool add = _btnAdd.Contains(e.Location);
        bool close = _btnClose.Contains(e.Location);

        bool ch = (btn != _hoverBtn) || (add != _hoverAdd) || (close != _hoverClose);
        _hoverBtn = btn;
        _hoverAdd = add;
        _hoverClose = close;
        Cursor = (btn >= 0 || add) ? Cursors.Hand : Cursors.Default;
        TrackListMouse(e.Location);
        if (ch) Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        int btn = -1;
        if (_btnSave.Contains(e.Location)) btn = 0;
        else if (_btnStop.Contains(e.Location)) btn = 1;
        else if (_btnRefresh.Contains(e.Location)) btn = 2;

        if (btn >= 0) { _pressBtn = btn; Invalidate(); return; }
        if (_btnAdd.Contains(e.Location)) { AddRow(); return; }
        if (_btnClose.Contains(e.Location)) { Close(); return; }
        if (_viewport.Contains(e.Location)) { ListClick(e.Location); return; }
        if (e.Y < Ui.P(60)) DragWindow();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_viewport.Contains(e.Location)) ScrollBy(-e.Delta / 3);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_pressBtn < 0) return;
        int btn = _pressBtn;
        _pressBtn = -1;
        Invalidate();

        bool inside = (btn == 0 && _btnSave.Contains(e.Location)) ||
                      (btn == 1 && _btnStop.Contains(e.Location)) ||
                      (btn == 2 && _btnRefresh.Contains(e.Location));
        if (!inside) return;

        if (btn == 0) SaveAll();
        else if (btn == 1) StopLock();
        else if (btn == 2) { RefreshStatus(); Flash("已刷新", Ui.Sub); }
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

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Ui.S > 1f && ClientSize.Width > 0)
        {
            var rgn = CreateRoundRectRgn(0, 0, ClientSize.Width + 1, ClientSize.Height + 1, Ui.P(18), Ui.P(18));
            SetWindowRgn(Handle, rgn, true);
        }
    }
}

internal static class Program
{
    private static int SetWindows(string spec)
    {
        try
        {
            var list = new List<TimeWindow>();
            foreach (string part in spec.Split(','))
            {
                string[] ab = part.Trim().Split('-');
                if (ab.Length != 2) throw new ArgumentException("格式应为 开始-结束，用逗号分隔多个时段");
                list.Add(new TimeWindow { Start = TimeWindow.Parse(ab[0]), End = TimeWindow.Parse(ab[1]) });
            }
            if (list.Count == 0) throw new ArgumentException("至少一个时段");
            var cfg = new Config();
            cfg.Windows.AddRange(list);
            cfg.Save();
            return App.Apply();
        }
        catch (Exception ex)
        {
            App.WriteResult("参数错误：" + ex.Message);
            return 4;
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length > 1 && args[0] == "--set") return SetWindows(args[1]);
            if (args.Length > 0 && args[0] == "--apply") return App.Apply();
            if (args.Length > 0 && args[0] == "--uninstall") return App.Uninstall();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }
        catch (Exception ex)
        {
            App.WriteResult("启动失败：" + ex.Message);
            return 1;
        }
    }
}
