// PPPoEGuard | .NET Framework 4.8, C# 5
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("PPPoEGuard")]
[assembly: System.Reflection.AssemblyDescription("Windows PPPoE 断线守护")]
[assembly: System.Reflection.AssemblyProduct("PPPoEGuard")]
[assembly: System.Reflection.AssemblyVersion("2.0.0.0")]

namespace PPPoEGuard {
    enum Link { None, Primary, Fallback }
    enum Stage { Waiting, Online, Verify, Deferred, Countdown, Paused, Blocked, Dial, Failed }

    sealed class Observation {
        public string Wire;
        public bool OtherRoute, Wifi, Client, HasProfile;
        public Link Up;
        public DateTime Time;
        public bool SafeWire { get { return !String.IsNullOrEmpty(Wire) && !OtherRoute; } }
    }

    sealed class Drop {
        public Link Profile;
        public int Reason;
        public DateTime At;
        public long RecordId;
    }


    internal sealed class GuardConfig {
        public string PrimaryEntry = "", FallbackEntry = "", Adapter = "", ConfigPath = "";
        public string[] ClientProcesses = new string[0];
        public int CountdownSeconds = 15, CooldownSeconds = 120;
        public bool AllowWifi = false, RecoverOnUnlock = true, MinimizeToTrayOnClose = true;
        public bool LogEnabled = true, StartInTray = false, ShowHelp = false;

