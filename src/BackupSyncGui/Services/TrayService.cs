using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using WpfApplication = System.Windows.Application;

namespace BackupSyncGui.Services;

/// <summary>
/// Tray icon. A WinForms NotifyIcon needs a real WinForms message pump, so it lives on its own STA
/// thread with its own ApplicationContext; the WPF side only raises requests. Every event is raised on
/// that thread, so the subscribers marshal to the dispatcher themselves.
/// </summary>
internal sealed class TrayService : IDisposable
{
    private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
    private readonly Thread _thread;
    private NotifyIcon? _icon;
    private ContextMenuStrip? _menu;
    private System.Windows.Forms.Timer? _timer;
    private volatile bool _exitRequested;
    private volatile bool _balloonPending;
    private string _balloonTitle = string.Empty;
    private string _balloonText = string.Empty;
    private bool _disposed;

    public TrayService()
    {
        _thread = new Thread(RunTrayThread);
        _thread.IsBackground = true;
        _thread.Name = "BackupSyncTray";
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public event Action? ShowWindowRequested;

    public event Action? SyncAllRequested;

    public event Action? SettingsRequested;

    public event Action? ExitRequested;

    public void ShowBalloon(string title, string text)
    {
        _balloonTitle = title;
        _balloonText = text;
        _balloonPending = true;
    }

    private void RunTrayThread()
    {
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            _menu = new ContextMenuStrip();
            _menu.BackColor = Color.FromArgb(0x1E, 0x1E, 0x23);
            _menu.ForeColor = Color.FromArgb(0xE9, 0xE9, 0xEE);
            _menu.Renderer = new ToolStripProfessionalRenderer(new DarkColorTable());
            _menu.ShowImageMargin = false;

            _menu.Items.Add(BuildItem("Open BackupSync", delegate { ShowWindowRequested?.Invoke(); }));
            _menu.Items.Add(BuildItem("Sync every configuration", delegate { SyncAllRequested?.Invoke(); }));
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(BuildItem("Settings…", delegate { SettingsRequested?.Invoke(); }));
            _menu.Items.Add(BuildItem("Exit", delegate { ExitRequested?.Invoke(); }));

            _icon = new NotifyIcon();
            _icon.Icon = LoadIcon();
            _icon.Text = "BackupSync";
            _icon.ContextMenuStrip = _menu;
            _icon.Visible = true;
            _icon.DoubleClick += delegate { ShowWindowRequested?.Invoke(); };

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 100;
            _timer.Tick += OnTimerTick;
            _timer.Start();

            _ready.Set();
            Application.Run(new ApplicationContext());
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
            _ready.Set();
        }
    }

    private ToolStripMenuItem BuildItem(string text, EventHandler handler)
    {
        ToolStripMenuItem item = new ToolStripMenuItem(text);
        item.BackColor = Color.FromArgb(0x1E, 0x1E, 0x23);
        item.ForeColor = Color.FromArgb(0xE9, 0xE9, 0xEE);
        item.Click += handler;
        return item;
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (_balloonPending)
        {
            _balloonPending = false;
            try
            {
                _icon?.ShowBalloonTip(5000, _balloonTitle, _balloonText, ToolTipIcon.Info);
            }
            catch (Exception exception)
            {
                CrashLog.Write(exception);
            }
        }
        if (!_exitRequested)
        {
            return;
        }
        _timer?.Stop();
        try
        {
            if (_icon is not null)
            {
                _icon.Visible = false;
                _icon.Dispose();
                _icon = null;
            }
            _menu?.Dispose();
            _menu = null;
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
        }
        Application.ExitThread();
    }

    private static Icon LoadIcon()
    {
        try
        {
            System.Windows.Resources.StreamResourceInfo? resource =
                WpfApplication.GetResourceStream(new Uri("pack://application:,,,/Assets/App.ico", UriKind.Absolute));
            if (resource is not null && resource.Stream is not null)
            {
                using (Stream stream = resource.Stream)
                using (Icon original = new Icon(stream))
                {
                    // Icon has no copy constructor; this overload makes an independent copy that
                    // survives the stream being disposed.
                    return new Icon(original, original.Width, original.Height);
                }
            }
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
        }
        try
        {
            string? executable = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(executable))
            {
                Icon? associated = Icon.ExtractAssociatedIcon(executable);
                if (associated is not null)
                {
                    return associated;
                }
            }
        }
        catch (Exception exception)
        {
            CrashLog.Write(exception);
        }
        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _exitRequested = true;
        _thread.Join(3000);
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color MenuItemSelected
        {
            get { return Color.FromArgb(0x2F, 0x2F, 0x37); }
        }

        public override Color MenuItemBorder
        {
            get { return Color.FromArgb(0x4C, 0x8D, 0xFF); }
        }

        public override Color ToolStripDropDownBackground
        {
            get { return Color.FromArgb(0x1E, 0x1E, 0x23); }
        }

        public override Color ImageMarginGradientBegin
        {
            get { return Color.FromArgb(0x1E, 0x1E, 0x23); }
        }

        public override Color ImageMarginGradientMiddle
        {
            get { return Color.FromArgb(0x1E, 0x1E, 0x23); }
        }

        public override Color ImageMarginGradientEnd
        {
            get { return Color.FromArgb(0x1E, 0x1E, 0x23); }
        }

        public override Color MenuBorder
        {
            get { return Color.FromArgb(0x33, 0x33, 0x3C); }
        }

        public override Color SeparatorDark
        {
            get { return Color.FromArgb(0x33, 0x33, 0x3C); }
        }

        public override Color SeparatorLight
        {
            get { return Color.FromArgb(0x33, 0x33, 0x3C); }
        }
    }
}
