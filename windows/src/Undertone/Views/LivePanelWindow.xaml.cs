using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Undertone.Core;
using Undertone.Desktop.Platform;
using Undertone.Engine.Meeting;

namespace Undertone.Desktop.Views;

/// <summary>Picks how a card is drawn from its kind.</summary>
public sealed class CardTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Answer { get; set; }
    public DataTemplate? Explain { get; set; }
    public DataTemplate? Notice { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => (item as CardViewModel)?.Kind switch
    {
        CardKind.Answer => Answer,
        CardKind.Explainer or CardKind.Glossary => Explain,
        _ => Notice,
    };
}

/// <summary>
/// The live panel: suggested answers, words explained and the transcript,
/// while the meeting goes on.
/// </summary>
public partial class LivePanelWindow : Window
{
    private static readonly Brush MeBrush = Frozen(Color.FromRgb(79, 175, 248));
    private static readonly Brush ThemBrush = Frozen(Color.FromRgb(228, 114, 225));
    private static readonly Brush RoomBrush = Frozen(Color.FromRgb(236, 235, 246));

    /// <summary>One colour per voice, readable on the dark panel; the first is the same as "Them".</summary>
    private static readonly Brush[] VoiceBrushes =
    [
        ThemBrush,
        Frozen(Color.FromRgb(245, 166, 35)),
        Frozen(Color.FromRgb(94, 214, 160)),
        Frozen(Color.FromRgb(255, 128, 112)),
        Frozen(Color.FromRgb(166, 148, 255)),
        Frozen(Color.FromRgb(93, 213, 230)),
        Frozen(Color.FromRgb(214, 206, 98)),
        Frozen(Color.FromRgb(240, 170, 205)),
    ];

    private readonly AppModel model;
    private readonly ObservableCollection<CardViewModel> cards = [];
    private readonly ObservableCollection<TranscriptLine> lines = [];
    private readonly DispatcherTimer timer;
    private MeetingSession? session;
    private long shownVersion = -1;

    internal LivePanelWindow(AppModel model)
    {
        InitializeComponent();
        this.model = model;
        CardsList.ItemsSource = cards;
        TranscriptList.ItemsSource = lines;
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        SourceInitialized += (_, _) => ApplyScreenSharingSetting();
        Loaded += (_, _) => PlaceOnTheRight();
    }

    public void ApplyScreenSharingSetting() => WindowEffects.HideFromCapture(this, model.Settings.HideFromScreenSharing);

    public void Attach(MeetingSession meeting)
    {
        session = meeting;
        shownVersion = -1;
        cards.Clear();
        lines.Clear();
        EmptyShortcut.Text = $"Press {model.Settings.ShortcutFor(ShortcutAction.AnswerNow)} at any time for an answer to the last question.";
        Refresh();
        timer.Start();
    }

    public void Detach()
    {
        timer.Stop();
        session = null;
        Hide();
    }

    /// <summary>Shows sample cards, for the screenshots the self-test takes.</summary>
    internal void ShowSample(string status, IEnumerable<LiveCard> sample, IEnumerable<Segment> transcript)
    {
        Dot.Fill = (Brush)FindResource("RecordingBrush");
        StatusText.Text = status;
        foreach (var card in sample) cards.Add(new CardViewModel(card));
        foreach (var segment in transcript) lines.Add(Line(segment, Names()));
        EmptyShortcut.Text = "Press Ctrl+Alt+A at any time for an answer to the last question.";
        UpdateEmptyStates();
    }

    internal void ShowTranscriptTab() => TranscriptTab.IsChecked = true;

    private void Refresh()
    {
        if (session is null) return;
        var snapshot = session.Snapshot();
        if (snapshot.Version == shownVersion) return;
        shownVersion = snapshot.Version;

        Dot.Fill = (Brush)FindResource(snapshot.Phase == MeetingPhase.Recording ? "RecordingBrush" : "FaintBrush");
        var mode = session.Mode == MeetingMode.Online ? "online" : "in person";
        StatusText.Text = snapshot.Phase switch
        {
            MeetingPhase.Starting => "Starting the speech model…",
            MeetingPhase.Recording => $"Recording {mode} · {TranscriptFormatter.Clock(snapshot.Elapsed)}",
            MeetingPhase.Stopping => "Finishing the transcript…",
            MeetingPhase.Finished => "Meeting saved",
            _ => snapshot.Error ?? "Stopped",
        };

        SyncCards(snapshot.Cards);
        SyncTranscript(snapshot.Segments);
        UpdateEmptyStates();
    }

