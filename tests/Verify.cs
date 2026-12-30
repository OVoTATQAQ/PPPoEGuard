using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Text;
using System.Windows.Forms;
using PPPoEGuard;

static class Verify {
    static int count;
    static readonly DateTime Epoch = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    static void Check(bool ok, string name) {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("OK {0} {1}", ++count, name);
    }

    [STAThread]
    static int Main() {
        string dir = Path.Combine(Path.GetTempPath(), "PPPoEGuard-" + Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(dir);
            try {
                Configuration(dir);
                Interfaces();
                Outages();
                Recovery();
                MissedResume();
                CableAndDelayedEvents();
                Logging(dir);
                Window();
            } finally {
                Directory.Delete(dir, true);
            }
            Console.WriteLine("ALL {0} CHECKS PASSED", count);
            return 0;
        } catch (Exception ex) {
            Console.Error.WriteLine("FAILED after {0} checks: {1}", count, ex);
            return 1;
        }
    }

    static void Configuration(string dir) {
        string ini = Path.Combine(dir, "pppoeguard.ini");
        string book = Path.Combine(dir, "rasphone.pbk");
        string[] empty = new string[0];
        var c = GuardConfig.Load(empty, dir, book);
        Check(c.PrimaryEntry == "" && c.FallbackEntry == "" && c.Adapter == "" &&
              c.ClientProcesses.Length == 0 && c.ConfigPath == ini, "Default paths and empty selection");
        Check(c.CountdownSeconds == 15 && c.CooldownSeconds == 120 && !c.AllowWifi &&
              c.RecoverOnUnlock && c.MinimizeToTrayOnClose && c.LogEnabled &&
              !c.StartInTray && !c.ShowHelp, "Default timers and flags");
        Check(!Local.ValidBook(book, "my-pppoe") && Local.ListValidPppoeEntries(book).Count == 0,
              "Missing phonebook is safe");
        const string invalid = "[VPN]\r\nType=2\r\nDEVICE=PPPoE\r\n[Incomplete]\r\nType=5\r\n";
        File.WriteAllText(book, invalid);
        Check(!Local.ValidBook(book, "VPN") && !Local.ValidBook(book, "Incomplete") &&
              GuardConfig.Load(empty, dir, book).FallbackEntry == "", "VPN and missing device rejected");
        const string valid = "[my-pppoe]\r\nType=5\r\nDEVICE=PPPoE\r\n";
        File.WriteAllText(book, invalid + valid, Encoding.Unicode);
        Check(Local.ValidBook(book, "MY-PPPOE") && GuardConfig.Load(empty, dir, book).FallbackEntry == "my-pppoe",
              "Auto-select sole valid PPPoE entry from Unicode phonebook");
        c = GuardConfig.Load(new[] { "--fallback", "invalid\nname" }, dir, book);
        Check(c.FallbackEntry == "", "Invalid explicit fallback does not trigger auto-selection");
        c = GuardConfig.Load(new[] { "--fallback", "Absent" }, dir, book);
        Check(c.FallbackEntry == "Absent" && !Local.ValidBook(book, c.FallbackEntry),
              "Unavailable explicit entry is never silently replaced");
        File.WriteAllText(book, valid + "[Second]\r\ntype = 5\r\ndevice = pppoe\r\n");
        Check(Local.ListValidPppoeEntries(book).Count == 2 &&
              GuardConfig.Load(empty, dir, book).FallbackEntry == "", "Ambiguous phonebook stays unselected");

        File.WriteAllText(ini, " [General] \n pRiMaRyEnTrY = 主连接 \n FallbackEntry = 备用 \n" +
            " #PrimaryEntry=ignored\n ;FallbackEntry=ignored\n Adapter = 有线 \n" +
            "ClientProcesses= Alpha.exe, BETA.EXE ,alpha, , Beta, .exe\n" +
            "CountdownSeconds=-1\nCooldownSeconds=9000\nAllowWifi=YES\nRecoverOnUnlock=off\n",
            new UTF8Encoding(false));
        c = GuardConfig.Load(empty, dir, book);
        Check(c.PrimaryEntry == "主连接" && c.FallbackEntry == "备用" && c.Adapter == "有线" &&
              c.AllowWifi && !c.RecoverOnUnlock, "UTF-8 INI sections, comments, spacing, flags and case");
        Check(String.Join(",", c.ClientProcesses) == "Alpha,BETA", "Process list trims, strips suffix and deduplicates");
        Check(c.CountdownSeconds == 3 && c.CooldownSeconds == 3600, "INI clamps low countdown and high cooldown");
        c = GuardConfig.Load(new[] { "--config", ini, "--primary", "CorpDial", "--fallback", "my-pppoe",
            "--adapter", "Intel", "--clients", " Dial.exe, dial, Tray.EXE ", "--countdown", "9",
            "--cooldown", "60", "--no-wifi", "--recover-on-unlock", "--close-exits", "--no-log",
            "--tray", "--help" }, dir, book);
        Check(c.PrimaryEntry == "CorpDial" && c.FallbackEntry == "my-pppoe" && c.Adapter == "Intel" &&
              String.Join(",", c.ClientProcesses) == "Dial,Tray" && c.CountdownSeconds == 9 &&
              c.CooldownSeconds == 60, "CLI values override INI");
        Check(!c.AllowWifi && c.RecoverOnUnlock && !c.MinimizeToTrayOnClose && !c.LogEnabled &&
              c.StartInTray && c.ShowHelp, "CLI switch overrides, tray and help");
        File.WriteAllText(ini, "AllowWifi=no\nRecoverOnUnlock=on\nCountdownSeconds=999\nCooldownSeconds=-1");
        c = GuardConfig.Load(new[] { "--with-wifi", "--no-recover-on-unlock" }, dir, book);
        Check(c.AllowWifi && !c.RecoverOnUnlock && c.CountdownSeconds == 120 && c.CooldownSeconds == 30,
              "Reverse CLI flags and opposite timer bounds");
        c = GuardConfig.Load(new[] { "--primary", "my-pppoe", "--fallback", "MY-PPPOE" }, dir, book);
        Link role = Local.Profile(c, "my-pppoe");
        Check(role == Link.Fallback && !Policy.Eligible(role, 631), "Shared entry is fallback for 631");
    }

