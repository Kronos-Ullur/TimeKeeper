using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Kronos.Core.Abstractions;
using Forms = System.Windows.Forms;

namespace Kronos.App.Shell;

/// <summary>Icône de la zone de notification + notifications (bulles affichées en toasts sous Windows 10/11).</summary>
public sealed class TrayIcon : INotifier, IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _stopItem;
    private readonly IntPtr _hIcon;
    private NotificationTarget _lastTarget;

    public event Action<NotificationTarget>? OpenRequested;
    public event Action? StopTimerRequested;
    public event Action? SyncRequested;
    public event Action? ExitRequested;

    public TrayIcon()
    {
        using var bitmap = DrawLogo(32);
        _hIcon = bitmap.GetHicon();
        AppIcon = Icon.FromHandle(_hIcon);
        WindowIcon = Imaging.CreateBitmapSourceFromHIcon(_hIcon, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

        _stopItem = new Forms.ToolStripMenuItem("Arrêter le chronomètre", null, (_, _) => StopTimerRequested?.Invoke()) { Enabled = false };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(new Forms.ToolStripMenuItem("Ouvrir Kronos", null, (_, _) => OpenRequested?.Invoke(NotificationTarget.Today)) { Font = new Font(menu.Font, System.Drawing.FontStyle.Bold) });
        menu.Items.Add(_stopItem);
        menu.Items.Add("Réunions à imputer", null, (_, _) => OpenRequested?.Invoke(NotificationTarget.Meetings));
        menu.Items.Add("Sessions IA à imputer", null, (_, _) => OpenRequested?.Invoke(NotificationTarget.AiSessions));
        menu.Items.Add("Synchroniser maintenant", null, (_, _) => SyncRequested?.Invoke());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quitter", null, (_, _) => ExitRequested?.Invoke());

        _icon = new Forms.NotifyIcon
        {
            Icon = AppIcon,
            Text = "Kronos",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke(NotificationTarget.Today);
        _icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke(_lastTarget);
    }

    public Icon AppIcon { get; }
    public BitmapSource WindowIcon { get; }

    public void Notify(string title, string message, NotificationTarget target = NotificationTarget.Today)
    {
        _lastTarget = target;
        _icon.ShowBalloonTip(10_000, title, message, Forms.ToolTipIcon.Info);
    }

    public void SetTimerState(string? runningLabel)
    {
        _stopItem.Enabled = runningLabel is not null;
        var text = runningLabel is null ? "Kronos — aucun chronomètre" : $"Kronos — {runningLabel}";
        _icon.Text = text.Length > 63 ? text[..62] + "…" : text;
    }

    private static Bitmap DrawLogo(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var bg = new SolidBrush(Color.FromArgb(0x4F, 0x46, 0xE5));
        g.FillEllipse(bg, 0, 0, size - 1, size - 1);
        using var font = new Font("Segoe UI", size * 0.5f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("K", font, Brushes.White, new RectangleF(0, 1, size, size), format);
        return bmp;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        AppIcon.Dispose();
        DestroyIcon(_hIcon);
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
