namespace NullZip.App.Services;

/// <summary>
/// Wraps the Windows Forms NotifyIcon (part of the .NET desktop runtime) so the rest of the
/// app never has to reference Windows Forms. The tray icon stays visible for the whole run.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _icon;
    private readonly System.Drawing.Icon _ownedIcon;
    private bool _disposed;

    public TrayIconService()
    {
        _ownedIcon = LoadIcon();
        _icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _ownedIcon,
            Text = "NullZip",
            Visible = true
        };
        _icon.MouseClick += OnMouseClick;
        _icon.MouseUp += OnMouseUp;
        _icon.MouseDoubleClick += OnMouseDoubleClick;
        _icon.BalloonTipClicked += OnBalloonTipClicked;
    }

    /// <summary>Raised when the user asks to bring the main window back (click, double-click, balloon).</summary>
    public event Action? OpenRequested;

    /// <summary>Raised on right-click; the window opens its styled WPF context menu at the cursor.</summary>
    public event Action? ContextMenuRequested;

    public void UpdateStatus(bool hasActiveJob, bool paused, string title, double percent)
    {
        if (_disposed)
        {
            return;
        }

        string text;
        if (hasActiveJob)
        {
            var state = paused ? "Paused" : $"{Math.Clamp(percent, 0, 100):0}%";
            text = $"NullZip - {title} - {state}";
        }
        else
        {
            text = "NullZip - ready";
        }

        _icon.Text = text.Length <= 63 ? text : text[..62] + "\u2026";
    }

    public void ShowNotification(string title, string message)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var safeTitle = title.Length <= 60 ? title : title[..59] + "\u2026";
            var safeMessage = message.Length <= 250 ? message : message[..249] + "\u2026";
            _icon.ShowBalloonTip(4500, safeTitle, safeMessage, System.Windows.Forms.ToolTipIcon.None);
        }
        catch
        {
            // Notification delivery is best-effort and can be disabled by policy.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _ownedIcon.Dispose();
    }

    private void OnMouseClick(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button == System.Windows.Forms.MouseButtons.Left)
        {
            OpenRequested?.Invoke();
        }
    }

    private void OnMouseUp(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button == System.Windows.Forms.MouseButtons.Right)
        {
            ContextMenuRequested?.Invoke();
        }
    }

    private void OnMouseDoubleClick(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button == System.Windows.Forms.MouseButtons.Left)
        {
            OpenRequested?.Invoke();
        }
    }

    private void OnBalloonTipClicked(object? sender, EventArgs e) => OpenRequested?.Invoke();

    private static System.Drawing.Icon LoadIcon()
    {
        try
        {
            var resource = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/nullzip.ico"));
            if (resource?.Stream is { } stream)
            {
                using (stream)
                {
                    return new System.Drawing.Icon(stream, System.Windows.Forms.SystemInformation.SmallIconSize);
                }
            }
        }
        catch
        {
            // Fall through to the executable icon.
        }

        try
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(processPath))
            {
                var extracted = System.Drawing.Icon.ExtractAssociatedIcon(processPath);
                if (extracted is not null)
                {
                    return extracted;
                }
            }
        }
        catch
        {
            // Fall through to the stock icon.
        }

        return (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
    }
}
