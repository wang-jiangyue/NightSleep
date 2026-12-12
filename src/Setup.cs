using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Program
{
    public const string AppName = "NightSleep";
    public const string AppTitle = "NightSleep 夜间锁屏";
    public const string Version = "1.0.0";

    public static string InstallDir
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NightSleep"); }
    }

    public static string AppExe { get { return Path.Combine(InstallDir, "NightSleep.exe"); } }
    public static string UninstallExe { get { return Path.Combine(InstallDir, "uninstall.exe"); } }

    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (mode == "--uninstall" || mode == "/uninstall")
        {
            Installer.UninstallInteractive();
            return;
        }

        if (!IsAdmin())
        {
            if (RelaunchElevated(args)) return;
            MessageBox.Show("安装需要管理员权限。请右键 → 以管理员身份运行。", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (mode == "--silent")
        {
            bool ok = Installer.Install(delegate(string s) { });
            Environment.Exit(ok ? 0 : 1);
        }
        if (mode == "--silent-uninstall")
        {
            bool ok = Installer.Uninstall(delegate(string s) { }, false);
            if (ok) Installer.ScheduleSelfDelete();
            Environment.Exit(ok ? 0 : 1);
        }

        Application.Run(new SetupForm());
    }

    public static bool IsAdmin()
    {
        var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool RelaunchElevated(string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath, string.Join(" ", args));
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }
}

internal static class Installer
{
    public static string LastError = "";

    public static bool IsInstalled()
    {
        return File.Exists(Program.AppExe);
    }

