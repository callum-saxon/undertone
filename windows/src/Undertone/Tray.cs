using System.Reflection;
using System.Windows;
using Undertone.Core;
using Undertone.Desktop.Platform;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Undertone.Desktop;

/// <summary>
/// The icon in the notification area by the clock, and its menu. Click it
/// (left or right) for the menu.
/// </summary>
internal sealed class Tray : IDisposable
{
    private readonly AppModel model;
    private readonly Forms.NotifyIcon icon;
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Drawing.Icon idleIcon;
    private readonly Drawing.Icon recordingIcon;
    private readonly System.Windows.Threading.DispatcherTimer timer;

    public Tray(AppModel model)
    {
        this.model = model;
        using (var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Undertone.ico")).Stream)
        {
            idleIcon = new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        }
        recordingIcon = WithRedDot(idleIcon);
        menu.Opening += (_, _) => Build();
        icon = new Forms.NotifyIcon { Icon = idleIcon, Text = "Undertone", ContextMenuStrip = menu, Visible = true };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) ShowMenu();
        };
        timer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => Refresh(), Application.Current.Dispatcher);
        timer.Start();
        Build();
    }

    /// <summary>Updates the icon and its tooltip.</summary>
    public void Refresh()
    {
        icon.Icon = model.IsRecording ? recordingIcon : idleIcon;
        // Tooltips are limited to 127 characters.
        icon.Text = TextTools.Clip($"Undertone: {model.StatusText}", 120);
    }

    public void ShowHint(string text) => icon.ShowBalloonTip(4000, "Undertone", text, Forms.ToolTipIcon.None);

    private void ShowMenu()
    {
        // NotifyIcon only opens its menu on a right click; this opens it on a left click too.
        typeof(Forms.NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(icon, null);
    }

    private void Build()
    {
        menu.Items.Clear();
        var settings = model.Settings;
        string Keys(ShortcutAction action) => settings.ShortcutFor(action).ToString();

        menu.Items.Add(new Forms.ToolStripMenuItem(model.StatusText) { Enabled = false });
        menu.Items.Add(new Forms.ToolStripSeparator());

        if (model.Session is { } session)
        {
            Add("Answer the last question", Keys(ShortcutAction.AnswerNow), () => model.Perform(ShortcutAction.AnswerNow), session.IsActive);
            Add("Show or hide the live panel", Keys(ShortcutAction.TogglePanel), () => model.Perform(ShortcutAction.TogglePanel));
            Add("Stop and write notes", Keys(ShortcutAction.ToggleRecording), () => _ = model.StopMeetingAsync(), session.IsActive);
        }
        else
        {
            var online = settings.LastMode == MeetingMode.Online;
            Add("Start online meeting", online ? Keys(ShortcutAction.ToggleRecording) : "", () => _ = model.StartMeetingAsync(MeetingMode.Online));
            Add("Start in-person meeting", online ? "" : Keys(ShortcutAction.ToggleRecording), () => _ = model.StartMeetingAsync(MeetingMode.InPerson));
            menu.Items.Add(new Forms.ToolStripMenuItem("Online records your microphone and the call's sound") { Enabled = false });
        }

        menu.Items.Add(new Forms.ToolStripSeparator());
        var recent = new Forms.ToolStripMenuItem("Recent meetings");
        if (model.RecentMeetings.Count == 0)
        {
            recent.DropDownItems.Add(new Forms.ToolStripMenuItem("No meetings yet") { Enabled = false });
        }
        foreach (var meeting in model.RecentMeetings)
        {
            var label = $"{meeting.Title}  ({meeting.StartedAt.ToLocalTime():d MMM, HH:mm})".Replace("&", "&&");
            var item = new Forms.ToolStripMenuItem(label);
            item.Click += (_, _) => model.OpenMeeting(meeting);
            recent.DropDownItems.Add(item);
        }
        menu.Items.Add(recent);
        Add("Open meetings folder", "", model.OpenMeetingsFolder);
        Add("Open context folder", "", model.OpenContextFolder);
        menu.Items.Add(new Forms.ToolStripSeparator());
        Add("Settings…", "", () => model.ShowSettings());
        Add("Quit Undertone", "", () => _ = model.QuitAsync());
    }

    private void Add(string text, string keys, Action action, bool enabled = true)
    {
        var item = new Forms.ToolStripMenuItem(text) { ShortcutKeyDisplayString = keys, Enabled = enabled };
        // Run on the WPF thread once the menu has closed.
        item.Click += (_, _) => Application.Current.Dispatcher.BeginInvoke(action);
        menu.Items.Add(item);
    }

    /// <summary>The same icon with a red recording dot in the corner.</summary>
    private static Drawing.Icon WithRedDot(Drawing.Icon source)
    {
        using var bitmap = source.ToBitmap();
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var size = bitmap.Width * 0.46f;
            var x = bitmap.Width - size;
            var y = bitmap.Height - size;
            using var ring = new Drawing.SolidBrush(Drawing.Color.FromArgb(10, 9, 24));
            graphics.FillEllipse(ring, x - 1, y - 1, size + 1, size + 1);
            using var red = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 74, 64));
            graphics.FillEllipse(red, x, y, size - 1, size - 1);
        }
        return Drawing.Icon.FromHandle(bitmap.GetHicon());
    }

    public void Dispose()
    {
        timer.Stop();
        icon.Visible = false;
        icon.Dispose();
        menu.Dispose();
    }
}