    private void SyncCards(IReadOnlyList<LiveCard> latest)
    {
        var byId = cards.ToDictionary(c => c.Id);
        for (var i = 0; i < latest.Count; i++)
        {
            var card = latest[i];
            if (byId.TryGetValue(card.Id, out var existing))
            {
                existing.Apply(card);
                var at = cards.IndexOf(existing);
                if (at != i) cards.Move(at, i);
            }
            else
            {
                cards.Insert(i, new CardViewModel(card));
            }
        }
        while (cards.Count > latest.Count) cards.RemoveAt(cards.Count - 1);
    }

    private void SyncTranscript(IReadOnlyList<Segment> segments)
    {
        // Lines are only ever added, except when an echo is taken out, or when
        // a second voice is heard and the earlier lines get their speaker labels.
        var names = Names();
        var same = lines.Count <= segments.Count
            && lines.Select(l => (l.Id, l.Speaker)).SequenceEqual(segments.Take(lines.Count).Select(s => (s.Id, names.Name(s))));
        if (!same) lines.Clear();
        var atBottom = TranscriptScroll.VerticalOffset >= TranscriptScroll.ScrollableHeight - 24;
        for (var i = lines.Count; i < segments.Count; i++) lines.Add(Line(segments[i], names));
        if (atBottom) TranscriptScroll.ScrollToEnd();
    }

    private SpeakerNames Names() =>
        new(me: string.IsNullOrWhiteSpace(model.Settings.UserName) ? "Me" : model.Settings.UserName.Split(' ')[0]);

    private static TranscriptLine Line(Segment segment, SpeakerNames names)
    {
        var brush = segment.Speaker switch
        {
            Speaker.Me => MeBrush,
            _ when segment.Voice is { } voice => VoiceBrushes[(voice - 1 + VoiceBrushes.Length) % VoiceBrushes.Length],
            Speaker.Them => ThemBrush,
            _ => RoomBrush,
        };
        return new TranscriptLine(segment.Id, names.Name(segment), TranscriptFormatter.Clock(segment.Start), segment.Text, brush);
    }

    private void UpdateEmptyStates()
    {
        var live = LiveTab.IsChecked == true;
        EmptyState.Visibility = live && cards.Count(c => c.Kind != CardKind.Notice) == 0 ? Visibility.Visible : Visibility.Collapsed;
        TranscriptEmpty.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PlaceOnTheRight()
    {
        var area = SystemParameters.WorkArea;
        Height = Math.Min(Height, area.Height - 80);
        Left = area.Right - ActualWidth - 16;
        Top = area.Top + 70;
    }

    // Actions

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (CardsScroll is null) return;
        var live = LiveTab.IsChecked == true;
        CardsScroll.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        TranscriptScroll.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        if (!live) TranscriptScroll.ScrollToEnd();
        UpdateEmptyStates();
    }

    private void OnPin(object sender, RoutedEventArgs e) => Topmost = PinButton.IsChecked == true;

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CardViewModel card) Clipboard.SetText(card.CopyText);
    }

    private void OnDismiss(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CardViewModel card) session?.Dismiss(card.Id);
    }

    private void OnAsk(object sender, RoutedEventArgs e) => Ask();

    private void OnAskKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Ask();
    }

    private void Ask()
    {
        if (session is null) return;
        var text = AskBox.Text.Trim();
        session.AnswerNow(text.Length == 0 ? null : text);
        AskBox.Clear();
        LiveTab.IsChecked = true;
        CardsScroll.ScrollToTop();
    }

    private void OnAskChanged(object sender, TextChangedEventArgs e) =>
        AskPlaceholder.Visibility = AskBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing only hides it; the shortcut brings it back.
        if (session is not null)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
