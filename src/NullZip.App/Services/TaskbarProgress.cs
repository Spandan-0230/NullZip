using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NullZip.App.Services;

public enum TaskbarProgressState
{
    None = 0,
    Indeterminate = 1,
    Normal = 2,
    Error = 4,
    Paused = 8
}

public enum TaskbarOverlay
{
    None,
    Completed,
    Failed
}

/// <summary>
/// Mirrors the active job's progress on the Windows taskbar button through ITaskbarList3 and
/// shows a small monochrome status badge over the taskbar icon when a background job finishes.
/// All failures are ignored so older shells or restricted desktops never affect a job.
/// </summary>
public sealed class TaskbarProgress : IDisposable
{
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private static readonly Guid TaskbarListClsid = new("56FDF344-FD6D-11d0-958A-006097C9A090");

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly IntPtr _windowHandle;
    private readonly ITaskbarList3? _taskbar;
    private TaskbarProgressState _lastState = TaskbarProgressState.None;
    private int _lastValue = -1;
    private TaskbarOverlay _overlay = TaskbarOverlay.None;
    private IntPtr _overlayHandle;
    private bool _disposed;

    public TaskbarProgress(IntPtr windowHandle)
    {
        _windowHandle = windowHandle;
        try
        {
            var type = Type.GetTypeFromCLSID(TaskbarListClsid);
            if (type is not null && Activator.CreateInstance(type) is ITaskbarList3 taskbar)
            {
                taskbar.HrInit();
                _taskbar = taskbar;
            }
        }
        catch
        {
            _taskbar = null;
        }
    }

    public void Update(bool hasActiveJob, bool paused, double percent)
    {
        if (_disposed || _taskbar is null)
        {
            return;
        }

        try
        {
            if (!hasActiveJob)
            {
                if (_lastState != TaskbarProgressState.None)
                {
                    _taskbar.SetProgressState(_windowHandle, TaskbarProgressState.None);
                    _lastState = TaskbarProgressState.None;
                    _lastValue = -1;
                }
                return;
            }

            var state = paused ? TaskbarProgressState.Paused : TaskbarProgressState.Normal;
            if (state != _lastState)
            {
                _taskbar.SetProgressState(_windowHandle, state);
                _lastState = state;
            }

            var value = (int)Math.Clamp(Math.Round(percent), 0, 100);
            if (value != _lastValue)
            {
                _taskbar.SetProgressValue(_windowHandle, (ulong)value, 100);
                _lastValue = value;
            }
        }
        catch
        {
            // The shell may not expose a taskbar button (for example while hidden to tray).
        }
    }

    /// <summary>Shows a monochrome badge (check for completed, cross for failed) over the taskbar icon.</summary>
    public void ShowOverlay(TaskbarOverlay overlay)
    {
        if (_disposed || _taskbar is null || _overlay == overlay)
        {
            return;
        }

        var nextHandle = IntPtr.Zero;
        try
        {
            if (overlay != TaskbarOverlay.None)
            {
                nextHandle = CreateOverlayHandle(overlay);
            }

            var description = overlay switch
            {
                TaskbarOverlay.Completed => "Job completed",
                TaskbarOverlay.Failed => "Job failed",
                _ => null
            };
            _taskbar.SetOverlayIcon(_windowHandle, nextHandle, description);

            var previous = _overlayHandle;
            _overlayHandle = nextHandle;
            _overlay = overlay;
            if (previous != IntPtr.Zero)
            {
                DestroyIcon(previous);
            }
        }
        catch
        {
            if (nextHandle != IntPtr.Zero)
            {
                DestroyIcon(nextHandle);
            }
        }
    }

    public void ClearOverlay() => ShowOverlay(TaskbarOverlay.None);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_taskbar is null)
        {
            return;
        }

        try
        {
            _taskbar.SetProgressState(_windowHandle, TaskbarProgressState.None);
            _taskbar.SetOverlayIcon(_windowHandle, IntPtr.Zero, null);
        }
        catch
        {
            // Ignore shell teardown races.
        }

        if (_overlayHandle != IntPtr.Zero)
        {
            DestroyIcon(_overlayHandle);
            _overlayHandle = IntPtr.Zero;
        }

        try
        {
            Marshal.FinalReleaseComObject(_taskbar);
        }
        catch
        {
            // Ignore.
        }
    }

    private static IntPtr CreateOverlayHandle(TaskbarOverlay overlay)
    {
        var size = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.Clear(Color.Transparent);

            // Dark disc with a white ring and glyph: stays legible over both the
            // white app icon corner and the dark taskbar background.
            var inset = size * 0.04f;
            using var badge = new SolidBrush(Color.FromArgb(255, 0, 0, 0));
            using var outline = new Pen(Color.FromArgb(240, 255, 255, 255), Math.Max(1f, size * 0.09f));
            graphics.FillEllipse(badge, inset, inset, size - inset * 2f, size - inset * 2f);
            graphics.DrawEllipse(outline, inset, inset, size - inset * 2f, size - inset * 2f);

            using var glyph = new Pen(Color.FromArgb(255, 255, 255, 255), Math.Max(1.8f, size * 0.125f))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            if (overlay == TaskbarOverlay.Completed)
            {
                graphics.DrawLines(glyph,
                [
                    new PointF(size * 0.27f, size * 0.52f),
                    new PointF(size * 0.43f, size * 0.68f),
                    new PointF(size * 0.74f, size * 0.34f)
                ]);
            }
            else
            {
                graphics.DrawLine(glyph, size * 0.32f, size * 0.32f, size * 0.68f, size * 0.68f);
                graphics.DrawLine(glyph, size * 0.68f, size * 0.32f, size * 0.32f, size * 0.68f);
            }
        }

        return bitmap.GetHicon();
    }

    [ComImport]
    [Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hwnd);
        [PreserveSig] int DeleteTab(IntPtr hwnd);
        [PreserveSig] int ActivateTab(IntPtr hwnd);
        [PreserveSig] int SetActiveAlt(IntPtr hwnd);
        [PreserveSig] int MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        [PreserveSig] int SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        [PreserveSig] int SetProgressState(IntPtr hwnd, TaskbarProgressState state);
        [PreserveSig] int RegisterTab(IntPtr hwndTab, IntPtr hwndMdi);
        [PreserveSig] int UnregisterTab(IntPtr hwndTab);
        [PreserveSig] int SetTabOrder(IntPtr hwndTab, IntPtr hwndInsertBefore);
        [PreserveSig] int SetTabActive(IntPtr hwndTab, IntPtr hwndMdi, uint reserved);
        [PreserveSig] int ThumbBarAddButtons(IntPtr hwnd, uint count, IntPtr buttons);
        [PreserveSig] int ThumbBarUpdateButtons(IntPtr hwnd, uint count, IntPtr buttons);
        [PreserveSig] int ThumbBarSetImageList(IntPtr hwnd, IntPtr imageList);
        [PreserveSig] int SetOverlayIcon(IntPtr hwnd, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
        [PreserveSig] int SetThumbnailTooltip(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string tip);
        [PreserveSig] int SetThumbnailClip(IntPtr hwnd, IntPtr clip);
    }
}