    static NicInfo Nic(string name, NetworkInterfaceType type, bool gateway = false) {
        return new NicInfo { Id = name + "-id", Name = name, Description = name, Type = type, HasGateway = gateway };
    }

    static Observation Routes(GuardConfig c, params NicInfo[] nics) {
        var s = new Observation();
        Local.EvaluateInterfaces(nics, c, s);
        return s;
    }

    static void Interfaces() {
        var c = new GuardConfig { PrimaryEntry = "CorpDial", FallbackEntry = "my-pppoe" };
        var wire = Nic("Intel Ethernet", NetworkInterfaceType.Ethernet);
        var box = Nic("VirtualBox Host-Only Ethernet Adapter", NetworkInterfaceType.Ethernet);
        var s = Routes(c, box, wire);
        Check(s.SafeWire && s.Wire == wire.Id && Local.IsVirtualAdapter(box.Description, null) &&
              !Local.IsVirtualAdapter(wire.Description, wire.Name), "Ignore unrouted host-only NIC");
        foreach (string name in new[] { "Wintun Userspace Tunnel", "Clash", "WireGuard" }) {
            s = Routes(c, wire, Nic(name, NetworkInterfaceType.Ethernet, true));
            Check(Local.IsVirtualAdapter(null, name.ToLowerInvariant()) && s.Wire == wire.Id &&
                  s.OtherRoute && !s.SafeWire, "Block routed virtual NIC " + name);
        }
        var second = Nic("USB Ethernet", NetworkInterfaceType.GigabitEthernet);
        Check(Routes(c, wire, second).OtherRoute, "Ambiguous physical NICs block auto mode");
        c.Adapter = "intel";
        s = Routes(c, second, wire);
        Check(s.Wire == wire.Id && s.SafeWire, "Explicit adapter selects only target");
        second.HasGateway = true;
        s = Routes(c, second, wire);
        Check(s.Wire == wire.Id && s.OtherRoute && !s.SafeWire, "Explicit adapter respects other gateway");
        Check(Routes(c, wire, Nic("Wi-Fi", NetworkInterfaceType.Wireless80211)).Wifi, "Wi-Fi detected");
        Check(Routes(c, wire, Nic("WWAN", NetworkInterfaceType.Wwanpp)).OtherRoute, "WWAN blocks");
        Check(Routes(c, wire, Nic("Unknown", NetworkInterfaceType.Ppp)).OtherRoute, "Unknown PPP blocks");
        var primary = Nic(c.PrimaryEntry, NetworkInterfaceType.Ppp);
        Check(Routes(c, wire, primary).Up == Link.Primary, "Known PPP role detected");
        Check(Routes(c, wire, primary, Nic(c.FallbackEntry, NetworkInterfaceType.Ppp)).OtherRoute,
              "Two known PPP links block");
    }