        internal static bool ValidEntryName(string name) {
            if (String.IsNullOrWhiteSpace(name) || name.Length > 256) return false;
            foreach (char c in name) if (Char.IsControl(c)) return false;
            return true;
        }
        static int Bounded(string raw, int current, int min, int max) {
            int v;
            return Int32.TryParse(raw, out v) ? Math.Min(max, Math.Max(min, v)) : current;
        }
        static bool Flag(string raw, bool current) {
            switch (raw.ToLowerInvariant()) {
                case "1": case "true": case "yes": case "on": return true;
                case "0": case "false": case "no": case "off": return false;
                default: return current;
            }
        }
        static string[] Clients(string csv) {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string token in csv.Split(',')) {
                string name = token.Trim();
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    name = name.Substring(0, name.Length - 4).Trim();
                if (name.Length != 0 && seen.Add(name)) result.Add(name);
            }
            return result.ToArray();
        }
        void Set(string key, string value) {
            value = value.Trim();
            switch (key.Trim().ToLowerInvariant()) {
                case "primaryentry": PrimaryEntry = value; break;
                case "fallbackentry": FallbackEntry = value; break;
                case "adapter": Adapter = value; break;
                case "clientprocesses": ClientProcesses = Clients(value); break;
                case "countdownseconds": CountdownSeconds = Bounded(value, CountdownSeconds, 3, 120); break;
                case "cooldownseconds": CooldownSeconds = Bounded(value, CooldownSeconds, 30, 3600); break;
                case "allowwifi": AllowWifi = Flag(value, AllowWifi); break;
                case "recoveronunlock": RecoverOnUnlock = Flag(value, RecoverOnUnlock); break;
                case "minimizetotrayonclose": MinimizeToTrayOnClose = Flag(value, MinimizeToTrayOnClose); break;
                case "logenabled": LogEnabled = Flag(value, LogEnabled); break;
            }
        }
        static string Value(string[] args, ref int i) {
            if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("缺少命令行参数值。");
            return args[i];
        }
        public static GuardConfig Load(string[] args, string baseDir, string bookPath) {
            var c = new GuardConfig();
            c.ConfigPath = Path.Combine(baseDir, "pppoeguard.ini");
            bool custom = false;
            for (int i=0; i<args.Length; i++) {
                if (!String.Equals(args[i], "--config", StringComparison.OrdinalIgnoreCase)) continue;
                c.ConfigPath = Path.GetFullPath(Value(args, ref i));
                custom = true;
            }
            if (custom || File.Exists(c.ConfigPath)) {
                foreach (string raw in File.ReadLines(c.ConfigPath, new UTF8Encoding(false, true))) {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0]=='#' || line[0]==';' || line[0]=='[') continue;
                    int split = line.IndexOf('=');
                    if (split > 0) c.Set(line.Substring(0,split), line.Substring(split+1));
                }
            }
            for (int i=0; i<args.Length; i++) {
                switch (args[i].ToLowerInvariant()) {
                    case "--config": i++; break;
                    case "--primary": c.Set("PrimaryEntry", Value(args,ref i)); break;
                    case "--fallback": c.Set("FallbackEntry", Value(args,ref i)); break;
                    case "--adapter": c.Set("Adapter", Value(args,ref i)); break;
                    case "--clients": c.Set("ClientProcesses", Value(args,ref i)); break;
                    case "--countdown": c.Set("CountdownSeconds", Value(args,ref i)); break;
                    case "--cooldown": c.Set("CooldownSeconds", Value(args,ref i)); break;
                    case "--with-wifi": c.AllowWifi=true; break;
                    case "--no-wifi": c.AllowWifi=false; break;
                    case "--recover-on-unlock": c.RecoverOnUnlock=true; break;
                    case "--no-recover-on-unlock": c.RecoverOnUnlock=false; break;
                    case "--close-exits": c.MinimizeToTrayOnClose=false; break;
                    case "--no-log": c.LogEnabled=false; break;
                    case "--tray": c.StartInTray=true; break;
                    case "--help": case "-h": c.ShowHelp=true; break;
                    default: throw new ArgumentException("未知命令行选项。");
                }
            }
            if (!ValidEntryName(c.PrimaryEntry)) c.PrimaryEntry="";
            if (c.FallbackEntry.Length==0) c.FallbackEntry=Local.DetectSingleEntry(bookPath);
            else if (!ValidEntryName(c.FallbackEntry)) c.FallbackEntry="";
            return c;
        }
        public static string UsageText() {
            return "PPPoEGuard 2.0  ·  Windows PPPoE 断线守护\r\n\r\n" +
                "--config <路径>  指定 UTF-8 配置文件，默认读取程序旁的 pppoeguard.ini\r\n" +
                "--primary <主连接>  --fallback <Windows 宽带连接>\r\n" +
                "--adapter <网卡名称或描述>  --clients <进程名，以逗号分隔>\r\n" +
                "--countdown <3–120 秒>  --cooldown <30–3600 秒>\r\n" +
                "--with-wifi / --no-wifi  允许或禁止同时连接 Wi-Fi\r\n" +
                "--recover-on-unlock / --no-recover-on-unlock  解锁后恢复或跳过\r\n" +
                "--close-exits  关闭即退出    --no-log  不写日志\r\n" +
                "--tray  启动时收至托盘    --help / -h  查看帮助";
        }
    }

    internal sealed class GuardLog {
        static readonly object Gate = new object();
        public readonly string FilePath;
        readonly bool enabled;
        public GuardLog(string baseDir, bool enabled = true) {
            FilePath = Path.Combine(baseDir, "logs", "pppoeguard.log");
            this.enabled = enabled;
        }
        public void Info(string message) { Write("INFO", message); }
        // Callers supply fixed templates, link roles and numeric event fields only.
        public void Write(string level, string message) {
            if (!enabled) return;
            lock (Gate) {
                try {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                        + " [" + level + "] " + message + Environment.NewLine;
                    var encoding = new UTF8Encoding(false);
                    if (File.Exists(FilePath) && new FileInfo(FilePath).Length + encoding.GetByteCount(line) > 262144) {
                        if (File.Exists(FilePath + ".1")) File.Delete(FilePath + ".1");
                        File.Move(FilePath, FilePath + ".1");
                    }
                    File.AppendAllText(FilePath, line, encoding);
                } catch { /* Monitoring must work in a read-only installation. */ }
            }
        }
    }

    internal sealed class NicInfo {
        public string Id, Name, Description;
        public NetworkInterfaceType Type;
        public bool HasGateway;
    }

    sealed class PowerWindow {
        public DateTime Enter, Leave;
        public bool Sleeping { get { return Enter != DateTime.MinValue && Leave == DateTime.MinValue; } }
        public bool Contains(DateTime when) {
            return Enter != DateTime.MinValue && Enter <= when && (Sleeping || when <= Leave);
        }
        public static PowerWindow Read() {
            const string filter = "*[System[(Provider[@Name='Microsoft-Windows-Kernel-Power'] and " +
                "(EventID=506 or EventID=507 or EventID=42 or EventID=107 or EventID=41)) or " +
                "(Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=12)]]";
            var q = new EventLogQuery("System",PathType.LogName,filter) { ReverseDirection=true };
            var w = new PowerWindow();
            using(var reader = new EventLogReader(q)) {
                reader.BatchSize=2;
                int expected=0;
                for(int i=0;i<2;i++) using(var e=reader.ReadEvent()) {
                    if(e==null || !e.TimeCreated.HasValue) break;
                    var at=e.TimeCreated.Value.ToUniversalTime();
                    if(i==0 && (e.Id==507 || e.Id==107)) {
                        w.Leave=at; expected=e.Id==507 ? 506 : 42; continue;
                    }
                    if((e.Id==506 || e.Id==42) && (expected==0 || expected==e.Id)) w.Enter=at;
                    break;
                }
            }
            return w;
        }
    }


    internal static class Local {
        public static readonly string Book = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Network\Connections\Pbk\rasphone.pbk");

        static readonly string[] VirtualMarkers = {
            "VirtualBox", "VMware", "Hyper-V", "vEthernet", "TAP-Windows", "TAP-Win32",
            "Wintun", "WireGuard", "Tailscale", "ZeroTier", "Npcap", "Bluetooth", "Radmin",
            "Clash", "Mihomo", "Loopback", "Virtual", "Pseudo-Interface", "Meta Tunnel", "Sing-box"
        };
        static bool Has(string text, string part) {
            return text != null && text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
        }
        internal static bool IsVirtualAdapter(string description, string name) {
            foreach (string marker in VirtualMarkers)
                if (Has(description, marker) || Has(name, marker)) return true;
            return false;
        }
        internal static Link Profile(GuardConfig config, string name) {
            if (String.IsNullOrEmpty(name)) return Link.None;
            if (String.Equals(name,config.FallbackEntry,StringComparison.OrdinalIgnoreCase)) return Link.Fallback;
            if (String.Equals(name,config.PrimaryEntry,StringComparison.OrdinalIgnoreCase)) return Link.Primary;
            return Link.None;
        }
        internal static List<string> ListValidPppoeEntries(string bookPath) {
            var names = new List<string>();
            try {
                using (var f = new FileStream(bookPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(f, Encoding.Default, true)) {
                    string name = null, line;
                    bool broadband = false, pppoe = false;
                    while ((line=reader.ReadLine()) != null) {
                        line = line.Trim();
                        if (line.StartsWith("[",StringComparison.Ordinal)) {
                            if (name!=null && broadband && pppoe) names.Add(name);
                            name = line.EndsWith("]",StringComparison.Ordinal) ? line.Substring(1,line.Length-2) : null;
                            if (!GuardConfig.ValidEntryName(name)) name = null;
                            broadband = pppoe = false;
                            continue;
                        }
                        if (name==null) continue;
                        int split = line.IndexOf('=');
                        if (split<=0) continue;
                        string key = line.Substring(0,split).Trim();
                        if (key.Equals("Type",StringComparison.OrdinalIgnoreCase))
                            broadband = line.Substring(split+1).Trim()=="5";
                        if (key.Equals("DEVICE",StringComparison.OrdinalIgnoreCase))
                            pppoe = line.Substring(split+1).Trim().Equals("PPPoE",StringComparison.OrdinalIgnoreCase);
                    }
                    if (name!=null && broadband && pppoe) names.Add(name);
                }
            } catch { names.Clear(); }
            return names;
        }
        internal static string DetectSingleEntry(string bookPath) {
            var names = ListValidPppoeEntries(bookPath);
            return names.Count==1 ? names[0] : "";
        }
        internal static bool ValidBook(string bookPath, string entryName) {
            if (!GuardConfig.ValidEntryName(entryName)) return false;
            foreach (string name in ListValidPppoeEntries(bookPath))
                if (String.Equals(name,entryName,StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        static bool Running(string name) {
            Process[] ps = Process.GetProcessesByName(name);
            foreach (var p in ps) p.Dispose();
            return ps.Length != 0;
        }

        internal static void EvaluateInterfaces(IEnumerable<NicInfo> upInterfaces, GuardConfig config, Observation obs) {
            int peers = 0;
            foreach (var n in upInterfaces) {
                switch (n.Type) {
                    case NetworkInterfaceType.Ethernet:
                    case NetworkInterfaceType.GigabitEthernet:
                        bool match = String.IsNullOrEmpty(config.Adapter)
                            ? !IsVirtualAdapter(n.Description,n.Name)
                            : Has(n.Description,config.Adapter) || Has(n.Name,config.Adapter);
                        if (match) {
                            if (obs.Wire!=null) obs.OtherRoute=true;
                            else obs.Wire=n.Id;
                        } else if (n.HasGateway) obs.OtherRoute=true;
                        break;
                    case NetworkInterfaceType.Wireless80211: obs.Wifi=true; break;
                    case NetworkInterfaceType.Wwanpp:
                    case NetworkInterfaceType.Wwanpp2: obs.OtherRoute=true; break;
                    case NetworkInterfaceType.Ppp:
                        peers++;
                        Link link = Profile(config,n.Name);
                        if (link==Link.None) obs.OtherRoute=true;
                        else obs.Up=link;
                        break;
                    default:
                        if (n.HasGateway) obs.OtherRoute=true;
                        break;
                }
            }
            if (peers>1) obs.OtherRoute=true;
        }
        public static Observation Read(GuardConfig config, bool checkClient) {
            var s = new Observation { Time=DateTime.UtcNow, HasProfile=ValidBook(Book,config.FallbackEntry) };
            var list = new List<NicInfo>();
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces()) {
                if (n.OperationalStatus!=OperationalStatus.Up) continue;
                list.Add(new NicInfo { Id=n.Id, Type=n.NetworkInterfaceType, Name=n.Name,
                    Description=n.Description, HasGateway=n.GetIPProperties().GatewayAddresses.Count>0 });
            }
            EvaluateInterfaces(list,config,s);
            if (checkClient && s.Up==Link.None) {
                s.Client=Running("rasdial") || Running("rasphone");
                foreach (string name in config.ClientProcesses)
                    if (Running(name)) { s.Client=true; break; }
            }
            return s;
        }
        // 只接受当前最新的一次拨号事件。用户已经重拨或开始连接时，旧的断线事件不再有效。
        public static Drop LatestDrop(GuardConfig config) {
            const string filter = "*[System[Provider[@Name='RasClient'] and (EventID=20221 or EventID=20225 or EventID=20226 or EventID=20227)]]";
            var q = new EventLogQuery("Application", PathType.LogName, filter) { ReverseDirection = true };
            using (var reader = new EventLogReader(q)) {
                reader.BatchSize = 1;
                using (var e = reader.ReadEvent()) {
                    if (e == null || e.Id != 20226 || !e.TimeCreated.HasValue || !e.RecordId.HasValue) return null;
                    var props = e.Properties;
                    if (props.Count < 4) return null;
                    int code;
                    if (!Int32.TryParse(Convert.ToString(props[3].Value), out code)) return null;
                    return new Drop { Profile = Profile(config,Convert.ToString(props[2].Value)), Reason = code,
                        At = e.TimeCreated.Value.ToUniversalTime(), RecordId = e.RecordId.Value };
                }
            }
        }
        public static string Explain(int code) {
            switch (code) {
                case 628: return "连接已终止";
                case 629: return "远端关闭连接";
                case 631: return "本机发起断开";
                case 691: return "认证未通过";
                case 828: return "空闲超时";
                case 829: return "链路故障";
                case 830: return "用户注销";
                case 831: return "用户切换";
                case 832: return "电脑休眠";
                case 833: return "系统挂起";
                case 834: return "连接管理服务停止";
                default: return "其他原因";
            }
        }
        public static List<string> Recent(GuardConfig config) {
            var rows = new List<string>();
            const string filter = "*[System[Provider[@Name='RasClient'] and (EventID=20226 or EventID=20227)]]";
            var q = new EventLogQuery("Application", PathType.LogName, filter) { ReverseDirection = true };
            using (var reader = new EventLogReader(q)) {
                reader.BatchSize = 12;
                for (int i=0; i<100 && rows.Count<10; i++) using (var e = reader.ReadEvent()) {
                    if (e == null) break;
                    if (!e.TimeCreated.HasValue) continue;
                    var props = e.Properties;
                    if (props.Count < 4) continue;
                    Link link = Profile(config,Convert.ToString(props[2].Value));
                    int code;
                    if (link == Link.None || !Int32.TryParse(Convert.ToString(props[3].Value),out code)) continue;
                    rows.Add(String.Format("{0:MM-dd HH:mm:ss}     {1}     {2}   {3}", e.TimeCreated.Value,
                        link == Link.Primary ? "主连接" : "目标宽带", code, Explain(code)));
                }
            }
            return rows;
        }
        [DllImport("wtsapi32.dll", ExactSpelling=true)]
        static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int info, out IntPtr data, out int bytes);
        [DllImport("wtsapi32.dll", ExactSpelling=true)]
        static extern void WTSFreeMemory(IntPtr data);
        public static bool Interactive() {
            IntPtr data=IntPtr.Zero; int bytes;
            try {
                // WTSInfoEx，Level 1。仅看本会话是否处于活动且已解锁状态。
                if(!WTSQuerySessionInformationW(IntPtr.Zero,-1,25,out data,out bytes) ||
                    data==IntPtr.Zero || bytes<20 || Marshal.ReadInt32(data)!=1) return false;
                return Marshal.ReadInt32(data,12)==0 && Marshal.ReadInt32(data,16)==1;
            } finally { if(data!=IntPtr.Zero) WTSFreeMemory(data); }
        }
    }


    // 不将账号或密码转成字符串，不在参数、文件或日志中传递。直接把系统返回的
    // RASDIALPARAMSW 及其中的不透明引用交还给 Windows，仅在后台线程同步拨号。
    internal static class SavedDial {
        internal const int Missing=-1, Changed=-2, Unavailable=-3;
        [DllImport("rasapi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern uint RasGetEntryDialParamsW(string book,IntPtr parameters,out int saved);
        [DllImport("rasapi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern uint RasDialW(IntPtr extensions,string book,IntPtr parameters,uint kind,IntPtr callback,ref IntPtr connection);
        [DllImport("rasapi32.dll",ExactSpelling=true)]
        static extern uint RasHangUpW(IntPtr connection);
        internal static int Check(GuardConfig config) { return WithParameters(config,null); }
        internal static int Connect(GuardConfig config, string wire, long record, bool allowWifi, Func<bool> cancelled) {
            if(String.IsNullOrEmpty(wire) || record<=0 || cancelled==null) return Changed;
            try {
                return WithParameters(config,delegate(IntPtr ptr) {
                    var s=Local.Read(config,true);
                    var d=Local.LatestDrop(config);
                    if(!s.SafeWire || s.Wire!=wire || s.Up!=Link.None || s.Client || !s.HasProfile ||
                        (s.Wifi && !allowWifi) || d==null || d.RecordId!=record || !Policy.Eligible(d.Profile,d.Reason) ||
                        PowerWindow.Read().Sleeping || !Local.Interactive() || cancelled()) return Changed;
                    IntPtr handle=IntPtr.Zero;
                    int code=(int)RasDialW(IntPtr.Zero,Local.Book,ptr,0,IntPtr.Zero,ref handle);
                    if(code!=0 && handle!=IntPtr.Zero) RasHangUpW(handle);
                    return code;
                });
            } catch { return Unavailable; }
        }
        static int WithParameters(GuardConfig config, Func<IntPtr,int> action) {
            if(!Local.ValidBook(Local.Book,config.FallbackEntry)) return 623;
            // Windows 10+ RASDIALPARAMSW，4 字节对齐，末字段为 dwIfIndex。
            int size=IntPtr.Size==8?2112:2108;
            byte[] buf=new byte[size];
            var pin=GCHandle.Alloc(buf,GCHandleType.Pinned);
            try {
                IntPtr ptr=pin.AddrOfPinnedObject();
                Marshal.WriteInt32(ptr,size);
                int bytes=Encoding.Unicode.GetBytes(config.FallbackEntry,0,config.FallbackEntry.Length,buf,4);
                buf[4+bytes]=buf[5+bytes]=0;
                int saved;
                int code=(int)RasGetEntryDialParamsW(Local.Book,ptr,out saved);
                if(code!=0) return code;
                if(saved==0) return Missing;
                return action==null?0:action(ptr);
            } finally { Array.Clear(buf,0,buf.Length); pin.Free(); }
        }
    }

    // One attempt per observed outage. State changes never initiate a system call.
    internal sealed class Policy {
        public readonly GuardConfig Config;
        public Stage State = Stage.Waiting;
        public string Hint = "";
        public string LastTransitionReason { get { return Hint; } }
        public int Remaining;
        public Link Previous;
        public long PendingRecord;
        public bool Paused, AllowWifi;
        public bool NeedsEvidence { get { return Previous != Link.None; } }
        string wire;
        DateTime seen, lastTick, due, lastAttempt, beforeDefer, resumed;
        long deferredRecord, verifyingRecord;
        bool wokePending;

        public Policy(GuardConfig config) {
            Config=config;
            AllowWifi=config.AllowWifi;
        }
        public void Clear(Stage stage, string hint) {
            State=stage; Hint=hint; Previous=Link.None; wire=null;
            PendingRecord=deferredRecord=verifyingRecord=0;
            wokePending=false;
            Remaining=0; due=beforeDefer=resumed=DateTime.MinValue;
        }
        public void Toggle() {
            Paused=!Paused;
            Clear(Paused ? Stage.Paused : Stage.Waiting, Paused ?
                "不会发起新连接。恢复后需先观察到宽带在线。" : "等待宽带连接。");
        }
        public static bool Eligible(Link p, int code) {
            return (p==Link.Primary && code==631) ||
                ((p==Link.Primary || p==Link.Fallback) && (code==829 || code==629));
        }
        bool Stop(string reason) {
            Clear(Stage.Waiting,reason);
            return false;
        }
        bool Verify(string reason) {
            State=Stage.Verify; Hint=reason;
            return false;
        }
        public bool Step(Observation s, Drop d) {
            return StepWithPower(s,d,new PowerWindow(),false,true);
        }
        public bool StepWithPower(Observation s, Drop d, PowerWindow w, bool reset, bool unlocked) {
            if (Paused) return false;
            var now=s.Time;
            var prevTick=lastTick;
            double gap=(now-prevTick).TotalSeconds;
            lastTick=now;
            if (!s.HasProfile || s.OtherRoute || (s.Wifi && !AllowWifi)) {
                Clear(Stage.Blocked,!s.HasProfile ? "请在 Windows 中创建宽带连接。若有多条连接，请指定 FallbackEntry。" :
                    s.OtherRoute ? "检测到其他活动网络或多个候选网卡，已停止本次重拨。" :
                    "Wi-Fi 已连接。勾选下方选项后可自动恢复有线宽带。");
                return false;
            }
            bool powerOrSession=w.Sleeping || !unlocked || reset;
            if (s.Up!=Link.None || Previous==Link.None) {
                if (!s.SafeWire) {
                    Clear(Stage.Blocked,"未检测到可用的有线网卡，等待网线接通。");
                } else if (s.Up!=Link.None) {
                    Clear(Stage.Online,s.Up==Link.Primary ? "主连接在线。意外断开后将尝试用 Windows 宽带接替。" :
                        "Windows 宽带在线。主动断开后会保持离线。");
                    Previous=s.Up; wire=s.Wire; seen=now;
                } else if (State!=Stage.Failed && State!=Stage.Dial) {
                    Clear(Stage.Waiting,"请先手动连接一次宽带。守护程序只会恢复已观察到的连接。");
                }
                return false;
            }
            if (gap<0 || (s.SafeWire && s.Wire!=wire) ||
                (now-lastAttempt).TotalSeconds<Config.CooldownSeconds)
                return Stop("网卡或时间发生变化，或仍在冷却期，本次不重拨。");

            var anchor=deferredRecord==0 ? seen : beforeDefer;
            // Capture wake evidence before waiting for a delayed disconnect event.
            bool wokeFromSleep=w.Enter!=DateTime.MinValue && w.Leave!=DateTime.MinValue &&
                !w.Sleeping && anchor<=w.Enter && prevTick<w.Leave;
            if ((powerOrSession || wokeFromSleep) && !Config.RecoverOnUnlock)
                return Stop("未启用唤醒或解锁后恢复，本次不重拨。");
            if (!s.SafeWire && !powerOrSession && !wokeFromSleep && !wokePending && deferredRecord==0) {
                Clear(Stage.Blocked,"未检测到可用的有线网卡，等待网线接通。");
                return false;
            }
            long expected=PendingRecord!=0 ? PendingRecord : deferredRecord!=0 ? deferredRecord : verifyingRecord;
            if (wokeFromSleep) {
                wokePending=true; resumed=now;
                verifyingRecord=expected;
                PendingRecord=0; Remaining=0;
            }
            bool awaitingWakeEvidence=wokePending || powerOrSession ||
                (deferredRecord!=0 && PendingRecord==0);
            if (expected!=0 && (d!=null ? expected!=d.RecordId : !awaitingWakeEvidence))
                return Stop("拨号记录已变化，本次不重拨。");
            if (d==null) {
                if (powerOrSession && deferredRecord!=0) {
                    State=Stage.Deferred; PendingRecord=0; Remaining=0; resumed=DateTime.MinValue;
                    Hint="正在等待唤醒、解锁和 Windows 断线记录。";
                    return false;
                }
                if (!powerOrSession && deferredRecord!=0 && resumed==DateTime.MinValue) resumed=now;
                var waitStart=(wokePending || deferredRecord!=0) && resumed!=DateTime.MinValue ? resumed : seen;
                if ((now-waitStart).TotalSeconds<=6) return Verify("正在核对 Windows 断线记录。");
                return Stop("未确认意外断线，本次不重拨。");
            }
            bool nearby=(d.At-anchor).TotalSeconds>=-4 && (d.At-anchor).TotalSeconds<=38;
            bool duringSleep=anchor<=w.Enter && w.Contains(d.At);
            if (d.RecordId<=0 || d.Profile!=Previous || !Eligible(Previous,d.Reason) ||
                (d.At-now).TotalSeconds>2 || now-d.At>TimeSpan.FromHours(12) ||
                (!nearby && !duringSleep && deferredRecord==0))
                return Stop("断线原因或时间不符合恢复条件，本次不重拨。");

            if (duringSleep && !Config.RecoverOnUnlock)
                return Stop("未启用唤醒或解锁后恢复，本次不重拨。");

            // Keep the original online observation and event across a suspend or lock.
            // A second interruption invalidates any partial countdown.
            if (powerOrSession || !s.SafeWire) {
                deferredRecord=d.RecordId; beforeDefer=anchor; resumed=DateTime.MinValue;
                wokePending=false; PendingRecord=0; Remaining=0;
                State=Stage.Deferred;
                Hint="检测到待机或锁屏期间断线，等待唤醒、解锁且有线网卡就绪后开始倒计时。";
                return false;
            }
            if (wokePending) {
                deferredRecord=d.RecordId; beforeDefer=anchor; wokePending=false;
                if (resumed==DateTime.MinValue) resumed=now;
                PendingRecord=0; Remaining=0;
            } else if (deferredRecord!=0 && resumed==DateTime.MinValue) {
                resumed=now;
            } else if (gap>12 || (deferredRecord==0 && PendingRecord==0 && (now-seen).TotalSeconds>38)) {
                return Stop("监测间隔过长，等待重新联网。");
            }
            if (s.Client) {
                var start=deferredRecord==0 ? seen : resumed;
                if (PendingRecord!=0 || (now-start).TotalSeconds>12)
                    return Stop("已有拨号程序在运行，本次不重拨。");
                verifyingRecord=d.RecordId;
                return Verify("等待原客户端完成退出。");
            }
            if (PendingRecord==0) {
                PendingRecord=d.RecordId;
                due=now.AddSeconds(Config.CountdownSeconds);
            }
            Remaining=Math.Max(0,(int)Math.Ceiling((due-now).TotalSeconds));
            State=Stage.Countdown;
            Hint=Previous==Link.Primary ? "主连接已断开。若是你主动退出，请点击「取消并暂停」。" :
                "Windows 报告链路中断。将用现有宽带连接尝试恢复。";
            return Remaining==0;
        }
        public bool Commit(Observation s, Drop d) {
            long id=PendingRecord;
            if (id==0 || State!=Stage.Countdown || !Step(s,d) || PendingRecord!=id) return false;
            lastAttempt=s.Time;
            Clear(Stage.Dial,"由 Windows 使用现有宽带连接拨号，最多尝试一次。");
            return true;
        }
    }

    sealed class MainWindow : Form {
        const string TitleText = "PPPoEGuard";
        readonly Policy policy;
        readonly GuardConfig config;
        readonly GuardLog log;
        readonly LinkLabel logLink = new LinkLabel();
        bool explicitExit, shownCloseHint;
        long lastRecord;
        Stage? loggedState;
        Link loggedLink;
        readonly Button pause = new Button(), trayButton = new Button();
        readonly LinkLabel history = new LinkLabel();
        readonly CheckBox preferCable = new CheckBox();
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ToolStripMenuItem pauseItem = new ToolStripMenuItem();
        readonly bool preview, startInTray;
        readonly float zoom;
        readonly Color ink = Color.FromArgb(23, 45, 57), muted = Color.FromArgb(78, 100, 112);
        readonly Color green = Color.FromArgb(0, 111, 93);
        Task<int> dialing;
        DateTime dialBegan;
        volatile bool reset;
        bool wasHidden, restoredForWarning;
        volatile bool ending;
        string visualKey;
        public MainWindow(Policy rules, bool forPreview, bool minimized) {
            policy = rules; preview = forPreview; startInTray = minimized;
            config = rules.Config;
            log = new GuardLog(AppDomain.CurrentDomain.BaseDirectory, config.LogEnabled && !preview);
            Text = TitleText; Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            StartPosition = FormStartPosition.CenterScreen; FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false; AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true; BackColor = Color.White;
            using (var g = CreateGraphics()) zoom = g.DpiX / 96f;
            ClientSize = new Size(Px(496), Px(387));
            preferCable.SetBounds(Px(25),Px(222),Px(444),Px(32));
            preferCable.Font = new Font("Microsoft YaHei UI", 14 * zoom, FontStyle.Regular, GraphicsUnit.Pixel);
            preferCable.ForeColor = ink; preferCable.Text = "同时连着 Wi-Fi 时，也自动恢复有线宽带";
            preferCable.Checked = rules.AllowWifi;
            preferCable.CheckedChanged += delegate { policy.AllowWifi = preferCable.Checked; if (!preview) Poll(); };
            Controls.Add(preferCable);
            history.SetBounds(Px(373),Px(332),Px(104),Px(27)); history.Text = "查看断线记录";
            history.Font = new Font("Microsoft YaHei UI",13 * zoom,FontStyle.Regular,GraphicsUnit.Pixel);
            history.TextAlign = ContentAlignment.TopRight; history.LinkColor = green; history.ActiveLinkColor = ink;
            history.LinkBehavior = LinkBehavior.HoverUnderline; history.LinkClicked += delegate { ShowHistory(); };
            Controls.Add(history);
            logLink.SetBounds(Px(259),Px(19),Px(212),Px(30));
            logLink.Font = new Font("Microsoft YaHei UI",13 * zoom,FontStyle.Regular,GraphicsUnit.Pixel);
            logLink.TextAlign = ContentAlignment.TopRight; logLink.LinkColor=green; logLink.ActiveLinkColor=ink;
            logLink.LinkBehavior = LinkBehavior.HoverUnderline;
            logLink.LinkClicked += delegate { ShowLog(); }; Controls.Add(logLink);
            logLink.Text="打开日志";
            StyleButton(pause, 24, 272, 216, true); StyleButton(trayButton, 252, 272, 220, false);
            trayButton.Text = "收至托盘"; trayButton.Click += delegate { HideToTray(true); };
            pause.Click += delegate { Toggle(); }; pauseItem.Click += delegate { Toggle(); };
            if (!preview) {
                var menu = new ContextMenuStrip();
                menu.Items.Add("查看状态", null, delegate { OpenPanel(true); });
                menu.Items.Add("查看断线记录", null, delegate { ShowHistory(); });
                menu.Items.Add("打开运行日志", null, delegate { ShowLog(); });
                menu.Items.Add(pauseItem); menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出守护", null, delegate { explicitExit=true; Close(); });
                tray.Icon = Icon; tray.Text = TitleText; tray.ContextMenuStrip = menu; tray.Visible = true;
                tray.MouseClick += delegate(object sender, MouseEventArgs a) { if (a.Button == MouseButtons.Left) OpenPanel(true); };
                tray.BalloonTipClicked += delegate { OpenPanel(true); };
                SystemEvents.PowerModeChanged += OnPower;
                SystemEvents.SessionSwitch += OnSession;
                SystemEvents.SessionEnding += OnEnding;
                tick.Interval = 2000; tick.Tick += delegate { Poll(); };
            }
            UpdateView();
        }
        int Px(float v) { return (int)Math.Round(v * zoom); }
        void StyleButton(Button b, int x, int y, int w, bool primary) {
            b.SetBounds(Px(x), Px(y), Px(w), Px(43));
            b.Font = new Font("Microsoft YaHei UI", 14 * zoom, FontStyle.Bold, GraphicsUnit.Pixel);
            b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = primary ? 0 : 1;
            b.FlatAppearance.BorderColor = Color.FromArgb(201, 216, 221);
            b.BackColor = primary ? green : Color.White; b.ForeColor = primary ? Color.White : ink;
            b.Cursor = Cursors.Hand; b.UseVisualStyleBackColor = false; Controls.Add(b);
        }
        protected override void OnShown(EventArgs e) {
            base.OnShown(e);
            if (preview) return;
            log.Info("Started"); Poll(); tick.Start();
            if (startInTray) BeginInvoke((Action)delegate { HideToTray(false); });
        }
        protected override void OnResize(EventArgs e) {
            base.OnResize(e);
            if (!preview && WindowState == FormWindowState.Minimized && tray.Visible) HideToTray(false);
        }
        protected override bool ShowWithoutActivation { get { return restoredForWarning; } }
        void HideToTray(bool tip) {
            Hide(); wasHidden = true;
            if (tip) Notify("已收至托盘", "已收至托盘继续守护，右键托盘图标可彻底退出。");
        }
        void OpenPanel(bool user) {
            if (user) restoredForWarning = false;
            wasHidden = false; WindowState = FormWindowState.Normal; Show();
            if (user) Activate();
        }
        void Notify(string title, string message) {
            if (!preview && tray.Visible) {
                try { tray.ShowBalloonTip(8000, title, message, ToolTipIcon.Info); } catch { }
            }
        }
        void ShowHistory() {
            if (preview) return;
            string body;
            try {
                var rows = Local.Recent(config);
                body = rows.Count == 0 ? "没有找到所监测连接的断线记录。" :
                    String.Join(Environment.NewLine, rows.ToArray()) + "\r\n\r\n631 也可能由客户端退出触发，单凭代码无法判断是谁操作的。";
            } catch { body = "暂时无法读取 Windows 应用程序日志。"; }
            MessageBox.Show(this, body, "最近的断线记录 · Windows RasClient", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        void ShowLog() {
            if (preview) return;
            try {
                if (config.LogEnabled && File.Exists(log.FilePath)) {
                    using (Process.Start(new ProcessStartInfo {
                        FileName=Path.Combine(Environment.SystemDirectory,"notepad.exe"),
                        Arguments="\"" + log.FilePath + "\"", UseShellExecute=false })) { }
                    return;
                }
            } catch { }
            MessageBox.Show(this,config.LogEnabled ? "尚无可读日志，请检查程序目录的写入权限。" :
                "当前已关闭运行日志。",TitleText);
        }
        internal static bool ShouldHideOnClose(bool preview, bool explicitExit, bool minimizeToTray, CloseReason reason) {
            return !preview && !explicitExit && minimizeToTray && reason==CloseReason.UserClosing;
        }
        protected override void OnFormClosing(FormClosingEventArgs e) {
            if (ShouldHideOnClose(preview,explicitExit,config.MinimizeToTrayOnClose,e.CloseReason)) {
                e.Cancel=true;
                HideToTray(!shownCloseHint);
                shownCloseHint=true;
            }
            base.OnFormClosing(e);
        }
        void OnPower(object sender, PowerModeChangedEventArgs e) {
            if (e.Mode == PowerModes.Suspend || e.Mode == PowerModes.Resume) reset = true;
        }
        void OnSession(object sender, SessionSwitchEventArgs e) { reset = true; }
        void OnEnding(object sender, SessionEndingEventArgs e) { explicitExit = true; ending = true; reset = true; }
        protected override void WndProc(ref Message m) {
            const int WM_ENDSESSION=0x0016;
            if (m.Msg==WM_ENDSESSION) HandleEndSession(m.WParam!=IntPtr.Zero);
            base.WndProc(ref m);
        }
        internal void HandleEndSession(bool endingSession) {
            ending=endingSession;
            explicitExit=endingSession;
            if (!endingSession && !preview && IsHandleCreated) UpdateView();
        }
        protected override void OnFormClosed(FormClosedEventArgs e) {
            ending = true; tick.Stop(); tick.Dispose();
            log.Info("Exited");
            if (!preview) {
                SystemEvents.PowerModeChanged -= OnPower; SystemEvents.SessionSwitch -= OnSession;
                SystemEvents.SessionEnding -= OnEnding;
            }
            tray.Visible = false;
            if (tray.ContextMenuStrip != null) tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            if (dialing != null && dialing.IsCompleted) dialing.Dispose();
            base.OnFormClosed(e);
        }
        void Toggle() {
            if (dialing != null || ending) return;
            policy.Toggle(); log.Info(policy.Paused ? "Paused" : "Resumed"); restoredForWarning = false;
            if (!policy.Paused) Poll();
            UpdateView();
        }
        void Failure(string message) {
            policy.Clear(Stage.Failed, message); Notify("本次未重拨成功", message);
        }
        public static string FailureHint(int code) {
            if (code == SavedDial.Missing) return "Windows 没有可用的已保存登录信息。请在系统中连接宽带并选择记住登录信息。";
            if (code == SavedDial.Changed) return "连接、待机或锁屏状态发生变化，本次已取消。";
            if (code == SavedDial.Unavailable) return "无法核实系统状态或使用 Windows 拨号。本次不再重试。";
            if (code == 703) return "该宽带连接需要交互操作，请手动连接一次并检查连接属性。";
            if (code == 691 || code == 646 || code == 647 || code == 648)
                return "认证未通过（" + code + "）。请先在 Windows 中连接宽带并保存登录信息。本次不再重试。";
            if (code == 623 || code == 621 || code == 622)
                return "Windows 无法打开宽带连接（" + code + "）。请检查当前用户的宽带配置。";
            if (code == 813) return "已经有宽带连接（813），本次不再重拨。";
            return "Windows 返回 " + code + "。请检查网线和宽带连接。本次不再重试。";
        }
        void CheckResult() {
            if (!dialing.IsCompleted) {
                if ((DateTime.UtcNow - dialBegan).TotalSeconds > 70)
                    policy.Hint = "Windows 仍在处理连接。工具不会另起一次拨号，可直接退出工具。";
                return;
            }
            int code = dialing.Result; dialing.Dispose(); dialing = null;
            log.Info("Dial result code=" + code);
            var s = Local.Read(config,false);
            if (s.Up != Link.None) {
                policy.Step(s, null);
                Notify("宽带已连接", s.Up == Link.Fallback ? "Windows 宽带已接通。" : "主连接已恢复连接。");
                if (restoredForWarning) { restoredForWarning = false; HideToTray(false); }
            } else if (code == 0) {
                policy.Clear(Stage.Waiting, "Windows 已处理拨号请求，等待确认连接。");
            } else Failure(FailureHint(code));
        }
        void Poll() {
            if (ending || preview) return;
            try {
                if (dialing != null) { CheckResult(); return; }
                bool interrupted=reset; reset=false;
                if (policy.Paused) return;
                var before = policy.State;
                Observation s = Local.Read(config,policy.NeedsEvidence);
                bool inspect=s.Up==Link.None && policy.NeedsEvidence;
                Drop d=inspect?Local.LatestDrop(config):null;
                var power=inspect?PowerWindow.Read():new PowerWindow();
                if (d!=null && d.Profile!=Link.None && d.RecordId!=lastRecord) {
                    lastRecord=d.RecordId;
                    log.Info("Drop entry=" + d.Profile + " code=" + d.Reason + " recordId=" + d.RecordId);
                }
                bool ready=policy.StepWithPower(s,d,power,interrupted,!inspect || Local.Interactive());
                if (policy.State == Stage.Countdown && before != Stage.Countdown) {
                    if (wasHidden) { restoredForWarning = true; OpenPanel(false); }
                    Notify(config.CountdownSeconds + " 秒后自动重拨", "若想保持离线，请打开工具点击「取消并暂停」。");
                }
                if (ready && !ending && !reset && !PowerWindow.Read().Sleeping && Local.Interactive() &&
                    policy.Commit(Local.Read(config,true), Local.LatestDrop(config))) {
                    if (ending || reset) {
                        policy.Clear(Stage.Waiting,"会话或电源状态变化，本次已取消。");
                        return;
                    }
                    dialBegan = DateTime.UtcNow;
                    bool wifi=policy.AllowWifi;
                    dialing=Task.Run<int>(delegate { return SavedDial.Connect(config,s.Wire,d.RecordId,wifi,delegate { return ending || reset; }); });
                }
            } catch {
                if (dialing == null && policy.State != Stage.Failed)
                    Failure("无法核实本机状态或调用 Windows 拨号。已停止本次重拨。");
            } finally { UpdateView(); }
        }
        string StatusTitle() {
            switch (policy.State) {
                case Stage.Online: return policy.Previous == Link.Primary ? "主连接已连接" : "Windows 宽带已连接";
                case Stage.Paused: return "已暂停重拨";
                case Stage.Blocked: return "暂不重拨";
                case Stage.Countdown: return policy.Remaining + " 秒后自动重拨";
                case Stage.Dial: return "正在连接宽带";
                case Stage.Verify: return "正在确认断线";
                case Stage.Deferred: return "等待唤醒后重拨";
                case Stage.Failed: return "本次重拨已停止";
                default: return "等待宽带连接";
            }
        }
        public void UpdateView() {
            tick.Interval = policy.State == Stage.Countdown || policy.State == Stage.Dial ? 1000 :
                policy.State==Stage.Deferred ? 5000 : 2000;
            if (loggedState!=policy.State || loggedLink!=policy.Previous) {
                if (loggedState==Stage.Countdown && policy.State!=Stage.Dial) log.Info("Countdown cancelled");
                loggedState=policy.State; loggedLink=policy.Previous;
                log.Info("State=" + policy.State + " entry=" + loggedLink + " " + policy.LastTransitionReason);
            }
            string key = StatusTitle() + policy.Hint;
            if (key == visualKey) return;
            visualKey = key;
            pause.Enabled = pauseItem.Enabled = dialing == null && policy.State != Stage.Dial;
            history.Enabled = policy.State != Stage.Countdown && policy.State != Stage.Dial;
            preferCable.Enabled=pause.Enabled;
            pauseItem.Text=policy.Paused ? "恢复监测" : "暂停守护";
            pause.Text = policy.Paused ? "恢复监测" : policy.State == Stage.Countdown ? "取消并暂停" : "暂停重拨";
            pause.BackColor = policy.State == Stage.Countdown ? Color.FromArgb(172, 70, 15) : green;
            if (!preview) tray.Text = TitleText + " · " + StatusTitle();
            AccessibleName = TitleText + "，" + StatusTitle() + "，" + policy.Hint;
            Invalidate();
        }
        static void Write(Graphics g, string text, float size, bool strong, Color color, int x, int y, int width, int height) {
            using (var font = new Font("Microsoft YaHei UI", size, strong ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(color))
            using (var fmt = new StringFormat()) {
                fmt.Trimming = StringTrimming.EllipsisCharacter; fmt.FormatFlags = StringFormatFlags.LineLimit;
                g.DrawString(text, font, brush, new RectangleF(x, y, width, height), fmt);
            }
        }
        protected override void OnPaint(PaintEventArgs e) {
            base.OnPaint(e); var g = e.Graphics;
            g.ScaleTransform(zoom, zoom); g.SmoothingMode = SmoothingMode.AntiAlias;
            bool warn = policy.State == Stage.Countdown || policy.State == Stage.Failed;
            var accent = warn ? Color.FromArgb(165, 68, 12) : policy.State == Stage.Online ? green : Color.FromArgb(54, 87, 119);
            using (var pen = new Pen(accent, 2.4f)) {
                g.DrawEllipse(pen, 26, 24, 12, 12); g.DrawEllipse(pen, 37, 24, 12, 12);
            }
            Write(g, TitleText, 16, true, ink, 58, 18, 230, 29);
            using (var brush = new SolidBrush(warn ? Color.FromArgb(255, 245, 232) :
                    policy.State == Stage.Online ? Color.FromArgb(233, 247, 242) : Color.FromArgb(239, 245, 250)))
                g.FillRectangle(brush, 24, 61, 448, 149);
            using (var brush = new SolidBrush(accent)) g.FillEllipse(brush, 45, 94, 10, 10);
            Write(g, StatusTitle(), 23, true, accent, 64, 80, 393, 39);
            Write(g, policy.Hint, 14, false, ink, 42, 128, 410, 71);
            Write(g, config.MinimizeToTrayOnClose ? "关闭窗口将收至托盘继续守护；右键托盘图标可彻底退出。" :
                "关闭窗口即退出守护，不会断开现有网络。", 13, false, muted, 23, 331, 330, 48);
        }
    }

    static class Program {
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [STAThread] public static void Main(string[] args) {
            SetProcessDPIAware(); Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            GuardConfig config;
            try { config=GuardConfig.Load(args,AppDomain.CurrentDomain.BaseDirectory,Local.Book); }
            catch {
                MessageBox.Show("无法加载参数或配置文件。请检查路径和 UTF-8 编码。\r\n\r\n" +
                    GuardConfig.UsageText(),"PPPoEGuard",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                return;
            }
            if (config.ShowHelp) { MessageBox.Show(GuardConfig.UsageText(),"PPPoEGuard"); return; }
            bool owner;
            using (var single = new Mutex(true, @"Local\PPPoEGuard.SingleInstance.v2", out owner)) {
                if (!owner) { MessageBox.Show("工具已在运行，请点击任务栏右侧的托盘图标。","PPPoEGuard"); return; }
                try { Application.Run(new MainWindow(new Policy(config),false,config.StartInTray)); }
                finally { single.ReleaseMutex(); }
            }
        }
    }
}
