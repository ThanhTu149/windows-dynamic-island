using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Windows;
using Microsoft.Win32;
using WindowsDynamicIsland.Models;
using WindowsDynamicIsland.Services;
using Forms = System.Windows.Forms;

namespace WindowsDynamicIsland;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Global\\WindowsDynamicIsland_SingleInstance_v1";
    private const string StartupRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "WindowsDynamicIsland";
    private const string StartupTaskName = "WindowsDynamicIsland_FastStartup";

    private Mutex? _singleInstanceMutex;
    private AppSettings _settings = new();
    private MainWindow? _mainWindow;
    private SettingsWindow? _settingsWindow;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _toggleVisibleItem;
    private Forms.ToolStripMenuItem? _autoHideFsItem;
    private Forms.ToolStripMenuItem? _lockPosItem;
    private Forms.ToolStripMenuItem? _startupItem;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            System.Diagnostics.Debug.WriteLine($"[UnhandledUI] {args.Exception}");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            System.Diagnostics.Debug.WriteLine($"[UnhandledDomain] {args.ExceptionObject}");
        };

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        _settings = SettingsService.Load();
        _mainWindow = new MainWindow(_settings);
        _mainWindow.OpenSettingsRequested += OpenSettingsWindow;

        // Paint the Dynamic Island pill FIRST, then attach tray icon & startup check without blocking frame 1
        _mainWindow.Show();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(SetupTrayIcon));
    }

    private void SetupTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();

        var settingsItem = new Forms.ToolStripMenuItem("Cài đặt giao diện & tùy biến...");
        settingsItem.Click += (_, _) => OpenSettingsWindow();

        _toggleVisibleItem = new Forms.ToolStripMenuItem("Ẩn Dynamic Island");
        _toggleVisibleItem.Click += (_, _) => ToggleIslandVisibility();

        var switchSourceItem = new Forms.ToolStripMenuItem("Đổi nguồn nhạc tiếp theo");
        switchSourceItem.Click += (_, _) => _mainWindow?.CycleMediaSession();

        var resetPosItem = new Forms.ToolStripMenuItem("Đưa về chính giữa mép trên");
        resetPosItem.Click += (_, _) => _mainWindow?.ResetToTopCenter();

        _lockPosItem = new Forms.ToolStripMenuItem("Khóa vị trí")
        {
            CheckOnClick = true,
            Checked = _settings.LockPosition
        };
        _lockPosItem.CheckedChanged += (_, _) =>
        {
            _settings.LockPosition = _lockPosItem.Checked;
            _mainWindow?.ApplySettings(_settings);
        };

        _autoHideFsItem = new Forms.ToolStripMenuItem("Tự ẩn khi toàn màn hình (Game/Video)")
        {
            CheckOnClick = true,
            Checked = _settings.AutoHideOnFullscreen
        };
        _autoHideFsItem.CheckedChanged += (_, _) =>
        {
            _settings.AutoHideOnFullscreen = _autoHideFsItem.Checked;
            _mainWindow?.ApplySettings(_settings);
        };

        _startupItem = new Forms.ToolStripMenuItem("Khởi động cùng Windows")
        {
            CheckOnClick = true,
            Checked = IsStartupEnabled()
        };
        _startupItem.CheckedChanged += (_, _) => SetStartupEnabled(_startupItem.Checked);

        var exitItem = new Forms.ToolStripMenuItem("Thoát");
        exitItem.Click += (_, _) => CleanupAndExit();

        menu.Items.Add(settingsItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_toggleVisibleItem);
        menu.Items.Add(switchSourceItem);
        menu.Items.Add(resetPosItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_lockPosItem);
        menu.Items.Add(_autoHideFsItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = CreatePillTrayIcon(),
            Text = "Dynamic Island v4.0 — Apple Liquid Glass",
            Visible = true,
            ContextMenuStrip = menu
        };

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                ToggleIslandVisibility();
            }
        };
    }

    private void OpenSettingsWindow()
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(
            _settings,
            updated =>
            {
                _mainWindow?.ApplySettings(updated);
                SyncTrayChecks();
            },
            () => _mainWindow?.ResetToTopCenter(),
            IsStartupEnabled,
            enable =>
            {
                SetStartupEnabled(enable);
                if (_startupItem != null) _startupItem.Checked = enable;
            },
            () => _mainWindow?.ShowSampleNotification());

        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void SyncTrayChecks()
    {
        if (_lockPosItem != null) _lockPosItem.Checked = _settings.LockPosition;
        if (_autoHideFsItem != null) _autoHideFsItem.Checked = _settings.AutoHideOnFullscreen;
    }

    private void ToggleIslandVisibility()
    {
        if (_mainWindow == null) return;
        if (_mainWindow.IsManuallyHidden)
        {
            _mainWindow.SetManuallyHidden(false);
            if (_toggleVisibleItem != null) _toggleVisibleItem.Text = "Ẩn Dynamic Island";
        }
        else
        {
            _mainWindow.SetManuallyHidden(true);
            if (_toggleVisibleItem != null) _toggleVisibleItem.Text = "Hiện Dynamic Island";
        }
    }

    private static bool IsStartupEnabled()
    {
        if (IsFastStartupTaskPresent()) return true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKey, false);
            var val = key?.GetValue(StartupValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Registers a zero-delay Windows Task Scheduler Logon Task (bypasses Explorer's sequential
    /// 30s-per-app HKCU\Run boot queue!). Falls back cleanly to HKCU\Run if schtasks is unavailable.
    /// </summary>
    private static void SetStartupEnabled(bool enable)
    {
        try
        {
            // Always clean legacy Run key first so Windows never launches twice or stalls in Run queue
            using (var key = Registry.CurrentUser.OpenSubKey(StartupRunKey, true))
            {
                key?.DeleteValue(StartupValueName, false);
            }

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return;

                if (TryRegisterFastLogonTask(exePath)) return;

                // Fallback to HKCU\Run only if Task Scheduler creation failed
                using var key = Registry.CurrentUser.OpenSubKey(StartupRunKey, true);
                key?.SetValue(StartupValueName, $"\"{exePath}\"");
            }
            else
            {
                RunSchtasks($"/Delete /TN \"{StartupTaskName}\" /F");
            }
        }
        catch { }
    }

    private static bool IsFastStartupTaskPresent()
    {
        return RunSchtasks($"/Query /TN \"{StartupTaskName}\"") == 0;
    }

    private static bool TryRegisterFastLogonTask(string exePath)
    {
        try
        {
            string workDir = Path.GetDirectoryName(exePath) ?? "";
            string userId = $@"{Environment.UserDomainName}\{Environment.UserName}";
            string xmlPath = Path.Combine(Path.GetTempPath(), "wdi_startup_task.xml");
            string escExe = System.Security.SecurityElement.Escape(exePath) ?? exePath;
            string escDir = System.Security.SecurityElement.Escape(workDir) ?? workDir;
            string escUser = System.Security.SecurityElement.Escape(userId) ?? userId;

            string xml = $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Launches Windows Dynamic Island immediately on user logon with zero Explorer Run-key delay.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escUser}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{escUser}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>5</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{escExe}</Command>
      <WorkingDirectory>{escDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
            File.WriteAllText(xmlPath, xml, System.Text.Encoding.Unicode);
            int rc = RunSchtasks($"/Create /TN \"{StartupTaskName}\" /XML \"{xmlPath}\" /F");
            try { File.Delete(xmlPath); } catch { }
            return rc == 0;
        }
        catch
        {
            return false;
        }
    }

    private static int RunSchtasks(string arguments)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return -1;
            p.WaitForExit(4000);
            return p.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static Icon CreatePillTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var path = new GraphicsPath();
            int x = 2, y = 9, w = 28, r = 14;
            path.AddArc(x, y, r, r, 90, 180);
            path.AddArc(x + w - r, y, r, r, 270, 180);
            path.CloseFigure();

            using var fill = new SolidBrush(Color.FromArgb(255, 18, 18, 22));
            using var border = new Pen(Color.FromArgb(220, 96, 165, 250), 1.6f);
            g.FillPath(fill, path);
            g.DrawPath(border, path);

            using var barBrush = new SolidBrush(Color.FromArgb(255, 120, 215, 255));
            g.FillRectangle(barBrush, 11, 14, 2, 5);
            g.FillRectangle(barBrush, 15, 12, 2, 8);
            g.FillRectangle(barBrush, 19, 13, 2, 6);
        }
        IntPtr hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    private void CleanupAndExit()
    {
        _settingsWindow?.Close();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _mainWindow?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
