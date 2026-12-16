using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Undertone.Core;
using Undertone.Engine.Meeting;
using Undertone.Engine.Storage;

namespace Undertone.Desktop.Views;

/// <summary>After a meeting: the notes and action plan, or the full transcript.</summary>
public partial class NotesWindow : Window
{
    private readonly AppModel model;
    private readonly StringBuilder streamed = new();
    private readonly DispatcherTimer redraw;
    private MeetingRecord record;
    private string notes = "";
    private CancellationTokenSource? writing;

    internal NotesWindow(AppModel model, string folder, MeetingRecord record, string? savedNotes)
    {
        InitializeComponent();
        this.model = model;
        Folder = folder;
        this.record = record;
        redraw = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => DrawStreamed(), Dispatcher);
        ShowHeader();
        TranscriptView.Document = TranscriptDocument();
        if (savedNotes is not null)
        {
            notes = savedNotes;
            NotesView.Document = Markdown.ToDocument(notes, skipTitle: true);
            StateText.Text = record.NotesModel is { } m ? $"Written by {m}" : "";
        }
    }

    public string Folder { get; private set; }

    private void ShowHeader()
    {
        Title = $"{record.Title} – Undertone";
        TitleText.Text = record.Title;
        var minutes = Math.Max(1, (int)Math.Round(record.Duration / 60));
        SubtitleText.Text = $"{DateText.Long(record.StartedAt)} · {minutes} min · {record.Mode.DisplayName()} · {record.Segments.Count} lines";
    }

    /// <summary>Asks the AI for the summary, decisions and action plan.</summary>
    public async void Generate()
    {
        writing?.Cancel();
        var cancel = writing = new CancellationTokenSource();
        if (record.Segments.Count == 0)
        {
            notes = MeetingNotes.NothingTranscribed;
            NotesView.Document = Markdown.ToDocument(notes, skipTitle: true);
            StateText.Text = "";
            return;
        }
        if (!model.AiReady)
        {
            StateText.Text = model.AiNotReadyMessage;
            NotesView.Document = Markdown.ToDocument("Notes have not been written yet.");
            return;
        }

        lock (streamed) streamed.Clear();
        notes = "";
        NotesView.Document = Markdown.ToDocument("");
        WriteAgainButton.IsEnabled = false;
        StateText.Text = model.Settings.Provider == AIProvider.BuiltIn
            ? $"Writing with {model.ModelName(Route.Notes)} on this computer. This can take a minute or two…"
            : $"Writing with {model.ModelName(Route.Notes)}…";
        NotesTab.IsChecked = true;
        redraw.Start();
        try
        {
            using var hold = model.HoldAi();
            var result = await MeetingNotes.WriteAsync(record, Folder, model.Settings, model.Library, model.MakeClient(), true,
                text => { lock (streamed) streamed.Append(text); }, cancel.Token,
                notReadyMessage: model.AiNotReadyMessage, contextFolder: AppPaths.ContextFolder(model.Settings));
            if (cancel.IsCancellationRequested) return;
            record = result.Record;
            Folder = result.Folder;
            notes = result.Markdown;
            NotesView.Document = Markdown.ToDocument(notes, skipTitle: true);
            StateText.Text = result.ContextFile is null
                ? $"Written by {record.NotesModel}. Saved in the meeting folder."
                : $"Written by {record.NotesModel}. Saved in the meeting folder and added to the company context.";
            if (result.ContextFile is not null) model.ReloadContext();
            ShowHeader();
            model.RefreshRecentMeetings();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // "Write again" started a new run.
        }
        catch (Exception e)
        {
            if (!cancel.IsCancellationRequested) StateText.Text = $"Could not write the notes: {e.Message}";
        }
        finally
        {
            if (writing == cancel)
            {
                redraw.Stop();
                WriteAgainButton.IsEnabled = true;
            }
        }
    }

    private void DrawStreamed()
    {
        string text;
        lock (streamed) text = streamed.ToString();
        if (text.Length == 0) return;
        var visible = ModelText.Visible(text);
        // The title is written first; show it in the header as soon as it arrives.
        if (MeetingNaming.Title(visible) is { } title) TitleText.Text = title;
        NotesView.Document = Markdown.ToDocument(visible, skipTitle: true);
    }

    private FlowDocument TranscriptDocument()
    {
        var document = Markdown.NewDocument();
        if (record.Segments.Count == 0)
        {
            document.Blocks.Add(new Paragraph(new Run("No speech was transcribed.")) { Foreground = Markdown.Muted });
            return document;
        }
        var names = new SpeakerNames(me: string.IsNullOrWhiteSpace(model.Settings.UserName) ? "Me" : model.Settings.UserName.Split(' ')[0]);
        foreach (var segment in TranscriptFormatter.Merged(record.Segments))
        {
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 10) };
            paragraph.Inlines.Add(new Run(names.Name(segment)) { FontWeight = FontWeights.SemiBold });
            paragraph.Inlines.Add(new Run("  " + TranscriptFormatter.Clock(segment.Start)) { Foreground = Markdown.Muted, FontSize = 11 });
            paragraph.Inlines.Add(new LineBreak());
            paragraph.Inlines.Add(new Run(segment.Text));
            document.Blocks.Add(paragraph);
        }
        return document;
    }

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (NotesView is null) return;
        var showNotes = NotesTab.IsChecked == true;
        NotesView.Visibility = showNotes ? Visibility.Visible : Visibility.Collapsed;
        TranscriptView.Visibility = showNotes ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnWriteAgain(object sender, RoutedEventArgs e) => Generate();

    private void OnOpenFolder(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo { FileName = Folder, UseShellExecute = true });

    private void OnCopyNotes(object sender, RoutedEventArgs e) => Copy(ModelText.Visible(notes));

    private void OnCopyPlan(object sender, RoutedEventArgs e) => Copy(MeetingNotes.ActionPlan(notes));

    private void OnCopyTranscript(object sender, RoutedEventArgs e) => Copy(MeetingNotes.TranscriptMarkdown(record));

    private void Copy(string text)
    {
        if (text.Length == 0) return;
        Clipboard.SetText(text);
        StateText.Text = "Copied.";
    }

    protected override void OnClosed(EventArgs e)
    {
        writing?.Cancel();
        redraw.Stop();
        base.OnClosed(e);
    }
}

