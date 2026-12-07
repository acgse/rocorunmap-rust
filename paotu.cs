// PAOTU.exe —— 只做一件事：沿 route11.txt 这条轨道，从第 11 圈跑到第 1 圈。
// 用法：PAOTU.exe [--uid 2550978] [--航线 route11.txt] [--窗口 197652]
// 飞行中按 F8 立刻停（松开所有按键并退出）。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Paotu
{
    // ================= Win32 =================
    internal static class W
    {
        public struct RECT { public int L, T, R, B; }
        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        public delegate bool CtrlHandler(uint type);
        [DllImport("kernel32.dll")] public static extern bool SetConsoleCtrlHandler(CtrlHandler h, bool add);
        [DllImport("kernel32.dll")] public static extern bool SetConsoleOutputCP(uint cp);
    }

    // ================= Interception（只发键盘） =================
    internal static class Ic
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct KeyStroke { public ushort code; public ushort state; public uint information; }

        public const ushort KEY_UP = 0x01;
        public const int DevKbd = 1;

        [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr interception_create_context();
        [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void interception_destroy_context(IntPtr ctx);
        [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int interception_send(IntPtr ctx, int device, ref KeyStroke stroke, uint n);
    }

    internal sealed class Inj : IDisposable
    {
        IntPtr _ctx;
        static readonly string[] Hold = new string[] { "w", "a", "s", "d", "space" };

        public Inj()
        {
            _ctx = Ic.interception_create_context();
            if (_ctx == IntPtr.Zero)
                throw new InvalidOperationException("Interception 不可用：请确认驱动已装、并且用管理员身份运行");
            ReleaseAll();
        }

        static ushort Code(string n)
        {
            switch (n)
            {
                case "esc": return 0x01;
                case "1": return 0x02;
                case "w": return 0x11;
                case "a": return 0x1E;
                case "s": return 0x1F;
                case "d": return 0x20;
                case "space": return 0x39;
            }
            throw new ArgumentException("未知键：" + n);
        }

        void Send(string n, bool down)
        {
            Ic.KeyStroke s = new Ic.KeyStroke();
            s.code = Code(n);
            s.state = (ushort)(down ? 0 : Ic.KEY_UP);
            s.information = 0;
            Ic.interception_send(_ctx, Ic.DevKbd, ref s, 1);
        }

        public void Down(string n) { Send(n, true); }
        public void Up(string n) { Send(n, false); }

        public void Tap(string n, int hold)
        {
            Send(n, true);
            Thread.Sleep(hold < 1 ? 30 : hold);
            Send(n, false);
        }

        public void ReleaseAll()
        {
            for (int i = 0; i < Hold.Length; i++)
                try { Send(Hold[i], false); } catch { }
        }

        public void Dispose()
        {
            ReleaseAll();
            if (_ctx != IntPtr.Zero) Ic.interception_destroy_context(_ctx);
        }
    }

    // ================= 主程序 =================
    internal static class P
    {
        const string HELPER = "http://127.0.0.1:4939";
        const double BRUSH_PCT = 2.78;

        static string _uid = "2550978";
        static List<double[]> _track = new List<double[]>();
        static int _idx;
        static IntPtr _win = IntPtr.Zero;
        static double _yaw = double.NaN;      // 相机朝向（W 键对应的绝对方位角）
        static double _u, _v, _z;
        static double _usedDelta;
        static double _zTarget = 45000;   // 巡航高度（game_z），到顶就不再拍空格
        static bool _stopOnVariant = true;   // 遇到异色/炫彩是否停下（--异色 不停 可关闭）
        static volatile bool _stop;
        static Inj _inj;
        static W.CtrlHandler _closeHandler;   // 必须留引用，否则会被 GC 掉

        // 8 方向按键组合：下标 4 是正前方（W）
        static readonly string[][] Combos = new string[][] {
            new string[]{ "s" }, new string[]{ "s","a" }, new string[]{ "a" }, new string[]{ "w","a" },
            new string[]{ "w" }, new string[]{ "w","d" }, new string[]{ "d" }, new string[]{ "s","d" },
            new string[]{ "s" }
        };

        static int Main(string[] a)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                try { Console.WriteLine("[异常] " + e.ExceptionObject); } catch { }
            };
            W.SetProcessDPIAware();
            W.SetConsoleOutputCP(65001);

            string winArg = "", ringOpt = "";
            bool uidGiven = false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] == "--uid" && i + 1 < a.Length) { _uid = a[++i]; uidGiven = true; }
                else if ((a[i] == "--窗口" || a[i] == "--hwnd") && i + 1 < a.Length) winArg = a[++i];
                else if (a[i] == "--高度" && i + 1 < a.Length) double.TryParse(a[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out _zTarget);
                else if (a[i] == "--圈" && i + 1 < a.Length) ringOpt = a[++i];
                else if (a[i] == "--异色" && i + 1 < a.Length)
                {
                    string v = a[++i].Trim();
                    _stopOnVariant = !(v == "0" || v == "不停" || v == "关" || v == "off" || v == "no");
                }
                else if (a[i] == "--不抓异色" || a[i] == "--不停异色" || a[i] == "--异色不停") _stopOnVariant = false;
                else if (a[i] == "--异色停") _stopOnVariant = true;
                else if (a[i] == "帮助" || a[i] == "--help" || a[i] == "-h") { Help(); return 0; }
            }

            Console.WriteLine("PAOTU —— 沿轨道从第 11 圈跑到第 1 圈（F8 随时停）");
            if (!LoadTrackFromExe()) { Console.WriteLine("[航线] exe 里没带航线数据"); return 2; }
            Console.WriteLine("[航线] 内置航线 " + _track.Count + " 个航点（不需要 route11.txt）");
            // --圈 9-5：只跑第 9 圈到第 5 圈（前面的圈数大、后面的圈数小）
            if (ringOpt.Length > 0)
            {
                string[] rr = ringOpt.Split('-');
                int hi, lo;
                if (rr.Length == 2 && int.TryParse(rr[0].Trim(), out hi) && int.TryParse(rr[1].Trim(), out lo))
                {
                    if (hi < lo) { int t2 = hi; hi = lo; lo = t2; }
                    List<double[]> sub = new List<double[]>();
                    for (int i = 0; i < _track.Count; i++)
                    {
                        int r = (int)_track[i][2];
                        if (r <= hi && r >= lo) sub.Add(_track[i]);
                    }
                    if (sub.Count > 4) { _track = sub; Console.WriteLine("[航线] 只跑第 " + hi + " 圈 -> 第 " + lo + " 圈（" + sub.Count + " 个航点）"); }
                    else Console.WriteLine("[航线] --圈 " + ringOpt + " 里没有航点，按全程跑");
                }
            }
            Console.WriteLine(string.Format("[航线] 第 {0} 圈 -> 第 {1} 圈", (int)_track[0][2], (int)_track[_track.Count - 1][2]));

            // 没给 --uid 就用助手里当前选中的号，避免换个人测试时读错号
            if (!uidGiven)
            {
                string sel = DetectUid();
                if (sel.Length > 0) _uid = sel;
            }
            Console.WriteLine("[账号] uid=" + _uid);

            if (!ReadPos(out _u, out _v)) { Console.WriteLine("[位置] 读不到助手坐标，请确认洛克助手已打开、uid=" + _uid + " 是当前登录的号"); return 3; }

            // 从「最外圈离当前位置最近的点」开始，别从文件第一点硬飞过去
            int maxRing = (int)_track[0][2];
            double bd = 1e9; int bi = 0;
            for (int i = 0; i < _track.Count; i++)
            {
                if ((int)_track[i][2] != maxRing) continue;
                double d = Dist(_u, _v, _track[i][0], _track[i][1]);
                if (d < bd) { bd = d; bi = i; }
            }
            _idx = bi;
            Console.WriteLine(string.Format("[轨道] 当前位置 {0:0.##},{1:0.##}，从第 {2} 圈离得最近的点 {3:0.##},{4:0.##}（{5:0.##}%）接入",
                _u, _v, maxRing, _track[bi][0], _track[bi][1], bd));

            _win = winArg.Length > 0 ? (IntPtr)long.Parse(winArg) : FindGameWindow();
            if (_win == IntPtr.Zero) { Console.WriteLine("[窗口] 没找到《洛克王国：世界》窗口，请先把游戏打开再运行"); return 4; }
            Console.WriteLine("[窗口] 操作窗口句柄 " + _win + "（《" + Title(_win) + "》）");

            // 切到游戏窗口；切不过去就每秒重试，最多 10 秒
            for (int i = 0; i < 10; i++)
            {
                EnsureWin();
                if (W.GetForegroundWindow() == _win) break;
                Console.WriteLine("[窗口] 正在切到《洛克王国：世界》…");
                Thread.Sleep(1000);
            }
            if (W.GetForegroundWindow() != _win) { Console.WriteLine("[窗口] 切不过去，请手动点一下游戏窗口再重跑"); return 6; }
            Console.WriteLine("[窗口] 已切到游戏窗口，准备起飞");

            // 程序自己生成一份「该涂哪里」的覆盖表，用来核对进度和漏涂
            BuildNeed();
            Console.WriteLine("[涂色] 自己生成覆盖表：" + _needTotal + " 格（笔刷半径 " + BRUSH_R + "%）");

            try { _inj = new Inj(); }
            catch (Exception ex) { Console.WriteLine("[注入] " + ex.Message); return 5; }

            using (_inj)
            {
                StartAbort(_inj);
                StartVariantWatch(_inj);
                // 直接点控制台右上角 × 或 Ctrl+C 时也把按键松开，别让角色一直顶着按键跑
                _closeHandler = delegate(uint type)
                {
                    try { _inj.ReleaseAll(); } catch { }
                    return false;
                };
                W.SetConsoleCtrlHandler(_closeHandler, true);

                Console.WriteLine("[起飞] 连点空格 12 下…");
                for (int i = 0; i < 12 && !_stop; i++) { _inj.Tap("space", 90); Thread.Sleep(250); }
                Thread.Sleep(600);
                ReadPos(out _u, out _v);
                Console.WriteLine(string.Format("[高度] 目标 {0:0}（起飞后 {1:0}），到顶就停止拍空格", _zTarget, _z));

                DateTime t0 = DateTime.Now, lastLog = t0;
                double speed = 3.0;
                MarkVisit(_u, _v);

                while (!_stop)
                {
                    EnsureWin();
                    double u, v;
                    if (!ReadPos(out u, out v)) { Thread.Sleep(600); continue; }

                    if (_idx >= _track.Count - 2)
                    {
                        Console.WriteLine("[完成] 已到第 1 圈终点，用时 " + ((int)(DateTime.Now - t0).TotalMinutes) + " 分");
                        break;
                    }

                    double tu, tv, cross; string note;
                    LineTarget(ref _idx, u, v, 0.5, 0.8, out tu, out tv, out cross, out note);
                    int ring = (int)_track[_idx][2];

                    double d = Dist(u, v, tu, tv);
                    int ms = (int)Math.Min(1200.0, Math.Max(250.0, d / speed * 1000.0 * 0.7));
                    Steer(Angle(tu - u, tv - v), ms);
                    Thread.Sleep(120);

                    double nu, nv;
                    if (!ReadPos(out nu, out nv)) { Thread.Sleep(300); continue; }
                    MarkVisit(nu, nv);
                    double moved = Dist(u, v, nu, nv);
                    if (moved > 0.04)
                    {
                        CalibYaw(Angle(nu - u, nv - v), _usedDelta);
                        double inst = moved / ((ms + 120) / 1000.0);
                        if (inst > 0.02 && inst < 40) speed = speed * 0.75 + inst * 0.25;
                    }

                    if ((DateTime.Now - lastLog).TotalSeconds >= 20)
                    {
                        lastLog = DateTime.Now;
                        Console.WriteLine(string.Format("[进度] 第 {0} 圈  {1}/{2} 点  ({3:0.##},{4:0.##})  z={5:0}  离轨道 {6:0.##}%  速度 {7:0.##}%/s  已覆盖 {8:0.#}%",
                            ring, _idx, _track.Count, u, v, _z, cross, speed, Coverage()));
                    }
                }
                _inj.ReleaseAll();
            }
            return 0;
        }

        // ---------------- 找《洛克王国：世界》窗口 ----------------
        // 按窗口标题找（双击 exe 时前台是资源管理器，不能拿前台当游戏窗口）；
        // 标题里带「洛克王国」就算，找不到再退回类名带 Unreal 的大窗口。
        static bool IsBigWindow(IntPtr h)
        {
            if (h == IntPtr.Zero || !W.IsWindowVisible(h)) return false;
            W.RECT r;
            if (!W.GetWindowRect(h, out r)) return false;
            return (r.R - r.L) >= 800 && (r.B - r.T) >= 600;
        }

        static string Title(IntPtr h)
        {
            StringBuilder sb = new StringBuilder(256);
            W.GetWindowTextW(h, sb, 256);
            return sb.ToString();
        }

        static bool IsRocoWindow(IntPtr h)
        {
            if (!IsBigWindow(h)) return false;
            string t = Title(h);
            return t.IndexOf("洛克王国", StringComparison.Ordinal) >= 0
                || t.IndexOf("Roco", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool IsUnrealWindow(IntPtr h)
        {
            if (!IsBigWindow(h)) return false;
            StringBuilder sb = new StringBuilder(128);
            W.GetClassNameW(h, sb, 128);
            return sb.ToString().IndexOf("Unreal", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static IntPtr FindGameWindow()
        {
            // 1) 前台正好是游戏窗口，直接用
            IntPtr fg = W.GetForegroundWindow();
            if (IsRocoWindow(fg) && IsUnrealWindow(fg)) return fg;

            // 2) 标题带「洛克王国」并且类名是 UnrealWindow 的，取面积最大的
            //    （只按标题找会误把浏览器里带 Roco 的标签页当成游戏）
            IntPtr found = IntPtr.Zero;
            int bestArea = 0, cnt = 0;
            W.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsRocoWindow(h) || !IsUnrealWindow(h)) return true;
                W.RECT r;
                if (!W.GetWindowRect(h, out r)) return true;
                cnt++;
                Console.WriteLine(string.Format("[窗口] 发现《{0}》handle={1} {2}x{3}", Title(h).Trim(), h, r.R - r.L, r.B - r.T));
                int area = (r.R - r.L) * (r.B - r.T);
                if (area > bestArea) { bestArea = area; found = h; }
                return true;
            }, IntPtr.Zero);
            if (cnt > 1) Console.WriteLine("[窗口] 开了 " + cnt + " 个游戏窗口，用面积最大的 " + found + "；不对就加 --窗口 指定");

            // 3) 标题被改过 / 读不到标题时，退回类名 UnrealWindow
            if (found == IntPtr.Zero)
            {
                W.EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    if (!IsUnrealWindow(h)) return true;
                    W.RECT r;
                    if (!W.GetWindowRect(h, out r)) return true;
                    int area = (r.R - r.L) * (r.B - r.T);
                    if (area > bestArea) { bestArea = area; found = h; }
                    return true;
                }, IntPtr.Zero);
                if (found != IntPtr.Zero) Console.WriteLine("[窗口] 标题里没看到「洛克王国」，按 UnrealWindow 兜底选了 " + found);
            }
            return found;
        }

        static void Help()
        {
            Console.WriteLine("PAOTU.exe  沿轨道从第 11 圈跑到第 1 圈");
            Console.WriteLine("  --uid 2550978       跟哪个号（默认取助手当前选中的号）");
            Console.WriteLine("  --圈 9-5            只跑第 9 圈到第 5 圈（默认 11-1 全程）");
            Console.WriteLine("  --异色 不停         遇到异色/炫彩不停（默认：停）；也可写 --不抓异色");
            Console.WriteLine("  --高度 45000        巡航高度（低于 35000 会强制补空格拉升）");
            Console.WriteLine("  --窗口 197652       游戏窗口句柄；不填就自动找");
            Console.WriteLine("  飞行中按 F8 立刻停");
        }

        static string BaseDir() { return AppDomain.CurrentDomain.BaseDirectory; }

        // ---------------- 自己生成一份涂色（不依赖网页） ----------------
        // 每飞一步就把角色周围一个笔刷半径的格子标记上，等于程序自己画一张涂色图，
        // 只用来核对「这条轨道到底走了多少、有没有漏」。
        const double COV_STEP = 0.5;
        const int COV_N = 200;
        const double BRUSH_R = 1.39;                 // 笔刷半径（%），和网页涂色等宽
        static bool[,] _need = new bool[COV_N, COV_N];   // 轨道应该覆盖的格子
        static bool[,] _got = new bool[COV_N, COV_N];    // 实际走过的格子
        static int _needTotal;

        static void Mark(bool[,] g, double u, double v, double r)
        {
            int cx = (int)(u / COV_STEP), cy = (int)(v / COV_STEP);
            int rr = (int)Math.Ceiling(r / COV_STEP);
            for (int dy = -rr; dy <= rr; dy++)
                for (int dx = -rr; dx <= rr; dx++)
                {
                    if (dx * dx + dy * dy > rr * rr) continue;
                    int x = cx + dx, y = cy + dy;
                    if (x < 0 || y < 0 || x >= COV_N || y >= COV_N) continue;
                    g[y, x] = true;
                }
        }

        static void BuildNeed()
        {
            for (int i = 0; i < _track.Count; i++) Mark(_need, _track[i][0], _track[i][1], BRUSH_R * 0.9);
            _needTotal = 0;
            for (int y = 0; y < COV_N; y++)
                for (int x = 0; x < COV_N; x++) if (_need[y, x]) _needTotal++;
        }

        static void MarkVisit(double u, double v) { Mark(_got, u, v, BRUSH_R); }

        static double Coverage()
        {
            if (_needTotal <= 0) return 0;
            int n = 0;
            for (int y = 0; y < COV_N; y++)
                for (int x = 0; x < COV_N; x++) if (_need[y, x] && _got[y, x]) n++;
            return n * 100.0 / _needTotal;
        }

        // 助手前端把当前选的号存在 web-storage 里，读它就不用每次手写 --uid
        static string DetectUid()
        {
            string js = HttpGet(HELPER + "/api/web-storage?key=roco-helper.selected-uid");
            if (string.IsNullOrEmpty(js)) return "";
            Match m = Regex.Match(js, "\"value\"\\s*:\\s*\"?([0-9]{4,})\"?");
            return m.Success ? m.Groups[1].Value : "";
        }

        // ---------------- 助手坐标 ----------------
        static bool ReadPos(out double u, out double v)
        {
            u = v = 0;
            string js = HttpGet(HELPER + "/api/map/player-position?uid=" + _uid);
            if (string.IsNullOrEmpty(js)) return false;
            double gx = Num(js, "game_x"), gy = Num(js, "game_y");
            if (double.IsNaN(gx) || double.IsNaN(gy)) return false;
            _z = Num(js, "game_z");
            u = ((gx - 510000.0) / 408000.0 + 0.5) * 100.0;
            v = ((gy - 612000.0) / 408000.0 + 0.5) * 100.0;
            return u > -8 && u < 108 && v > -8 && v < 108;
        }

        static string HttpGet(string url)
        {
            try
            {
                HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(url);
                rq.Proxy = null;
                rq.KeepAlive = false;
                rq.Timeout = 2500;
                rq.ReadWriteTimeout = 2500;
                using (WebResponse rs = rq.GetResponse())
                using (Stream st = rs.GetResponseStream())
                using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return null; }
        }

        static double Num(string js, string key)
        {
            Match m = Regex.Match(js, "\"" + key + "\"\\s*:\\s*(-?[0-9]+(?:\\.[0-9]+)?)");
            double v;
            if (!m.Success) return double.NaN;
            return double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
        }

        // ---------------- 轨道文件 ----------------
        // 默认用编进 exe 的资源；--航线 指定时读外部文件（方便临时换线）
        static bool LoadTrackFromExe()
        {
            try
            {
                System.Reflection.Assembly asm = System.Reflection.Assembly.GetExecutingAssembly();
                Stream st = asm.GetManifestResourceStream("route11.txt");
                if (st == null)
                    foreach (string n in asm.GetManifestResourceNames())
                        if (n.EndsWith("route11.txt", StringComparison.OrdinalIgnoreCase)) { st = asm.GetManifestResourceStream(n); break; }
                if (st == null) return false;
                using (st)
                using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
                    return ParseTrack(sr.ReadToEnd());
            }
            catch { return false; }
        }

        static bool ParseTrack(string all)
        {
            string[] lines = all.Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string s = lines[i].Trim();
                if (s.Length == 0 || s[0] == '#') continue;
                string[] p = s.Split(',');
                if (p.Length < 2) continue;
                double u, v, r = 11;
                if (!double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out u)) continue;
                if (!double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) continue;
                if (p.Length >= 3) double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out r);
                _track.Add(new double[] { u, v, r });
            }
            return _track.Count > 10;
        }

        // ---------------- 纯追踪：只走这条轨道 ----------------
        static void LineTarget(ref int idx, double pu, double pv, double lookahead, double crossMax,
                               out double tu, out double tv, out double cross, out string note)
        {
            note = "";
            tu = _track[idx][0]; tv = _track[idx][1];
            int i0 = Math.Max(0, idx - 4);
            int i1 = Math.Min(_track.Count - 2, idx + 40);
            double best = 1e9; int bi = i0; double bt = 0;

            for (int i = i0; i <= i1; i++)
            {
                double ax = _track[i][0], ay = _track[i][1];
                double vx = _track[i + 1][0] - ax, vy = _track[i + 1][1] - ay;
                double len2 = vx * vx + vy * vy;
                double t = len2 <= 1e-9 ? 0 : ((pu - ax) * vx + (pv - ay) * vy) / len2;
                if (t < 0) t = 0; else if (t > 1) t = 1;
                double d = Dist(pu, pv, ax + vx * t, ay + vy * t);
                if (d < best) { best = d; bi = i; bt = t; }
            }
            cross = best;
            int adv = bi + (bt > 0.5 ? 1 : 0);
            if (adv > idx) idx = Math.Min(adv, _track.Count - 1);

            double su = _track[bi][0] + (_track[bi + 1][0] - _track[bi][0]) * bt;
            double sv = _track[bi][1] + (_track[bi + 1][1] - _track[bi][1]) * bt;
            double need = lookahead;
            if (best > crossMax) { need = 0; note = "偏离轨道"; }

            int k = bi;
            while (k < _track.Count - 1)
            {
                double ex = _track[k + 1][0] - su, ey = _track[k + 1][1] - sv;
                double l = Math.Sqrt(ex * ex + ey * ey);
                if (need <= l && l > 1e-9)
                {
                    double r = need / l;
                    tu = su + ex * r; tv = sv + ey * r;
                    return;
                }
                need -= l; su = _track[k + 1][0]; sv = _track[k + 1][1];
                k++;
            }
            tu = _track[_track.Count - 1][0]; tv = _track[_track.Count - 1][1];
        }

        // ---------------- 按键飞行 ----------------
        static DateTime _lastSpace = DateTime.MinValue;

        static void SpaceTick()
        {
            // 掉得太低（<35000）不等间隔，立刻补空格拉升，否则会贴地/掉水里被卡住
            if (_z > 0 && _z < 35000)
            {
                _lastSpace = DateTime.Now;
                _inj.Tap("space", 90);
                return;
            }
            // 空格拍翅膀会拔高：只在没到巡航高度时才拍，间隔 1 秒
            if ((DateTime.Now - _lastSpace).TotalMilliseconds < 1000) return;
            _lastSpace = DateTime.Now;
            if (_zTarget > 0 && _z >= _zTarget) return;   // 已经够高，别再往上撞空气墙
            _inj.Tap("space", 90);
        }

        static void RunKeys(string[] keys, int ms)
        {
            for (int i = 0; i < keys.Length; i++) _inj.Down(keys[i]);
            try
            {
                int rest = ms;
                while (rest > 0 && !_stop)
                {
                    int d = rest > 100 ? 100 : rest;
                    Thread.Sleep(d); rest -= d;
                    SpaceTick();
                }
            }
            finally
            {
                for (int i = 0; i < keys.Length; i++) _inj.Up(keys[i]);
            }
        }

        static void Steer(double bearing, int ms)
        {
            double delta = Norm(bearing - (double.IsNaN(_yaw) ? 0 : _yaw));
            int idx = (int)Math.Floor((delta + 180.0) / 45.0);
            if (idx < 0) idx = 0; if (idx > 7) idx = 7;
            double off1 = -180 + idx * 45.0;
            double w2 = (delta - off1) / 45.0;
            _usedDelta = delta;
            int ms1 = (int)Math.Round(ms * (1 - w2));
            int ms2 = ms - ms1;
            if (ms1 >= 120) RunKeys(Combos[idx], ms1); else ms2 = ms;
            if (ms2 >= 120) RunKeys(Combos[idx + 1], ms2);
        }

        static void CalibYaw(double obsBearing, double usedDelta)
        {
            double y = Norm(obsBearing - usedDelta);
            if (double.IsNaN(_yaw)) { _yaw = y; return; }
            double err = Norm(y - _yaw);
            if (Math.Abs(err) > 50) { _yaw = y; return; }
            _yaw = Norm(_yaw + 0.6 * err);
        }

        // ---------------- 小工具 ----------------
        static double Dist(double au, double av, double bu, double bv)
        {
            double du = bu - au, dv = bv - av;
            return Math.Sqrt(du * du + dv * dv);
        }

        static double Angle(double du, double dv) { return Math.Atan2(dv, du) * 180.0 / Math.PI; }

        static double Norm(double a)
        {
            while (a > 180) a -= 360;
            while (a <= -180) a += 360;
            return a;
        }

        static void EnsureWin()
        {
            if (_win == IntPtr.Zero || W.GetForegroundWindow() == _win) return;
            if (W.IsIconic(_win)) { W.ShowWindow(_win, 9); Thread.Sleep(600); }
            W.keybd_event(0x12, 0, 0, UIntPtr.Zero);      // 轻点 Alt 骗过前台限制
            W.keybd_event(0x12, 0, 2, UIntPtr.Zero);
            Thread.Sleep(80);
            W.SetForegroundWindow(_win);
            Thread.Sleep(200);
        }

        // 每 3 秒看一眼野生宠物：只要出现 mutation_type 不为 0（异色/炫彩/污染等）就停下
        static void StartVariantWatch(Inj inj)
        {
            if (!_stopOnVariant)
            {
                Console.WriteLine("[异色] 已关闭（--异色 不停）：遇到异色/炫彩不停，继续飞");
                return;
            }
            Thread t = new Thread(delegate()
            {
                while (true)
                {
                    Thread.Sleep(2000);
                    string js = null;
                    try { js = HttpGet("http://127.0.0.1:4939/api/map/wild-pets?uid=" + _uid); } catch { }
                    if (string.IsNullOrEmpty(js)) continue;
                    MatchCollection ms = Regex.Matches(js, "\"mutation_type\"\\s*:\\s*([0-9]+)");
                    int hit = -1, cnt = 0;
                    string all = "";
                    for (int i = 0; i < ms.Count; i++)
                    {
                        int v;
                        if (!int.TryParse(ms[i].Groups[1].Value, out v)) continue;
                        // mutation_type 是位标记：1=异色，2=污染（不停），4=炫彩
                        // 只用 (v & 5) 判断：1/4/5/6/7 会停，纯 2（污染）继续飞
                        if ((v & 5) == 0) continue;
                        cnt++;
                        all += (all.Length > 0 ? "," : "") + v;
                        if (hit < 0) hit = v;
                    }
                    if (hit < 0) continue;
                    _stop = true;
                    try { inj.ReleaseAll(); } catch { }
                    Thread snd = new Thread(delegate()
                    {
                        try { for (int k = 0; k < 4; k++) Console.Beep(1600, 260); } catch { }
                    });
                    snd.IsBackground = true;
                    snd.Start();
                    string msg = "\n[发现] 变异宠物 mutation_type=" + hit + "（本次 " + cnt + " 只：" + all + "），已松开所有按键，进程结束 —— 快去抓！";
                    Thread p = new Thread(delegate() { try { Console.WriteLine(msg); } catch { } });
                    p.IsBackground = true;
                    p.Start();
                    Thread.Sleep(1500);
                    try { System.Diagnostics.Process.GetCurrentProcess().Kill(); } catch { }
                    Environment.Exit(0);
                }
            });
            t.IsBackground = true;
            t.Start();
            Console.WriteLine("[异色] 已启用：每 2 秒查一次野生宠物，异色(1)/炫彩(4) 停下，污染(2) 不停");
        }

        static void StartAbort(Inj inj)
        {
            Thread t = new Thread(delegate()
            {
                while (true)
                {
                    if ((W.GetAsyncKeyState(0x77) & 0x8000) != 0)
                    {
                        _stop = true;
                        try { inj.ReleaseAll(); } catch { }
                        // 打印放到后台线程：万一控制台被 QuickEdit 卡住，也不挡着结束进程
                        Thread p = new Thread(delegate()
                        {
                            try { Console.WriteLine("\n[F8] 终止：已松开所有按键，进程退出"); } catch { }
                        });
                        p.IsBackground = true;
                        p.Start();
                        Thread.Sleep(150);
                        try { System.Diagnostics.Process.GetCurrentProcess().Kill(); } catch { }
                        Environment.Exit(0);
                    }
                    Thread.Sleep(25);
                }
            });
            t.IsBackground = true;
            t.Start();
            Console.WriteLine("[F8] 已启用：飞行中随时按 F8 立刻终止");
        }
    }
}
