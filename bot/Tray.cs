#if WINDOWS
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

// The icon next to the clock (system tray). It lives inside the bot: when the bot stops, the icon is gone too.
// Green = searching, yellow = paused. Hover for the status, right-click for Open #marktplaats, Open log and Stop bot.
public sealed class Tray
{
    private readonly Watcher watcher;
    private readonly Settings settings;
    private NotifyIcon icon;
    private ToolStripMenuItem statusItem;
    private Icon greenIcon;
    private Icon yellowIcon;
    private SynchronizationContext ui;

    private Tray(Watcher watcher, Settings settings)
    {
        this.watcher = watcher;
        this.settings = settings;
    }

    // Starts the icon on its own thread (Windows needs a message loop for it).
    public static Tray Start(Watcher watcher, Settings settings)
    {
        Tray tray = new Tray(watcher, settings);
        Thread thread = new Thread(tray.Run) { IsBackground = true, Name = "Tray icon" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tray;
    }

    private void Run()
    {
        try
        {
            Application.EnableVisualStyles();
            ui = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(ui);

            greenIcon = MakeDot(Color.FromArgb(34, 197, 94));
            yellowIcon = MakeDot(Color.FromArgb(234, 179, 8));

            statusItem = new ToolStripMenuItem("Starting...") { Enabled = false };
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open #marktplaats", null, (s, e) => OpenChannel());
            menu.Items.Add("Open log", null, (s, e) => OpenLog());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Stop bot", null, (s, e) => RequestStop());

            icon = new NotifyIcon { Icon = greenIcon, Text = "Marktplaats Bot: starting", ContextMenuStrip = menu, Visible = true };
            icon.DoubleClick += (s, e) => OpenChannel();

            System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 10000 };
            timer.Tick += (s, e) => Refresh();
            timer.Start();
            Refresh();

            Application.Run();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Tray icon not available: {ex.Message}");
        }
    }

    private void Refresh()
    {
        string state = settings.Paused ? "paused" : "running";
        string checkedAt = watcher.LastRoundAt == DateTime.MinValue ? "first check running" : $"checked {watcher.LastRoundAt:HH:mm}";
        int today = watcher.Deals.Recent(24).Count(r => r.Time.Date == DateTime.Today);
        string text = $"Marktplaats Bot: {state} · {checkedAt} · {today} find{(today == 1 ? "" : "s")} today";

        icon.Icon = settings.Paused ? yellowIcon : greenIcon;
        icon.Text = text.Length > 127 ? text.Substring(0, 127) : text;
        statusItem.Text = (settings.Paused ? "🟡 " : "🟢 ") + text.Replace("Marktplaats Bot: ", "");
    }

    // A filled dot drawn in code, so no icon file is needed.
    private static Icon MakeDot(Color color)
    {
        using Bitmap bitmap = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using SolidBrush fill = new SolidBrush(color);
            g.FillEllipse(fill, 3, 3, 26, 26);
            using Pen ring = new Pen(Color.FromArgb(40, 40, 40), 2);
            g.DrawEllipse(ring, 3, 3, 26, 26);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }

    private void OpenChannel()
    {
        // The Discord app if it's installed, otherwise the browser.
        string path = $"/channels/{settings.GuildId}/{settings.ChannelId}";
        try { Process.Start(new ProcessStartInfo("discord://-" + path) { UseShellExecute = true }); }
        catch { Process.Start(new ProcessStartInfo("https://discord.com" + path) { UseShellExecute = true }); }
    }

    private static void OpenLog()
    {
        string log = Path.Combine(Environment.CurrentDirectory, "logs", "bot.log");
        string target = File.Exists(log) ? log : Environment.CurrentDirectory;
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    // Same as the "Stop Marktplaats Bot" shortcut: the bot saves, shows "off" in Discord and closes completely.
    // stopped.flag tells the auto-restart (watchdog.ps1) you stopped it on purpose, so it stays off until you press Start.
    private static void RequestStop()
    {
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "stopped.flag"), "");
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "stop.request"), "");
    }

    // Removes the icon right away (otherwise Windows shows a dead icon until you hover over it).
    public void Close()
    {
        try
        {
            ui?.Send(_ =>
            {
                if (icon != null)
                {
                    icon.Visible = false;
                    icon.Dispose();
                }

                Application.ExitThread();
            }, null);
        }
        catch { }
    }
}
#else
// On the Linux server there is no tray icon.
public sealed class Tray
{
    public static Tray Start(Watcher watcher, Settings settings) => new Tray();
    public void Close() { }
}
#endif