    static Observation At(int seconds, Link up = Link.None) {
        return new Observation { Time = Epoch.AddSeconds(seconds), Wire = "wire", HasProfile = true, Up = up };
    }

    static Drop Event(Link link, int reason, int seconds = 1, long id = 10) {
        return new Drop { Profile = link, Reason = reason, At = Epoch.AddSeconds(seconds), RecordId = id };
    }

    static Policy Online(Link link, GuardConfig config = null) {
        var policy = new Policy(config ?? new GuardConfig { CountdownSeconds = 5, CooldownSeconds = 30 });
        if (policy.Step(At(0, link), null) || policy.State != Stage.Online || policy.Previous != link)
            throw new InvalidOperationException("Could not observe online " + link);
        return policy;
    }

    // Simulate every second, including the due instant. No call into Windows RAS.
    static int Finish(Policy p, Drop d, int start, string name) {
        int length = p.Config.CountdownSeconds;
        bool valid = p.State == Stage.Countdown && p.Remaining == length && p.PendingRecord == d.RecordId;
        for (int i = 1; i <= length; i++) {
            bool ready = p.Step(At(start + i), d);
            valid &= ready == (i == length) && p.State == Stage.Countdown && p.Remaining == length - i;
        }
        Check(valid, name + " full countdown");
        var final = At(start + length);
        Check(p.Commit(final, d) && p.State == Stage.Dial && !p.Commit(final, d) && !p.NeedsEvidence,
              name + " commits exactly once");
        return start + length;
    }

    static void Outages() {
        var d = Event(Link.Primary, 631);
        var p = new Policy(new GuardConfig());
        Check(!p.Step(At(1), d) && p.State == Stage.Waiting && p.Previous == Link.None &&
              !p.Commit(At(20), d), "No first dial from historical event");
        p = Online(Link.Primary);
        var s = At(1);
        s.Client = true;
        Check(!p.Step(s, d) && p.State == Stage.Verify && p.PendingRecord == 0, "631 waits for client exit");
        Check(!p.Step(At(3), d) && p.State == Stage.Countdown, "631 starts timer after client exit");
        int dial = Finish(p, d, 3, "Primary 631");
        p.Step(At(dial + 1, Link.Fallback), null);
        var again = Event(Link.Fallback, 829, dial + 2, 11);
        Check(!p.Step(At(dial + 2), again) && p.State == Stage.Waiting && !p.NeedsEvidence,
              "Cooldown cancels rapid second outage");
        Check(!p.Step(At(dial + 31), again) && p.State == Stage.Waiting, "Cooldown expiry alone cannot rearm");
        p.Step(At(dial + 32, Link.Primary), null);
        Check(!p.Step(At(dial + 33), Event(Link.Primary, 829, dial + 33, 12)) &&
              p.State == Stage.Countdown, "Fresh online observation rearms after cooldown");

        foreach (Link role in new[] { Link.Primary, Link.Fallback }) {
            foreach (int code in new[] { 829, 629, 830, 831, 834, 631 }) {
                if (role == Link.Primary && code == 631) continue;
                p = Online(role);
                bool eligible = code == 829 || code == 629;
                Check(!p.Step(At(1), Event(role, code)) &&
                      p.State == (eligible ? Stage.Countdown : Stage.Waiting) && p.NeedsEvidence == eligible,
                      role + " " + code + (eligible ? " eligible" : " skipped"));
            }
        }
        s = At(1);
        s.Wifi = true;
        p = Online(Link.Primary);
        Check(!p.Step(s, d) && p.State == Stage.Blocked, "Wi-Fi blocks by default");
        p = Online(Link.Primary, new GuardConfig { AllowWifi = true });
        Check(!p.Step(s, d) && p.State == Stage.Countdown, "Wi-Fi opt-in permits recovery");
        s = At(1);
        s.OtherRoute = true;
        p = Online(Link.Primary);
        Check(!p.Step(s, d) && p.State == Stage.Blocked, "Another route blocks immediately");
        s = At(1);
        s.HasProfile = false;
        p = Online(Link.Primary);
        Check(!p.Step(s, d) && p.State == Stage.Blocked, "Missing fallback profile blocks immediately");
        p = Online(Link.Primary);
        p.Step(At(1), d);
        Check(!p.Step(At(2), Event(Link.Primary, 631, 2, 11)) && p.State == Stage.Waiting &&
              p.PendingRecord == 0 && !p.Commit(At(6), d), "Changed record cancels countdown");
        p = Online(Link.Primary);
        p.Step(At(1), d);
        p.Toggle();
        Check(p.Paused && p.State == Stage.Paused && p.Remaining == 0 && p.PendingRecord == 0 &&
              !p.Step(At(6), d) && !p.Commit(At(6), d), "Pause cancels countdown");
        p.Toggle();
        Check(!p.Paused && !p.Step(At(7), d) && p.State == Stage.Waiting && !p.NeedsEvidence,
              "Resume requires new online observation");
        p = Online(Link.Primary);
        p.Step(At(1), d);
        s = At(6);
        s.OtherRoute = true;
        Check(!p.Commit(s, d) && p.State == Stage.Blocked, "Final commit rechecks route");
    }

