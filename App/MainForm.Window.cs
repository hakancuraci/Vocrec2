using System.Runtime.InteropServices;

namespace SesKayit;

public sealed partial class MainForm
{
    private readonly NotifyIcon trayIcon = new();
    private readonly ContextMenuStrip trayMenu = new() { ShowImageMargin = false, BackColor = StudioTheme.Field, ForeColor = StudioTheme.Ink };
    private readonly ToolStripMenuItem trayShow = new("Pencereyi aç");
    private readonly ToolStripMenuItem trayStop = new("Kaydı bitir");
    private readonly ToolStripMenuItem trayHistory = new("İşlem geçmişi / Arşiv");
    private readonly ToolStripMenuItem trayExit = new("Çıkış");
    private FormWindowState restoreState = FormWindowState.Normal;
    private FormWindowState previousWindowState = FormWindowState.Normal;
    private bool windowExperienceDisposed;
    internal bool TrayVisible => trayIcon.Visible;
    internal string TrayStatus => trayIcon.Text;

    private void InitializeWindowExperience()
    {
        trayIcon.Icon = Icon; trayIcon.ContextMenuStrip = trayMenu;
        trayMenu.Items.AddRange([trayShow, trayStop, trayHistory, new ToolStripSeparator(), trayExit]);
        trayShow.Click += (_, _) => RestoreMainWindow();
        trayIcon.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) RestoreMainWindow(); };
        trayHistory.Click += (_, _) => { RestoreMainWindow(); OpenProcessingHub(); };
        trayStop.Click += async (_, _) => await StopAsync();
        trayExit.Click += (_, _) => { RestoreMainWindow(); Close(); };
        Shown += (_, _) => { trayIcon.Visible = true; UpdateWindowStatus(); };
        historyTimer.Tick += (_, _) => UpdateWindowStatus();
        hints.SetToolTip(start, "Kaydı başlatır. Pencereyi küçültmek kaydı durdurmaz.");
        hints.SetToolTip(stop, "Ses dosyasını tamamlar; STT / LLM işi arka planda kuyruğa alınır.");
    }

    internal void RestoreMainWindow()
    {
        if (IsDisposed || Disposing) return;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = restoreState;
        EnsureWindowVisible();
        Activate(); BringToFront(); updateTextLayout?.Invoke();
    }

    private void UpdateWindowStatus()
    {
        if (IsDisposed || Disposing) return;
        var jobs = processingQueue.Snapshot();
        var active = jobs.FirstOrDefault(j => j.Status == Core.ProcessingStatus.Running);
        int waiting = jobs.Count(j => j.Status == Core.ProcessingStatus.Queued);
        string state = busy ? "İşlem tamamlanıyor" : session != null ? $"Kayıtta · {elapsed.Text}" : active != null
            ? $"{active.Phase} · {waiting} sırada" : waiting > 0 ? $"{waiting} iş sırada" : "Hazır";
        Text = $"Vocrec2 v{AppVersion.Number} · {state}";
        trayIcon.Text = ("Vocrec2 · " + state)[..Math.Min(63, ("Vocrec2 · " + state).Length)];
        trayStop.Enabled = session != null && !busy;
        trayHistory.Enabled = !closingRequested;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        bool restoring = previousWindowState == FormWindowState.Minimized && WindowState != FormWindowState.Minimized;
        previousWindowState = WindowState;
        if (WindowState != FormWindowState.Minimized)
        { restoreState = WindowState; if (restoring) EnsureWindowVisible(); updateTextLayout?.Invoke(); }
    }

    private void EnsureWindowVisible()
    {
        if (WindowState != FormWindowState.Normal) return;
        var titleBounds = new Rectangle(Left, Top, Width, Math.Min(40, Height));
        if (Screen.AllScreens.Any(screen => { var visible = Rectangle.Intersect(screen.WorkingArea, titleBounds); return visible.Width >= 80 && visible.Height >= 24; })) return;
        var work = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(work.Left + Math.Max(0, (work.Width - Width) / 2), work.Top + Math.Max(0, (work.Height - Height) / 2));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (OperatingSystem.IsWindowsVersionAtLeast(10)) { int dark = 1; DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); }
    }

    private void DisposeWindowExperience()
    {
        if (windowExperienceDisposed) return;
        windowExperienceDisposed = true;
        trayIcon.Visible = false; trayIcon.Dispose(); trayMenu.Dispose();
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
