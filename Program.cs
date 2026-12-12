using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Windows.Media.Control;

record Device(string Label, string Name, string? Id = null);
[ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] class PolicyConfigClient { }
[ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPolicyConfig
{
    [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
    [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
    [PreserveSig] int ResetDeviceFormat(IntPtr a);
    [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
    [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
    [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
    [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
    [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
    [PreserveSig] int GetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
    [PreserveSig] int SetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
    [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    [PreserveSig] int SetEndpointVisibility(IntPtr a, int b);
}
record Btn(string Label, string? Icon, string Type, string Value, int Page = 0);
record Cfg(int Port, string Token, string Svv, List<Device> Devices, List<Btn> Buttons) { public List<string> Pages { get; set; } = new() { "メイン" }; public int ArtMin { get; set; } = 96; }

static class Program
{
    static Cfg cfg = null!;
    static readonly List<WebSocket> clients = new();
    static readonly SemaphoreSlim gate = new(1, 1);
    static readonly MMDeviceEnumerator en = new();
    static AudioEndpointVolume? ep;
    static string defId = "";
    static string title = "", artist = "";
    static bool playing;
    static GlobalSystemMediaTransportControlsSessionManager? mgr;
    static GlobalSystemMediaTransportControlsSession? cur;

    // ---- 音量 ----
    static AudioEndpointVolume Ep
    {
        get
        {
            if (ep == null)
            {
                var dd = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defId = dd.ID; ep = dd.AudioEndpointVolume;
                ep.OnVolumeNotification += _ => Push();
            }
            return ep;
        }
    }

    // ---- キー送信 ----
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    static readonly Dictionary<string, byte> VK = new()
    {
        ["ctrl"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12, ["win"] = 0x5B, ["enter"] = 0x0D,
        ["esc"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20, ["play"] = 0xB3, ["next"] = 0xB0,
        ["prev"] = 0xB1, ["mute"] = 0xAD, ["volup"] = 0xAF, ["voldown"] = 0xAE
    };
    static byte Vk(string k)
    {
        if (VK.TryGetValue(k, out var v)) return v;
        if (k.Length > 1 && k[0] == 'f' && int.TryParse(k[1..], out var n)) return (byte)(0x6F + n);
        return (byte)char.ToUpper(k[0]);
    }
    static void Press(string combo)
    {
        var ks = combo.ToLower().Split('+').Select(Vk).ToArray();
        foreach (var k in ks) keybd_event(k, 0, 0, UIntPtr.Zero);
        foreach (var k in ks.Reverse()) keybd_event(k, 0, 2, UIntPtr.Zero);
    }

    // ---- Now Playing (SMTCのイベント駆動。ポーリングなし) ----
    static async Task InitMedia()
    {
        mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        mgr.CurrentSessionChanged += (_, _) => Hook();
        Hook();
    }
    static void OnProps(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs a) => _ = Refresh();
    static void OnPlay(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs a) => _ = Refresh(false);
    static void Hook()
    {
        if (cur != null) { cur.MediaPropertiesChanged -= OnProps; cur.PlaybackInfoChanged -= OnPlay; }
        cur = mgr!.GetCurrentSession();
        if (cur != null) { cur.MediaPropertiesChanged += OnProps; cur.PlaybackInfoChanged += OnPlay; }
        _ = Refresh();
    }
    static async Task Refresh(bool reload = true)
    {
        try
        {
            var s = cur;
            if (s == null) { title = artist = ""; playing = false; artKey = ""; SetArt(""); }
            else
            {
                var p = await s.TryGetMediaPropertiesAsync();
                title = p.Title; artist = p.Artist;
                var key = p.Title + "\u0001" + p.Artist;
                if (reload)
                {
                    bool changed = key != artKey; artKey = key;
                    var a = await LoadArt(p);          // 同じ曲でも毎回取り直す(Chromeは画像が後から届くため)
                    if (a != "" || changed) SetArt(a);
                    if (changed) _ = RetryArt(key);    // 曲が変わった直後は少し待って再取得
                }
                playing = s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
        }
        catch { }
        Push();
    }

    // ---- ジャケット画像(曲が変わった時だけ送る) ----
    static string art = "", artKey = "";
    static string ArtJson() => JsonSerializer.Serialize(new { art });
    static void SetArt(string a)
    {
        if (a == art) return;
        art = a;
        lock (clients) if (clients.Count == 0) return;
        _ = Broadcast(ArtJson());
    }
    static async Task RetryArt(string key)
    {
        foreach (var wait in new[] { 800, 2500 })
        {
            await Task.Delay(wait);
            if (artKey != key || cur == null) return;
            try { var a = await LoadArt(await cur.TryGetMediaPropertiesAsync()); if (a != "") SetArt(a); } catch { }
        }
    }
    static async Task<string> LoadArt(GlobalSystemMediaTransportControlsSessionMediaProperties p)
    {
        try
        {
            if (p.Thumbnail == null) return "";
            using var st = await p.Thumbnail.OpenReadAsync();
            using var ms = new MemoryStream();
            await st.AsStreamForRead().CopyToAsync(ms);
            ms.Position = 0;
            using var src = System.Drawing.Image.FromStream(ms);
            int side = Math.Min(src.Width, src.Height);
            if (side < cfg.ArtMin) return "";   // ファビコンやアプリアイコンなど小さい画像は使わない
            using var bmp = new System.Drawing.Bitmap(256, 256);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, new System.Drawing.Rectangle(0, 0, 256, 256),
                    new System.Drawing.Rectangle((src.Width - side) / 2, (src.Height - side) / 2, side, side), System.Drawing.GraphicsUnit.Pixel);
            }
            using var o = new MemoryStream();
            bmp.Save(o, System.Drawing.Imaging.ImageFormat.Jpeg);
            return "data:image/jpeg;base64," + Convert.ToBase64String(o.ToArray());
        }
        catch { return ""; }
    }

    // ---- 出力デバイス切替(PolicyConfig COM。外部exe不要) ----
    static void SetDefaultDevice(string id)
    {
        var pc = (IPolicyConfig)new PolicyConfigClient();
        foreach (var role in new[] { 0, 1, 2 }) pc.SetDefaultEndpoint(id, role);
    }

    // ---- CPU/メモリ使用率(接続中のみ2秒間隔。API呼び出し2回だけで負荷は無視できる) ----
    [StructLayout(LayoutKind.Sequential)] struct MEMSTAT { public uint dwLength, dwMemoryLoad; public ulong a, b, c, d, e, f, g; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMSTAT m);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    static long pi, pk, pu; static int cpuPct, memPct; static System.Threading.Timer? sysTimer;
    static string SysJson() => JsonSerializer.Serialize(new { sys = new { cpu = cpuPct, mem = memPct } });
    static void SysTick()
    {
        lock (clients) if (clients.Count == 0) { pi = 0; return; }
        GetSystemTimes(out var i, out var k, out var u);
        int c = cpuPct;
        if (pi != 0) { long di = i - pi, dt = (k - pk) + (u - pu); if (dt > 0) c = (int)Math.Round(100.0 * (dt - di) / dt); }
        pi = i; pk = k; pu = u;
        var m = new MEMSTAT { dwLength = (uint)Marshal.SizeOf<MEMSTAT>() };
        GlobalMemoryStatusEx(ref m);
        if (c != cpuPct || (int)m.dwMemoryLoad != memPct) { cpuPct = c; memPct = (int)m.dwMemoryLoad; _ = Broadcast(SysJson()); }
    }

    // ---- アプリ別音量(オーディオセッション。開いている間だけiPadが1.5秒ごとに問い合わせる) ----
    static List<AudioSessionControl> Sessions()
    {
        var sm = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).AudioSessionManager;
        sm.RefreshSessions();
        var l = new List<AudioSessionControl>();
        for (int i = 0; i < sm.Sessions.Count; i++) l.Add(sm.Sessions[i]);
        return l;
    }
    static (string name, string disp, string? path) SessInfo(AudioSessionControl s)
    {
        if (s.IsSystemSoundsSession) return ("system", "システム音", null);
        try
        {
            using var p = Process.GetProcessById((int)s.GetProcessID);
            string? path = null, disp = null;
            try { path = p.MainModule?.FileName; disp = p.MainModule?.FileVersionInfo.FileDescription; } catch { }
            return (p.ProcessName, string.IsNullOrWhiteSpace(disp) ? p.ProcessName : disp!, path);
        }
        catch { return ("?", string.IsNullOrEmpty(s.DisplayName) ? "不明" : s.DisplayName, null); }
    }
    static string IconPath(string? path, bool on) => on && path != null ? IconOf(path) : "";
    static string MixJson(bool icons)
    {
        var ss = Sessions();
        try
        {
            var g = ss.Where(s => s.State != AudioSessionState.AudioSessionStateExpired)
                .Select(s => (info: SessInfo(s), s))
                .GroupBy(x => x.info.name)
                .Select(gr => new
                {
                    n = gr.Key,
                    d = gr.First().info.disp,
                    v = (int)Math.Round(gr.Max(x => x.s.SimpleAudioVolume.Volume) * 100),
                    m = gr.All(x => x.s.SimpleAudioVolume.Mute),
                    a = gr.Any(x => x.s.State == AudioSessionState.AudioSessionStateActive),
                    ic = IconPath(gr.First().info.path, icons)
                })
                .OrderByDescending(x => x.a).ThenBy(x => x.n).ToList();
            return JsonSerializer.Serialize(new { mix = g });
        }
        finally { foreach (var s in ss) s.Dispose(); }
    }
    static void SetApp(string name, int vol, bool toggleMute)
    {
        var ss = Sessions();
        try
        {
            var m = ss.Where(s => SessInfo(s).name == name).ToList();
            if (toggleMute) { bool t = !m.All(s => s.SimpleAudioVolume.Mute); foreach (var s in m) s.SimpleAudioVolume.Mute = t; }
            else foreach (var s in m) s.SimpleAudioVolume.Volume = Math.Clamp(vol, 0, 100) / 100f;
        }
        finally { foreach (var s in ss) s.Dispose(); }
    }

    // ---- 通信 ----
    static string StateJson() => JsonSerializer.Serialize(new
    {
        vol = (int)Math.Round(Ep.MasterVolumeLevelScalar * 100),
        mute = Ep.Mute, dev = defId, title, artist, playing
    });
    static void Push()
    {
        lock (clients) if (clients.Count == 0) return;
        _ = Broadcast(StateJson());
    }
    static async Task Broadcast(string s)
    {
        WebSocket[] list; lock (clients) list = clients.ToArray();
        foreach (var w in list) await SendTo(w, s);
    }
    static async Task SendTo(WebSocket w, string s)
    {
        await gate.WaitAsync();
        try { if (w.State == WebSocketState.Open) await w.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Text, true, default); }
        catch { }
        finally { gate.Release(); }
    }

    static void Handle(string json)
    {
        using var d = JsonDocument.Parse(json);
        var r = d.RootElement;
        switch (r.GetProperty("t").GetString())
        {
            case "vol": Ep.MasterVolumeLevelScalar = Math.Clamp(r.GetProperty("v").GetInt32(), 0, 100) / 100f; break;
            case "mute": Ep.Mute = !Ep.Mute; break;
            case "media": Press(r.GetProperty("a").GetString()!); break;
            case "dev":
                {
                    var dev = cfg.Devices[r.GetProperty("i").GetInt32()];
                    if (dev.Id != null) SetDefaultDevice(dev.Id);
                    else
                    {
                        var psi = new ProcessStartInfo(cfg.Svv) { CreateNoWindow = true, UseShellExecute = false };
                        psi.ArgumentList.Add("/SetDefault"); psi.ArgumentList.Add(dev.Name); psi.ArgumentList.Add("all");
                        Process.Start(psi);
                    }
                    _ = Task.Delay(800).ContinueWith(_ => { ep = null; Push(); });
                    break;
                }
            case "apps":
                ScanApps();
                _ = Broadcast(JsonSerializer.Serialize(new { apps = apps.Select(a => a.Kind == "steam" ? "🎮 " + a.Name : a.Name) }));
                break;
            case "addapp":
                { var a = apps[r.GetProperty("i").GetInt32()]; cfg.Buttons.Add(new Btn(a.Name, null, a.Kind, a.Path, r.TryGetProperty("p", out var pp) ? pp.GetInt32() : 0)); Save(); break; }
            case "del": cfg.Buttons.RemoveAt(r.GetProperty("i").GetInt32()); Save(); break;
            case "move":
                {
                    int f = r.GetProperty("from").GetInt32(), t = r.GetProperty("to").GetInt32();
                    var x = cfg.Buttons[f]; cfg.Buttons.RemoveAt(f); cfg.Buttons.Insert(t, x); Save(); break;
                }
            case "devs":
                _ = Broadcast(JsonSerializer.Serialize(new { devs = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Select(x => new { n = x.FriendlyName, i = x.ID }).ToList() }));
                break;
            case "setdev":
                {
                    int slot = r.GetProperty("slot").GetInt32();
                    var id = r.GetProperty("id").GetString()!; var nm = r.GetProperty("n").GetString()!;
                    if (slot >= 0 && slot < cfg.Devices.Count) cfg.Devices[slot] = cfg.Devices[slot] with { Name = nm, Id = id };
                    else cfg.Devices.Add(new Device(nm.Split(" (")[0], nm, id));
                    Save(); break;
                }
            case "deldev": if (cfg.Devices.Count > 1) { cfg.Devices.RemoveAt(r.GetProperty("i").GetInt32()); Save(); } break;
            case "topage":
                {
                    int bi = r.GetProperty("i").GetInt32(), pn = r.GetProperty("p").GetInt32();
                    if (pn >= 0 && pn < cfg.Pages.Count) { cfg.Buttons[bi] = cfg.Buttons[bi] with { Page = pn }; Save(); }
                    break;
                }
            case "addpage": cfg.Pages.Add($"ページ{cfg.Pages.Count + 1}"); Save(); break;
            case "renpage": cfg.Pages[r.GetProperty("i").GetInt32()] = r.GetProperty("n").GetString()!; Save(); break;
            case "delpage":
                {
                    int pi2 = r.GetProperty("i").GetInt32();
                    if (cfg.Pages.Count > 1 && pi2 >= 0 && pi2 < cfg.Pages.Count)
                    {
                        cfg.Buttons.RemoveAll(x => x.Page == pi2);
                        for (int q = 0; q < cfg.Buttons.Count; q++)
                            if (cfg.Buttons[q].Page > pi2) cfg.Buttons[q] = cfg.Buttons[q] with { Page = cfg.Buttons[q].Page - 1 };
                        cfg.Pages.RemoveAt(pi2); Save();
                    }
                    break;
                }
            case "mix":
                { bool icv = r.TryGetProperty("ic", out var icp) && icp.GetInt32() == 1; _ = Broadcast(MixJson(icv)); break; }
            case "asv": SetApp(r.GetProperty("n").GetString()!, r.GetProperty("v").GetInt32(), false); break;
            case "asm": SetApp(r.GetProperty("n").GetString()!, 0, true); break;
            case "btn":
                {
                    var b = cfg.Buttons[r.GetProperty("i").GetInt32()];
                    if (b.Type == "keys") Press(b.Value);
                    else if (b.Type == "steam" && b.Value.All(char.IsDigit))
                        Process.Start(new ProcessStartInfo("steam://rungameid/" + b.Value) { UseShellExecute = true });
                    else if (b.Type == "app") Process.Start(new ProcessStartInfo(b.Value) { UseShellExecute = true });
                    else if (b.Type == "run")
                        Process.Start(new ProcessStartInfo("cmd", "/c " + b.Value) { CreateNoWindow = true, UseShellExecute = false });
                    break;
                }
        }
    }

    // ---- アプリ一覧・アイコン・設定保存 ----
    static List<(string Name, string Path, string Kind)> apps = new();
    static readonly Dictionary<string, string> iconCache = new();
    static string IconOf(string path)
    {
        if (iconCache.TryGetValue(path, out var c)) return c;
        try
        {
            using var ic = System.Drawing.Icon.ExtractAssociatedIcon(path)!;
            using var bmp = ic.ToBitmap();
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return iconCache[path] = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
        }
        catch { return iconCache[path] = ""; }
    }
    static void ScanApps()
    {
        var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), Environment.GetFolderPath(Environment.SpecialFolder.StartMenu) };
        apps = roots.Select(r => Path.Combine(r, "Programs")).Where(Directory.Exists)
            .SelectMany(r => Directory.EnumerateFiles(r, "*.lnk", SearchOption.AllDirectories))
            .Select(f => (Name: Path.GetFileNameWithoutExtension(f), Path: f, Kind: "app"))
            .Where(a => !a.Name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) && !a.Name.Contains("アンインストール"))
            .DistinctBy(a => a.Name).OrderBy(a => a.Name).ToList();
        apps.AddRange(SteamGames());
    }
    static string CfgJson() => JsonSerializer.Serialize(new
    {
        cfg = new
        {
            devices = cfg.Devices.Select(d => new { label = d.Label, id = d.Id }),
            pages = cfg.Pages,
            buttons = cfg.Buttons.Select(b => new { label = b.Label, icon = IconFor(b), page = b.Page, type = b.Type })
        }
    });
    static void Save()
    {
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "config.json"), JsonSerializer.Serialize(cfg, new JsonSerializerOptions
        {
            WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
        _ = Broadcast(CfgJson());
    }

    // ---- Steam ----
    static string? steamRoot;
    static string? SteamRoot() => (Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") as string)?.Replace('/', '\\');
    static List<(string Name, string Path, string Kind)> SteamGames()
    {
        var list = new List<(string Name, string Path, string Kind)>();
        try
        {
            var root = steamRoot ??= SteamRoot();
            if (root == null) return list;
            var libs = new List<string> { root };
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
            foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var sa = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(sa)) continue;
                foreach (var f in Directory.EnumerateFiles(sa, "appmanifest_*.acf"))
                {
                    var t = File.ReadAllText(f);
                    var id = Regex.Match(t, "\"appid\"\\s+\"(\\d+)\"");
                    var nm = Regex.Match(t, "\"name\"\\s+\"([^\"]+)\"");
                    if (!id.Success || !nm.Success) continue;
                    var n = nm.Groups[1].Value;
                    if (n.StartsWith("Steamworks Common") || n.StartsWith("Proton") || n.StartsWith("Steam Linux Runtime")) continue;
                    list.Add((n, id.Groups[1].Value, "steam"));
                }
            }
        }
        catch { }
        return list.OrderBy(g => g.Name).ToList();
    }
    static string SteamIcon(string id)
    {
        var key = "steam:" + id;
        if (iconCache.TryGetValue(key, out var c)) return c;
        try
        {
            var dir = Path.Combine(steamRoot ??= SteamRoot() ?? "", "appcache", "librarycache", id);
            string? f = null;
            if (Directory.Exists(dir))
                foreach (var name in new[] { "library_600x900.jpg", "header.jpg" })
                    if ((f = Directory.EnumerateFiles(dir, name, SearchOption.AllDirectories).FirstOrDefault()) != null) break;
            if (f == null) return iconCache[key] = "";
            using var src = System.Drawing.Image.FromFile(f);
            int side = Math.Min(src.Width, src.Height);
            using var bmp = new System.Drawing.Bitmap(64, 64);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
                g.DrawImage(src, new System.Drawing.Rectangle(0, 0, 64, 64),
                    new System.Drawing.Rectangle((src.Width - side) / 2, (src.Height - side) / 2, side, side), System.Drawing.GraphicsUnit.Pixel);
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
            return iconCache[key] = "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
        }
        catch { return iconCache[key] = ""; }
    }
    static string IconFor(Btn b)
    {
        var i = b.Type == "app" ? IconOf(b.Value) : b.Type == "steam" ? SteamIcon(b.Value) : (b.Icon ?? "");
        return i;
    }

    // ---- 自動起動(レジストリ) ----
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static bool GetAuto() { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("DeckPad") != null; }
    static void SetAuto(bool on)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, true)!;
        if (on) k.SetValue("DeckPad", $"\"{Environment.ProcessPath}\""); else k.DeleteValue("DeckPad", false);
    }

    static string LocalIp()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            s.Connect("10.255.255.255", 1);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch { return "127.0.0.1"; }
    }

    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "DeckPad.Single", out var first);
        if (!first) return;
        var dir = AppContext.BaseDirectory;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => File.AppendAllText(Path.Combine(dir, "error.log"), e.ExceptionObject + "\n");
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; // ゲームを邪魔しない

        cfg = JsonSerializer.Deserialize<Cfg>(File.ReadAllText(Path.Combine(dir, "config.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        if (cfg.Pages.Count == 0) cfg.Pages.Add("メイン");
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseUrls($"http://0.0.0.0:{cfg.Port}");
        var app = b.Build();
        app.UseWebSockets();
        app.MapGet("/", () => Results.File(Path.Combine(dir, "index.html"), "text/html"));
        app.Map("/ws", async ctx =>
        {
            if (ctx.Request.Query["k"] != cfg.Token || !ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 403; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            lock (clients) clients.Add(ws);
            await SendTo(ws, CfgJson());
            await SendTo(ws, StateJson());
            await SendTo(ws, ArtJson());
            await SendTo(ws, SysJson());
            var buf = new byte[1024];
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(buf, default);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    try { Handle(Encoding.UTF8.GetString(buf, 0, r.Count)); } catch { }
                }
            }
            catch { }
            lock (clients) clients.Remove(ws);
        });
        app.StartAsync().GetAwaiter().GetResult();
        _ = InitMedia();
        sysTimer = new System.Threading.Timer(_ => { try { SysTick(); } catch { } }, null, 2000, 2000);

        var url = $"http://{LocalIp()}:{cfg.Port}/?k={cfg.Token}";
        var urlHost = $"http://{Environment.MachineName}.local:{cfg.Port}/?k={cfg.Token}";
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("URLを表示", null, (_, _) => System.Windows.Forms.MessageBox.Show(url + "\n\n" + urlHost, "DeckPad"));
        menu.Items.Add("URLをコピー", null, (_, _) => System.Windows.Forms.Clipboard.SetText(urlHost));
        var auto = new System.Windows.Forms.ToolStripMenuItem("ログオン時に自動起動") { Checked = GetAuto(), CheckOnClick = true };
        auto.CheckedChanged += (_, _) => SetAuto(auto.Checked);
        menu.Items.Add(auto);
        using var iconStream = typeof(Program).Assembly.GetManifestResourceStream("DeckPad.app.ico");
        using var appIcon = iconStream != null
            ? new System.Drawing.Icon(iconStream)
            : (Environment.ProcessPath != null ? System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath) : null);
        var tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = appIcon ?? System.Drawing.SystemIcons.Application, Text = "DeckPad", Visible = true, ContextMenuStrip = menu
        };
        menu.Items.Add("終了", null, (_, _) => { tray.Visible = false; System.Windows.Forms.Application.Exit(); });
        System.Windows.Forms.Application.Run();
    }
}