    static void Standby(Link role, int code, int eventTime) {
        var p = Online(role);
        var d = Event(role, code, eventTime);
        var w = new PowerWindow { Enter = Epoch.AddSeconds(2) };
        string name = role + " " + code + " standby";
        Check(w.Sleeping && !p.StepWithPower(At(eventTime + 2), d, w, false, true) &&
              p.State == Stage.Deferred && !p.Commit(At(eventTime + 2), d), name + " defers");
        Check(!p.StepWithPower(At(7200), d, w, false, false) && p.State == Stage.Deferred &&
              !p.Commit(At(7200), d), name + " survives two hours asleep");
        w.Leave = Epoch.AddSeconds(7201);
        Check(!p.StepWithPower(At(7202), d, w, true, false) &&
              !p.StepWithPower(At(7204), d, w, false, false) && p.State == Stage.Deferred &&
              !p.Commit(At(7204), d), name + " stays deferred while locked");
        var unplugged = At(7205);
        unplugged.Wire = null;
        Check(!p.StepWithPower(unplugged, d, w, false, true) && p.State == Stage.Deferred,
              name + " waits for NIC");
        Check(!p.StepWithPower(At(7207), d, w, false, true) && p.State == Stage.Countdown,
              name + " ready after wake and unlock");
        Finish(p, d, 7207, name);
    }

    static void Recovery() {
        Standby(Link.Primary, 631, 90);
        Standby(Link.Primary, 829, 1);
        Standby(Link.Fallback, 829, 90);
        var p = Online(Link.Primary);
        var d = Event(Link.Primary, 631);
        var awake = new PowerWindow();
        Check(!p.StepWithPower(At(1), d, awake, false, false) && p.State == Stage.Deferred &&
              !p.Commit(At(20), d), "Lock alone defers primary 631");
        Check(!p.StepWithPower(At(600), d, awake, false, true) && p.State == Stage.Countdown,
              "Unlock starts fresh countdown");
        Finish(p, d, 600, "Unlock");
        p = Online(Link.Primary);
        p.StepWithPower(At(1), d, awake, false, false);
        Check(p.State == Stage.Deferred && !p.StepWithPower(At(43202), d, awake, false, true) &&
              p.State == Stage.Waiting && !p.NeedsEvidence, "Deferred event older than 12 hours expires");
        p = Online(Link.Primary, new GuardConfig { RecoverOnUnlock = false });
        Check(!p.StepWithPower(At(1), d, awake, false, false) && p.State == Stage.Waiting,
              "Recovery opt-out skips locked outage");
        var sleep = new PowerWindow { Enter = Epoch.AddSeconds(1) };
        foreach (var window in new[] { awake, sleep }) {
            p = Online(Link.Fallback);
            Check(!p.StepWithPower(At(2), Event(Link.Fallback, 631), window, false, false) &&
                  p.State == Stage.Waiting && !p.NeedsEvidence,
                  "Fallback 631 never defers during " + (window.Sleeping ? "standby" : "lock"));
        }
        p = Online(Link.Primary);
        p.StepWithPower(At(2), d, sleep, false, false);
        Check(p.State == Stage.Deferred && !p.StepWithPower(At(3), Event(Link.Primary, 829, 3, 11),
              sleep, false, false) && p.State == Stage.Waiting && !p.NeedsEvidence,
              "Newer record invalidates deferred event");
        p = Online(Link.Primary);
        sleep.Leave = Epoch.AddSeconds(7200);
        d = Event(Link.Primary, 829, 120);
        Check(!p.StepWithPower(At(7201), d, sleep, true, true) && p.State == Stage.Deferred &&
              !p.StepWithPower(At(7203), d, sleep, false, true) && p.State == Stage.Countdown,
              "First observation after sleep with resume notification");
    }

