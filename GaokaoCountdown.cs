using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

// 声明目标框架，WinForms 才会启用 4.7+ 的高 DPI 改善（ToolStrip / 上下文菜单缩放）
[assembly: System.Runtime.Versioning.TargetFramework(
    ".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: AssemblyVersion("1.1.1.0")]
[assembly: AssemblyFileVersion("1.1.1.0")]

// 高考倒计时悬浮文字（Catime 风格）：无边框透明窗口，锁定后鼠标穿透，只做桌面水印。
// 单文件、无第三方依赖，用 .NET Framework 自带的 csc.exe 编译，见 README。
internal sealed class CountdownForm : Form
{
    // ===== 常量 =====
    private static readonly DateTime GaokaoTarget = new DateTime(2028, 6, 7, 9, 0, 0);
    private const int XueKaoMonth = 12;
    private const int XueKaoDay = 26;
    private const int XueKaoHour = 9;

    private const float MinFontSize = 8f;
    private const float MaxFontSize = 200f;

    private static readonly string ExeDir = AppDomain.CurrentDomain.BaseDirectory;
    private static readonly string FontsDir = Path.Combine(ExeDir, "fonts");

    // 默认字体和托盘图标编进 exe（csc /resource:），运行时不需要任何附带文件
    private const string FontResource = "Terminess.ttf";
    private const string IconResource = "app.ico";

    // 设置放 %APPDATA%：exe 在 Program Files 或移动文件夹后仍能保存
    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GaokaoCountdown");
    private static readonly string SettingsPath = Path.Combine(DataDir, "settings.txt");
    private static readonly string LegacySettingsPath = Path.Combine(ExeDir, "settings.txt");

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "GaokaoCountdown";

    private const int WM_HOTKEY = 0x0312;
    private const int HotkeyId = 0x4B31;
    private const uint ModAlt = 0x0001, ModControl = 0x0002;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;

    private static readonly Color TransparentKey = Color.FromArgb(1, 2, 3);

    private static readonly Color[] Palette =
    {
        Color.White,                       // 纯白
        Color.FromArgb(255, 210, 80),      // 暖黄
        Color.FromArgb(255, 110, 130),     // 粉红
        Color.FromArgb(90, 220, 160),      // 薄荷绿
        Color.FromArgb(110, 190, 255),     // 天蓝
        Color.Black,                       // 纯黑
    };

    private static readonly string[] PaletteNames = { "白色", "黄色", "粉色", "绿色", "蓝色", "黑色" };

    private static readonly float[] SizePresets = { 14f, 20f, 26f, 36f };
    private static readonly string[] SizePresetNames = { "小 14", "中 20", "大 26", "超大 36" };

    private static readonly int[] SpecialDays =
        { 666, 555, 444, 333, 222, 111, 100, 99, 88, 66, 50, 40, 30, 20, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1 };

    private static readonly string[] Quotes =
    {
        "乾坤未定，你我皆是黑马",
        "所有的失去了，会以另一种方式归来",
        "你要搞清楚自己人生的剧本，你不是父母的续集",
        "同是寒窗苦读，怎能甘拜下风",
        "愿你合上笔盖的那一刻，有战士收刀入鞘的骄傲",
        "半山腰太挤了，我们山顶见",
        "所谓万丈深渊，下去也是前程万里",
        "星光不问赶路人，时光不负有心人",
        "我当然不会试图摘月，我要月亮奔我而来",
        "这笔墨写下的是天亮",
    };

    // ===== 状态 =====
    private readonly Timer timer = new Timer();
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly NotifyIcon tray = new NotifyIcon();
    private readonly Random rng = new Random();

    private static PrivateFontCollection defaultFonts;
    private static byte[] defaultFontData;
    private static IntPtr fontBuffer;                  // AddMemoryFont 用的非托管内存，常驻不释放
    private static readonly Dictionary<string, PrivateFontCollection> fileFonts =
        new Dictionary<string, PrivateFontCollection>();
    private static readonly Dictionary<string, GlyphCoverage> coverageCache =
        new Dictionary<string, GlyphCoverage>();

    private Font font;
    private Font fallbackFont;                         // 当前字体缺字时用来画中文/符号
    private GlyphCoverage coverage;
    private string text = "";
    private bool examDay, specialDay;

    private bool editMode, dragging, sizeDrag, rainbow, hotkeyReady;
    private Point dragStart;

    private int colorIndex, showMode = 1, fontMode, targetMode;
    private float fontSize = 26f;
    private string systemFontName = "Consolas";
    private string fontFile = "";

    private ToolStripMenuItem sizeInfo;
    private ToolStripMenuItem xueKaoItem;
    private DpiMenuRenderer renderer;
    private float menuScale = 1f;

    private string quote;
    private DateTime quoteUntil;
    private bool hasPosition;

    public CountdownForm()
    {
        // 最先订阅：下面任何一句都可能提前创建窗口句柄（例如 TopMost 下的 CenterToScreen），
        // 晚订阅就永远等不到 HandleCreated，热键和锁定态都会失效。
        HandleCreated += (s, e) =>
        {
            RegisterEditHotkey();
            SetEditMode(false);                // 启动即锁定
        };

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;   // 尺寸全按文字实测，交给系统缩放会错位
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        Text = "高考倒计时";
        BackColor = TransparentKey;
        TransparencyKey = TransparentKey;
        Cursor = Cursors.SizeAll;
        KeyPreview = true;

        LoadSettings();
        if (!hasPosition) CenterToScreen();   // 首次运行摆屏幕中间

        BuildMenu();
        this.ContextMenuStrip = menu;          // 窗口与托盘共用一个菜单，勾选状态天然一致
        tray.Icon = LoadIcon();
        tray.ContextMenuStrip = menu;
        tray.Visible = true;
        tray.MouseClick += (s, e) =>
        {
            if (e.Button == MouseButtons.Left) Visible = !Visible;
        };
        UpdateTitle();

        BuildFont();

        timer.Interval = 200;
        timer.Tick += (s, e) => Tick();
        timer.Start();

        FormClosing += (s, e) =>
        {
            SaveSettings();
            if (hotkeyReady) UnregisterHotKey(Handle, HotkeyId);
            tray.Visible = false;
            tray.Dispose();
        };

        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Escape && editMode) SetEditMode(false);
        };
    }

    // 不出现在 Alt+Tab 切换列表（WS_EX_TOOLWINDOW）；锁定态加 WS_EX_TRANSPARENT 让鼠标穿透。
    // 用 CreateParams 而不是 SetWindowLong：WinForms 自己也会改 EXSTYLE，直接写会被覆盖。
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x80;
            if (!editMode) cp.ExStyle |= WS_EX_TRANSPARENT;
            return cp;
        }
    }

    // ===== 内容与绘制 =====
    private void Tick()
    {
        string next = ComposeText();
        bool changed = next != text;
        if (changed)
        {
            text = next;
            FitToText(next);
        }
        if (changed || rainbow) Invalidate();   // 彩虹是逐帧算色，必须持续重绘
    }

    private string ComposeText()
    {
        DateTime now = DateTime.Now;

        if (quote != null && now < quoteUntil) return quote;
        quote = null;

        DateTime target = GetTarget(now);
        TimeSpan remain = target - now;
        if (remain.TotalSeconds < 0) remain = TimeSpan.Zero;

        examDay = now.Date == target.Date && remain.TotalSeconds > 0;
        if (examDay) return "必胜！";

        specialDay = Array.IndexOf(SpecialDays, remain.Days) >= 0;
        string s = showMode == 0
            ? remain.Days + "天"
            : remain.Days + "天 " + remain.Hours.ToString("00") + ":" +
              remain.Minutes.ToString("00") + ":" + remain.Seconds.ToString("00");
        return specialDay ? s + "!" : s;
    }

    // 学考按“下一个 12 月 26 日”：考试当天过后仍显示当天，到次日才滚到明年
    private DateTime GetTarget(DateTime now)
    {
        if (targetMode == 0) return GaokaoTarget;

        DateTime target = new DateTime(now.Year, XueKaoMonth, XueKaoDay, XueKaoHour, 0, 0);
        if (now >= target.Date.AddDays(1)) target = target.AddYears(1);
        return target;
    }

    private string ExamName
    {
        get { return targetMode == 0 ? "高考" : "学考"; }
    }

    private void UpdateTitle()
    {
        Text = ExamName + "倒计时";
        tray.Text = ExamName + "倒计时";
    }

    // 量尺寸前把数字统一换成 8：比例字体每秒数字宽度不同，否则窗口会逐秒抖动、也会打断菜单
    private static string WidthProbe(string s)
    {
        char[] chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (chars[i] >= '0' && chars[i] <= '9') chars[i] = '8';
        return new string(chars);
    }

    // 窗口尺寸按当前文字实测，文字变化时才调用，避免每秒抖动
    private void FitToText(string s)
    {
        if (font == null) return;
        SizeF size;
        using (Graphics g = CreateGraphics()) size = MeasureText(g, WidthProbe(s));
        int w = (int)Math.Ceiling(size.Width) + 16;
        int h = (int)Math.Ceiling(size.Height) + 6;
        if (w != Width || h != Height) SetBounds(Left, Top, w, h);
    }

    // 内置字体和 fonts/ 里的字体大多只带数字和冒号，缺字时按 Unicode 字形覆盖切段，
    // 交给中文字体补画“天”、符号和语录，避免出现方框或比例奇怪的备用字形
    private sealed class TextRun
    {
        public string Text;
        public Font Font;
    }

    private static readonly StringFormat Typographic = StringFormat.GenericTypographic;

    private List<TextRun> BuildRuns(string s)
    {
        List<TextRun> runs = new List<TextRun>();
        if (string.IsNullOrEmpty(s) || font == null) return runs;

        StringBuilder sb = new StringBuilder();
        bool main = true;
        for (int i = 0; i < s.Length; )
        {
            int cp = char.ConvertToUtf32(s, i);
            int len = char.IsHighSurrogate(s[i]) && i + 1 < s.Length ? 2 : 1;
            bool useMain = coverage == null || fallbackFont == null || coverage.Has(cp);
            if (sb.Length > 0 && useMain != main)
            {
                runs.Add(new TextRun { Text = sb.ToString(), Font = main ? font : fallbackFont });
                sb.Length = 0;
            }
            main = useMain;
            sb.Append(s, i, len);
            i += len;
        }
        if (sb.Length > 0)
            runs.Add(new TextRun { Text = sb.ToString(), Font = main ? font : fallbackFont });
        return runs;
    }

    // 字体磅值 × DPI/72 得到像素高，比较不同字体的基线位置用
    private static float Ascent(Font f, Graphics g)
    {
        float pixels = f.SizeInPoints * g.DpiY / 72f;
        try
        {
            return pixels * f.FontFamily.GetCellAscent(f.Style) / f.FontFamily.GetEmHeight(f.Style);
        }
        catch
        {
            // 个别字体取不到字体度量时按 0.8 倍字号估算，不能让绘制抛异常
            return pixels * 0.8f;
        }
    }

    private SizeF MeasureText(Graphics g, string s)
    {
        List<TextRun> runs = BuildRuns(s);
        float maxAscent = font == null ? 0f : Ascent(font, g);
        foreach (TextRun run in runs) maxAscent = Math.Max(maxAscent, Ascent(run.Font, g));

        float width = 0f, height = 0f;
        foreach (TextRun run in runs)
        {
            SizeF size = g.MeasureString(run.Text, run.Font, PointF.Empty, Typographic);
            width += size.Width;
            height = Math.Max(height, maxAscent - Ascent(run.Font, g) + size.Height);
        }
        return new SizeF(width, height);
    }

    // 多字体基线对齐，否则中文和数字会一高一低
    private void DrawText(Graphics g, string s, Brush brush, float x, float y)
    {
        List<TextRun> runs = BuildRuns(s);
        float maxAscent = font == null ? 0f : Ascent(font, g);
        foreach (TextRun run in runs) maxAscent = Math.Max(maxAscent, Ascent(run.Font, g));

        foreach (TextRun run in runs)
        {
            g.DrawString(run.Text, run.Font, brush, x, y + maxAscent - Ascent(run.Font, g), Typographic);
            x += g.MeasureString(run.Text, run.Font, PointF.Empty, Typographic).Width;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        if (editMode)
        {
            // 编辑模式：实心底块（透明像素会被色键抠掉，半透明画不出效果），提示此刻可拖动/可右键
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(40, 44, 62)))
                g.FillRectangle(bg, ClientRectangle);
        }

        if (font == null || text.Length == 0) return;

        Color color;
        if (rainbow) color = HslToRgb((DateTime.Now.Ticks / 4000) % 360, 0.9f, 0.65f);
        else if (previewColor >= 0) color = Palette[previewColor];   // 悬停预览优先于特殊天数变色
        else if (examDay) color = Color.FromArgb(255, 60, 60);
        else if (specialDay) color = Color.FromArgb(255, 80, 80);
        else color = Palette[colorIndex];

        using (SolidBrush b = new SolidBrush(color))
            DrawText(g, text, b, 6, 0);
    }

    private static Color HslToRgb(float h, float s, float l)
    {
        float c = (1 - Math.Abs(2 * l - 1)) * s;
        float x = c * (1 - Math.Abs((h / 60f) % 2 - 1));
        float m = l - c / 2;
        float r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }
        return Color.FromArgb(255,
            (int)((r + m) * 255), (int)((g + m) * 255), (int)((b + m) * 255));
    }

    // ===== 编辑模式 / 热键 =====
    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private void SetEditMode(bool on)
    {
        editMode = on;
        UpdateStyles();          // 重算 CreateParams：锁定态挂穿透位，编辑态摘掉
        if (on) Activate();
        RefreshChecks();
        Invalidate();
    }

    // 锁定后窗口收不到鼠标消息，所以必须有全局热键回到编辑模式
    private void RegisterEditHotkey()
    {
        try { hotkeyReady = RegisterHotKey(Handle, HotkeyId, ModControl | ModAlt, (uint)Keys.E); }
        catch { hotkeyReady = false; }   // 热键被占用/受限时托盘菜单仍可用
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
        {
            SetEditMode(!editMode);
            return;
        }
        base.WndProc(ref m);
    }

    // ===== 字体 =====
    private Font CreateFont(float size)
    {
        return CreateFont(size, fontMode, systemFontName, fontFile);
    }

    // 显式传参版本：悬停预览要按“候选值”造字体，不能改已保存的设置
    private Font CreateFont(float size, int mode, string systemName, string file)
    {
        try
        {
            if (mode == 1 && !string.IsNullOrEmpty(systemName))
            {
                Font f = TrySystemFont(systemName, size, FontStyle.Bold) ??
                         TrySystemFont(systemName, size, FontStyle.Regular);
                if (f != null) return f;
            }

            if (mode == 2 && !string.IsNullOrEmpty(file))
            {
                string path = Path.Combine(FontsDir, file);
                if (File.Exists(path))
                {
                    PrivateFontCollection fonts = GetFileFonts(path);
                    if (fonts.Families.Length > 0)
                        return new Font(fonts.Families[0], size, FontStyle.Regular);
                }
            }

            PrivateFontCollection builtin = GetDefaultFonts();
            if (builtin != null && builtin.Families.Length > 0)
                return new Font(builtin.Families[0], size, FontStyle.Regular);
        }
        catch { }

        try { return new Font("Consolas", size, FontStyle.Bold); }   // 兜底
        catch { return new Font(FontFamily.GenericSansSerif, size, FontStyle.Bold); }
    }

    // 缺字时用的中文字体：雅黑优先，找不到再试黑体和系统 UI 字体
    private static readonly string[] FallbackFontNames =
        { "Microsoft YaHei UI", "Microsoft YaHei", "微软雅黑", "SimHei", "Segoe UI" };

    private static Font TrySystemFont(string name, float size, FontStyle style)
    {
        try
        {
            Font f = new Font(name, size, style);
            if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.FontFamily.Name, name, StringComparison.OrdinalIgnoreCase))
                return f;
            f.Dispose();
        }
        catch { }
        return null;
    }

    private static Font CreateFallbackFont(float size, bool bold)
    {
        FontStyle style = bold ? FontStyle.Bold : FontStyle.Regular;
        foreach (string name in FallbackFontNames)
        {
            Font f = TrySystemFont(name, size, style);
            if (f == null && bold) f = TrySystemFont(name, size, FontStyle.Regular);
            if (f != null) return f;
        }
        try { return new Font(FontFamily.GenericSansSerif, size, style); }
        catch { return new Font(FontFamily.GenericSansSerif, size); }
    }

    // 查当前字体是否真的带这个字：内存/文件字体读 cmap，系统字体问 GDI
    private sealed class GlyphCoverage
    {
        private readonly HashSet<int> codepoints;
        private readonly string faceName;
        private readonly Dictionary<int, bool> probed;

        private static readonly GlyphCoverage All = new GlyphCoverage();

        private GlyphCoverage() { }
        private GlyphCoverage(HashSet<int> cps) { codepoints = cps; }
        private GlyphCoverage(string face) { faceName = face; probed = new Dictionary<int, bool>(); }

        public static GlyphCoverage ForFontData(byte[] data)
        {
            if (data == null) return All;
            HashSet<int> cps = ParseCmap(data);
            return cps == null || cps.Count == 0 ? All : new GlyphCoverage(cps);
        }

        public static GlyphCoverage ForSystemFont(string name)
        {
            return string.IsNullOrEmpty(name) ? All : new GlyphCoverage(name);
        }

        public bool Has(int cp)
        {
            if (cp < 0) return false;
            if (codepoints != null) return codepoints.Contains(cp);
            if (faceName == null) return true;

            bool ok;
            if (!probed.TryGetValue(cp, out ok))
            {
                ok = SystemFontHasGlyph(faceName, cp);
                probed[cp] = ok;
            }
            return ok;
        }

        private const uint GGI_MARK_NONEXISTING_GLYPHS = 0x0001;

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation,
            int weight, uint italic, uint underline, uint strikeOut, uint charSet,
            uint outputPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string face);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetGlyphIndicesW(IntPtr hdc, string text, int count,
            [Out] ushort[] glyphs, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

        private static bool SystemFontHasGlyph(string family, int cp)
        {
            if (cp > 0xFFFF) return true;   // 生僻的增补平面字符交给 GDI+ 自己处理

            IntPtr hfont = IntPtr.Zero, hdc = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hfont = CreateFontW(-16, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, family);
                if (hfont == IntPtr.Zero) return true;
                hdc = GetDC(IntPtr.Zero);
                if (hdc == IntPtr.Zero) return true;
                old = SelectObject(hdc, hfont);

                ushort[] glyph = new ushort[1];
                uint result = GetGlyphIndicesW(hdc, ((char)cp).ToString(), 1, glyph,
                    GGI_MARK_NONEXISTING_GLYPHS);
                return result != 0xFFFFFFFF && glyph[0] != 0xFFFF;
            }
            catch { return true; }
            finally
            {
                if (hdc != IntPtr.Zero)
                {
                    if (old != IntPtr.Zero) SelectObject(hdc, old);
                    ReleaseDC(IntPtr.Zero, hdc);
                }
                if (hfont != IntPtr.Zero) DeleteObject(hfont);
            }
        }

        // ---- TrueType/OpenType cmap 解析（format 4 / 12 / 13 / 6）----
        private static HashSet<int> ParseCmap(byte[] data)
        {
            try
            {
                if (data == null || data.Length < 12) return null;

                int font = 0;
                if (data[0] == 0x74 && data[1] == 0x74 && data[2] == 0x63 && data[3] == 0x66) // ttcf
                    font = (int)ReadU32(data, 12);

                int numTables = ReadU16(data, font + 4);
                int cmap = -1;
                for (int i = 0; i < numTables; i++)
                {
                    int record = font + 12 + i * 16;
                    if (data[record] == 'c' && data[record + 1] == 'm' &&
                        data[record + 2] == 'a' && data[record + 3] == 'p')
                    {
                        cmap = (int)ReadU32(data, record + 8);
                        break;
                    }
                }
                if (cmap < 0) return null;

                int subCount = ReadU16(data, cmap + 2);
                int bestOffset = -1, bestScore = -1;
                for (int i = 0; i < subCount; i++)
                {
                    int record = cmap + 4 + i * 8;
                    int platform = ReadU16(data, record);
                    int encoding = ReadU16(data, record + 2);
                    int offset = cmap + (int)ReadU32(data, record + 4);
                    int format = ReadU16(data, offset);

                    int score;
                    if (format == 12 || format == 13) score = 4;
                    else if (format == 4) score = 3;
                    else if (format == 6) score = 2;
                    else continue;

                    if (platform != 0 && platform != 3) continue;
                    if (platform == 3 && encoding != 1 && encoding != 10) continue;
                    if (encoding == 10 || encoding == 4 || encoding == 6) score += 2;

                    if (score > bestScore) { bestScore = score; bestOffset = offset; }
                }
                if (bestOffset < 0) return null;

                HashSet<int> set = new HashSet<int>();
                int chosen = ReadU16(data, bestOffset);
                if (chosen == 4) ParseFormat4(data, bestOffset, set);
                else if (chosen == 12 || chosen == 13) ParseFormat12(data, bestOffset, chosen == 13, set);
                else if (chosen == 6) ParseFormat6(data, bestOffset, set);
                return set;
            }
            catch { return null; }
        }

        private static void ParseFormat4(byte[] data, int offset, HashSet<int> set)
        {
            int segCount = ReadU16(data, offset + 6) / 2;
            int endBase = offset + 14;
            int startBase = endBase + segCount * 2 + 2;
            int deltaBase = startBase + segCount * 2;
            int rangeBase = deltaBase + segCount * 2;

            for (int i = 0; i < segCount; i++)
            {
                int end = ReadU16(data, endBase + i * 2);
                int start = ReadU16(data, startBase + i * 2);
                int delta = ReadU16(data, deltaBase + i * 2);
                int rangeOffset = ReadU16(data, rangeBase + i * 2);
                if (start > end || start == 0xFFFF) continue;

                for (int cp = start; cp <= end && cp < 0xFFFF; cp++)
                {
                    int glyph;
                    if (rangeOffset == 0)
                    {
                        glyph = (cp + delta) & 0xFFFF;
                    }
                    else
                    {
                        int address = rangeBase + i * 2 + rangeOffset + (cp - start) * 2;
                        glyph = ReadU16(data, address);
                        if (glyph != 0) glyph = (glyph + delta) & 0xFFFF;
                    }
                    if (glyph != 0) set.Add(cp);
                }
            }
        }

        private static void ParseFormat12(byte[] data, int offset, bool constant, HashSet<int> set)
        {
            long groups = ReadU32(data, offset + 12);
            int groupBase = offset + 16;
            for (long i = 0; i < groups; i++)
            {
                int record = groupBase + (int)(i * 12);
                if (record + 11 >= data.Length) break;
                int start = (int)ReadU32(data, record);
                int end = (int)ReadU32(data, record + 4);
                int glyph = (int)ReadU32(data, record + 8);
                if (start > end) continue;

                for (int cp = start; cp <= end; cp++)
                {
                    int g = constant ? glyph : glyph + (cp - start);
                    if (g != 0) set.Add(cp);
                }
            }
        }

        private static void ParseFormat6(byte[] data, int offset, HashSet<int> set)
        {
            int first = ReadU16(data, offset + 6);
            int count = ReadU16(data, offset + 8);
            for (int i = 0; i < count; i++)
            {
                int glyph = ReadU16(data, offset + 10 + i * 2);
                if (glyph != 0) set.Add(first + i);
            }
        }

        private static int ReadU16(byte[] data, int offset)
        {
            if (offset < 0 || offset + 1 >= data.Length) return 0;
            return (data[offset] << 8) | data[offset + 1];
        }

        private static long ReadU32(byte[] data, int offset)
        {
            if (offset < 0 || offset + 3 >= data.Length) return 0;
            return ((long)data[offset] << 24) | ((long)data[offset + 1] << 16) |
                   ((long)data[offset + 2] << 8) | data[offset + 3];
        }
    }

    private static GlyphCoverage GetCoverage(int mode, string systemName, string file)
    {
        string key;
        byte[] data = null;

        if (mode == 1)
        {
            key = "sys:" + systemName;
        }
        else if (mode == 2 && !string.IsNullOrEmpty(file))
        {
            key = "file:" + file;
            try
            {
                string path = Path.Combine(FontsDir, file);
                if (File.Exists(path)) data = File.ReadAllBytes(path);
            }
            catch { }
        }
        else
        {
            key = "builtin";
            data = GetDefaultFontData();
        }

        GlyphCoverage coverage;
        if (!coverageCache.TryGetValue(key, out coverage))
        {
            coverage = mode == 1
                ? GlyphCoverage.ForSystemFont(systemName)
                : GlyphCoverage.ForFontData(data);
            coverageCache[key] = coverage;
        }
        return coverage;
    }

    private static byte[] GetDefaultFontData()
    {
        if (defaultFontData == null) defaultFontData = ReadResource(FontResource);
        return defaultFontData;
    }

    private void ApplyFont(Font next, GlyphCoverage cov, float size, bool bold)
    {
        Font oldFont = font;
        Font oldFallback = fallbackFont;

        font = next;                 // 先换再释放，绘制线程不会拿到已释放对象
        coverage = cov;
        fallbackFont = CreateFallbackFont(size, bold);

        if (oldFont != null) oldFont.Dispose();
        if (oldFallback != null) oldFallback.Dispose();
    }

    // ===== 字体 =====
    // 编进 exe 的资源：读成字节数组（字体要用非托管内存喂 AddMemoryFont）
    private static byte[] ReadResource(string name)
    {
        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        {
            if (s == null) return null;
            using (MemoryStream ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }
    }

    private static PrivateFontCollection GetDefaultFonts()
    {
        if (defaultFonts == null)
        {
            byte[] data = GetDefaultFontData();
            if (data == null) return null;

            defaultFonts = new PrivateFontCollection();
            // AddMemoryFont 要求这块内存一直有效，所以放在非托管堆且不释放（进程生命周期内就一份）
            fontBuffer = Marshal.AllocHGlobal(data.Length);
            Marshal.Copy(data, 0, fontBuffer, data.Length);
            defaultFonts.AddMemoryFont(fontBuffer, data.Length);
        }
        return defaultFonts;
    }

    // 缓存持有：PrivateFontCollection 被 GC 回收后 GDI+ 会崩
    private static PrivateFontCollection GetFileFonts(string path)
    {
        string key = Path.GetFileName(path);
        PrivateFontCollection pfc;
        if (!fileFonts.TryGetValue(key, out pfc))
        {
            pfc = new PrivateFontCollection();
            pfc.AddFontFile(path);
            fileFonts[key] = pfc;
        }
        return pfc;
    }

    private void BuildFont()
    {
        ApplyFont(CreateFont(fontSize), GetCoverage(fontMode, systemFontName, fontFile),
                  fontSize, fontMode == 1);

        text = ComposeText();
        FitToText(text);
        Invalidate();
    }

    // ===== 悬停预览：鼠标划过菜单选项时临时套用，移开/关菜单即还原，不写设置 =====
    private int previewColor = -1;
    private bool hasPreview;

    private void PreviewColor(int index)
    {
        previewColor = index;
        hasPreview = true;
        Invalidate();
    }

    private void PreviewFont(int mode, string systemName, string file, float size)
    {
        ApplyFont(CreateFont(size, mode, systemName, file),
                  GetCoverage(mode, systemName, file), size, mode == 1);

        hasPreview = true;
        FitToText(text);
        Invalidate();
    }

    private void ClearPreview()
    {
        if (!hasPreview) return;
        hasPreview = false;
        previewColor = -1;
        BuildFont();                 // 按已保存的设置重建字体和窗口尺寸
    }

    // ===== 鼠标 =====
    private static float ClampFontSize(float size)
    {
        return Math.Max(MinFontSize, Math.Min(MaxFontSize, size));
    }

    private int SizeGrabWidth
    {
        get { return Math.Max(12, (int)Math.Round(14 * menuScale)); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        if (e.Button == MouseButtons.Middle)
        {
            rainbow = !rainbow;      // 彩蛋：彩虹流光
            Invalidate();
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            dragging = true;
            dragStart = e.Location;
            sizeDrag = e.X > Width - SizeGrabWidth;   // 右边缘拖动 = 调字号
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (dragging && sizeDrag)
        {
            // 无极缩放：按像素连续变化，不再吸附固定档位
            fontSize = ClampFontSize(fontSize + (e.X - dragStart.X) * 0.5f);
            dragStart = e.Location;
            BuildFont();
            return;
        }
        if (dragging)
        {
            Point p = Location;
            p.Offset(e.X - dragStart.X, e.Y - dragStart.Y);
            Location = p;
            return;
        }
        Cursor = e.X > Width - SizeGrabWidth ? Cursors.SizeWE : Cursors.SizeAll;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!dragging) return;
        dragging = false;
        sizeDrag = false;
        SaveSettings();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        // 滚轮 0.5pt 一档；按住 Shift 用 0.1pt 微调
        float step = (ModifierKeys & Keys.Shift) != 0 ? 0.1f : 0.5f;
        fontSize = ClampFontSize(fontSize + Math.Sign(e.Delta) * step);
        BuildFont();
        SaveSettings();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left) return;
        quote = Quotes[rng.Next(Quotes.Length)];   // 彩蛋：双击显示语录 4 秒
        quoteUntil = DateTime.Now.AddSeconds(4);
        text = ComposeText();
        FitToText(text);
        Invalidate();
    }

    // ===== 菜单 =====
    private void BuildMenu()
    {
        // 菜单跟着系统 DPI 走：字形（磅值）自动随 DPI 放大，勾选区和内边距这些像素值手动补
        menuScale = GetSystemScale();
        Font systemMenuFont = SystemFonts.MenuFont;
        if (systemMenuFont != null) menu.Font = systemMenuFont;
        renderer = new DpiMenuRenderer(menuScale);
        menu.Renderer = renderer;

        Add("编辑模式  Ctrl+Alt+E", "edit", () => SetEditMode(!editMode)).Font =
            new Font(menu.Font, FontStyle.Bold);
        menu.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem targets = new ToolStripMenuItem("倒计时目标");
        Add(targets, "高考 2028-06-07 09:00", "target0", () => SetTargetMode(0));
        xueKaoItem = Add(targets, "学考 12-26 09:00", "target1", () => SetTargetMode(1));
        targets.DropDownOpening += (s, e) =>
        {
            xueKaoItem.Text = "学考 " + GetTarget(DateTime.Now).ToString("yyyy-MM-dd") + " 09:00";
            ApplyMenuDpi();
        };
        menu.Items.Add(targets);

        ToolStripMenuItem colors = new ToolStripMenuItem("颜色");
        for (int i = 0; i < Palette.Length; i++)
        {
            int idx = i;
            Hover(Add(colors, PaletteNames[i], "color:" + i, () => { colorIndex = idx; SaveAndRefresh(); }),
                  () => PreviewColor(idx));
        }
        menu.Items.Add(colors);

        ToolStripMenuItem fonts = new ToolStripMenuItem("字体");
        fonts.DropDownOpening += (s, e) => FillFontMenu(fonts);   // 每次打开重扫 fonts 目录
        menu.Items.Add(fonts);
        FillFontMenu(fonts);

        ToolStripMenuItem sizes = new ToolStripMenuItem("字号");
        sizeInfo = new ToolStripMenuItem("当前：" + FormatFontSize(fontSize) + " pt");
        sizeInfo.Enabled = false;
        sizes.DropDownItems.Add(sizeInfo);
        sizes.DropDownItems.Add(new ToolStripSeparator());
        Add(sizes, "自定义字号...", "sizecustom", PickFontSize);
        sizes.DropDownItems.Add(new ToolStripSeparator());
        for (int i = 0; i < SizePresets.Length; i++)
        {
            int idx = i;
            Hover(Add(sizes, SizePresetNames[i], "size:" + i, () =>
                  {
                      fontSize = SizePresets[idx];
                      BuildFont();
                      SaveAndRefresh();
                  }),
                  () => PreviewFont(fontMode, systemFontName, fontFile, SizePresets[idx]));
        }
        sizes.DropDownOpening += (s, e) =>
        {
            sizeInfo.Text = "当前：" + FormatFontSize(fontSize) + " pt（滚轮无极缩放）";
            ApplyMenuDpi();
        };
        menu.Items.Add(sizes);

        Add("只显示天数", "mode0", () => { showMode = 0; BuildFont(); SaveAndRefresh(); });
        Add("天数+时分秒", "mode1", () => { showMode = 1; BuildFont(); SaveAndRefresh(); });

        menu.Items.Add(new ToolStripSeparator());
        Add("窗口置顶", "top", () => { TopMost = !TopMost; SaveAndRefresh(); });
        Add("开机自启", "autorun", () => { SetAutoRun(!GetAutoRun()); RefreshChecks(); });

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, (s, e) => Close()));

        menu.Opening += (s, e) => ApplyMenuDpi();   // 每次弹出前按当前 DPI 重新适配
        menu.Closed += (s, e) => ClearPreview();   // 菜单关掉兜底还原
        ApplyMenuDpi();
        RefreshChecks();
    }

    private static string FormatFontSize(float size)
    {
        return size.ToString("0.#", CultureInfo.InvariantCulture);
    }

    private void SetTargetMode(int mode)
    {
        if (targetMode == mode) return;
        targetMode = mode;
        quote = null;                       // 切目标立即生效，不等语录结束
        quoteUntil = DateTime.MinValue;
        UpdateTitle();
        BuildFont();
        SaveAndRefresh();
    }

    // 高分屏菜单：DPI 缩放值单独算，不改字号磅值（磅值本身已经随 DPI 变大）
    private static float GetSystemScale()
    {
        try
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                return Math.Max(1f, g.DpiX / 96f);
        }
        catch { return 1f; }
    }

    private void ApplyMenuDpi()
    {
        menuScale = GetSystemScale();

        int image = Math.Max(16, (int)Math.Round(16 * menuScale));
        menu.ImageScalingSize = new Size(image, image);
        if (renderer != null) renderer.Scale = menuScale;
        ApplyItemMetrics(menu.Items);
    }

    private void ApplyItemMetrics(ToolStripItemCollection items)
    {
        int pad = Math.Max(1, (int)Math.Round(3 * menuScale));
        int image = Math.Max(16, (int)Math.Round(16 * menuScale));

        foreach (ToolStripItem item in items)
        {
            ToolStripMenuItem mi = item as ToolStripMenuItem;
            if (mi == null) continue;

            mi.Padding = new Padding(0, pad, 0, pad);
            if (mi.DropDownItems.Count > 0)
            {
                ToolStripDropDownMenu dropDown = mi.DropDown as ToolStripDropDownMenu;
                if (dropDown != null)
                {
                    dropDown.ImageScalingSize = new Size(image, image);
                    dropDown.Padding = new Padding(Math.Max(2, (int)Math.Round(2 * menuScale)));
                }
                ApplyItemMetrics(mi.DropDownItems);
            }
        }
    }

    // 矢量勾选：高分屏下不再是小而糊的 16px 位图
    private sealed class DpiMenuRenderer : ToolStripProfessionalRenderer
    {
        public float Scale;

        public DpiMenuRenderer(float scale)
        {
            Scale = scale;
            RoundedEdges = false;
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle r = e.ImageRectangle;
            if (r.Width <= 0 || r.Height <= 0) return;

            Graphics g = e.Graphics;
            SmoothingMode oldMode = g.SmoothingMode;
            Color color = e.Item.Selected ? SystemColors.HighlightText : e.Item.ForeColor;

            using (Pen pen = new Pen(color, Math.Max(1.4f, 1.7f * Scale)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.SmoothingMode = SmoothingMode.AntiAlias;

                float w = r.Width, h = r.Height;
                g.DrawLines(pen, new[]
                {
                    new PointF(r.X + w * 0.22f, r.Y + h * 0.52f),
                    new PointF(r.X + w * 0.42f, r.Y + h * 0.72f),
                    new PointF(r.X + w * 0.78f, r.Y + h * 0.28f),
                });
            }
            g.SmoothingMode = oldMode;
        }
    }

    // 悬停预览绑定：进入时套用候选值，离开时还原
    private ToolStripMenuItem Hover(ToolStripMenuItem item, Action enter)
    {
        item.MouseEnter += (s, e) => enter();
        item.MouseLeave += (s, e) => ClearPreview();
        return item;
    }

    private ToolStripMenuItem Add(string label, string tag, Action click)
    {
        return Add(menu, label, tag, click);
    }

    private static ToolStripMenuItem Add(ToolStripMenuItem parent, string label, string tag, Action click)
    {
        ToolStripMenuItem item = new ToolStripMenuItem(label);
        item.Tag = tag;
        item.Click += (s, e) => click();
        parent.DropDownItems.Add(item);
        return item;
    }

    private static ToolStripMenuItem Add(ContextMenuStrip parent, string label, string tag, Action click)
    {
        ToolStripMenuItem item = new ToolStripMenuItem(label);
        item.Tag = tag;
        item.Click += (s, e) => click();
        parent.Items.Add(item);
        return item;
    }

    private void FillFontMenu(ToolStripMenuItem fonts)
    {
        fonts.DropDownItems.Clear();

        Hover(Add(fonts, "默认 (Catime Terminess)", "font0", () => { fontMode = 0; BuildFont(); SaveAndRefresh(); }),
              () => PreviewFont(0, systemFontName, fontFile, fontSize));
        Add(fonts, "选择系统字体...", "font1", PickSystemFont);

        try
        {
            if (!Directory.Exists(FontsDir))
            {
                AddHint(fonts, "（把 .ttf/.otf 放进程序目录的 fonts 文件夹）");
                return;
            }

            bool found = false;
            foreach (string ext in new[] { "*.ttf", "*.otf" })
            {
                foreach (string path in Directory.GetFiles(FontsDir, ext))
                {
                    string name = Path.GetFileName(path);
                    if (name.Equals("Terminess.ttf", StringComparison.OrdinalIgnoreCase)) continue;
                    found = true;
                    string captured = name;
                    Hover(Add(fonts, Shorten(name), "fontfile:" + name, () =>
                          {
                              fontFile = captured;
                              fontMode = 2;
                              BuildFont();
                              SaveAndRefresh();
                          }),
                          () => PreviewFont(2, systemFontName, captured, fontSize));
                }
            }
            if (!found) AddHint(fonts, "（把 .ttf/.otf 放进程序目录的 fonts 文件夹）");
        }
        catch { }
        ApplyMenuDpi();
    }

    private static void AddHint(ToolStripMenuItem parent, string label)
    {
        ToolStripMenuItem hint = new ToolStripMenuItem(label);
        hint.Enabled = false;
        parent.DropDownItems.Add(hint);
    }

    private static string Shorten(string name)
    {
        return name.Length > 40 ? name.Substring(0, 37) + "..." : name;
    }

    private void PickSystemFont()
    {
        using (FontDialog fd = new FontDialog())
        {
            fd.ShowColor = false;
            try { fd.Font = new Font(systemFontName, 12f); } catch { }
            if (fd.ShowDialog(this) != DialogResult.OK) return;
            systemFontName = fd.Font.Name;
            fontMode = 1;
            BuildFont();
            SaveAndRefresh();
        }
    }

    // 滑块 + 数值框，拖动时实时套用；取消则还原
    private void PickFontSize()
    {
        float original = fontSize;

        using (Form dlg = new Form())
        {
            dlg.Text = "自定义字号";
            dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
            dlg.StartPosition = FormStartPosition.CenterParent;
            dlg.MinimizeBox = false;
            dlg.MaximizeBox = false;
            dlg.ShowInTaskbar = false;
            dlg.AutoScaleMode = AutoScaleMode.Dpi;
            dlg.AutoScaleDimensions = new SizeF(96f, 96f);
            dlg.Font = SystemFonts.MessageBoxFont;
            dlg.ClientSize = new Size(324, 150);

            Label caption = new Label();
            caption.AutoSize = true;
            caption.Location = new Point(16, 14);
            caption.Text = "字号：" + FormatFontSize(fontSize) + " pt";

            TrackBar bar = new TrackBar();
            bar.Minimum = (int)(MinFontSize * 2);
            bar.Maximum = (int)(MaxFontSize * 2);
            bar.TickStyle = TickStyle.None;
            bar.SmallChange = 1;
            bar.LargeChange = 20;
            bar.Location = new Point(12, 40);
            bar.Width = 300;
            bar.Value = Math.Max(bar.Minimum, Math.Min(bar.Maximum, (int)Math.Round(fontSize * 2)));

            NumericUpDown num = new NumericUpDown();
            num.DecimalPlaces = 1;
            num.Increment = 0.5m;
            num.Minimum = (decimal)MinFontSize;
            num.Maximum = (decimal)MaxFontSize;
            num.Location = new Point(16, 98);
            num.Width = 92;
            num.Value = (decimal)fontSize;

            Button ok = new Button();
            ok.Text = "确定";
            ok.DialogResult = DialogResult.OK;
            ok.Location = new Point(150, 96);
            ok.Size = new Size(76, 28);

            Button cancel = new Button();
            cancel.Text = "取消";
            cancel.DialogResult = DialogResult.Cancel;
            cancel.Location = new Point(234, 96);
            cancel.Size = new Size(76, 28);

            dlg.AcceptButton = ok;
            dlg.CancelButton = cancel;

            bool syncing = false;
            EventHandler apply = (s, e) =>
            {
                if (syncing) return;
                syncing = true;

                float value = bar.Value / 2f;
                num.Value = (decimal)value;
                caption.Text = "字号：" + FormatFontSize(value) + " pt";
                fontSize = value;
                BuildFont();

                syncing = false;
            };
            bar.ValueChanged += apply;
            num.ValueChanged += (s, e) =>
            {
                if (syncing) return;
                syncing = true;

                bar.Value = Math.Max(bar.Minimum,
                    Math.Min(bar.Maximum, (int)Math.Round(num.Value * 2)));
                float value = bar.Value / 2f;
                caption.Text = "字号：" + FormatFontSize(value) + " pt";
                fontSize = value;
                BuildFont();

                syncing = false;
            };
            dlg.FormClosing += (s, e) =>
            {
                if (dlg.DialogResult != DialogResult.OK)
                {
                    fontSize = original;
                    BuildFont();
                }
            };

            dlg.Controls.Add(caption);
            dlg.Controls.Add(bar);
            dlg.Controls.Add(num);
            dlg.Controls.Add(ok);
            dlg.Controls.Add(cancel);

            dlg.ShowDialog(this);
            SaveAndRefresh();        // 取消时 FormClosing 已还原，勾选状态照常刷新
        }
    }

    private void SaveAndRefresh()
    {
        SaveSettings();
        RefreshChecks();
        Invalidate();
    }

    private void RefreshChecks()
    {
        UpdateChecks(menu.Items);
    }

    private void UpdateChecks(ToolStripItemCollection items)
    {
        foreach (ToolStripItem item in items)
        {
            ToolStripMenuItem mi = item as ToolStripMenuItem;
            if (mi == null) continue;
            string tag = mi.Tag as string;
            if (tag != null) ApplyCheck(mi, tag);
            if (mi.DropDownItems.Count > 0) UpdateChecks(mi.DropDownItems);
        }
    }

    private void ApplyCheck(ToolStripMenuItem mi, string tag)
    {
        switch (tag)
        {
            case "edit": mi.Checked = editMode; return;
            case "top": mi.Checked = TopMost; return;
            case "autorun": mi.Checked = GetAutoRun(); return;
            case "mode0": mi.Checked = showMode == 0; return;
            case "mode1": mi.Checked = showMode == 1; return;
            case "font0": mi.Checked = fontMode == 0; return;
            case "font1": mi.Checked = fontMode == 1; return;
            case "target0": mi.Checked = targetMode == 0; return;
            case "target1": mi.Checked = targetMode == 1; return;
        }

        if (tag.StartsWith("color:"))
            mi.Checked = tag == "color:" + colorIndex;
        else if (tag.StartsWith("size:"))
        {
            float preset = SizePresets[int.Parse(tag.Substring(5), CultureInfo.InvariantCulture)];
            mi.Checked = Math.Abs(fontSize - preset) < 0.05f;
        }
        else if (tag.StartsWith("fontfile:"))
            mi.Checked = fontMode == 2 && tag.Substring(9) == fontFile;
    }

    private Icon LoadIcon()
    {
        byte[] ico = ReadResource(IconResource);
        if (ico != null)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream(ico))
                    return new Icon(ms, SystemInformation.SmallIconSize);   // 托盘按小尺寸取帧，避免缩放糊
            }
            catch { }
        }
        try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch { }
        return SystemIcons.Application;
    }

    // ===== 设置 =====
    // settings.txt 行序（旧版一致）：
    // 0 位置 X,Y  1 颜色  2 字号  3 显示模式  4 置顶  5 字体模式  6 系统字体名  7 fonts 内文件名
    // 8 倒计时目标（0 高考 / 1 学考），旧文件没有这一行时默认高考
    private void LoadSettings()
    {
        // 只有旧位置确实有设置才迁移；否则保持“无设置”状态，等首次定位后再写
        bool legacy = !File.Exists(SettingsPath) && File.Exists(LegacySettingsPath);
        string path = legacy ? LegacySettingsPath : SettingsPath;

        try
        {
            if (File.Exists(path))
            {
                string[] lines = File.ReadAllLines(path);
                if (lines.Length >= 1) ApplyPosition(lines[0]);
                if (lines.Length >= 2) int.TryParse(lines[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out colorIndex);
                if (lines.Length >= 3) float.TryParse(lines[2], NumberStyles.Float, CultureInfo.InvariantCulture, out fontSize);
                if (lines.Length >= 4) int.TryParse(lines[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out showMode);
                if (lines.Length >= 5) TopMost = lines[4] == "1";
                if (lines.Length >= 6) int.TryParse(lines[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out fontMode);
                if (lines.Length >= 7 && lines[6].Length > 0) systemFontName = lines[6];
                if (lines.Length >= 8 && lines[7].Length > 0) fontFile = lines[7];
                if (lines.Length >= 9) int.TryParse(lines[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out targetMode);
            }
        }
        catch { }

        // 范围校验放在 try 外：文件坏一半也不该带着非法值跑
        if (colorIndex < 0 || colorIndex >= Palette.Length) colorIndex = 0;
        if (fontMode < 0 || fontMode > 2) fontMode = 0;
        if (showMode < 0 || showMode > 1) showMode = 1;
        if (targetMode < 0 || targetMode > 1) targetMode = 0;
        fontSize = ClampFontSize(fontSize);

        if (legacy) SaveSettings();   // 迁移到 %APPDATA%，旧文件保留不动
    }

    private void ApplyPosition(string line)
    {
        string[] parts = line.Split(',');
        if (parts.Length < 2) return;

        int x, y;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)) return;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y)) return;

        // 夹回屏幕内：换显示器 / 改分辨率后不会跑到看不见的地方
        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(
            Math.Max(wa.Left, Math.Min(x, wa.Right - 80)),
            Math.Max(wa.Top, Math.Min(y, wa.Bottom - 40)));
        hasPosition = true;
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllLines(SettingsPath, new[]
            {
                Location.X.ToString(CultureInfo.InvariantCulture) + "," +
                    Location.Y.ToString(CultureInfo.InvariantCulture),
                colorIndex.ToString(CultureInfo.InvariantCulture),
                fontSize.ToString(CultureInfo.InvariantCulture),
                showMode.ToString(CultureInfo.InvariantCulture),
                TopMost ? "1" : "0",
                fontMode.ToString(CultureInfo.InvariantCulture),
                systemFontName,
                fontFile,
                targetMode.ToString(CultureInfo.InvariantCulture),
            });
        }
        catch { }
    }

    // ===== 开机自启 =====
    private static bool GetAutoRun()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                return key != null && key.GetValue(RunValueName) != null;
        }
        catch { return false; }
    }

    private static void SetAutoRun(bool enable)
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (enable) key.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"");
                else key.DeleteValue(RunValueName, false);
            }
        }
        catch { }
    }

    [STAThread]
    public static void Main()
    {
        Application.EnableVisualStyles();
        Application.Run(new CountdownForm());
    }
}
