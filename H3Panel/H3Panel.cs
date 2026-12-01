// H3 面板 - a native Windows control panel for the ComfyUI + MiniMax-H3-Image stack.
// Same idea as StrataPanel: no SDK, no runtime, compile with the C# compiler that ships with Windows.
//
// Build:
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe ^
//     /out:H3Panel.exe /win32manifest:H3Panel.manifest /win32icon:H3Panel.ico ^
//     /codepage:65001 /r:System.Web.Extensions.dll H3Panel.cs
//
// Run: double-click H3Panel.exe (services keep running when the panel closes).
// CLI: H3Panel.exe --start | --stop | --restart | --status | --open
//                  --lora <file> [--strength 0.9] | --off
//      H3Panel.exe --dir D:\H3 --portable D:\H3\ComfyUI_windows_portable --comfy http://127.0.0.1:8188
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace H3Panel
{
    // ------------------------------------------------------------------ palette
    static class Ui
    {
        // ComfyUI's mark is a yellow glyph on near-black plum; the panel keeps that hue family.
        public static readonly Color Bg       = Color.FromArgb(18, 13, 24);
        public static readonly Color Surface  = Color.FromArgb(30, 22, 39);
        public static readonly Color Surface2 = Color.FromArgb(38, 29, 49);
        public static readonly Color Line     = Color.FromArgb(57, 45, 72);
        public static readonly Color LineSoft = Color.FromArgb(42, 33, 54);
        public static readonly Color Ink      = Color.FromArgb(238, 234, 246);
        public static readonly Color Muted    = Color.FromArgb(157, 146, 174);
        public static readonly Color Accent   = Color.FromArgb(255, 224, 96);
        public static readonly Color AccentHi = Color.FromArgb(255, 238, 142);
        public static readonly Color AccentInk= Color.FromArgb(30, 22, 6);
        public static readonly Color Info     = Color.FromArgb(122, 162, 247);
        public static readonly Color Ok       = Color.FromArgb(74, 222, 128);
        public static readonly Color Warn     = Color.FromArgb(251, 176, 59);
        public static readonly Color Bad      = Color.FromArgb(248, 113, 113);

        static string displayFace, textFace, monoFace;

        static string Pick(string[] names)
        {
            foreach (string n in names)
            {
                try { using (FontFamily ff = new FontFamily(n)) { return n; } }
                catch { }
            }
            return "Segoe UI";
        }

        static void Faces()
        {
            if (displayFace != null) return;
            displayFace = Pick(new string[] { "Segoe UI Variable Display", "Segoe UI Semibold", "Segoe UI" });
            textFace = Pick(new string[] { "Segoe UI Variable Text", "Segoe UI" });
            monoFace = Pick(new string[] { "Cascadia Mono", "Consolas" });
        }

        public static Font F(float size, bool bold, bool mono)
        {
            if (!mono && size < 8.5f) size = 8.5f;
            Faces();
            string face = mono ? monoFace : (bold ? displayFace : textFace);
            return new Font(face, size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
        }

        // a four-point spark, the "generate" motif, drawn at any size
        public static void Logo(Graphics g, int x, int y, int size, Color color)
        {
            float s = size / 32f;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush b = new SolidBrush(color))
            {
                g.FillPolygon(b, new PointF[] {
                    new PointF(x + 16f * s, y + 2f * s),
                    new PointF(x + 20.2f * s, y + 11.8f * s),
                    new PointF(x + 30f * s, y + 16f * s),
                    new PointF(x + 20.2f * s, y + 20.2f * s),
                    new PointF(x + 16f * s, y + 30f * s),
                    new PointF(x + 11.8f * s, y + 20.2f * s),
                    new PointF(x + 2f * s, y + 16f * s),
                    new PointF(x + 11.8f * s, y + 11.8f * s) });
            }
            using (SolidBrush d = new SolidBrush(Color.FromArgb(200, color)))
                g.FillEllipse(d, x + 23f * s, y + 5f * s, 3.4f * s, 3.4f * s);
        }

        public static GraphicsPath Round(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Text(Graphics g, string s, Font f, Color c, int x, int y)
        {
            TextRenderer.DrawText(g, s, f, new Point(x, y), c, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // dark title bar on Windows 10 1809+ / 11; silently ignored on older builds
        public static void DarkBar(IntPtr hwnd, Color caption)
        {
            try
            {
                int on = 1;
                int cref = caption.R | (caption.G << 8) | (caption.B << 16);
                DwmSetWindowAttribute(hwnd, 20, ref on, 4);
                DwmSetWindowAttribute(hwnd, 19, ref on, 4);
                DwmSetWindowAttribute(hwnd, 35, ref cref, 4);
            }
            catch { }
        }

        public static string GB(double bytes)
        {
            return (bytes / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture);
        }

        public static string GB(ulong bytes)
        {
            return (bytes / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture);
        }

        public static string Num(long v)
        {
            return v.ToString("#,##0", CultureInfo.InvariantCulture);
        }

        public static string Int(long v)
        {
            return v.ToString(CultureInfo.InvariantCulture);
        }
    }

    // ------------------------------------------------------------------ data
    class LoraState
    {
        public bool Enabled;
        public string Name = "";
        public double Strength = 1.0;
    }

    class ThumbItem
    {
        public string Path = "";
        public DateTime Time;
        public int W, H;
        public Bitmap Thumb;
    }

    class LoadedThumb
    {
        public string Path = "";
        public Bitmap Bmp;
        public int W, H;
    }

    class Snap
    {
        public bool ComfyUp, ApiUp, ApiOk;
        public string ComfyVersion = "";
        public int QueueRunning, QueuePending;
        public long VramTotal, VramFree;
        public long ComfyRamTotal, ComfyRamFree;
        public string DeviceName = "";
        public long ApiMs = -1;
        public bool BackendT2I, BackendEdit;
        public bool IdleOk, IdleEnabled, IdleLoaded;
        public long IdleSeconds, IdleAfter;
        public bool GpuOk; public int GpuUtil, GpuTemp, GpuPower = -1; public long GpuUsed, GpuTotal; public string GpuName = "";
        public bool RamOk; public ulong RamTotal, RamAvail;
        public LoraState Lora = new LoraState();
        public List<string> Loras = new List<string>();
        public Dictionary<string, List<string>> LoraGroups = new Dictionary<string, List<string>>();
        public Dictionary<string, string> LoraLabels = new Dictionary<string, string>();
    }

    // ------------------------------------------------------------------ the far side: HTTP, paths, nvidia-smi, config files
    static class Backend
    {
        public static string BaseDir = "";
        public static string Script = "";
        public static string Comfy = "http://127.0.0.1:8188";
        public static string Api = "http://127.0.0.1:8000";
        public static string Portable = "";
        public static string Models = "";
        public static string OutDir = "";
        public static string LogDir = "";
        public static string LoraFile = "";
        public static string ApiKey = "";

        static Backend()
        {
            ServicePointManager.DefaultConnectionLimit = 8;
            ServicePointManager.Expect100Continue = false;
        }

        // ---------------------------------------------------------- paths
        public static void Init(string dirHint, string portableHint)
        {
            string found = null;
            if (!string.IsNullOrEmpty(dirHint) && Directory.Exists(dirHint)) found = dirHint;
            else
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                string[] probes = new string[] {
                    exeDir,
                    Path.Combine(exeDir, ".."),
                    Path.Combine(exeDir, "..", "..")
                };
                foreach (string probe in probes)
                {
                    try
                    {
                        string full = Path.GetFullPath(probe);
                        if (File.Exists(Path.Combine(full, "start_h3.ps1"))) { found = full; break; }
                    }
                    catch { }
                }
                if (found == null) found = exeDir;
            }

            BaseDir = Path.GetFullPath(found);
            Script = Path.Combine(BaseDir, "start_h3.ps1");
            LogDir = Path.Combine(BaseDir, "logs");
            LoraFile = Path.Combine(BaseDir, "lora_state.json");
            LoadNetConfig();
            Portable = FindPortable(portableHint);
            Models = FindModels();
            if (!string.IsNullOrEmpty(Portable) && Directory.Exists(Path.Combine(Portable, "ComfyUI", "output")))
                OutDir = Path.Combine(Portable, "ComfyUI", "output");
            else
                OutDir = Path.Combine(BaseDir, "out");
        }

        static void LoadNetConfig()
        {
            try
            {
                string path = Path.Combine(BaseDir, "h3_network.json");
                if (!File.Exists(path)) return;
                object root = Json(File.ReadAllText(path, Encoding.UTF8));
                ApiKey = St(At(root, "api_key"));
            }
            catch { }
        }

        static string FindPortable(string hint)
        {
            List<string> cands = new List<string>();
            if (!string.IsNullOrEmpty(hint)) cands.Add(hint);
            cands.Add(Path.Combine(BaseDir, "ComfyUI_windows_portable"));
            try { cands.Add(Path.Combine(BaseDir, "..", "ComfyUI_windows_portable")); } catch { }
            cands.Add(@"F:\ComfyUI\ComfyUI_windows_portable");
            cands.Add(@"E:\ComfyUI\ComfyUI_windows_portable");
            cands.Add(@"D:\ComfyUI\ComfyUI_windows_portable");
            foreach (string c in cands)
            {
                try
                {
                    string full = Path.GetFullPath(c);
                    if (File.Exists(Path.Combine(full, "ComfyUI", "main.py"))) return full;
                }
                catch { }
            }
            return null;
        }

        static string FindModels()
        {
            if (!string.IsNullOrEmpty(Portable))
            {
                string yaml = Path.Combine(Portable, "ComfyUI", "extra_model_paths.yaml");
                if (File.Exists(yaml))
                {
                    try
                    {
                        foreach (string line in File.ReadAllLines(yaml))
                        {
                            Match m = Regex.Match(line, @"^\s*base_path\s*:\s*(.+?)\s*$");
                            if (m.Success)
                            {
                                string v = m.Groups[1].Value.Trim().Trim('"').Trim('\'');
                                v = v.Replace('/', '\\');
                                if (Directory.Exists(v)) return v;
                            }
                        }
                    }
                    catch { }
                }
                string local = Path.Combine(Portable, "ComfyUI", "models");
                if (Directory.Exists(local)) return local;
            }
            string[] more = new string[] {
                Path.Combine(BaseDir, "models"),
                @"F:\ComfyUI\models",
                @"E:\ComfyUI\models"
            };
            foreach (string p in more)
            {
                try { if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return p; } catch { }
            }
            return "";
        }

        public static bool ScriptExists { get { return !string.IsNullOrEmpty(Script) && File.Exists(Script); } }

        public static string LogPath(string key)
        {
            return Path.Combine(LogDir, key + ".log");
        }

        // ---------------------------------------------------------- actions
        public static bool RunScript(string args, out string err)
        {
            err = "";
            try
            {
                if (!ScriptExists) { err = "找不到启动脚本：" + Script; return false; }
                string cmd = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + Script + "\"";
                if (!string.IsNullOrEmpty(Portable)) cmd += " -Portable \"" + Portable + "\"";
                if (!string.IsNullOrEmpty(args)) cmd += " " + args;
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe", cmd);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.WorkingDirectory = BaseDir;
                Process.Start(psi);
                Log("script " + args);
                return true;
            }
            catch (Exception ex) { err = ex.Message; return false; }
        }

        public static void Start() { string e; RunScript("-NoBrowser", out e); }
        public static void Stop() { string e; RunScript("-Stop", out e); }
        public static void Restart() { string e; RunScript("-Restart -NoBrowser", out e); }

        public static void Log(string msg)
        {
            try
            {
                if (string.IsNullOrEmpty(LogDir)) return;
                if (!Directory.Exists(LogDir)) Directory.CreateDirectory(LogDir);
                File.AppendAllText(Path.Combine(LogDir, "panel.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + msg + "\r\n",
                    new UTF8Encoding(false));
            }
            catch { }
        }

        // ---------------------------------------------------------- http
        public static string Get(string url, int ms)
        {
            try
            {
                HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(url);
                rq.Method = "GET";
                rq.Timeout = ms;
                rq.UserAgent = "h3-panel";
                rq.Proxy = null;
                rq.KeepAlive = false;
                if (!string.IsNullOrEmpty(ApiKey) && url.StartsWith(Api, StringComparison.OrdinalIgnoreCase))
                    rq.Headers["Authorization"] = "Bearer " + ApiKey;
                using (WebResponse rs = rq.GetResponse())
                using (StreamReader sr = new StreamReader(rs.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return null; }
        }

        static string PostJson(string url, string body, int ms)
        {
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(url);
                rq.Method = "POST";
                rq.Timeout = ms;
                rq.ContentType = "application/json";
                rq.UserAgent = "h3-panel";
                rq.Proxy = null;
                rq.KeepAlive = false;
                rq.ContentLength = data.Length;
                if (!string.IsNullOrEmpty(ApiKey) && url.StartsWith(Api, StringComparison.OrdinalIgnoreCase))
                    rq.Headers["Authorization"] = "Bearer " + ApiKey;
                using (Stream s = rq.GetRequestStream()) s.Write(data, 0, data.Length);
                using (WebResponse rs = rq.GetResponse())
                using (StreamReader sr = new StreamReader(rs.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return null; }
        }

        static int PostStatus(string url, string body, int ms)
        {
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                HttpWebRequest rq = (HttpWebRequest)WebRequest.Create(url);
                rq.Method = "POST";
                rq.Timeout = ms;
                rq.ContentType = "application/json";
                rq.UserAgent = "h3-panel";
                rq.Proxy = null;
                rq.KeepAlive = false;
                rq.ContentLength = data.Length;
                if (!string.IsNullOrEmpty(ApiKey) && url.StartsWith(Api, StringComparison.OrdinalIgnoreCase))
                    rq.Headers["Authorization"] = "Bearer " + ApiKey;
                using (Stream s = rq.GetRequestStream()) s.Write(data, 0, data.Length);
                using (HttpWebResponse rs = (HttpWebResponse)rq.GetResponse()) return (int)rs.StatusCode;
            }
            catch (WebException we)
            {
                HttpWebResponse hr = we.Response as HttpWebResponse;
                return hr != null ? (int)hr.StatusCode : 0;
            }
            catch { return 0; }
        }

        public static bool ComfyAlive() { return Get(Comfy + "/system_stats", 1500) != null; }
        public static bool ApiAlive() { return Get(Api + "/health", 1500) != null; }

        // frees the VRAM used by the models; ComfyUI reloads them on the next prompt
        public static bool UnloadModels(bool viaApi, out string msg)
        {
            msg = "";
            if (viaApi)
            {
                int code = PostStatus(Api + "/v1/debug/unload", "{}", 20000);
                if (code == 200) { Log("unload via api"); return true; }
                if (code == 409) { msg = "有任务在跑，先等它结束"; return false; }
            }
            int direct = PostStatus(Comfy + "/free", "{\"unload_models\":true,\"free_memory\":true}", 15000);
            if (direct == 200) { Log("unload via comfyui"); return true; }
            msg = "卸载失败：服务没有响应";
            return false;
        }

        // ---------------------------------------------------------- json helpers
        static Dictionary<string, object> Dict(object o) { return o as Dictionary<string, object>; }

        static object At(object o, string key)
        {
            Dictionary<string, object> d = Dict(o);
            if (d == null) return null;
            object v; return d.TryGetValue(key, out v) ? v : null;
        }

        static double Df(object o, double def)
        {
            if (o == null) return def;
            double v;
            return double.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Any,
                CultureInfo.InvariantCulture, out v) ? v : def;
        }

        static bool Bl(object o) { return o != null && Convert.ToString(o, CultureInfo.InvariantCulture) == "True"; }
        static string St(object o) { return o == null ? "" : Convert.ToString(o, CultureInfo.InvariantCulture); }
        static object Json(string text) { return new JavaScriptSerializer().Deserialize<object>(text); }

        // ---------------------------------------------------------- LoRA
        public static LoraState ReadLora()
        {
            LoraState st = new LoraState();
            try
            {
                if (!string.IsNullOrEmpty(LoraFile) && File.Exists(LoraFile))
                {
                    object root = Json(File.ReadAllText(LoraFile, Encoding.UTF8));
                    st.Enabled = Bl(At(root, "enabled"));
                    string n = St(At(root, "name"));
                    if (!string.IsNullOrEmpty(n)) st.Name = n;
                    st.Strength = Df(At(root, "strength"), 1.0);
                    if (!string.IsNullOrEmpty(st.Name) && !IsH3ImageLora(st.Name)) st.Enabled = false;
                }
            }
            catch { }
            return st;
        }

        static bool WriteLora(string name, double strength, bool enabled)
        {
            try
            {
                if (string.IsNullOrEmpty(LoraFile)) return false;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["enabled"] = enabled;
                d["name"] = string.IsNullOrEmpty(name) ? null : name;
                d["strength"] = Math.Round(strength, 2);
                File.WriteAllText(LoraFile, new JavaScriptSerializer().Serialize(d), new UTF8Encoding(false));
                return true;
            }
            catch { return false; }
        }

        // name may be empty: only the strength/enabled switch changes then
        public static bool SetLora(string name, double strength, bool enabled, out string msg)
        {
            msg = "";
            try
            {
                if (!string.IsNullOrEmpty(name) && !IsH3ImageLora(name))
                {
                    msg = "该文件不是 MiniMax H3 图像 LoRA，已拒绝";
                    return false;
                }
                Dictionary<string, object> body = new Dictionary<string, object>();
                if (!string.IsNullOrEmpty(name)) body["name"] = name;
                body["strength"] = Math.Round(strength, 2);
                body["enabled"] = enabled;

                if (ApiAlive())
                {
                    string r = PostJson(Api + "/v1/debug/lora", new JavaScriptSerializer().Serialize(body), 8000);
                    if (r != null)
                    {
                        Log("lora " + (enabled ? "on " : "off ") + name + " @" + strength.ToString("0.00", CultureInfo.InvariantCulture));
                        return true;
                    }
                }
                LoraState st = ReadLora();
                bool ok = WriteLora(string.IsNullOrEmpty(name) ? st.Name : name, strength, enabled);
                msg = ok ? "服务未就绪，已写入配置（下次启动生效）" : "写入配置失败";
                if (ok) Log("lora file " + (enabled ? "on " : "off ") + name + " @" + strength.ToString("0.00", CultureInfo.InvariantCulture));
                return ok;
            }
            catch (Exception ex) { msg = ex.Message; return false; }
        }

        public static bool IsH3ImageLora(string file)
        {
            string n = (file ?? "").ToLowerInvariant();
            if (n.Contains("sensenova")) return false;
            return n.Contains("h3_image") || n.Contains("h3-image") ||
                   n.Contains("h3_img") || n.Contains("tanaami") || n.Contains("chenxing");
        }

        public static readonly string[] LoraFolderKeys =
            new string[] { "h3_video", "h3_image", "moss", "sensenova", "krea2" };
        public static readonly string[] LoraFolderDirs =
            new string[] { "minimax_h3_video", "minimax_h3_image", "moss_image", "sensenova", "krea2" };
        public static readonly string[] LoraFolderNames =
            new string[] { "MiniMax H3 视频", "MiniMax H3 图像", "MOSS-Image", "SenseNova U1.6", "Krea2" };

        public static string LoraFolderDir(string key)
        {
            int i = Array.IndexOf(LoraFolderKeys, key);
            return i < 0 ? "" : LoraFolderDirs[i];
        }

        public static string LoraFolderName(string key)
        {
            int i = Array.IndexOf(LoraFolderKeys, key);
            return i < 0 ? key : LoraFolderNames[i];
        }

        public static Dictionary<string, List<string>> ScanLoraGroups()
        {
            Dictionary<string, List<string>> map = new Dictionary<string, List<string>>();
            for (int i = 0; i < LoraFolderKeys.Length; i++)
            {
                List<string> list = new List<string>();
                try
                {
                    if (!string.IsNullOrEmpty(Models))
                    {
                        string dir = Path.Combine(Models, LoraFolderDirs[i], "loras");
                        if (Directory.Exists(dir))
                        {
                            string[] pats = new string[] { "*.safetensors", "*.sft", "*.pt", "*.ckpt" };
                            foreach (string pat in pats)
                                foreach (string f in Directory.GetFiles(dir, pat, SearchOption.TopDirectoryOnly))
                                {
                                    string n = Path.GetFileName(f);
                                    if (!list.Contains(n)) list.Add(n);
                                }
                        }
                    }
                }
                catch { }
                list.Sort(StringComparer.OrdinalIgnoreCase);
                map[LoraFolderKeys[i]] = list;
            }
            return map;
        }

        public static List<string> ScanLoras()
        {
            List<string> list = new List<string>();
            Dictionary<string, List<string>> map = ScanLoraGroups();
            foreach (string key in LoraFolderKeys)
            {
                List<string> part;
                if (map.TryGetValue(key, out part))
                    foreach (string n in part) if (!list.Contains(n)) list.Add(n);
            }
            return list;
        }

        public static string LoraSizeText(string name)
        {
            try
            {
                if (string.IsNullOrEmpty(Models)) return "";
                foreach (string folder in LoraFolderDirs)
                {
                    string p = Path.Combine(Models, folder, "loras", name);
                    if (!File.Exists(p)) continue;
                    long len = new FileInfo(p).Length;
                    if (len >= 1073741824L) return (len / 1073741824.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
                    return (len / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
                }
            }
            catch { }
            return "";
        }

        public static string DisplayLora(string file)
        {
            string n = file == null ? "" : file;
            int dot = n.LastIndexOf('.');
            if (dot > 0) n = n.Substring(0, dot);
            if (n.IndexOf("chenxing", StringComparison.OrdinalIgnoreCase) >= 0) n = "尘星 · " + n;
            return n;
        }

        // ---------------------------------------------------------- snapshot
        public static Snap Grab()
        {
            Snap s = new Snap();

            string stats = Get(Comfy + "/system_stats", 1800);
            if (!string.IsNullOrEmpty(stats))
            {
                s.ComfyUp = true;
                try
                {
                    object root = Json(stats);
                    object sys = At(root, "system");
                    s.ComfyVersion = St(At(sys, "comfyui_version"));
                    s.ComfyRamTotal = (long)Df(At(sys, "ram_total"), 0);
                    s.ComfyRamFree = (long)Df(At(sys, "ram_free"), 0);
                    object[] devs = At(root, "devices") as object[];
                    if (devs != null && devs.Length > 0)
                    {
                        object d = devs[0];
                        s.DeviceName = St(At(d, "name"));
                        s.VramTotal = (long)Df(At(d, "vram_total"), 0);
                        s.VramFree = (long)Df(At(d, "vram_free"), 0);
                    }
                }
                catch { }
            }
            if (s.ComfyUp)
            {
                string q = Get(Comfy + "/queue", 1500);
                if (!string.IsNullOrEmpty(q))
                {
                    try
                    {
                        object root = Json(q);
                        object[] run = At(root, "queue_running") as object[];
                        object[] pend = At(root, "queue_pending") as object[];
                        s.QueueRunning = run == null ? 0 : run.Length;
                        s.QueuePending = pend == null ? 0 : pend.Length;
                    }
                    catch { }
                }
            }

            Stopwatch sw = Stopwatch.StartNew();
            string health = Get(Api + "/health", 2500);
            if (!string.IsNullOrEmpty(health))
            {
                s.ApiUp = true;
                s.ApiMs = sw.ElapsedMilliseconds;
                {
                    try
                    {
                        object root = Json(health);
                        s.ApiOk = Bl(At(root, "ok"));
                        object b = At(root, "backends");
                        s.BackendT2I = Bl(At(b, "t2i"));
                        s.BackendEdit = Bl(At(b, "edit"));
                        object idle = At(root, "idle");
                        if (idle != null)
                        {
                            s.IdleOk = true;
                            s.IdleEnabled = Bl(At(idle, "enabled"));
                            s.IdleLoaded = Bl(At(idle, "loaded"));
                            s.IdleSeconds = (long)Df(At(idle, "seconds"), 0);
                            s.IdleAfter = (long)Df(At(idle, "after"), 0);
                        }
                    }
                    catch { }
                }
            }

            s.Lora = ReadLora();
            Dictionary<string, List<string>> groups = null;
            Dictionary<string, string> labels = new Dictionary<string, string>();
            if (s.ApiUp)
            {
                string lj = Get(Api + "/v1/debug/lora", 4000);
                if (!string.IsNullOrEmpty(lj))
                {
                    try
                    {
                        object root = Json(lj);
                        object st = At(root, "state");
                        if (st != null)
                        {
                            s.Lora.Enabled = Bl(At(st, "enabled"));
                            s.Lora.Strength = Df(At(st, "strength"), 1.0);
                            string nm = St(At(st, "name"));
                            if (!string.IsNullOrEmpty(nm)) s.Lora.Name = nm;
                        }
                        Dictionary<string, object> gd = Dict(At(root, "groups"));
                        if (gd != null)
                        {
                            groups = new Dictionary<string, List<string>>();
                            foreach (string key in LoraFolderKeys)
                            {
                                object arrObj;
                                object[] arr = gd.TryGetValue(key, out arrObj) ? arrObj as object[] : null;
                                List<string> list = new List<string>();
                                if (arr != null)
                                    foreach (object o in arr)
                                    {
                                        string n = St(o);
                                        if (!string.IsNullOrEmpty(n) && !list.Contains(n)) list.Add(n);
                                    }
                                groups[key] = list;
                            }
                        }
                        Dictionary<string, object> ld = Dict(At(root, "group_labels"));
                        if (ld != null)
                            foreach (string key in LoraFolderKeys)
                            {
                                object v;
                                if (ld.TryGetValue(key, out v) && v != null) labels[key] = St(v);
                            }
                    }
                    catch { }
                }
            }
            if (groups == null) groups = ScanLoraGroups();
            s.LoraGroups = groups;
            s.LoraLabels = labels;
            foreach (string key in LoraFolderKeys)
                if (!s.LoraLabels.ContainsKey(key)) s.LoraLabels[key] = LoraFolderName(key);
            List<string> h3Loras;
            s.Loras = groups.TryGetValue("h3_image", out h3Loras) ? new List<string>(h3Loras) : new List<string>();

            string smi = Capture("nvidia-smi.exe",
                "--query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw --format=csv,noheader,nounits", 6000);
            if (!string.IsNullOrEmpty(smi))
            {
                string line = smi.Replace("\r", "").Split('\n')[0];
                string[] parts = line.Split(',');
                if (parts.Length >= 6)
                {
                    int bi = parts.Length - 5;
                    StringBuilder nm = new StringBuilder();
                    for (int i = 0; i < bi; i++)
                    {
                        if (i > 0) nm.Append(", ");
                        nm.Append(parts[i].Trim());
                    }
                    s.GpuName = nm.ToString();
                    s.GpuUtil = (int)Df(parts[bi], 0);
                    s.GpuUsed = (long)(Df(parts[bi + 1], 0) * 1048576);
                    s.GpuTotal = (long)(Df(parts[bi + 2], 0) * 1048576);
                    s.GpuTemp = (int)Df(parts[bi + 3], 0);
                    s.GpuPower = (int)Df(parts[bi + 4], -1);
                    s.GpuOk = true;
                }
            }

            MEMORYSTATUSEX ms = new MEMORYSTATUSEX();
            ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            if (GlobalMemoryStatusEx(ref ms))
            {
                s.RamOk = true;
                s.RamTotal = ms.ullTotalPhys;
                s.RamAvail = ms.ullAvailPhys;
            }
            return s;
        }

        public static string Capture(string file, string args, int ms)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = false;
                psi.StandardOutputEncoding = Encoding.UTF8;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(ms)) { try { p.Kill(); } catch { } }
                    return o;
                }
            }
            catch { return null; }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength; public uint dwMemoryLoad;
            public ulong ullTotalPhys; public ulong ullAvailPhys;
            public ulong ullTotalPageFile; public ulong ullAvailPageFile;
            public ulong ullTotalVirtual; public ulong ullAvailVirtual; public ulong ullAvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        // ---------------------------------------------------------- outputs
        public static List<ThumbItem> RecentOutputs(int max)
        {
            List<ThumbItem> list = new List<ThumbItem>();
            try
            {
                if (string.IsNullOrEmpty(OutDir) || !Directory.Exists(OutDir)) return list;
                List<FileInfo> files = new List<FileInfo>();
                foreach (string f in Directory.GetFiles(OutDir, "*.png", SearchOption.TopDirectoryOnly))
                    files.Add(new FileInfo(f));
                foreach (string f in Directory.GetFiles(OutDir, "*.jpg", SearchOption.TopDirectoryOnly))
                    files.Add(new FileInfo(f));
                foreach (string f in Directory.GetFiles(OutDir, "*.webp", SearchOption.TopDirectoryOnly))
                    files.Add(new FileInfo(f));
                files.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTime.CompareTo(a.LastWriteTime); });
                DateTime now = DateTime.Now;
                for (int i = 0; i < files.Count && list.Count < max; i++)
                {
                    // a PNG is visible while ComfyUI is still writing it; a partial decode caches
                    // a half-black thumbnail, so ignore files that just appeared
                    if ((now - files[i].LastWriteTime).TotalSeconds < 3) continue;
                    ThumbItem t = new ThumbItem();
                    t.Path = files[i].FullName;
                    t.Time = files[i].LastWriteTime;
                    list.Add(t);
                }
            }
            catch { }
            return list;
        }

        public static Bitmap LoadThumb(string path, int maxW, int maxH, out int w, out int h)
        {
            w = 0; h = 0;
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (Image img = Image.FromStream(fs))
                {
                    w = img.Width; h = img.Height;
                    float sc = Math.Min((float)maxW / img.Width, (float)maxH / img.Height);
                    if (sc > 1f) sc = 1f;
                    int tw = Math.Max(1, (int)Math.Round(img.Width * sc));
                    int th = Math.Max(1, (int)Math.Round(img.Height * sc));
                    Bitmap bmp = new Bitmap(tw, th);
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.DrawImage(img, 0, 0, tw, th);
                    }
                    return bmp;
                }
            }
            catch { return null; }
        }

        public static string Tail(string key, int lines)
        {
            string path = LogPath(key);
            try
            {
                if (!File.Exists(path)) return "(还没有日志：" + path + ")";
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long len = fs.Length;
                    int take = (int)Math.Min(len, 192 * 1024);
                    fs.Seek(-take, SeekOrigin.End);
                    byte[] buf = new byte[take];
                    int read = 0;
                    while (read < take)
                    {
                        int n = fs.Read(buf, read, take - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    string all = Encoding.UTF8.GetString(buf, 0, read);
                    int cut = all.IndexOf('\n');
                    if (cut >= 0 && cut < all.Length - 1) all = all.Substring(cut + 1);

                    // ComfyUI writes ANSI colours and tqdm carriage returns; a text box would
                    // show the escape bytes literally, so drop them and keep the last state of
                    // each progress line, the way a terminal does.
                    all = Ansi.Replace(all, "");
                    StringBuilder clean = new StringBuilder();
                    foreach (string line in all.Replace("\r\n", "\n").Split('\n'))
                    {
                        string one = line;
                        int cr = one.LastIndexOf('\r');
                        if (cr >= 0) one = one.Substring(cr + 1);
                        clean.Append(one);
                        clean.Append('\n');
                    }
                    string[] parts = clean.ToString().Split('\n');
                    int start = Math.Max(0, parts.Length - lines);
                    StringBuilder sb = new StringBuilder();
                    for (int i = start; i < parts.Length; i++)
                    {
                        sb.Append(parts[i]);
                        sb.Append("\r\n");
                    }
                    return sb.ToString();
                }
            }
            catch (Exception ex) { return "(读不到日志：" + ex.Message + ")"; }
        }

        static readonly Regex Ansi = new Regex("\u001b\\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);

        public static void OpenPath(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
        }

        public static string ShortGpu(string n)
        {
            if (string.IsNullOrEmpty(n)) return "";
            n = n.Replace("NVIDIA GeForce ", "").Replace("NVIDIA ", "");
            int i = n.IndexOf(" : ");
            if (i > 0) n = n.Substring(0, i);
            return n;
        }
    }

    // ------------------------------------------------------------------ drawn pieces
    class Card : Panel
    {
        public string Title = "";
        public string Value = "—";
        public string Sub = "";
        public Color ValueColor = Ui.Ink;

        public Card()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Surface;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (GraphicsPath p = Ui.Round(new Rectangle(0, 0, Width - 1, Height - 1), 10))
            using (SolidBrush b = new SolidBrush(Ui.Surface)) g.FillPath(b, p);

            Ui.Text(g, Title, Ui.F(9f, true, false), Ui.Muted, 20, 18);
            using (Font vf = Ui.F(18f, true, false))
            using (Font sf = Ui.F(9f, false, false))
            {
                Ui.Text(g, Value, vf, ValueColor, 20, 42);
                if (!string.IsNullOrEmpty(Sub))
                {
                    Rectangle area = new Rectangle(20, 86, Width - 40, Height - 90);
                    TextRenderer.DrawText(g, Sub, sf, area, Ui.Muted,
                        TextFormatFlags.NoPadding | TextFormatFlags.WordBreak);
                }
            }
        }
    }

    // the VRAM ring
    class GaugeCard : Panel
    {
        public string Title = "显存";
        public string Status = "";
        public Color StatusColor = Ui.Muted;
        public double Pct;
        public Color ArcColor = Ui.Accent;
        public string Center = "—";
        public string Sub = "";
        public string RightLabel = "空闲", RightValue = "—", RightNote = "";
        public Color RightColor = Ui.Ink;

        public GaugeCard()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Surface;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (GraphicsPath p = Ui.Round(new Rectangle(0, 0, Width - 1, Height - 1), 10))
            using (SolidBrush b = new SolidBrush(Ui.Surface)) g.FillPath(b, p);

            Ui.Text(g, Title, Ui.F(9f, true, false), Ui.Muted, 20, 18);
            using (Font sf = Ui.F(8.5f, true, false))
            {
                Size ss = TextRenderer.MeasureText(g, Status, sf, Size.Empty, TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, Status, sf, new Rectangle(Width - 18 - ss.Width, 17, ss.Width, 18),
                    StatusColor, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            }

            int d = 82, ry = 38;
            int colW = 74;
            int rx = Math.Max(16, (Width - (d + 16 + colW)) / 2);
            Rectangle ring = new Rectangle(rx, ry, d, d);
            using (Pen track = new Pen(Color.FromArgb(48, 38, 60), 6.5f))
            {
                track.StartCap = LineCap.Round;
                track.EndCap = LineCap.Round;
                g.DrawArc(track, ring, 135f, 270f);
            }
            double pct = Pct < 0 ? 0 : (Pct > 100 ? 100 : Pct);
            if (pct > 0.5)
            {
                using (Pen arc = new Pen(ArcColor, 6.5f))
                {
                    arc.StartCap = LineCap.Round;
                    arc.EndCap = LineCap.Round;
                    g.DrawArc(arc, ring, 135f, (float)(270.0 * pct / 100.0));
                }
            }
            TextRenderer.DrawText(g, Center, Ui.F(15f, true, false), new Rectangle(rx, ry + 22, d, 22), Ui.Ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            TextRenderer.DrawText(g, Sub, Ui.F(8.5f, false, false), new Rectangle(rx, ry + 44, d, 15), Ui.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

            int cx = rx + d + 16;
            Ui.Text(g, RightLabel, Ui.F(8.5f, true, false), Ui.Muted, cx, 46);
            Ui.Text(g, RightValue, Ui.F(13f, true, false), RightColor, cx, 62);
            if (!string.IsNullOrEmpty(RightNote))
            {
                Rectangle note = new Rectangle(cx, 88, Width - cx - 14, 34);
                TextRenderer.DrawText(g, RightNote, Ui.F(8f, false, false), note, Ui.Muted,
                    TextFormatFlags.NoPadding | TextFormatFlags.WordBreak);
            }
        }
    }

    class Pill : Panel
    {
        public string Label = "连接中…";
        public Color Dot = Ui.Muted;

        public Pill()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Bg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (GraphicsPath p = Ui.Round(new Rectangle(0, 0, Width - 1, Height - 1), (Height - 1) / 2))
            using (SolidBrush b = new SolidBrush(Ui.Surface)) g.FillPath(b, p);
            using (SolidBrush d = new SolidBrush(Dot)) g.FillEllipse(d, 18, (Height - 8) / 2, 8, 8);
            TextRenderer.DrawText(g, Label, Ui.F(10f, false, false), new Rectangle(36, 0, Width - 44, Height), Ui.Ink,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis);
        }
    }

    class RoundButton : Button
    {
        public bool Primary;
        public bool Danger;
        public bool Selected;
        public Color BackOverride = Color.Empty;
        bool hover, down;

        public RoundButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Color fill, fore;
            if (!Enabled)
            {
                fill = Color.FromArgb(26, 19, 34);
                fore = Color.FromArgb(91, 81, 104);
            }
            else if (Primary)
            {
                fill = down ? Ui.Accent : (hover ? Ui.AccentHi : Ui.Accent);
                fore = Ui.AccentInk;
            }
            else if (Selected)
            {
                fill = down ? Color.FromArgb(53, 40, 69) : (hover ? Color.FromArgb(60, 46, 77) : Color.FromArgb(50, 38, 65));
                fore = Ui.AccentHi;
            }
            else if (Danger && hover)
            {
                fill = down ? Color.FromArgb(52, 24, 30) : Color.FromArgb(61, 29, 36);
                fore = Color.FromArgb(255, 158, 152);
            }
            else
            {
                fill = down ? Color.FromArgb(30, 23, 39) : (hover ? Color.FromArgb(48, 37, 61) : Color.FromArgb(38, 29, 49));
                fore = Ui.Ink;
            }

            // clear the native button's own label underneath the rounded fill
            Color back = BackOverride.IsEmpty ? (Parent != null ? Parent.BackColor : Ui.Bg) : BackOverride;
            using (SolidBrush bg = new SolidBrush(back)) g.FillRectangle(bg, 0, 0, Width, Height);
            using (GraphicsPath p = Ui.Round(new Rectangle(0, 0, Width - 1, Height - 1), 6))
            using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);

            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, Width, Height), fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }
    }

    // ------------------------------------------------------------------ dark combo
    class DarkComboBox : Control
    {
        public readonly List<string> Items = new List<string>();
        public event EventHandler SelectedIndexChanged;

        int selectedIndex = -1;
        bool hover;
        bool down;
        Form dropDown;
        ListBox dropList;

        public DarkComboBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Ui.Surface2;
            ForeColor = Ui.Ink;
            Font = Ui.F(9f, false, false);
            Height = 26;
            TabStop = true;
            Cursor = Cursors.Hand;
        }

        public int SelectedIndex
        {
            get { return selectedIndex; }
            set
            {
                int next = (value < 0 || value >= Items.Count) ? -1 : value;
                if (next == selectedIndex) return;
                selectedIndex = next;
                Invalidate();
                if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
            }
        }

        public void BeginUpdate() { }
        public void EndUpdate() { }

        protected override void OnMouseEnter(EventArgs e)
        {
            hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                down = true;
                Invalidate();
                ShowDropDown();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            down = false;
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up)
            {
                if (dropDown == null)
                {
                    ShowDropDown();
                }
                else if (dropList != null && dropList.Items.Count > 0)
                {
                    int next = dropList.SelectedIndex + (e.KeyCode == Keys.Down ? 1 : -1);
                    if (next < 0) next = 0;
                    if (next >= dropList.Items.Count) next = dropList.Items.Count - 1;
                    dropList.SelectedIndex = next;
                }
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
            {
                if (dropDown == null) ShowDropDown();
                else CloseDropDown();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                CloseDropDown();
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Rectangle rc = new Rectangle(0, 0, Width - 1, Height - 1);
            Color fill = down ? Color.FromArgb(52, 40, 67) : (hover ? Color.FromArgb(48, 37, 61) : Ui.Surface2);
            using (GraphicsPath p = Ui.Round(rc, 6))
            using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
            using (GraphicsPath p = Ui.Round(rc, 6))
            using (Pen pen = new Pen(hover || down ? Ui.Line : Ui.LineSoft, 1f)) g.DrawPath(pen, p);

            string text = selectedIndex >= 0 && selectedIndex < Items.Count ? Items[selectedIndex] : "";
            Rectangle textRc = new Rectangle(11, 0, Math.Max(0, Width - 38), Height);
            TextRenderer.DrawText(g, text, Font, textRc, Ui.Ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

            int cx = Width - 19;
            int cy = Height / 2;
            using (Pen pen = new Pen(Ui.Muted, 1.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, cx - 4, cy - 2, cx, cy + 2);
                g.DrawLine(pen, cx, cy + 2, cx + 4, cy - 2);
            }
        }

        void ShowDropDown()
        {
            if (dropDown != null)
            {
                CloseDropDown();
                return;
            }
            if (Items.Count == 0) return;

            Form f = new Form();
            f.FormBorderStyle = FormBorderStyle.None;
            f.ShowInTaskbar = false;
            f.StartPosition = FormStartPosition.Manual;
            f.BackColor = Ui.Line;
            f.Padding = new Padding(1);

            ListBox lb = new ListBox();
            lb.BorderStyle = BorderStyle.None;
            lb.DrawMode = DrawMode.OwnerDrawFixed;
            lb.ItemHeight = 28;
            lb.IntegralHeight = false;
            lb.Dock = DockStyle.Fill;
            lb.Font = Font;
            lb.BackColor = Ui.Surface2;
            lb.ForeColor = Ui.Ink;
            foreach (string item in Items) lb.Items.Add(item);
            if (selectedIndex >= 0 && selectedIndex < lb.Items.Count) lb.SelectedIndex = selectedIndex;
            lb.DrawItem += delegate(object sender, DrawItemEventArgs de)
            {
                if (de.Index < 0) return;
                bool selected = (de.State & DrawItemState.Selected) != 0;
                using (SolidBrush b = new SolidBrush(selected ? Color.FromArgb(52, 40, 67) : Ui.Surface2))
                    de.Graphics.FillRectangle(b, de.Bounds);
                if (selected)
                {
                    using (SolidBrush b = new SolidBrush(Ui.Accent))
                        de.Graphics.FillRectangle(b, de.Bounds.X, de.Bounds.Y, 2, de.Bounds.Height);
                }
                TextRenderer.DrawText(de.Graphics, Convert.ToString(lb.Items[de.Index]), lb.Font,
                    new Rectangle(de.Bounds.X + 12, de.Bounds.Y, de.Bounds.Width - 24, de.Bounds.Height),
                    selected ? Ui.Ink : Color.FromArgb(214, 208, 224),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            };
            lb.Click += delegate
            {
                if (lb.SelectedIndex >= 0) SelectedIndex = lb.SelectedIndex;
                CloseDropDown();
            };
            lb.KeyDown += delegate(object sender, KeyEventArgs ke)
            {
                if (ke.KeyCode == Keys.Enter)
                {
                    if (lb.SelectedIndex >= 0) SelectedIndex = lb.SelectedIndex;
                    CloseDropDown();
                    ke.Handled = true;
                }
                else if (ke.KeyCode == Keys.Escape)
                {
                    CloseDropDown();
                    ke.Handled = true;
                }
            };
            f.Controls.Add(lb);

            int width = Math.Max(Width, 180);
            int height = Math.Min(260, Items.Count * 28 + 8);
            f.ClientSize = new Size(width, height);
            Point below = PointToScreen(new Point(0, Height + 2));
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            if (below.Y + height > wa.Bottom)
                below.Y = PointToScreen(new Point(0, 0)).Y - height - 2;
            if (below.X + width > wa.Right) below.X = wa.Right - width;
            f.Location = below;
            f.Deactivate += delegate { CloseDropDown(); };
            dropDown = f;
            dropList = lb;
            Form owner = FindForm();
            if (owner != null) f.Show(owner); else f.Show();
            lb.Focus();
        }

        void CloseDropDown()
        {
            down = false;
            if (dropDown != null)
            {
                Form f = dropDown;
                dropDown = null;
                dropList = null;
                f.Close();
                f.Dispose();
            }
            Invalidate();
        }
    }

    // ------------------------------------------------------------------ LoRA card
    class LoraCard : Panel
    {
        public List<string> Loras = new List<string>();
        public LoraState State = new LoraState();
        public Dictionary<string, List<string>> Groups = new Dictionary<string, List<string>>();
        public Dictionary<string, string> Labels = new Dictionary<string, string>();
        public string SelectedKey = "h3_image";
        public Action<string, string> OnPick;
        public Action OnToggle;
        public Action<double> OnStrength;

        const int RightW = 288;
        int hover = -1;
        int scroll = 0;
        RoundButton bMinus, bPlus;
        DarkComboBox categoryBox;
        List<string> categoryKeys = new List<string>();
        bool syncingCategories;
        string groupSignature = "";
        Rectangle switchRc;
        Rectangle[] rowRc = new Rectangle[0];

        public LoraCard()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Surface;

            bMinus = SmallButton("−");
            bPlus = SmallButton("+");
            bMinus.Click += delegate { if (OnStrength != null) OnStrength(-0.05); };
            bPlus.Click += delegate { if (OnStrength != null) OnStrength(0.05); };
            Controls.Add(bMinus);
            Controls.Add(bPlus);

            categoryBox = new DarkComboBox();
            categoryBox.Font = Ui.F(9f, false, false);
            categoryBox.BackColor = Ui.Surface2;
            categoryBox.ForeColor = Ui.Ink;
            categoryBox.TabStop = false;
            categoryBox.SelectedIndexChanged += delegate
            {
                if (syncingCategories) return;
                int i = categoryBox.SelectedIndex;
                if (i >= 0 && i < categoryKeys.Count)
                {
                    SelectedKey = categoryKeys[i];
                    RefreshList();
                }
            };
            Controls.Add(categoryBox);
        }

        public void SetGroups(Dictionary<string, List<string>> groups, Dictionary<string, string> labels)
        {
            if (groups == null) groups = new Dictionary<string, List<string>>();
            if (labels == null) labels = new Dictionary<string, string>();
            StringBuilder sig = new StringBuilder();
            foreach (string key in Backend.LoraFolderKeys)
            {
                List<string> items;
                if (!groups.TryGetValue(key, out items)) items = new List<string>();
                sig.Append(key).Append('=').Append(items.Count).Append(';');
                foreach (string n in items) sig.Append(n).Append('|');
            }
            string next = sig.ToString();
            if (next == groupSignature)
            {
                Labels = labels;
                Groups = groups;
                return;
            }
            groupSignature = next;
            Groups = groups;
            Labels = labels;

            syncingCategories = true;
            categoryBox.BeginUpdate();
            categoryBox.Items.Clear();
            categoryKeys.Clear();
            foreach (string key in Backend.LoraFolderKeys)
            {
                List<string> items;
                if (!groups.TryGetValue(key, out items) || items.Count == 0) continue;
                categoryKeys.Add(key);
                string label;
                if (!labels.TryGetValue(key, out label) || string.IsNullOrEmpty(label))
                    label = Backend.LoraFolderName(key);
                categoryBox.Items.Add(label + "  (" + items.Count + ")");
            }
            categoryBox.EndUpdate();
            int selected = categoryKeys.IndexOf(SelectedKey);
            if (selected < 0 && categoryKeys.Contains("h3_image")) selected = categoryKeys.IndexOf("h3_image");
            if (selected < 0 && categoryKeys.Count > 0) selected = 0;
            if (selected >= 0) SelectedKey = categoryKeys[selected];
            categoryBox.SelectedIndex = selected;
            syncingCategories = false;
            RefreshList();
        }

        void RefreshList()
        {
            List<string> items;
            if (Groups.TryGetValue(SelectedKey, out items)) Loras = new List<string>(items);
            else Loras = new List<string>();
            scroll = 0;
            hover = -1;
            Invalidate();
        }

        RoundButton SmallButton(string text)
        {
            RoundButton b = new RoundButton();
            b.Text = text;
            b.Font = Ui.F(11f, true, false);
            b.Size = new Size(26, 26);
            b.TabStop = false;
            b.BackOverride = Ui.Surface;
            return b;
        }

        int RowTop { get { return 64; } }
        int RowH { get { return 38; } }
        int VisibleRows { get { return Math.Max(1, (Height - RowTop - 18) / RowH); } }
        int Rx { get { return Width - 20 - RightW; } }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (bMinus == null) return;
            int rx = Rx;
            if (categoryBox != null)
                categoryBox.Bounds = new Rectangle(64, 12, Math.Max(140, Math.Min(260, rx - 84)), 26);
            bMinus.Location = new Point(rx, 78);
            bPlus.Location = new Point(rx + 88, 78);
        }

        int RowAt(Point p)
        {
            for (int i = 0; i < rowRc.Length; i++)
                if (rowRc[i].Contains(p)) return scroll + i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int idx = RowAt(e.Location);
            bool overSwitch = switchRc.Contains(e.Location);
            int newHover = (idx >= 0 && idx < Loras.Count) ? idx : -1;
            if (newHover != hover) { hover = newHover; Invalidate(); }
            Cursor = (newHover >= 0 || overSwitch) ? Cursors.Hand : Cursors.Default;
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = -1;
            Cursor = Cursors.Default;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (switchRc.Contains(e.Location))
            {
                if (OnToggle != null) OnToggle();
                return;
            }
            int idx = RowAt(e.Location);
            if (idx >= 0 && idx < Loras.Count && OnPick != null) OnPick(SelectedKey, Loras[idx]);
            base.OnMouseDown(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int max = Math.Max(0, Loras.Count - VisibleRows);
            scroll += e.Delta > 0 ? -1 : 1;
            if (scroll < 0) scroll = 0;
            if (scroll > max) scroll = max;
            Invalidate();
            base.OnMouseWheel(e);
        }

        void DrawSwitch(Graphics g, Rectangle r, bool on)
        {
            using (GraphicsPath p = Ui.Round(r, r.Height / 2))
            using (SolidBrush b = new SolidBrush(on ? Ui.Accent : Ui.LineSoft)) g.FillPath(b, p);
            int knob = r.Height - 6;
            int kx = on ? r.Right - knob - 3 : r.X + 3;
            using (SolidBrush b = new SolidBrush(on ? Ui.AccentInk : Ui.Muted))
                g.FillEllipse(b, kx, r.Y + 3, knob, knob);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (GraphicsPath p = Ui.Round(new Rectangle(0, 0, Width - 1, Height - 1), 10))
            using (SolidBrush b = new SolidBrush(Ui.Surface)) g.FillPath(b, p);

            Ui.Text(g, "LoRA", Ui.F(9f, true, false), Ui.Muted, 20, 18);
            string groupLabel;
            if (!Labels.TryGetValue(SelectedKey, out groupLabel) || string.IsNullOrEmpty(groupLabel))
                groupLabel = Backend.LoraFolderName(SelectedKey);
            using (Font f = Ui.F(8.5f, false, false))
                Ui.Text(g, "按模型文件夹 · " + groupLabel, f, Ui.Muted, 20, 42);

            // divider between the list and the controls
            using (Pen pen = new Pen(Color.FromArgb(44, 34, 57))) g.DrawLine(pen, Rx - 16, 18, Rx - 16, Height - 18);

            int rx = Rx;
            // switch
            switchRc = new Rectangle(Width - 20 - 44, 15, 44, 24);
            using (Font f = Ui.F(9f, true, false))
            {
                Size sz = TextRenderer.MeasureText(g, "持久启用", f, Size.Empty, TextFormatFlags.NoPadding);
                bool on = State.Enabled;
                TextRenderer.DrawText(g, "持久启用", f,
                    new Rectangle(switchRc.X - 10 - sz.Width, 18, sz.Width, 18),
                    on ? Ui.Ink : Ui.Muted, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            }
            DrawSwitch(g, switchRc, State.Enabled);

            // strength
            Ui.Text(g, "强度", Ui.F(9f, true, false), Ui.Muted, rx, 56);
            using (Font f = Ui.F(10.5f, true, false))
            {
                string sv = State.Strength.ToString("0.00", CultureInfo.InvariantCulture);
                Size sz = TextRenderer.MeasureText(g, sv, f, Size.Empty, TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, sv, f, new Rectangle(rx + 34, 80, 50, 22), Ui.Ink,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            }
            using (Font f = Ui.F(8.5f, false, false))
                Ui.Text(g, "0–2 · 步进 0.05", f, Ui.Muted, rx + 122, 84);

            // current
            Ui.Text(g, "当前 H3 图像", Ui.F(9f, true, false), Ui.Muted, rx, 118);
            string curName = string.IsNullOrEmpty(State.Name) ? "无" : Backend.DisplayLora(State.Name);
            using (Font f = Ui.F(9.5f, true, false))
                TextRenderer.DrawText(g, curName, f, new Rectangle(rx, 136, RightW, 18), Ui.Ink,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            using (Font f = Ui.F(8.5f, false, false))
            {
                string sub = string.IsNullOrEmpty(State.Name) ? "还没有选择 LoRA" :
                    (State.Enabled ? "已启用 · H3 图像生成时挂载" : "已选择但未启用");
                TextRenderer.DrawText(g, sub, f, new Rectangle(rx, 156, RightW, 18), Ui.Muted,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
            using (Font f = Ui.F(8.5f, false, false))
                TextRenderer.DrawText(g, "单次调用：提示词末尾写 -lora 名称:0.8", f,
                    new Rectangle(rx, 184, RightW, 18), Ui.Muted,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

            // list
            int rowsW = Rx - 20 - 20;
            int visible = VisibleRows;
            int max = Math.Max(0, Loras.Count - visible);
            if (scroll > max) scroll = max;
            int count = Math.Min(visible, Math.Max(0, Loras.Count - scroll));
            rowRc = new Rectangle[count];
            for (int i = 0; i < count; i++)
            {
                int index = scroll + i;
                Rectangle row = new Rectangle(20, RowTop + i * RowH, rowsW, RowH - 4);
                rowRc[i] = row;
                string file = Loras[index];
                bool active = State.Enabled && string.Equals(State.Name, file, StringComparison.OrdinalIgnoreCase);
                bool hov = index == hover;

                if (active)
                {
                    using (GraphicsPath p = Ui.Round(row, 8))
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(38, Ui.Accent))) g.FillPath(b, p);
                    using (GraphicsPath p = Ui.Round(row, 8))
                    using (Pen pen = new Pen(Color.FromArgb(150, Ui.Accent), 1f)) g.DrawPath(pen, p);
                }
                else if (hov)
                {
                    using (GraphicsPath p = Ui.Round(row, 8))
                    using (SolidBrush b = new SolidBrush(Ui.Surface2)) g.FillPath(b, p);
                }

                int cy = row.Y + row.Height / 2;
                if (active)
                {
                    using (SolidBrush b = new SolidBrush(Ui.Accent)) g.FillEllipse(b, 13, cy - 5, 10, 10);
                    using (SolidBrush b = new SolidBrush(Ui.AccentInk)) g.FillEllipse(b, 16, cy - 2, 4, 4);
                }
                else
                {
                    using (Pen pen = new Pen(Ui.Line, 1.2f)) g.DrawEllipse(pen, 13, cy - 5, 10, 10);
                }

                string label = Backend.DisplayLora(file);
                using (Font f = Ui.F(9.5f, active, false))
                {
                    Rectangle textRc = new Rectangle(row.X + 32, row.Y + 8, row.Width - 32 - 108, 20);
                    TextRenderer.DrawText(g, label, f, textRc, active ? Ui.Ink : Color.FromArgb(214, 208, 224),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                }
                string size = Backend.LoraSizeText(file);
                using (Font f = Ui.F(8.5f, false, false))
                {
                    Size sz = TextRenderer.MeasureText(g, size, f, Size.Empty, TextFormatFlags.NoPadding);
                    TextRenderer.DrawText(g, size, f, new Rectangle(row.Right - 12 - sz.Width, row.Y + 11, sz.Width, 16),
                        Ui.Muted, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
                if (active)
                {
                    using (Font f = Ui.F(8f, true, false))
                    using (Font sizeFont = Ui.F(8.5f, false, false))
                    {
                        Size sz = TextRenderer.MeasureText(g, "持久", f, Size.Empty, TextFormatFlags.NoPadding);
                        int sizeW = TextRenderer.MeasureText(g, size, sizeFont, Size.Empty, TextFormatFlags.NoPadding).Width;
                        int bx = row.Right - 12 - sizeW - 12 - sz.Width;
                        TextRenderer.DrawText(g, "持久", f, new Rectangle(bx, row.Y + 10, sz.Width, 18),
                            Color.FromArgb(190, Ui.Accent), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                    }
                }
            }

            if (Loras.Count == 0)
            {
                using (Font f = Ui.F(9f, false, false))
                    TextRenderer.DrawText(g, "没有找到 " + groupLabel + " LoRA（models\\loras）", f,
                        new Rectangle(20, 78, rowsW, 20), Ui.Muted, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            }
            else if (Loras.Count > visible)
            {
                using (Font f = Ui.F(8f, false, false))
                    TextRenderer.DrawText(g,
                        (scroll > 0 ? "↑ " : "") + "还有 " + (Loras.Count - visible) + " 个 · 滚轮翻看",
                        f, new Rectangle(22, Height - 20, rowsW, 16), Color.FromArgb(130, 119, 146),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
        }
    }

    // ------------------------------------------------------------------ recent outputs
    class ThumbStrip : Panel
    {
        public List<ThumbItem> Items = new List<ThumbItem>();
        public Action<string> OnOpen;
        public Action OnBrowse;

        int hover = -1;
        Rectangle browseRc;
        Rectangle[] cellRc = new Rectangle[0];

        public ThumbStrip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Surface;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int idx = -1;
            for (int i = 0; i < cellRc.Length; i++) if (cellRc[i].Contains(e.Location)) idx = i;
            if (idx != hover) { hover = idx; Invalidate(); }
            Cursor = (idx >= 0 || browseRc.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = -1;
            Cursor = Cursors.Default;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (browseRc.Contains(e.Location)) { if (OnBrowse != null) OnBrowse(); return; }
            for (int i = 0; i < cellRc.Length; i++)
            {
                if (cellRc[i].Contains(e.Location) && i < Items.Count && OnOpen != null) { OnOpen(Items[i].Path); return; }
            }
            base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (GraphicsPath p = Ui.Round(new Rectangle(0, 0, Width - 1, Height - 1), 10))
            using (SolidBrush b = new SolidBrush(Ui.Surface)) g.FillPath(b, p);

            Ui.Text(g, "最近出图", Ui.F(9f, true, false), Ui.Muted, 20, 18);
            using (Font f = Ui.F(8.5f, false, false))
            {
                string note = Items.Count == 0 ? "" : ("共 " + Items.Count + " 张 · 单击打开");
                Ui.Text(g, note, f, Ui.Muted, 84, 20);
                string browse = "输出目录";
                Size sz = TextRenderer.MeasureText(g, browse, f, Size.Empty, TextFormatFlags.NoPadding);
                browseRc = new Rectangle(Width - 20 - sz.Width, 18, sz.Width, 18);
                TextRenderer.DrawText(g, browse, f, browseRc, Ui.Accent, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            }

            if (Items.Count == 0)
            {
                using (Font f = Ui.F(9.5f, false, false))
                    Ui.Text(g, "还没有出图 · 调一次 API 图片会出现在这里", f, Ui.Muted, 20, 54);
                cellRc = new Rectangle[0];
                return;
            }

            int n = Math.Min(4, Items.Count);
            int gap = 12;
            int cellW = (Width - 40 - gap * (n - 1)) / n;
            int imgH = Height - 48 - 56;
            cellRc = new Rectangle[n];
            for (int i = 0; i < n; i++)
            {
                ThumbItem it = Items[i];
                Rectangle cell = new Rectangle(20 + i * (cellW + gap), 48, cellW, imgH);
                cellRc[i] = cell;
                using (GraphicsPath p = Ui.Round(cell, 6))
                using (SolidBrush b = new SolidBrush(Ui.Surface2)) g.FillPath(b, p);

                if (it.Thumb != null)
                {
                    float sc = Math.Min((float)cell.Width / it.Thumb.Width, (float)cell.Height / it.Thumb.Height);
                    int dw = Math.Max(1, (int)(it.Thumb.Width * sc));
                    int dh = Math.Max(1, (int)(it.Thumb.Height * sc));
                    int dx = cell.X + (cell.Width - dw) / 2;
                    int dy = cell.Y + (cell.Height - dh) / 2;
                    using (GraphicsPath p = Ui.Round(cell, 6))
                    {
                        Region old = g.Clip;
                        g.SetClip(p);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(it.Thumb, dx, dy, dw, dh);
                        g.Clip = old;
                    }
                }
                else
                {
                    using (Font f = Ui.F(8.5f, false, false))
                    {
                        Size sz = TextRenderer.MeasureText(g, "载入中…", f, Size.Empty, TextFormatFlags.NoPadding);
                        TextRenderer.DrawText(g, "载入中…", f,
                            new Point(cell.X + (cell.Width - sz.Width) / 2, cell.Y + cell.Height / 2 - 8),
                            Color.FromArgb(140, 129, 156), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                    }
                }

                if (i == hover)
                {
                    using (GraphicsPath p = Ui.Round(cell, 6))
                    using (Pen pen = new Pen(Ui.Accent, 1.5f)) g.DrawPath(pen, p);
                }

                string cap = it.Time.ToString("HH:mm", CultureInfo.InvariantCulture) +
                             (it.W > 0 ? " · " + it.W + "×" + it.H : "");
                using (Font f = Ui.F(8.5f, false, false))
                    TextRenderer.DrawText(g, cap, f, new Rectangle(cell.X, cell.Bottom + 6, cell.Width, 16),
                        Ui.Muted, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                using (Font f = Ui.F(8f, false, true))
                    TextRenderer.DrawText(g, Path.GetFileName(it.Path), f,
                        new Rectangle(cell.X, cell.Bottom + 22, cell.Width, 15), Color.FromArgb(125, 114, 141),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
        }
    }

    // ------------------------------------------------------------------ window
    class MainForm : Form
    {
        System.Windows.Forms.Timer timer;
        bool busy;
        Pill pill;
        Label title, sub;
        RoundButton bStart, bStop, bRestart, bUnload, bOut, bLog, bDocs, bWeb;
        Card cComfy, cApi, cGpu;
        GaugeCard gVram;
        LoraCard loraCard;
        ThumbStrip thumbs;
        Snap last = new Snap();

        string pending = null;
        bool pendingSawDown;
        DateTime pendingUntil = DateTime.MinValue;

        LogWindow logWin;
        Label toast;
        System.Windows.Forms.Timer toastTimer;
        ToolTip tips;

        List<ThumbItem> outFiles = new List<ThumbItem>();
        Dictionary<string, Bitmap> thumbCache = new Dictionary<string, Bitmap>();
        Dictionary<string, int[]> thumbDims = new Dictionary<string, int[]>();
        string outSignature = "";
        bool thumbLoading;

        int contentX = 28, contentW = 1044;

        public MainForm()
        {
            Text = "MiniMax H3 面板";
            BackColor = Ui.Bg;
            ForeColor = Ui.Ink;
            ClientSize = new Size(1100, 860);
            MinimumSize = new Size(1020, 800);
            StartPosition = FormStartPosition.CenterScreen;
            DoubleBuffered = true;
            Font = Ui.F(9f, false, false);

            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Ui.DarkBar(Handle, Ui.Bg);

            title = new Label();
            title.Text = "MiniMax H3 面板";
            title.Font = Ui.F(15f, true, false);
            title.ForeColor = Ui.Ink;
            title.BackColor = Color.Transparent;
            title.AutoSize = true;
            title.Location = new Point(74, 24);
            Controls.Add(title);

            sub = new Label();
            sub.Text = Backend.BaseDir;
            sub.Font = Ui.F(9f, false, false);
            sub.ForeColor = Ui.Muted;
            sub.BackColor = Color.Transparent;
            sub.AutoSize = true;
            sub.Location = new Point(75, 58);
            Controls.Add(sub);

            pill = new Pill();
            pill.Size = new Size(250, 36);
            Controls.Add(pill);

            bStart = Button("启动", true, false);
            bStop = Button("停止", false, true);
            bRestart = Button("重启", false, false);
            bUnload = Button("卸载显存", false, false);
            bOut = Button("出图目录", false, false);
            bLog = Button("日志", false, false);
            bDocs = Button("API 文档", false, false);
            bWeb = Button("打开网页端", false, false);

            cComfy = new Card(); cComfy.Title = "ComfyUI";
            cApi = new Card(); cApi.Title = "H3 API";
            cGpu = new Card(); cGpu.Title = "GPU 负载";
            gVram = new GaugeCard();
            loraCard = new LoraCard();
            thumbs = new ThumbStrip();
            Controls.Add(cComfy); Controls.Add(cApi); Controls.Add(cGpu); Controls.Add(gVram);
            Controls.Add(loraCard); Controls.Add(thumbs);

            loraCard.OnPick = PickLora;
            loraCard.OnToggle = ToggleLora;
            loraCard.OnStrength = ChangeStrength;
            thumbs.OnOpen = delegate(string p) { Backend.OpenPath(p); };
            thumbs.OnBrowse = OpenOut;

            tips = new ToolTip();
            tips.SetToolTip(bUnload, "立即释放显存里的模型；下次生成会自动重新加载");
            tips.SetToolTip(bWeb, "打开 ComfyUI 网页端（启动服务时不会自动弹出）");
            tips.SetToolTip(bOut, "打开 ComfyUI 的 output 目录");

            bStart.Click += delegate { Act("start"); };
            bStop.Click += delegate { Act("stop"); };
            bRestart.Click += delegate { Act("restart"); };
            bUnload.Click += delegate { Act("unload"); };
            bOut.Click += delegate { OpenOut(); };
            bLog.Click += delegate { ShowLog(); };
            bDocs.Click += delegate { OpenDocs(); };
            bWeb.Click += delegate { OpenWeb(); };

            Resize += delegate { Layout2(); };

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 2000;
            timer.Tick += Tick;

            Shown += delegate
            {
                Layout2();
                timer.Start();
                Tick(null, null);
                if (!Backend.ScriptExists)
                    Toast("找不到 start_h3.ps1：面板要和启动脚本放在同一目录");
            };
            FormClosed += delegate
            {
                timer.Stop();
                DisposeThumbs();
            };
        }

        // the spark next to the title, and the footer line
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Ui.Logo(e.Graphics, contentX, 25, 32, Ui.Accent);
            using (Font f = Ui.F(8.5f, false, false))
            {
                string hint = "后台服务 · 关闭面板不停止服务 · 启动不弹浏览器 · 30 分钟无任务自动卸载显存";
                Ui.Text(e.Graphics, hint, f, Ui.Muted, contentX, ClientSize.Height - 28);
                string ver = "H3Panel 1.0 · ComfyUI + MiniMax-H3-Image";
                Size sz = TextRenderer.MeasureText(e.Graphics, ver, f, Size.Empty, TextFormatFlags.NoPadding);
                Ui.Text(e.Graphics, ver, f, Color.FromArgb(112, 102, 128), contentX + contentW - sz.Width, ClientSize.Height - 28);
            }
        }

        RoundButton Button(string text, bool primary, bool danger)
        {
            RoundButton b = new RoundButton();
            b.Text = text;
            b.Primary = primary;
            b.Danger = danger;
            b.Font = Ui.F(10f, false, false);
            b.Size = new Size(TextRenderer.MeasureText(text, b.Font).Width + 30, 34);
            b.TabStop = false;
            Controls.Add(b);
            return b;
        }

        void Layout2()
        {
            int w = ClientSize.Width;
            contentW = Math.Min(w - 56, 1240);
            contentX = (w - contentW) / 2;

            title.Location = new Point(contentX + 46, 24);
            sub.Location = new Point(contentX + 47, 58);
            pill.Location = new Point(w - 28 - pill.Width, 26);

            int y = 102, gap = 10;
            int x = contentX;
            RoundButton[] left = new RoundButton[] { bStart, bStop, bRestart, bUnload };
            foreach (RoundButton b in left) { b.Location = new Point(x, y); x += b.Width + gap; }

            RoundButton[] right = new RoundButton[] { bOut, bLog, bDocs, bWeb };
            int rx = contentX + contentW;
            for (int i = right.Length - 1; i >= 0; i--)
            {
                rx -= right[i].Width;
                right[i].Location = new Point(rx, y);
                rx -= gap;
            }

            int cg = 16, gaugeW = 240;
            int cw = (contentW - gaugeW - cg * 3) / 3;
            cComfy.SetBounds(contentX, 154, cw, 132);
            cApi.SetBounds(contentX + cw + cg, 154, cw, 132);
            cGpu.SetBounds(contentX + 2 * (cw + cg), 154, cw, 132);
            gVram.SetBounds(contentX + 3 * (cw + cg), 154, gaugeW, 132);

            loraCard.SetBounds(contentX, 306, contentW, 216);

            int top = 540;
            thumbs.SetBounds(contentX, top, contentW, Math.Max(170, ClientSize.Height - top - 58));
            Invalidate();
        }

        void OnUi(Action a) { try { if (IsHandleCreated) BeginInvoke(a); } catch { } }

        // ---------------------------------------------------------- actions
        void Act(string kind)
        {
            if (pending != null) return;
            string err = "";
            if (kind == "start")
            {
                if (!Backend.RunScript("-NoBrowser", out err)) { Toast(err); return; }
                pending = "start"; pendingUntil = DateTime.Now.AddSeconds(300); pendingSawDown = true;
            }
            else if (kind == "stop")
            {
                if (!Backend.RunScript("-Stop", out err)) { Toast(err); return; }
                pending = "stop"; pendingUntil = DateTime.Now.AddSeconds(90); pendingSawDown = true;
            }
            else if (kind == "restart")
            {
                if (!Backend.RunScript("-Restart -NoBrowser", out err)) { Toast(err); return; }
                pending = "restart"; pendingUntil = DateTime.Now.AddSeconds(360); pendingSawDown = false;
            }
            else if (kind == "unload")
            {
                UnloadNow();
                return;
            }
            Tick(null, null);
        }

        void UnloadNow()
        {
            if (last.QueueRunning > 0)
            {
                Toast("有任务在跑，等它结束再卸载");
                return;
            }
            bUnload.Enabled = false;
            Task.Run(delegate
            {
                string msg;
                bool ok = Backend.UnloadModels(last.ApiUp, out msg);
                OnUi(delegate
                {
                    bUnload.Enabled = true;
                    Toast(ok ? "已卸载显存，下次生成时自动加载" : msg);
                    Tick(null, null);
                });
            });
        }

        void OpenOut()
        {
            if (string.IsNullOrEmpty(Backend.OutDir) || !Directory.Exists(Backend.OutDir))
            {
                Toast("还没有出图目录：" + Backend.OutDir);
                return;
            }
            Backend.OpenPath(Backend.OutDir);
        }

        void OpenWeb()
        {
            if (!last.ComfyUp)
            {
                Toast("ComfyUI 还没就绪，等状态变成「运行中」再打开");
                return;
            }
            Backend.OpenPath(Backend.Comfy);
        }

        void OpenDocs()
        {
            if (!last.ApiUp)
            {
                Toast("H3 API 还没就绪");
                return;
            }
            Backend.OpenPath(Backend.Api + "/docs");
        }

        void ShowLog()
        {
            if (logWin == null || logWin.IsDisposed)
            {
                logWin = new LogWindow();
                logWin.Show(this);
            }
            logWin.BringToFront();
        }

        // ---------------------------------------------------------- LoRA
        void PickLora(string category, string name)
        {
            if (category != "h3_image")
            {
                Toast(Backend.LoraFolderName(category) + " LoRA：" + Backend.DisplayLora(name) +
                      "（在对应模型工作流中使用）");
                return;
            }
            double strength = last.Lora.Strength;
            if (strength <= 0) strength = 1.0;
            string msg;
            if (Backend.SetLora(name, strength, true, out msg))
            {
                Toast("持久 LoRA：" + Backend.DisplayLora(name) + "  @" + strength.ToString("0.00", CultureInfo.InvariantCulture));
                Tick(null, null);
            }
            else Toast(msg);
        }

        void ToggleLora()
        {
            bool on = !last.Lora.Enabled;
            string name = last.Lora.Name;
            if (string.IsNullOrEmpty(name))
            {
                if (last.Loras.Count > 0) name = last.Loras[0];
                else { Toast("没有可用的 LoRA 文件"); return; }
            }
            string msg;
            if (Backend.SetLora(name, last.Lora.Strength, on, out msg))
            {
                Toast(on ? "持久 LoRA 已启用" : "持久 LoRA 已关闭");
                Tick(null, null);
            }
            else Toast(msg);
        }

        void ChangeStrength(double delta)
        {
            double st = Math.Round(Math.Min(2.0, Math.Max(0.0, last.Lora.Strength + delta)), 2);
            string name = last.Lora.Name;
            string msg;
            if (Backend.SetLora(name, st, last.Lora.Enabled, out msg))
            {
                Tick(null, null);
            }
            else Toast(msg);
        }

        // ---------------------------------------------------------- toast
        void Toast(string message)
        {
            if (toast == null)
            {
                toast = new Label();
                toast.AutoSize = false;
                toast.TextAlign = ContentAlignment.MiddleCenter;
                toast.BackColor = Color.FromArgb(42, 31, 54);
                toast.ForeColor = Ui.Ink;
                toast.Font = Ui.F(9f, false, false);
                toast.BorderStyle = BorderStyle.FixedSingle;
                Controls.Add(toast);
                toastTimer = new System.Windows.Forms.Timer();
                toastTimer.Interval = 3600;
                toastTimer.Tick += delegate { toast.Visible = false; toastTimer.Stop(); };
            }
            toast.Text = message;
            Size sz = TextRenderer.MeasureText(message, toast.Font);
            toast.Size = new Size(sz.Width + 36, 34);
            toast.Location = new Point(contentX + (contentW - toast.Width) / 2, ClientSize.Height - 78);
            toast.BringToFront();
            toast.Visible = true;
            toastTimer.Start();
        }

        // ---------------------------------------------------------- thumbnails
        void RefreshOutputs()
        {
            List<ThumbItem> files = Backend.RecentOutputs(4);
            string sig = "";
            foreach (ThumbItem t in files) sig += t.Path + "|";
            if (sig != outSignature)
            {
                outSignature = sig;
                foreach (ThumbItem t in files)
                {
                    Bitmap b;
                    if (thumbCache.TryGetValue(t.Path, out b))
                    {
                        t.Thumb = b;
                        int[] dim;
                        if (thumbDims.TryGetValue(t.Path, out dim)) { t.W = dim[0]; t.H = dim[1]; }
                    }
                }
                outFiles = files;
                thumbs.Items = files;
                thumbs.Invalidate();
            }

            if (thumbLoading) return;
            List<ThumbItem> missing = new List<ThumbItem>();
            foreach (ThumbItem t in outFiles) if (t.Thumb == null) missing.Add(t);
            if (missing.Count == 0) return;

            thumbLoading = true;
            Task.Run(delegate
            {
                List<LoadedThumb> done = new List<LoadedThumb>();
                foreach (ThumbItem t in missing)
                {
                    int w, h;
                    Bitmap b = Backend.LoadThumb(t.Path, 480, 480, out w, out h);
                    if (b != null)
                    {
                        LoadedThumb lt = new LoadedThumb();
                        lt.Path = t.Path; lt.Bmp = b; lt.W = w; lt.H = h;
                        done.Add(lt);
                    }
                }
                OnUi(delegate
                {
                    foreach (LoadedThumb lt in done)
                    {
                        thumbCache[lt.Path] = lt.Bmp;
                        thumbDims[lt.Path] = new int[] { lt.W, lt.H };
                    }
                    foreach (ThumbItem t in outFiles)
                    {
                        Bitmap b;
                        if (thumbCache.TryGetValue(t.Path, out b))
                        {
                            t.Thumb = b;
                            int[] dim;
                            if (thumbDims.TryGetValue(t.Path, out dim)) { t.W = dim[0]; t.H = dim[1]; }
                        }
                    }
                    thumbLoading = false;
                    thumbs.Invalidate();
                });
            });
        }

        void DisposeThumbs()
        {
            foreach (Bitmap b in thumbCache.Values) { try { b.Dispose(); } catch { } }
            thumbCache.Clear();
            thumbDims.Clear();
        }

        // ---------------------------------------------------------- refresh
        bool ModelsLoaded(Snap s)
        {
            if (s.IdleOk) return s.IdleLoaded;
            return s.GpuUsed > 6L * 1073741824L;
        }

        async void Tick(object sender, EventArgs e)
        {
            if (busy) return;
            busy = true;
            try
            {
                Snap s = await Task.Run<Snap>(delegate { return Backend.Grab(); });
                Apply(s);
            }
            finally { busy = false; }
        }

        void Apply(Snap s)
        {
            last = s;

            if (pending != null)
            {
                bool done = false;
                if (pending == "start") done = s.ComfyUp && s.ApiUp;
                else if (pending == "stop") done = !s.ComfyUp && !s.ApiUp;
                else if (pending == "restart")
                {
                    if (!s.ComfyUp && !s.ApiUp) pendingSawDown = true;
                    done = pendingSawDown && s.ComfyUp && s.ApiUp;
                }
                if (!done && DateTime.Now > pendingUntil)
                {
                    Toast(pending == "stop" ? "停止超时，看看日志" : "启动超时，看看日志");
                    pending = null;
                }
                else if (done) pending = null;
            }

            if (pending != null)
            {
                string w = pending == "start" ? "正在启动" : (pending == "stop" ? "正在停止" : "正在重启");
                pill.Label = w + "…"; pill.Dot = Ui.Warn;
            }
            else if (s.ComfyUp && s.ApiUp) { pill.Label = "运行中 · ComfyUI + API"; pill.Dot = Ui.Ok; }
            else if (s.ComfyUp) { pill.Label = "ComfyUI 在跑 · API 已停"; pill.Dot = Ui.Warn; }
            else if (s.ApiUp) { pill.Label = "API 在跑 · ComfyUI 已停"; pill.Dot = Ui.Warn; }
            else { pill.Label = "已停止"; pill.Dot = Ui.Bad; }
            pill.Invalidate();

            bool loaded = ModelsLoaded(s);
            bStart.Enabled = pending == null && !(s.ComfyUp && s.ApiUp) && Backend.ScriptExists;
            bStop.Enabled = pending == null && (s.ComfyUp || s.ApiUp);
            bRestart.Enabled = pending == null && (s.ComfyUp || s.ApiUp);
            bUnload.Enabled = pending == null && s.ComfyUp && loaded && s.QueueRunning == 0;

            string where = string.IsNullOrEmpty(Backend.Portable) ? "未找到 ComfyUI 目录"
                : Path.GetDirectoryName(Backend.Portable);
            sub.Text = "ComfyUI :8188  ·  H3 API :8000  ·  " + where +
                       "  ·  更新于 " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

            cComfy.Value = s.ComfyUp ? "运行中" : "已停止";
            cComfy.ValueColor = s.ComfyUp ? Ui.Ok : Ui.Bad;
            cComfy.Sub = s.ComfyUp
                ? "v" + (string.IsNullOrEmpty(s.ComfyVersion) ? "?" : s.ComfyVersion) +
                  " · " + (loaded ? "已加载" : "已卸载") +
                  " · 队列 " + s.QueueRunning + "/" + s.QueuePending + "\nhttp://127.0.0.1:8188"
                : "端口 8188 没有监听\n点「启动」在后台拉起";
            cComfy.Invalidate();

            cApi.Value = s.ApiUp ? "运行中" : "已停止";
            cApi.ValueColor = s.ApiUp ? Ui.Ok : Ui.Bad;
            if (s.ApiUp)
            {
                string be = "t2i " + (s.BackendT2I ? "✓" : "✗") + " · edit " + (s.BackendEdit ? "✓" : "✗");
                cApi.Sub = be + "\n" + (s.ApiMs >= 0 ? s.ApiMs + " ms · " : "") + "http://127.0.0.1:8000";
            }
            else
            {
                cApi.Sub = "端口 8000 没有监听\n随 ComfyUI 一起启动（OpenAI 兼容）";
            }
            cApi.Invalidate();

            cGpu.Value = s.GpuOk ? s.GpuUtil + " %" : "—";
            cGpu.ValueColor = s.GpuOk ? (s.GpuUtil > 90 ? Ui.Bad : Ui.Ink) : Ui.Muted;
            cGpu.Sub = s.GpuOk
                ? s.GpuTemp + " °C · " + (s.GpuPower > 0 ? s.GpuPower + " W" : "—") + "\n" + Backend.ShortGpu(s.GpuName)
                : "nvidia-smi 没响应";
            cGpu.Invalidate();

            long gTotal = s.GpuTotal > 0 ? s.GpuTotal : s.VramTotal;
            long gUsed = s.GpuTotal > 0 ? s.GpuUsed : Math.Max(0, s.VramTotal - s.VramFree);
            if (gTotal > 0)
            {
                double pct = gUsed * 100.0 / gTotal;
                gVram.Pct = pct;
                gVram.ArcColor = pct > 95 ? Ui.Bad : (pct > 85 ? Ui.Warn : Ui.Accent);
                gVram.Center = Ui.GB((double)gUsed) + "G";
                gVram.Sub = "of " + Ui.GB((double)gTotal) + " GB";
                gVram.RightLabel = "空闲";
                gVram.RightValue = Ui.GB((double)(gTotal - gUsed)) + " GB";
                gVram.RightColor = (gTotal - gUsed) < 1610612736L ? Ui.Warn : Ui.Ink;
                if (!s.ComfyUp) gVram.RightNote = "ComfyUI 未运行";
                else if (!loaded) gVram.RightNote = "模型已卸载";
                else if (!s.IdleOk) gVram.RightNote = "API 未运行";
                else if (!s.IdleEnabled) gVram.RightNote = "自动卸载已关";
                else
                {
                    long left = s.IdleAfter - s.IdleSeconds;
                    if (left <= 0) gVram.RightNote = "即将卸载";
                    else if (left < 90) gVram.RightNote = "1 分钟内卸载";
                    else gVram.RightNote = (left / 60) + " 分钟后卸载";
                }
                gVram.Status = Backend.ShortGpu(s.GpuName);
            }
            else
            {
                gVram.Pct = 0;
                gVram.Center = "—";
                gVram.Sub = "读不到显存";
                gVram.Status = "";
                gVram.RightLabel = "显存";
                gVram.RightValue = "—";
                gVram.RightNote = "nvidia-smi 没响应";
            }
            gVram.StatusColor = Ui.Muted;
            gVram.Invalidate();

            loraCard.SetGroups(s.LoraGroups, s.LoraLabels);
            loraCard.State = s.Lora;
            loraCard.Invalidate();

            RefreshOutputs();
        }
    }

    // ------------------------------------------------------------------ logs
    class LogWindow : Form
    {
        TextBox box;
        Label pathLabel;
        RoundButton[] tabs;
        string current = "comfyui.err";
        System.Windows.Forms.Timer timer;
        string[] keys = new string[] { "comfyui.err", "comfyui.out", "api.err", "api.out" };
        string[] names = new string[] { "ComfyUI 日志", "ComfyUI 输出", "API 日志", "API 输出" };

        public LogWindow()
        {
            Text = "日志";
            BackColor = Ui.Bg;
            ForeColor = Ui.Ink;
            ClientSize = new Size(940, 600);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(140, 100);
            Font = Ui.F(9f, false, false);

            tabs = new RoundButton[keys.Length];
            for (int i = 0; i < keys.Length; i++)
            {
                RoundButton b = new RoundButton();
                b.Text = names[i];
                b.Font = Ui.F(9f, false, false);
                b.Size = new Size(TextRenderer.MeasureText(b.Text, b.Font).Width + 24, 30);
                b.TabStop = false;
                int idx = i;
                b.Click += delegate { ShowView(keys[idx]); };
                Controls.Add(b);
                tabs[i] = b;
            }
            int x = 14;
            foreach (RoundButton b in tabs) { b.Location = new Point(x, 12); x += b.Width + 8; }

            RoundButton refresh = new RoundButton();
            refresh.Text = "刷新";
            refresh.Font = Ui.F(9f, false, false);
            refresh.Size = new Size(70, 30);
            refresh.TabStop = false;
            refresh.Location = new Point(ClientSize.Width - 14 - 70, 12);
            refresh.Click += delegate { ShowView(current); };
            Controls.Add(refresh);

            RoundButton folder = new RoundButton();
            folder.Text = "打开目录";
            folder.Font = Ui.F(9f, false, false);
            folder.Size = new Size(92, 30);
            folder.TabStop = false;
            folder.Location = new Point(refresh.Left - 8 - 92, 12);
            folder.Click += delegate { Backend.OpenPath(Backend.LogDir); };
            Controls.Add(folder);

            pathLabel = new Label();
            pathLabel.AutoSize = false;
            pathLabel.ForeColor = Ui.Muted;
            pathLabel.BackColor = Ui.Bg;
            pathLabel.Location = new Point(14, 50);
            pathLabel.Size = new Size(ClientSize.Width - 28, 18);
            pathLabel.Font = Ui.F(8.5f, false, false);
            Controls.Add(pathLabel);

            box = new TextBox();
            box.Multiline = true;
            box.ReadOnly = true;
            box.ScrollBars = ScrollBars.Both;
            box.BackColor = Color.FromArgb(14, 10, 19);
            box.ForeColor = Color.FromArgb(205, 198, 216);
            box.BorderStyle = BorderStyle.None;
            box.Location = new Point(14, 72);
            box.Size = new Size(ClientSize.Width - 28, ClientSize.Height - 86);
            box.Font = Ui.F(9f, false, true);
            box.WordWrap = false;
            box.HideSelection = false;
            Controls.Add(box);

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 2000;
            timer.Tick += delegate { if (Visible) ShowView(current); };
            timer.Start();

            ShowView(current);
            Ui.DarkBar(Handle, Ui.Bg);
        }

        void ShowView(string key)
        {
            current = key;
            for (int i = 0; i < keys.Length; i++)
            {
                tabs[i].Selected = keys[i] == key;
                tabs[i].Invalidate();
            }
            int pos = box.SelectionStart;
            bool atEnd = pos >= box.TextLength - 2;
            string text = Backend.Tail(current, 400);
            if (text != box.Text)
            {
                box.Text = text;
                if (atEnd) { box.SelectionStart = box.TextLength; box.ScrollToCaret(); }
                else box.SelectionStart = Math.Min(pos, box.TextLength);
            }
            pathLabel.Text = Backend.LogPath(current) +
                             (File.Exists(Backend.LogPath(current))
                                 ? "    " + (new FileInfo(Backend.LogPath(current)).Length / 1024) + " KB" : "    (文件还没生成)");
            Text = "日志 · " + Path.GetFileName(Backend.LogPath(current));
        }
    }

    // ------------------------------------------------------------------ CLI
    class Argv
    {
        public string Dir, Portable, Comfy, Api;
        public bool Start, Stop, Restart, Status, Open, Help, Off, HasLora, Unload;
        public string Lora;
        public double Strength = 1.0;
        public bool HasStrength;
    }

    static class Cli
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AttachConsole(int dwProcessId);

        static void Say(string s)
        {
            try { Console.WriteLine(s); } catch { }
            Backend.Log(s);
        }

        public static int Run(Argv a)
        {
            try { AttachConsole(-1); } catch { }
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            Backend.Init(a.Dir, a.Portable);
            if (!string.IsNullOrEmpty(a.Comfy)) Backend.Comfy = a.Comfy.TrimEnd('/');
            if (!string.IsNullOrEmpty(a.Api)) Backend.Api = a.Api.TrimEnd('/');

            if (a.Help)
            {
                Say("H3Panel - ComfyUI + MiniMax-H3-Image 面板");
                Say("");
                Say("  H3Panel.exe                       打开面板");
                Say("  H3Panel.exe --start               后台启动 ComfyUI + API（不弹浏览器）");
                Say("  H3Panel.exe --stop                停止两个服务");
                Say("  H3Panel.exe --restart             重启");
                Say("  H3Panel.exe --status              打印状态");
                Say("  H3Panel.exe --unload              卸载显存里的模型（下次生成自动加载）");
                Say("  H3Panel.exe --open                打开 ComfyUI 网页端");
                Say("  H3Panel.exe --lora <file> [--strength 0.9]   启用持久 LoRA");
                Say("  H3Panel.exe --off                 关闭持久 LoRA");
                Say("  --dir <base>  --portable <dir>  --comfy <url>  --api <url>");
                return 0;
            }

            bool did = false;
            if (a.Start) { Backend.Start(); did = true; }
            if (a.Restart) { Backend.Restart(); did = true; }
            if (a.Stop) { Backend.Stop(); Say("已发送停止指令"); return 0; }

            if (a.HasLora || a.Off)
            {
                double st = a.Strength;
                if (a.Off) st = Backend.ReadLora().Strength;
                string name = a.Off ? null : a.Lora;
                string msg;
                bool ok = Backend.SetLora(name, st, !a.Off, out msg);
                Say(ok ? ("LoRA " + (a.Off ? "已关闭" : ("已启用：" + name + " @" + st.ToString("0.00", CultureInfo.InvariantCulture)))) : ("失败：" + msg));
                if (!ok) return 1;
            }

            if (a.Unload)
            {
                string msg;
                bool ok = Backend.UnloadModels(Backend.ApiAlive(), out msg);
                Say(ok ? "已卸载显存（模型），下次生成自动加载" : ("卸载失败：" + msg));
                if (!ok) return 1;
                PrintStatus();
                return 0;
            }

            if (a.Start || a.Restart)
            {
                Say("等待服务就绪…");
                bool ready = Wait(true, 300);
                Say(ready ? "服务已就绪" : "超时：服务没有全部就绪，看看 logs");
                PrintStatus();
                return ready ? 0 : 1;
            }

            if (a.Status || did)
            {
                PrintStatus();
                return 0;
            }

            if (a.Open)
            {
                if (!Backend.ComfyAlive()) { Say("ComfyUI 没有运行"); return 1; }
                Backend.OpenPath(Backend.Comfy);
                Say("已打开 " + Backend.Comfy);
                return 0;
            }
            PrintStatus();
            return 0;
        }

        static bool Wait(bool up, int seconds)
        {
            DateTime until = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < until)
            {
                bool c = Backend.ComfyAlive();
                bool p = Backend.ApiAlive();
                if (up ? (c && p) : (!c && !p)) return true;
                Thread.Sleep(1500);
            }
            return false;
        }

        static void PrintStatus()
        {
            Snap s = Backend.Grab();
            Say("");
            Say("  ComfyUI   " + Backend.Comfy + "   " +
                (s.ComfyUp ? ("运行中  v" + s.ComfyVersion + "  队列 " + s.QueueRunning + "/" + s.QueuePending)
                           : "已停止"));
            Say("  H3 API    " + Backend.Api + "      " +
                (s.ApiUp ? ("运行中  " + (s.ApiMs >= 0 ? s.ApiMs + " ms" : "") +
                            "  t2i=" + (s.BackendT2I ? "on" : "off") + " edit=" + (s.BackendEdit ? "on" : "off"))
                         : "已停止"));
            string lora = s.Lora.Enabled
                ? (s.Lora.Name + " @" + s.Lora.Strength.ToString("0.00", CultureInfo.InvariantCulture))
                : ("关闭（" + (string.IsNullOrEmpty(s.Lora.Name) ? "未选择" : s.Lora.Name) + " @" +
                   s.Lora.Strength.ToString("0.00", CultureInfo.InvariantCulture) + "）");
            Say("  LoRA      " + lora);
            string idle = s.IdleOk
                ? (s.IdleLoaded
                    ? ("已加载 · " + Math.Max(0, s.IdleAfter - s.IdleSeconds) + " 秒后自动卸载")
                    : "模型已卸载（下次生成自动加载）")
                : "状态未知（API 未运行？）";
            Say("  显存      " + idle);
            Say("  base      " + Backend.BaseDir);
            Say("  comfyui   " + Backend.Portable);
            Say("  logs      " + Backend.LogDir);
            Say("");
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            Argv a = new Argv();
            bool cli = false;
            for (int i = 0; i < args.Length; i++)
            {
                string k = args[i].ToLowerInvariant();
                if (k == "--dir" && i + 1 < args.Length) a.Dir = args[++i];
                else if (k == "--portable" && i + 1 < args.Length) a.Portable = args[++i];
                else if (k == "--comfy" && i + 1 < args.Length) a.Comfy = args[++i];
                else if (k == "--api" && i + 1 < args.Length) a.Api = args[++i];
                else if (k == "--start") { a.Start = true; cli = true; }
                else if (k == "--stop") { a.Stop = true; cli = true; }
                else if (k == "--restart") { a.Restart = true; cli = true; }
                else if (k == "--status") { a.Status = true; cli = true; }
                else if (k == "--open") { a.Open = true; cli = true; }
                else if (k == "--unload") { a.Unload = true; cli = true; }
                else if (k == "--off") { a.Off = true; cli = true; }
                else if (k == "--help" || k == "-h" || k == "/?") { a.Help = true; cli = true; }
                else if (k == "--lora" && i + 1 < args.Length) { a.Lora = args[++i]; a.HasLora = true; cli = true; }
                else if (k == "--strength" && i + 1 < args.Length)
                {
                    double v;
                    if (double.TryParse(args[++i], NumberStyles.Any, CultureInfo.InvariantCulture, out v)) { a.Strength = v; a.HasStrength = true; }
                }
            }

            if (cli) return Cli.Run(a);

            Backend.Init(a.Dir, a.Portable);
            if (!string.IsNullOrEmpty(a.Comfy)) Backend.Comfy = a.Comfy.TrimEnd('/');
            if (!string.IsNullOrEmpty(a.Api)) Backend.Api = a.Api.TrimEnd('/');

            bool created;
            Mutex one = new Mutex(true, "Local\\H3PanelSingle", out created);
            if (!created)
            {
                MessageBox.Show("面板已经在运行了。", "MiniMax H3 面板", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            GC.KeepAlive(one);
            return 0;
        }
    }
}
