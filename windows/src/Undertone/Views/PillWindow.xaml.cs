using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Undertone.Core;
using Undertone.Desktop.Platform;
using Undertone.Engine.Meeting;

namespace Undertone.Desktop.Views;

/// <summary>The small floating bar shown while recording.</summary>
public partial class PillWindow : Window
{
    private readonly AppModel model;
    private readonly DispatcherTimer timer;
    private MeetingSession? session;
    private long shownVersion = -1;

    internal PillWindow(AppModel model)
    {
        InitializeComponent();
        this.model = model;
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        SourceInitialized += (_, _) =>
        {
            WindowEffects.MakeNonActivating(this);
            ApplyScreenSharingSetting();
        };
        Loaded += (_, _) => PlaceAtTop();
    }

    public void ApplyScreenSharingSetting() => WindowEffects.HideFromCapture(this, model.Settings.HideFromScreenSharing);

    /// <summary>Shows a message before a meeting starts, such as the speech model downloading.</summary>
    public void ShowPreparing(string text)
    {
        session = null;
        timer.Stop();
        Dot.Fill = (System.Windows.Media.Brush)FindResource("FaintBrush");
        Status.Text = text;
        MicLevel.Visibility = CallLevel.Visibility = Visibility.Collapsed;
        AnswerButton.IsEnabled = PanelButton.IsEnabled = false;
        StopButton.IsEnabled = false;
        UpdateTips();
        if (!IsVisible) Show();
    }

    /// <summary>Updates the message only if no meeting is shown and the pill is up.</summary>
    public void ShowPreparingIfIdle(string text)
    {
        if (session is null && IsVisible) Status.Text = text;
    }

    public void Attach(MeetingSession meeting)
    {
        session = meeting;
        shownVersion = -1;
        MicLevel.Visibility = Visibility.Visible;
        MicLevel.ToolTip = meeting.Mode == MeetingMode.Online ? "Your microphone" : "The room";
        CallLevel.Visibility = meeting.Mode == MeetingMode.Online ? Visibility.Visible : Visibility.Collapsed;
        AnswerButton.IsEnabled = PanelButton.IsEnabled = StopButton.IsEnabled = true;
        UpdateTips();
        Refresh();
        timer.Start();
        if (!IsVisible) Show();
    }

    /// <summary>A recording pill with made-up levels, for the screenshots the self-test takes.</summary>
    internal void ShowSample(string time, double mic, double call)
    {
        Dot.Fill = (System.Windows.Media.Brush)FindResource("RecordingBrush");
        Status.Text = time;
        MicLevel.Level = mic;
        CallLevel.Level = call;
        UpdateTips();
    }

    public void Detach()
    {
        timer.Stop();
        session = null;
        Hide();
    }

    public void UpdateTips()
    {
        AnswerButton.ToolTip = $"Answer the last question ({model.Settings.ShortcutFor(ShortcutAction.AnswerNow)})";
        PanelButton.ToolTip = $"Show or hide the live panel ({model.Settings.ShortcutFor(ShortcutAction.TogglePanel)})";
        StopButton.ToolTip = $"Stop and write notes ({model.Settings.ShortcutFor(ShortcutAction.ToggleRecording)})";
    }

    private void Refresh()
    {
        if (session is null) return;
        var snapshot = session.Snapshot();
        MicLevel.Level = snapshot.Levels.GetValueOrDefault(session.Mode.MicrophoneSpeaker());
        CallLevel.Level = snapshot.Levels.GetValueOrDefault(Speaker.Them);
        if (snapshot.Version == shownVersion) return;
        shownVersion = snapshot.Version;
        Dot.Fill = (System.Windows.Media.Brush)FindResource(snapshot.Phase switch
        {
            MeetingPhase.Recording => "RecordingBrush",
            MeetingPhase.Failed => "WarningBrush",
            _ => "FaintBrush",
        });
        Status.Text = snapshot.Phase switch
        {
            MeetingPhase.Starting => "Starting…",
            MeetingPhase.Recording => TranscriptFormatter.Clock(snapshot.Elapsed),
            MeetingPhase.Stopping => "Finishing…",
            MeetingPhase.Finished => "Saved",
            _ => "Stopped",
        };
    }

    private void PlaceAtTop()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Top + 12;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnAnswer(object sender, RoutedEventArgs e) => model.Perform(ShortcutAction.AnswerNow);

    private void OnPanel(object sender, RoutedEventArgs e) => model.Perform(ShortcutAction.TogglePanel);

    private async void OnStop(object sender, RoutedEventArgs e) => await model.StopMeetingAsync();
}
