// ExplorerWatchdog - real-time recovery for explorer.exe "Unknown Hard Error" + shell loss.
//
// Strategy (no SFC/DISM - those are slow and not the real fix):
//   1. NATIVE LEVERS (one-time registry config, the real fix):
//        - ErrorMode = 2          -> Windows never shows the blocking "Unknown Hard Error" message box.
//        - AutoRestartShell = 1   -> Windows itself relaunches the shell when explorer dies.
//        - WER DontShowUI = 1     -> no crash UI.
//        - Winlogon Shell = explorer.exe (repair if corrupted).
//      With these set, a crashing explorer dies silently and the OS brings the shell back by itself.
//   2. REAL-TIME WATCHDOG (belt-and-suspenders, 250 ms tick):
//        - instantly close any "Unknown Hard Error" / "explorer.exe - System Warning" dialog.
//        - detect dead/hung shell (Shell_TrayWnd missing or not responding) -> restart explorer DE-ELEVATED.
//        - on crash-loop (>=3 in 60 s) -> clear IconCache/ThumbCache (common real cause, fast).
//
// Build: csc /target:winexe /platform:x64  (see build.ps1). Runs as background, no window.
// Modes: --run (default) | --install | --uninstall | --selftest | --selftest-explorer
//
// Honest limit: a hard-error dialog drawn on the Winlogon *secure* desktop needs a SYSTEM service
// (phase 2). The normal explorer.exe case (interactive session) is fully covered here.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace ExplorerWatchdog
{
    internal static class Program
    {
        const string TaskName = "ExplorerWatchdog";
        const string MutexName = @"Global\ExplorerWatchdog_Singleton_3F2A";

        static readonly string InstallDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ExplorerWatchdog");
        static readonly string LogPath = Path.Combine(InstallDir, "watchdog.log");
        static readonly string TargetExe = Path.Combine(InstallDir, "ExplorerWatchdog.exe");

        // ---- entry point ---------------------------------------------------

        [STAThread]
        static int Main(string[] args)
        {
            string mode = (args.Length > 0 ? args[0] : "--run").ToLowerInvariant();
            if (mode != "--run") TryAttachConsole();

            try
            {
                switch (mode)
                {
                    case "--install": return DoInstall();
                    case "--uninstall": return DoUninstall();
                    case "--selftest": return SelfTest(false);
                    case "--selftest-explorer": return SelfTest(true);
                    case "--restart-explorer": return RestartExplorerOnce();
                    case "--run":
                    default: return RunWatchdog();
                }
            }
            catch (Exception ex)
            {
                Log("FATAL Main: " + ex);
                return 99;
            }
        }

        // ---- watchdog loop -------------------------------------------------

        static int RunWatchdog()
        {
            bool createdNew;
            using (var mtx = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    Log("Another instance is already running. Exiting.");
                    return 0;
                }

                Log("=== ExplorerWatchdog started === elevated=" + IsElevated() + " pid=" + Process.GetCurrentProcess().Id);
                ApplyNativeConfig(true);

                int unhealthy = 0;
                long tick = 0;
                var crashTimes = new List<DateTime>();

                while (true)
                {
                    try
                    {
                        // 1. always kill the blocking dialog first (highest priority)
                        int closed = DismissHardErrorDialogs();
                        if (closed > 0) Log("Closed " + closed + " hard-error dialog(s).");

                        // 2. shell health
                        if (!IsShellHealthy())
                        {
                            unhealthy++;
                            if (unhealthy >= 2) // debounce ~500 ms to ignore transient restarts
                            {
                                bool loop = RegisterCrashAndCheckLoop(crashTimes);
                                Log("Shell unhealthy (confirmed). crashLoop=" + loop + ". Recovering...");
                                RecoverShell(loop);
                                unhealthy = 0;
                            }
                        }
                        else
                        {
                            unhealthy = 0;
                            if (tick % 120 == 0) ApplyNativeConfig(false); // re-assert config every ~30 s
                            if (tick % 1200 == 0 && tick > 0) Log("alive (shell healthy)");
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("loop error: " + ex.Message);
                    }

                    tick++;
                    Thread.Sleep(250);
                }
            }
        }

        // One-shot: ensure the Shell value is clean, then start explorer de-elevated. Useful
        // to bring the desktop back immediately without installing the background service.
        static int RestartExplorerOnce()
        {
            Log("Manual --restart-explorer requested. elevated=" + IsElevated());
            TryReg(() => EnsureShell(), "Shell");
            KillExplorer();
            Thread.Sleep(300);
            bool ok = StartExplorerDeElevated();
            Console.WriteLine("restart-explorer: " + (ok ? "explorer launched" : "FAILED to launch"));
            for (int i = 0; i < 24; i++)
            {
                if (IsShellHealthy()) { Console.WriteLine("shell healthy (taskbar up)."); Log("restart-explorer: shell healthy."); return 0; }
                Thread.Sleep(250);
            }
            Console.WriteLine("explorer launched but taskbar not detected within 6s (may be a non-interactive session).");
            return ok ? 0 : 1;
        }

        static bool RegisterCrashAndCheckLoop(List<DateTime> crashTimes)
        {
            var now = DateTime.UtcNow;
            crashTimes.Add(now);
            crashTimes.RemoveAll(t => (now - t).TotalSeconds > 60);
            return crashTimes.Count >= 3;
        }

        // ---- native config (the real fix) ----------------------------------

        static void ApplyNativeConfig(bool initial)
        {
            // ErrorMode=2 : suppress the hard-error message box system-wide (applies to processes started after).
            TryReg(() => EnsureDword(Registry.LocalMachine,
                @"SYSTEM\CurrentControlSet\Control\Windows", "ErrorMode", 2), "ErrorMode");

            // AutoRestartShell=1 : let Windows relaunch the shell itself.
            TryReg(() => EnsureDword(Registry.LocalMachine,
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "AutoRestartShell", 1), "AutoRestartShell");

            // Winlogon Shell must be explorer.exe.
            TryReg(() => EnsureShell(), "Shell");

            // No WER UI on crash.
            TryReg(() => EnsureDword(Registry.LocalMachine,
                @"SOFTWARE\Microsoft\Windows\Windows Error Reporting", "DontShowUI", 1), "DontShowUI");

            // Remove a hijacked per-user shell, if any.
            TryReg(() => StripBadHkcuShell(), "HKCU Shell");

            if (initial) Log("Native config applied (ErrorMode/AutoRestartShell/Shell/WER).");
        }

        static void TryReg(Func<bool> act, string what)
        {
            try { act(); }
            catch (UnauthorizedAccessException) { Log("Cannot write " + what + " (need admin)."); }
            catch (Exception ex) { Log("Reg " + what + " error: " + ex.Message); }
        }

        static bool EnsureDword(RegistryKey root, string sub, string name, int val)
        {
            using (var k = root.CreateSubKey(sub))
            {
                if (k == null) return false;
                object cur = k.GetValue(name);
                if (cur is int && (int)cur == val) return false;
                k.SetValue(name, val, RegistryValueKind.DWord);
                Log("set " + sub + "\\" + name + " = " + val + " (was " + (cur ?? "null") + ")");
                return true;
            }
        }

        static bool EnsureShell()
        {
            // A healthy machine has Winlogon Shell EXACTLY "explorer.exe". Anything else
            // (e.g. "explorer.exe, <malware>") is a hijack -> back it up and reset.
            using (var k = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"))
            {
                if (k == null) return false;
                string cur = k.GetValue("Shell") as string;
                string norm = (cur ?? "").Trim();
                if (string.Equals(norm, "explorer.exe", StringComparison.OrdinalIgnoreCase)) return false; // clean

                if (!string.IsNullOrEmpty(norm))
                {
                    try { k.SetValue("Shell_Backup_" + DateTime.Now.ToString("yyyyMMddHHmmss"), cur, RegistryValueKind.String); }
                    catch { }
                    Log("SECURITY: HKLM Winlogon Shell hijacked -> '" + cur + "'. Backed up and resetting to explorer.exe.");
                }
                k.SetValue("Shell", "explorer.exe", RegistryValueKind.String);
                Log("repaired HKLM Winlogon Shell = explorer.exe");
                return true;
            }
        }

        static bool StripBadHkcuShell()
        {
            // Per-user Shell should not exist at all. If present and not exactly explorer.exe -> hijack.
            using (var k = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", true))
            {
                if (k == null) return false;
                string cur = k.GetValue("Shell") as string;
                if (cur != null && !string.Equals(cur.Trim(), "explorer.exe", StringComparison.OrdinalIgnoreCase))
                {
                    try { k.SetValue("Shell_Backup_" + DateTime.Now.ToString("yyyyMMddHHmmss"), cur, RegistryValueKind.String); }
                    catch { }
                    k.DeleteValue("Shell", false);
                    Log("SECURITY: removed hijacked HKCU Winlogon Shell (was '" + cur + "', backed up).");
                    return true;
                }
                return false;
            }
        }

        // ---- shell health --------------------------------------------------

        static bool IsShellHealthy()
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return false; // taskbar gone -> shell dead
            IntPtr res;
            IntPtr ok = SendMessageTimeout(tray, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 1000, out res);
            return ok != IntPtr.Zero; // no reply -> shell hung
        }

        static IntPtr FindDesktopDefView()
        {
            IntPtr prog = FindWindow("Progman", null);
            IntPtr dv = FindWindowEx(prog, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero) return dv;
            foreach (var w in TopLevelWindows())
            {
                if (GetClassNameOf(w) == "WorkerW")
                {
                    dv = FindWindowEx(w, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (dv != IntPtr.Zero) return dv;
                }
            }
            return IntPtr.Zero;
        }

        // ---- dialog dismissal ----------------------------------------------

        static int DismissHardErrorDialogs()
        {
            int closed = 0;
            foreach (var h in TopLevelWindows())
            {
                if (!IsWindowVisible(h)) continue;
                if (!IsHardErrorDialog(h)) continue;

                Log("Hard-error dialog found: '" + GetWindowTextTop(h) + "' class=" + GetClassNameOf(h));

                // 1. press default OK
                PostMessage(h, WM_COMMAND, (IntPtr)IDOK, IntPtr.Zero);
                // 2. click first button
                foreach (var c in ChildWindows(h))
                {
                    if (GetClassNameOf(c) == "Button")
                    {
                        SendMessage(c, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                        break;
                    }
                }
                // 3. plain close
                PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                closed++;
            }
            return closed;
        }

        static bool IsHardErrorDialog(IntPtr h)
        {
            string title = (GetWindowTextTop(h) ?? "").ToLowerInvariant();
            if (title.Contains("unknown hard error")) return true;
            if (title.Contains("explorer.exe") && title.Contains("system warning")) return true;

            // standard dialogs only: inspect static text
            if (GetClassNameOf(h) == "#32770")
            {
                foreach (var c in ChildWindows(h))
                {
                    if (GetClassNameOf(c) == "Static")
                    {
                        string t = (GetTextCrossProc(c) ?? "").ToLowerInvariant();
                        if (t.Contains("unknown hard error")) return true;
                    }
                }
            }
            return false;
        }

        // ---- recovery ------------------------------------------------------

        static void RecoverShell(bool crashLoop)
        {
            DismissHardErrorDialogs();
            KillExplorer();
            Thread.Sleep(400);
            if (crashLoop)
            {
                Log("Crash-loop: clearing icon/thumbnail cache.");
                ClearIconCache();
            }
            StartExplorerDeElevated();

            for (int i = 0; i < 40; i++) // up to ~10 s
            {
                DismissHardErrorDialogs();
                if (IsShellHealthy()) { Log("Shell restored."); return; }
                if (i == 16) // half-way: try once more
                {
                    Log("Still down, retrying explorer.");
                    KillExplorer();
                    Thread.Sleep(300);
                    StartExplorerDeElevated();
                }
                Thread.Sleep(250);
            }
            Log("WARNING: shell still unhealthy after recovery window.");
        }

        static void KillExplorer()
        {
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                try { p.Kill(); } catch { }
                try { p.Dispose(); } catch { }
            }
        }

        static void ClearIconCache()
        {
            try
            {
                string la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                TryDelete(Path.Combine(la, "IconCache.db"));
                string dir = Path.Combine(la, @"Microsoft\Windows\Explorer");
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "iconcache_*.db")) TryDelete(f);
                    foreach (var f in Directory.GetFiles(dir, "thumbcache_*.db")) TryDelete(f);
                }
            }
            catch (Exception ex) { Log("ClearIconCache: " + ex.Message); }
        }

        static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

        // ---- start explorer de-elevated ------------------------------------

        static bool StartExplorerDeElevated()
        {
            string exe = Path.Combine(Environment.GetEnvironmentVariable("windir") ?? @"C:\Windows", "explorer.exe");

            if (IsElevated())
            {
                IntPtr tok;
                if (BuildLoweredToken(out tok))
                {
                    try
                    {
                        var si = new STARTUPINFO();
                        si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                        si.lpDesktop = @"winsta0\default";
                        PROCESS_INFORMATION pi;
                        if (CreateProcessWithTokenW(tok, 0, exe, null, 0, IntPtr.Zero, null, ref si, out pi))
                        {
                            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                            Log("explorer.exe started (de-elevated, medium IL).");
                            return true;
                        }
                        Log("CreateProcessWithTokenW failed err=" + Marshal.GetLastWin32Error());
                    }
                    finally { CloseHandle(tok); }
                }
                else Log("BuildLoweredToken failed err=" + Marshal.GetLastWin32Error());
            }

            try { Process.Start(exe); Log("explorer.exe started (fallback)."); return true; }
            catch (Exception ex) { Log("fallback start failed: " + ex.Message); return false; }
        }

        static bool BuildLoweredToken(out IntPtr dupToken)
        {
            dupToken = IntPtr.Zero;
            IntPtr hTok;
            if (!OpenProcessToken(GetCurrentProcess(),
                TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID,
                out hTok)) return false;
            try
            {
                IntPtr dup;
                if (!DuplicateTokenEx(hTok, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out dup))
                    return false;

                IntPtr pSid;
                if (!ConvertStringSidToSid("S-1-16-8192", out pSid)) { CloseHandle(dup); return false; } // medium IL
                try
                {
                    var tml = new TOKEN_MANDATORY_LABEL();
                    tml.Label.Sid = pSid;
                    tml.Label.Attributes = SE_GROUP_INTEGRITY;
                    int size = Marshal.SizeOf(typeof(TOKEN_MANDATORY_LABEL));
                    IntPtr p = Marshal.AllocHGlobal(size);
                    try
                    {
                        Marshal.StructureToPtr(tml, p, false);
                        uint total = (uint)size + GetLengthSid(pSid);
                        if (!SetTokenInformation(dup, TokenIntegrityLevel, p, total)) { CloseHandle(dup); return false; }
                        dupToken = dup;
                        return true;
                    }
                    finally { Marshal.FreeHGlobal(p); }
                }
                finally { LocalFree(pSid); }
            }
            finally { CloseHandle(hTok); }
        }

        // ---- install / uninstall (Task Scheduler) --------------------------

        static int DoInstall()
        {
            if (!IsElevated())
            {
                Console.WriteLine("Elevating for install...");
                return Relaunch("--install");
            }

            Directory.CreateDirectory(InstallDir);
            string cur = Process.GetCurrentProcess().MainModule.FileName;
            if (!string.Equals(cur, TargetExe, StringComparison.OrdinalIgnoreCase))
                File.Copy(cur, TargetExe, true);
            Console.WriteLine("Installed to " + TargetExe);

            string xml = BuildTaskXml(TargetExe);
            string xmlPath = Path.Combine(Path.GetTempPath(), "ExplorerWatchdog.xml");
            File.WriteAllText(xmlPath, xml, new UnicodeEncoding(false, true)); // UTF-16 LE + BOM

            RunCmd("schtasks", "/Create /TN \"" + TaskName + "\" /XML \"" + xmlPath + "\" /F");
            RunCmd("schtasks", "/Run /TN \"" + TaskName + "\"");
            TryDelete(xmlPath);

            ApplyNativeConfig(true);
            Console.WriteLine("Done. Watchdog installed, running, and set to auto-start at logon (elevated).");
            return 0;
        }

        static int DoUninstall()
        {
            if (!IsElevated()) { Console.WriteLine("Elevating for uninstall..."); return Relaunch("--uninstall"); }
            RunCmd("schtasks", "/End /TN \"" + TaskName + "\"");
            RunCmd("schtasks", "/Delete /TN \"" + TaskName + "\" /F");
            Console.WriteLine("Uninstalled scheduled task. (Registry native config left in place; logs kept in " + InstallDir + ")");
            return 0;
        }

        static string BuildTaskXml(string exe)
        {
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n");
            sb.Append("<Task version=\"1.4\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n");
            sb.Append("  <RegistrationInfo><Description>Auto-recover explorer.exe shell and Unknown Hard Error.</Description></RegistrationInfo>\n");
            sb.Append("  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + Xml(user) + "</UserId></LogonTrigger></Triggers>\n");
            sb.Append("  <Principals><Principal id=\"Author\"><UserId>" + Xml(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\n");
            sb.Append("  <Settings>\n");
            sb.Append("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\n");
            sb.Append("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\n");
            sb.Append("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\n");
            sb.Append("    <AllowHardTerminate>false</AllowHardTerminate>\n");
            sb.Append("    <StartWhenAvailable>true</StartWhenAvailable>\n");
            sb.Append("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\n");
            sb.Append("    <Hidden>true</Hidden>\n");
            sb.Append("    <RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure>\n");
            sb.Append("  </Settings>\n");
            sb.Append("  <Actions Context=\"Author\"><Exec><Command>" + Xml(exe) + "</Command><Arguments>--run</Arguments></Exec></Actions>\n");
            sb.Append("</Task>\n");
            return sb.ToString();
        }

        static string Xml(string s)
        {
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        static int Relaunch(string verbArgs)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Process.GetCurrentProcess().MainModule.FileName,
                    Arguments = verbArgs,
                    Verb = "runas",
                    UseShellExecute = true
                };
                Process.Start(psi);
                return 0;
            }
            catch (Exception ex) { Console.WriteLine("Elevation cancelled/failed: " + ex.Message); return 1; }
        }

        static void RunCmd(string file, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    string e = p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    if (!string.IsNullOrWhiteSpace(o)) Console.WriteLine(o.Trim());
                    if (!string.IsNullOrWhiteSpace(e)) Console.WriteLine(e.Trim());
                }
            }
            catch (Exception ex) { Console.WriteLine(file + " failed: " + ex.Message); }
        }

        // ---- self test -----------------------------------------------------

        static int SelfTest(bool destructive)
        {
            var rb = new StringBuilder();
            int pass = 0, fail = 0;
            Action<string, bool, string> check = (name, ok, detail) =>
            {
                if (ok) pass++; else fail++;
                string line = (ok ? "[PASS] " : "[FAIL] ") + name + (string.IsNullOrEmpty(detail) ? "" : "  -> " + detail);
                rb.AppendLine(line);
                Console.WriteLine(line);
                Log("SELFTEST " + line);
            };

            rb.AppendLine("ExplorerWatchdog self-test @ " + DateTime.Now + "  elevated=" + IsElevated());
            Console.WriteLine(rb.ToString().Trim());

            // T1 - shell currently healthy
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            IntPtr defv = FindDesktopDefView();
            check("shell health detection", IsShellHealthy(),
                "Shell_TrayWnd=0x" + tray.ToInt64().ToString("X") + " DefView=0x" + defv.ToInt64().ToString("X"));

            // T2 - registry levers readable + report current values
            try
            {
                int em = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Windows", "ErrorMode", -1);
                int ars = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "AutoRestartShell", -1);
                string sh;
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"))
                    sh = (k != null ? k.GetValue("Shell") as string : null) ?? "(null)";
                check("registry levers readable", true, "ErrorMode=" + em + " AutoRestartShell=" + ars + " Shell=" + sh);
            }
            catch (Exception ex) { check("registry levers readable", false, ex.Message); }

            // T3 - de-elevation token chain (build only, no launch)
            if (IsElevated())
            {
                IntPtr tok;
                bool ok = BuildLoweredToken(out tok);
                if (ok) CloseHandle(tok);
                check("de-elevation token build", ok, ok ? "medium-IL primary token created" : "err=" + Marshal.GetLastWin32Error());
            }
            else check("de-elevation token build", true, "skipped (not elevated; fallback Process.Start will be used)");

            // T5 - destructive: real explorer kill + recover
            if (destructive)
            {
                Log("SELFTEST destructive: killing explorer to verify real recovery.");
                Console.WriteLine("Destructive test: killing explorer.exe and recovering...");
                KillExplorer();
                Thread.Sleep(800);
                bool wasDown = !IsShellHealthy();
                RecoverShell(false);
                bool back = false;
                for (int i = 0; i < 40 && !back; i++) { back = IsShellHealthy(); if (!back) Thread.Sleep(250); }
                check("live explorer kill -> recover", back, "shellWasDown=" + wasDown + " recovered=" + back);
            }

            rb.AppendLine();
            rb.AppendLine("RESULT: " + pass + " passed, " + fail + " failed.");
            string final = rb.ToString();
            Console.WriteLine();
            Console.WriteLine("RESULT: " + pass + " passed, " + fail + " failed.");
            try { File.WriteAllText(Path.Combine(Directory.GetCurrentDirectory(), "selftest-report.txt"), final, Encoding.UTF8); } catch { }
            Log("SELFTEST done: " + pass + " passed, " + fail + " failed.");
            return fail == 0 ? 0 : 1;
        }

     
        // ---- logging -------------------------------------------------------

        static readonly object _logLock = new object();
        static void Log(string msg)
        {
            try
            {
                lock (_logLock)
                {
                    Directory.CreateDirectory(InstallDir);
                    if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1000000)
                    {
                        try { File.Copy(LogPath, LogPath + ".old", true); } catch { }
                        try { File.Delete(LogPath); } catch { }
                    }
                    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + msg + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { }
            try { Console.WriteLine(msg); } catch { }
        }

        // ---- helpers -------------------------------------------------------

        static bool IsElevated()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }

        static int ReadDword(RegistryKey root, string sub, string name, int def)
        {
            using (var k = root.OpenSubKey(sub))
            {
                if (k == null) return def;
                object o = k.GetValue(name);
                return (o is int) ? (int)o : def;
            }
        }

        static void TryAttachConsole()
        {
            try { if (!AttachConsole(ATTACH_PARENT_PROCESS)) { /* no parent console; ignore */ } } catch { }
        }

        static List<IntPtr> TopLevelWindows()
        {
            var list = new List<IntPtr>();
            EnumWindows((h, l) => { list.Add(h); return true; }, IntPtr.Zero);
            return list;
        }

        static List<IntPtr> ChildWindows(IntPtr parent)
        {
            var list = new List<IntPtr>();
            EnumChildWindows(parent, (h, l) => { list.Add(h); return true; }, IntPtr.Zero);
            return list;
        }

        static string GetClassNameOf(IntPtr h)
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        static string GetWindowTextTop(IntPtr h)
        {
            int len = GetWindowTextLength(h);
            var sb = new StringBuilder(len + 2);
            GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        static string GetTextCrossProc(IntPtr h)
        {
            int len = (int)SendMessage(h, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero);
            if (len <= 0) return GetWindowTextTop(h);
            var sb = new StringBuilder(len + 1);
            SendMessageSB(h, WM_GETTEXT, (IntPtr)(len + 1), sb);
            return sb.ToString();
        }

        // ---- native interop ------------------------------------------------

        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        const uint WM_NULL = 0x0000, WM_CLOSE = 0x0010, WM_COMMAND = 0x0111, WM_GETTEXT = 0x000D, WM_GETTEXTLENGTH = 0x000E, BM_CLICK = 0x00F5;
        const uint SMTO_ABORTIFHUNG = 0x0002;
        const int IDOK = 1;
        const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFF;

        const uint TOKEN_ASSIGN_PRIMARY = 0x1, TOKEN_DUPLICATE = 0x2, TOKEN_QUERY = 0x8, TOKEN_ADJUST_DEFAULT = 0x80, TOKEN_ADJUST_SESSIONID = 0x100;
        const uint MAXIMUM_ALLOWED = 0x02000000;
        const int SecurityImpersonation = 2, TokenPrimary = 1, TokenIntegrityLevel = 25;
        const uint SE_GROUP_INTEGRITY = 0x20;

        [StructLayout(LayoutKind.Sequential)]
        struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }
        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_MANDATORY_LABEL { public SID_AND_ATTRIBUTES Label; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr p);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr p);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string win);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string win);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")] static extern IntPtr SendMessageSB(IntPtr h, uint msg, IntPtr w, StringBuilder l);
        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr res);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

        [DllImport("kernel32.dll")] static extern bool AttachConsole(uint pid);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);

        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attr, int imp, int type, out IntPtr newToken);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(IntPtr token, int cls, IntPtr info, uint len);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool ConvertStringSidToSid(string sid, out IntPtr pSid);
        [DllImport("advapi32.dll")] static extern uint GetLengthSid(IntPtr pSid);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessWithTokenW(IntPtr token, uint logonFlags, string app, string cmd, uint flags, IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    }
}