    static void MissedResume() {
        var sleep = new PowerWindow { Enter = Epoch.AddSeconds(3), Leave = Epoch.AddSeconds(7200) };
        var d = Event(Link.Primary, 631, 120);
        var p = Online(Link.Primary);
        Check(!p.StepWithPower(At(7201), d, sleep, false, true) && p.State == Stage.Countdown &&
              p.Remaining == p.Config.CountdownSeconds, "Sleep evidence substitutes for missing resume notification");
        // Finish uses Step and Commit without replaying the completed sleep window.
        Finish(p, d, 7201, "Missed resume");

        var brief = new PowerWindow { Enter = Epoch.AddSeconds(1), Leave = Epoch.AddSeconds(8) };
        p = Online(Link.Primary, new GuardConfig { RecoverOnUnlock = false });
        Check(!p.StepWithPower(At(9), Event(Link.Primary, 829, 3), brief, false, true) &&
              p.State == Stage.Waiting && !p.NeedsEvidence && p.PendingRecord == 0,
              "Short sleep respects recovery opt-out without notification");

        p = Online(Link.Fallback);
        var beforeSleep = Event(Link.Fallback, 829);
        Check(!p.Step(At(1), beforeSleep) && !p.Step(At(2), beforeSleep) &&
              p.State == Stage.Countdown && p.Remaining == p.Config.CountdownSeconds - 1,
              "Countdown partially elapsed before sleep");
        Check(!p.StepWithPower(At(7201), beforeSleep, sleep, false, true) && p.State == Stage.Countdown &&
              p.Remaining == p.Config.CountdownSeconds, "Missed resume restarts interrupted countdown");
        Finish(p, beforeSleep, 7201, "Interrupted countdown");

        p = Online(Link.Primary);
        Check(!p.StepWithPower(At(7201), d, sleep, false, true) && p.State == Stage.Countdown &&
              !p.StepWithPower(At(7214), d, sleep, false, true) && p.State == Stage.Waiting &&
              p.Hint.Contains("监测间隔过长") && !p.Commit(At(7214), d),
              "Same sleep window cannot excuse a later polling gap");
    }