/// <summary>Draws the Markdown the AI writes (headings, lists, tasks, bold) as a WPF document.</summary>
internal static class Markdown
{
    public static readonly Brush Ink = Frozen(Color.FromRgb(236, 235, 246));
    public static readonly Brush Muted = Frozen(Color.FromArgb(163, 236, 235, 246));
    private static readonly Brush Blue = Frozen(Color.FromRgb(79, 175, 248));

    public static FlowDocument NewDocument() => new()
    {
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
        FontSize = 14,
        Foreground = Ink,
        Background = Brushes.Transparent,
        PagePadding = new Thickness(16, 12, 16, 12),
        LineHeight = 21,
        TextAlignment = TextAlignment.Left,
    };

    /// <param name="skipTitle">Leave out the first "# Title" line, where the window shows the title already.</param>
    public static FlowDocument ToDocument(string markdown, bool skipTitle = false)
    {
        var document = NewDocument();
        foreach (var block in MarkdownText.Blocks(markdown))
        {
            if (skipTitle && block is MarkdownBlock.Heading { Level: 1 })
            {
                skipTitle = false;
                continue;
            }
            switch (block)
            {
                case MarkdownBlock.Heading heading:
                    var size = heading.Level switch { 1 => 22.0, 2 => 17.0, _ => 15.0 };
                    document.Blocks.Add(new Paragraph(new Run(MarkdownText.StripInline(heading.Text)))
                    {
                        FontSize = size,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, heading.Level == 1 ? 0 : 14, 0, 6),
                    });
                    break;
                case MarkdownBlock.Task task:
                    var taskParagraph = Line(task.Indent, task.Done ? "☑  " : "☐  ", Blue);
                    AddInline(taskParagraph, task.Text);
                    document.Blocks.Add(taskParagraph);
                    break;
                case MarkdownBlock.Bullet bullet:
                    var bulletParagraph = Line(bullet.Indent, "•  ", Muted);
                    AddInline(bulletParagraph, bullet.Text);
                    document.Blocks.Add(bulletParagraph);
                    break;
                case MarkdownBlock.Numbered numbered:
                    var numberedParagraph = Line(0, numbered.Number + ".  ", Muted);
                    AddInline(numberedParagraph, numbered.Text);
                    document.Blocks.Add(numberedParagraph);
                    break;
                case MarkdownBlock.Rule:
                    document.Blocks.Add(new BlockUIContainer(new System.Windows.Shapes.Rectangle
                    {
                        Height = 1,
                        Fill = Frozen(Color.FromArgb(31, 236, 235, 246)),
                        Margin = new Thickness(0, 8, 0, 8),
                    }));
                    break;
                case MarkdownBlock.Paragraph paragraph:
                    var p = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                    AddInline(p, paragraph.Text);
                    document.Blocks.Add(p);
                    break;
            }
        }
        return document;
    }

    private static Paragraph Line(int indent, string marker, Brush markerBrush)
    {
        var paragraph = new Paragraph { Margin = new Thickness(4 + indent * 18, 0, 0, 4), TextIndent = 0 };
        paragraph.Inlines.Add(new Run(marker) { Foreground = markerBrush });
        return paragraph;
    }

    /// <summary>**Bold** stays bold; other Markdown marks are taken out.</summary>
    private static void AddInline(Paragraph paragraph, string text)
    {
        var parts = text.Split("**");
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0) continue;
            var run = new Run(MarkdownText.StripInline(parts[i]));
            if (i % 2 == 1 && parts.Length > 2) run.FontWeight = FontWeights.SemiBold;
            paragraph.Inlines.Add(run);
        }
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