    public static string ReadEmbedded(string name)
    {
        using (Stream s = typeof(Installer).Assembly.GetManifestResourceStream(name))
        {
            if (s == null) throw new InvalidOperationException("缺少内置文件：" + name);
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return Convert.ToBase64String(ms.ToArray());
            }
        }
    }

    private static void Extract(string resourceName, string target)
    {
        string b64 = ReadEmbedded(resourceName);
        File.WriteAllBytes(target, Convert.FromBase64String(b64));
    }

    public static bool Install(Action<string> log)
    {
        try
        {
            LastError = "";
            Directory.CreateDirectory(Program.InstallDir);

            log("正在释放程序文件…");
            Extract("NightSleep.app", Program.AppExe);

            log("正在写入卸载程序…");
            File.Copy(Application.ExecutablePath, Program.UninstallExe, true);

            log("正在创建快捷方式…");
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            CreateShortcut(Path.Combine(desktop, "NightSleep.lnk"), Program.AppExe);
            string startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NightSleep");
            Directory.CreateDirectory(startMenu);
            CreateShortcut(Path.Combine(startMenu, "NightSleep.lnk"), Program.AppExe);

            log("正在注册卸载信息…");
            WriteUninstallKey();

            log("正在安装锁屏计划任务…");
            RunApp("--apply");

            log("安装完成。");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            log("失败：" + ex.Message);
            return false;
        }
    }

    public static bool Uninstall(Action<string> log, bool interactive)
    {
        try
        {
            LastError = "";
            if (interactive)
            {
                var r = MessageBox.Show(
                    "确定卸载 NightSleep？\r\n\r\n会删除计划任务、快捷方式和程序文件；你的时段设置会保留。",
                    Program.AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return false;
            }

            if (File.Exists(Program.AppExe))
            {
                log("正在移除锁屏计划任务…");
                RunApp("--uninstall");
            }

            log("正在删除快捷方式…");
            TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NightSleep.lnk"));
            TryDeleteDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NightSleep"));

            log("正在清理注册表…");
            DeleteUninstallKey();

            log("正在删除程序文件…");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            log("失败：" + ex.Message);
            return false;
        }
    }

    public static void UninstallInteractive()
    {
        var log = new System.Collections.Generic.List<string>();
        if (!Uninstall(log.Add, true)) return;
        ScheduleSelfDelete();
        MessageBox.Show("NightSleep 已卸载。\r\n\r\n时段配置文件在 %LOCALAPPDATA%\\NightSleep，需要的话手动删掉。",
            Program.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static string RunApp(string args)
    {
        try
        {
            if (!File.Exists(Program.AppExe)) return "";
            var psi = new ProcessStartInfo(Program.AppExe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            using (var p = Process.Start(psi))
            {
                string err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                return err;
            }
        }
        catch { return ""; }
    }

    private static void CreateShortcut(string lnkPath, string target)
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(t);
        object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
        Type sct = sc.GetType();
        sct.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
        sct.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(target) });
        sct.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
        sct.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "NightSleep 夜间锁屏" });
        sct.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
    }

    private static RegistryKey OpenKey(bool create)
    {
        using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        {
            if (create) return baseKey.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NightSleep");
            return baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NightSleep");
        }
    }

    private static void WriteUninstallKey()
    {
        using (var k = OpenKey(true))
        {
            if (k == null) return;
            k.SetValue("DisplayName", Program.AppTitle);
            k.SetValue("DisplayVersion", Program.Version);
            k.SetValue("Publisher", "NightSleep");
            k.SetValue("DisplayIcon", Program.AppExe);
            k.SetValue("InstallLocation", Program.InstallDir);
            k.SetValue("UninstallString", "\"" + Program.UninstallExe + "\" --uninstall");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    private static void DeleteUninstallKey()
    {
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                baseKey.DeleteSubKeyTree(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NightSleep", false);
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    /// <summary>启动结束后由 cmd 删除整个安装目录（自己删不掉自己）。</summary>
    public static void ScheduleSelfDelete()
    {
        try
        {
            string dir = Program.InstallDir;
            string cmd = "ping -n 3 127.0.0.1 >nul & rd /s /q \"" + dir + "\"";
            var psi = new ProcessStartInfo("cmd.exe", "/c " + cmd);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }
        catch { }
    }
}

internal static class Gfx
{
    public const float S = 1f;

    public static GraphicsPath Round(Rectangle r, float radius)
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

    public static readonly Color Ink = Color.FromArgb(26, 33, 47);
    public static readonly Color Sub = Color.FromArgb(94, 104, 124);
    public static readonly Color Accent = Color.FromArgb(46, 107, 230);
    public static readonly Color Ok = Color.FromArgb(16, 150, 103);
    public static readonly Color Bad = Color.FromArgb(212, 82, 78);

    public static void PaintBackdrop(Graphics g, int w, int h)
    {
        using (var br = new LinearGradientBrush(new Rectangle(0, 0, w, h),
            Color.FromArgb(242, 246, 253), Color.FromArgb(228, 239, 252), 35f))
            g.FillRectangle(br, 0, 0, w, h);

        Glow(g, w * 0.12f, h * 0.05f, w * 0.55f, Color.FromArgb(120, 110, 170, 255));
        Glow(g, w * 0.95f, h * 0.10f, w * 0.50f, Color.FromArgb(110, 255, 205, 155));
        Glow(g, w * 0.80f, h * 1.00f, w * 0.60f, Color.FromArgb(100, 130, 225, 185));
        Glow(g, w * 0.05f, h * 0.95f, w * 0.55f, Color.FromArgb(90, 185, 165, 255));
    }

    private static void Glow(Graphics g, float cx, float cy, float size, Color c)
    {
        var rect = new RectangleF(cx - size / 2f, cy - size / 2f, size, size);
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(rect);
            using (var br = new PathGradientBrush(path))
            {
                br.CenterColor = c;
                br.SurroundColors = new[] { Color.FromArgb(0, c.R, c.G, c.B) };
                g.FillPath(br, path);
            }
        }
    }

    public static void Glass(Graphics g, Rectangle r, float radius, Color tint, int shadow)
    {
        if (shadow > 0)
        {
            using (var sp = Round(new Rectangle(r.X, r.Y + shadow / 2, r.Width, r.Height), radius + shadow / 4f))
            using (var pen = new Pen(Color.FromArgb(22, tint.R, tint.G, tint.B), shadow))
                g.DrawPath(pen, sp);
        }
        using (var path = Round(r, radius))
        {
            using (var br = new LinearGradientBrush(r, Color.FromArgb(228, 255, 255, 255), Color.FromArgb(168, 255, 255, 255), 90f))
                g.FillPath(br, path);
            using (var pen = new Pen(Color.FromArgb(170, 255, 255, 255), 1.2f))
                g.DrawPath(pen, path);
        }
    }

    public static Font F(float px, FontStyle style)
    {
        return new Font("Microsoft YaHei UI", px, style, GraphicsUnit.Pixel);
    }
}

internal sealed class SetupForm : Form
{
    private readonly Rectangle _btnInstall = new Rectangle(20, 300, 150, 44);
    private readonly Rectangle _btnUninstall = new Rectangle(182, 300, 130, 44);
    private readonly Rectangle _btnClose = new Rectangle(342, 300, 130, 44);
    private readonly Rectangle _btnX = new Rectangle(444, 16, 28, 28);
    private string _msg = "";
    private Color _msgColor = Gfx.Sub;
    private bool _busy;
    private int _hover = -1;

    public SetupForm()
    {
        Text = "NightSleep 安装程序";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Color.White;
        try
        {
            using (var s = typeof(SetupForm).Assembly.GetManifestResourceStream("NightSleep.icon"))
                if (s != null) Icon = new Icon(s, new Size(256, 256));
        }
        catch { }

        ClientSize = new Size(492, 400);
        var rgn = CreateRoundRectRgn(0, 0, ClientSize.Width + 1, ClientSize.Height + 1, 18, 18);
        SetWindowRgn(Handle, rgn, true);

        _msg = Installer.IsInstalled() ? "已经装过了，可以直接卸载重装。" : "点「安装」，几十秒就好。";
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        IntPtr rgn = CreateRoundRectRgn(0, 0, ClientSize.Width + 1, ClientSize.Height + 1, 18, 18);
        SetWindowRgn(Handle, rgn, true);
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        Gfx.PaintBackdrop(g, ClientSize.Width, ClientSize.Height);

        DrawMark(g, new Rectangle(20, 18, 40, 40));
        using (var f = Gfx.F(19, FontStyle.Bold)) g.DrawString("NightSleep", f, new SolidBrush(Gfx.Ink), 70, 18);
        using (var f = Gfx.F(12, FontStyle.Regular)) g.DrawString("夜间锁屏 · 安装程序 v" + Program.Version, f, new SolidBrush(Gfx.Sub), 71, 42);

        var card = new Rectangle(20, 80, 452, 196);
        Gfx.Glass(g, card, 16, Gfx.Accent, 10);

        using (var f = Gfx.F(13, FontStyle.Bold)) g.DrawString("安装位置", f, new SolidBrush(Gfx.Sub), 38, 96);
        using (var f = Gfx.F(13, FontStyle.Regular)) g.DrawString(Program.InstallDir, f, new SolidBrush(Gfx.Ink), 38, 118);

        using (var f = Gfx.F(13, FontStyle.Bold)) g.DrawString("说明", f, new SolidBrush(Gfx.Sub), 38, 150);
        using (var f = Gfx.F(12.5f, FontStyle.Regular))
        {
            var rect = new RectangleF(38, 172, 416, 44);
            g.DrawString("装完会注册到「应用和功能」，并自动创建桌面快捷方式。\r\n会顺带安装锁屏计划任务，默认时段 13:00-15:00、22:00-07:00。", f, new SolidBrush(Gfx.Sub), rect);
        }

        using (var f = Gfx.F(12.5f, FontStyle.Regular))
            g.DrawString(_msg, f, new SolidBrush(_msgColor), 38, 238);

        DrawX(g);
        DrawButton(g, _btnInstall, "安装", _hover == 0, true);
        DrawButton(g, _btnUninstall, "卸载", _hover == 1, false);
        DrawButton(g, _btnClose, "关闭", _hover == 2, false);

        using (var f = Gfx.F(11, FontStyle.Regular))
            g.DrawString("作者：NightSleep  ·  " + DateTime.Now.Year + "  ·  安装后可在程序里随时改时段", f, new SolidBrush(Gfx.Sub), 22, 372);
    }

    private void DrawMark(Graphics g, Rectangle r)
    {
        using (var path = Gfx.Round(r, 12))
        using (var br = new LinearGradientBrush(r, Color.FromArgb(96, 150, 250), Color.FromArgb(44, 96, 210), 90f))
            g.FillPath(br, path);

        using (var moon = new GraphicsPath())
        {
            moon.AddEllipse(r.X + r.Width * 0.20f, r.Y + r.Height * 0.16f, r.Width * 0.52f, r.Height * 0.52f);
            using (var cut = new GraphicsPath())
            {
                cut.AddEllipse(r.X + r.Width * 0.40f, r.Y + r.Height * 0.12f, r.Width * 0.50f, r.Height * 0.50f);
                using (var region = new Region(moon))
                {
                    region.Exclude(cut);
                    using (var wb = new SolidBrush(Color.White)) g.FillRegion(wb, region);
                }
            }
        }
    }

    private void DrawX(Graphics g)
    {
        using (var path = Gfx.Round(_btnX, _btnX.Height / 2f))
        {
            using (var br = new SolidBrush(Color.FromArgb(_hover == 3 ? 240 : 190, 255, 255, 255))) g.FillPath(br, path);
            using (var pen = new Pen(Color.FromArgb(60, 40, 70, 130), 1f)) g.DrawPath(pen, path);
        }
        using (var pen = new Pen(Gfx.Sub, 1.8f))
        {
            g.DrawLine(pen, _btnX.X + 9, _btnX.Y + 9, _btnX.Right - 9, _btnX.Bottom - 9);
            g.DrawLine(pen, _btnX.Right - 9, _btnX.Y + 9, _btnX.X + 9, _btnX.Bottom - 9);
        }
    }

    private void DrawButton(Graphics g, Rectangle r, string text, bool hover, bool primary)
    {
        using (var path = Gfx.Round(r, 14))
        {
            if (primary)
            {
                using (var br = new LinearGradientBrush(r, Color.FromArgb(74, 130, 245), Color.FromArgb(38, 92, 210), 90f))
                    g.FillPath(br, path);
                if (hover)
                    using (var hl = new SolidBrush(Color.FromArgb(26, 255, 255, 255))) g.FillPath(hl, path);
            }
            else
            {
                using (var br = new LinearGradientBrush(r, Color.FromArgb(hover ? 250 : 216, 255, 255, 255), Color.FromArgb(hover ? 236 : 190, 255, 255, 255), 90f))
                    g.FillPath(br, path);
                using (var pen = new Pen(Color.FromArgb(150, 255, 255, 255), 1.2f)) g.DrawPath(pen, path);
                using (var pen = new Pen(Color.FromArgb(30, 40, 70, 130), 1f)) g.DrawPath(pen, path);
            }
        }

        using (var f = Gfx.F(14, FontStyle.Bold))
        using (var br = new SolidBrush(primary ? Color.White : Gfx.Ink))
        {
            SizeF sz = g.MeasureString(text, f);
            g.DrawString(text, f, br, r.X + (r.Width - sz.Width) / 2f, r.Y + (r.Height - sz.Height) / 2f - 1);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int h = HitTest(e.Location);
        if (h != _hover) { _hover = h; Invalidate(); Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (_hover != -1) { _hover = -1; Invalidate(); }
        base.OnMouseLeave(e);
    }

    private int HitTest(Point p)
    {
        if (_btnInstall.Contains(p)) return 0;
        if (_btnUninstall.Contains(p)) return 1;
        if (_btnClose.Contains(p)) return 2;
        if (_btnX.Contains(p)) return 3;
        return -1;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        if (_busy) return;
        switch (HitTest(e.Location))
        {
            case 0: DoInstall(); break;
            case 1: DoUninstall(); break;
            case 2: Close(); break;
            case 3: Close(); break;
        }
        base.OnMouseClick(e);
    }

    private void DoInstall()
    {
        _busy = true;
        try
        {
            var log = new System.Collections.Generic.List<string>();
            Action<string> sink = delegate(string s) { Flash(s, Gfx.Sub); Application.DoEvents(); };
            bool ok = Installer.Install(sink);
            if (ok)
            {
                Flash("安装完成，正在打开程序…", Gfx.Ok);
                Application.DoEvents();
                try { Process.Start(Program.AppExe); } catch { }
                System.Threading.Thread.Sleep(600);
                Close();
            }
            else
            {
                Flash("安装失败：" + Installer.LastError, Gfx.Bad);
            }
        }
        finally { _busy = false; }
    }

    private void DoUninstall()
    {
        if (!Installer.IsInstalled())
        {
            Flash("还没安装，没什么可卸的。", Gfx.Sub);
            return;
        }
        _busy = true;
        try
        {
            var log = new System.Collections.Generic.List<string>();
            Action<string> sink = delegate(string s) { Flash(s, Gfx.Sub); Application.DoEvents(); };
            if (!Installer.Uninstall(sink, true)) { Flash("已取消。", Gfx.Sub); return; }
            Installer.ScheduleSelfDelete();
            MessageBox.Show("已卸载。时段配置还在 %LOCALAPPDATA%\\NightSleep，需要的话手动删。",
                "NightSleep", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
        finally { _busy = false; }
    }

    private void Flash(string s, Color c)
    {
        _msg = s;
        _msgColor = c;
        Invalidate();
        Update();
    }
}