    static void CableAndDelayedEvents() {
        var d = Event(Link.Primary, 829);
        var unplugged = At(1);
        unplugged.Wire = null;
        foreach (Drop evidence in new Drop[] { null, d }) {
            var policy = Online(Link.Primary);
            string label = evidence == null ? "without event" : "with 829";
            Check(!policy.Step(unplugged, evidence) && policy.State == Stage.Blocked &&
                  policy.Previous == Link.None, "Awake cable removal blocks " + label);
            Check(!policy.Step(At(3601), d) && policy.State == Stage.Waiting &&
                  !policy.Commit(At(3606), d), "Replug after an hour cannot dial " + label);
        }

        var p = Online(Link.Primary);
        var w = new PowerWindow { Enter = Epoch.AddSeconds(2) };
        Check(!p.StepWithPower(At(3), d, w, false, true) && p.State == Stage.Deferred,
              "Standby establishes recovery before NIC loss");
        w.Leave = Epoch.AddSeconds(60);
        unplugged.Time = Epoch.AddSeconds(61);
        Check(!p.StepWithPower(unplugged, d, w, false, true) && p.State == Stage.Deferred &&
              !p.StepWithPower(At(65), d, w, false, true) && p.State == Stage.Countdown &&
              p.Remaining == p.Config.CountdownSeconds, "Unlock waits for the original NIC to return");

        w.Leave = Epoch.AddSeconds(4);
        p = Online(Link.Primary, new GuardConfig { RecoverOnUnlock = false });
        Check(!p.StepWithPower(At(5), null, w, false, true) && p.State == Stage.Waiting &&
              !p.NeedsEvidence, "Opt-out stops before delayed event arrives");
        Check(!p.StepWithPower(At(7), d, w, false, true) && p.State == Stage.Waiting &&
              !p.Commit(At(22), d), "Delayed event cannot bypass opt-out");

        foreach (int wake in new[] { 4, 7200 }) {
            w.Leave = Epoch.AddSeconds(wake);
            p = Online(Link.Primary);
            string label = wake == 4 ? "Short sleep" : "Long sleep";
            Check(!p.StepWithPower(At(wake + 1), null, w, false, true) && p.State == Stage.Verify &&
                  p.PendingRecord == 0, label + " waits for delayed event");
            Check(!p.StepWithPower(At(wake + 3), d, w, false, true) && p.State == Stage.Countdown,
                  label + " accepts delayed 829");
            Finish(p, d, wake + 3, label + " delayed event");
        }
    }

    static void Logging(string dir) {
        var disabled = new GuardLog(dir, false);
        disabled.Info("Ignored");
        Check(!File.Exists(disabled.FilePath), "Disabled logging creates no file");
        var log = new GuardLog(dir);
        log.Info("Started");
        log.Write("WARN", "Test");
        var lines = File.ReadAllLines(log.FilePath);
        Check(lines.Length == 2 && lines[0].EndsWith("[INFO] Started") && lines[1].EndsWith("[WARN] Test"),
              "Enabled logging appends separate lines");
        string backup = log.FilePath + ".1";
        File.WriteAllText(backup, "old");
        string full = new string('x', 256 * 1024);
        File.WriteAllText(log.FilePath, full, new UTF8Encoding(false));
        log.Info("Rotated");
        Check(File.ReadAllText(backup) == full && File.ReadAllLines(log.FilePath).Length == 1 &&
              File.ReadAllText(log.FilePath).Contains("[INFO] Rotated"), "Rotate at 256 KiB and replace old backup");
    }

    static void Window() {
        const CloseReason user = CloseReason.UserClosing;
        Check(MainWindow.ShouldHideOnClose(false, false, true, user), "User close hides to tray");
        Check(!MainWindow.ShouldHideOnClose(false, true, true, user), "Explicit exit closes");
        Check(!MainWindow.ShouldHideOnClose(false, false, false, user), "Close-exits setting closes");
        Check(!MainWindow.ShouldHideOnClose(false, false, true, CloseReason.WindowsShutDown), "Shutdown closes");
        Check(!MainWindow.ShouldHideOnClose(true, false, true, user), "Preview closes");
        string hint = MainWindow.FailureHint(703);
        Check(hint.Contains("交互") && !hint.Contains("认证") && MainWindow.FailureHint(691).Contains("认证"),
              "703 requires interaction, distinct from authentication failure");
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var window = new MainWindow(new Policy(new GuardConfig()), true, false);
        using (window) {
            if (window.Visible || window.Controls.Count == 0) throw new InvalidOperationException("Invalid preview");
            // Read the real flags without creating a live tray icon or starting network polling.
            const System.Reflection.BindingFlags fields =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var exit = typeof(MainWindow).GetField("explicitExit", fields);
            var ending = typeof(MainWindow).GetField("ending", fields);
            window.HandleEndSession(true);
            Check((bool)ending.GetValue(window) && (bool)exit.GetValue(window),
                  "Session end marks window for exit");
            window.HandleEndSession(false);
            Check(!(bool)ending.GetValue(window) &&
                  MainWindow.ShouldHideOnClose(false, (bool)exit.GetValue(window), true, user),
                  "Cancelled shutdown restores monitoring and close-to-tray flags");
        }
        Check(window.IsDisposed, "STA preview builds and disposes without showing");
    }
}
