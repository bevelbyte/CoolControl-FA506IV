// Entry point. Single-instance mutex covers CLI too (old CLI bypassed the
// mutex and raced the GUI's ensure timer). Model guard runs first: refuse
// non-FA506IV machines before touching the EC.
using System.Windows;
using CoolControl.Cli;
using CoolControl.Core;
using CoolControl.UI;

namespace CoolControl;

public static class Program
{
    /// <summary>IPC: a second GUI launch signals this event so the living
    /// instance shows + activates its window. Global\ to mirror the mutex
    /// naming; both processes run elevated in the same session.</summary>
    public const string ShowEventName = "Global\\CoolControl.Show";

    [STAThread]
    public static int Main(string[] args)
    {
        bool cli = args.Length > 0 && args[0].StartsWith("--");
        // --probe-watch is read-only telemetry observation (no EC write, no
        // profile change), so it may run beside a running GUI instance. Every
        // other CLI route still goes through the single-instance mutex, which
        // exists to keep two EC writers apart.
        bool watchOnly = cli && args[0] == "--probe-watch";
        using var mtx = new Mutex(true, CliRunner.MutexName, out bool created);
        // Created immediately after the mutex so the second-launch race window
        // (mutex held, event not yet existing) is microseconds, not the whole
        // startup. Named-object lifetime is refcounted: disposing a duplicate
        // open here never kills the first instance's event.
        using var showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out _);
        if (!created && !watchOnly)
        {
            if (!cli)
            {
                // A GUI instance is alive (visible or tray-hidden). Signal it
                // to show + activate. The old behavior printed to a console a
                // WinExe does not have and exited — launching the app while
                // the window was hidden did nothing, which users read as
                // "the app does not open".
                try
                {
                    using var existing = EventWaitHandle.OpenExisting(ShowEventName);
                    existing.Set();
                    Log.W("second-launch: show signal sent to the running instance");
                    return 0;
                }
                catch (Exception ex)
                {
                    Log.W("second-launch: show signal failed: " + ex.Message);
                    return 1;
                }
            }
            Console.WriteLine("CoolControl already running.");
            return 1;
        }

        var check = ModelProfile.Verify();
        if (!check.Ok)
        {
            string msg = "CoolControl refuses to run: " + check.Detail;
            try { Console.WriteLine(msg); } catch { }
            Log.W(msg);
            if (!cli)
            {
                System.Windows.MessageBox.Show(msg, "CoolControl — wrong machine",
                    MessageBoxButton.OK, MessageBoxImage.Stop);
            }
            return 3;
        }

        var cfg = ConfigStore.Load();
        using var atk = new AtkAcpiBackend();
        using var tel = new TelemetrySource(atk, cfg);
        var engine = new PolicyEngine(atk, cfg);

        if (cli)
        {
            return CliRunner.Run(args, atk, cfg, tel);
        }

        atk.Open();
        PowerPlanService.CaptureOriginals(cfg);
        bool pluggedAtBoot = System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus
            == System.Windows.Forms.PowerLineStatus.Online;
        engine.Reassert(ReassertReason.Startup,
            engine.PolicyProfile(pluggedAtBoot, cfg.ProfileOnAC, cfg.ProfileOnBattery));
        engine.ApplyBattery();
        KeyboardLight.ApplyAll(atk, cfg);
        if (cfg.StopAsusServices)
        {
            AsusServices.StopAll();
        }
        tel.Open();

        // Retire legacy autostart routes once. "CoolRun" and
        // "PerformanceController" are the pre-rename Run values and the old
        // task name; they must be cleared or a stale entry relaunches the old
        // binary beside CoolControl. Deliberately keeps the legacy spellings.
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
            k?.DeleteValue("PerformanceController", false); // legacy
            k?.DeleteValue("CoolRun", false);                // legacy pre-rename
        }
        catch { }
        Autostart.RetireLegacyTask();
        Autostart.EnsureNoTimeLimit(Environment.ProcessPath ?? "");

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            try { Log.W("fatal: " + (e.ExceptionObject != null ? e.ExceptionObject.ToString() : "null")); } catch { }
        };
        var app = new App();
        var win = new MainWindow(atk, tel, engine, cfg);
        // Second-launch activation watcher. IsBackground: it can never delay
        // process exit; WaitOne throws ObjectDisposedException once Main's
        // using-disposal releases the event, which ends the loop.
        var showWatcher = new System.Threading.Thread(() =>
        {
            while (true)
            {
                bool signaled;
                try { signaled = showEvt.WaitOne(); }
                catch (ObjectDisposedException) { return; }
                if (!signaled) return;
                try { win.ShowFromSecondLaunch(); }
                catch (Exception ex) { try { Log.W("second-launch: activation failed: " + ex.Message); } catch { } }
            }
        })
        { IsBackground = true };
        showWatcher.Start();
        app.Run(win);
        return 0;
    }
}
