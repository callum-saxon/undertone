using System.ComponentModel;
using System.Windows.Media;
using Undertone.Core;
using Undertone.Engine.Meeting;

namespace Undertone.Desktop.Views;

/// <summary>One card in the live panel, ready to draw.</summary>
public sealed class CardViewModel : INotifyPropertyChanged
{
    private static readonly Brush AnswerBrush = Freeze(Color.FromRgb(79, 175, 248));
    private static readonly Brush ExplainBrush = Freeze(Color.FromRgb(228, 114, 225));
    private static readonly Brush NoticeBrush = Freeze(Color.FromArgb(102, 236, 235, 246));

    public CardViewModel(LiveCard card) => Apply(card);

    public event PropertyChangedEventHandler? PropertyChanged;

    public LiveCard Card { get; private set; } = new();
    public Guid Id => Card.Id;
    public CardKind Kind => Card.Kind;

    public string KindLabel => Card.Kind switch
    {
        CardKind.Answer => "SUGGESTED ANSWER",
        CardKind.Explainer => "EXPLAINED",
        CardKind.Glossary => "FROM YOUR GLOSSARY",
        _ => "",
    };

    public Brush Accent => Card.Kind switch
    {
        CardKind.Answer => AnswerBrush,
        CardKind.Explainer or CardKind.Glossary => ExplainBrush,
        _ => NoticeBrush,
    };

    public string Time => TranscriptFormatter.Clock(Card.At);
    public string Title => Card.Kind == CardKind.Answer && !Card.Title.StartsWith("You asked", StringComparison.Ordinal) ? $"“{Card.Title}”" : Card.Title;
    public string Body => Card.Kind == CardKind.Answer ? ModelText.Visible(Card.Body) : Card.Body;
    public string Detail => Card.Detail;
    public bool HasDetail => Card.Detail.Length > 0;

    // Answers: the line to say, the supporting points and anything to check.
    public string Say { get; private set; } = "";
    public IReadOnlyList<string> Points { get; private set; } = [];
    public string? Check { get; private set; }
    public bool HasParts => Say.Length > 0;
    public bool HasPoints => Points.Count > 0;
    public bool HasCheck => !string.IsNullOrEmpty(Check);
    public bool ShowBody => Card.Kind != CardKind.Answer || (!HasParts && Body.Length > 0);

    public bool IsStreaming => Card.Status == CardStatus.Streaming;
    public bool IsFailed => Card.Status == CardStatus.Failed;

    public string Footer => Card.Status switch
    {
        CardStatus.Streaming when Card.Body.Length == 0 => "Thinking…",
        CardStatus.Streaming => "Writing…",
        CardStatus.Failed => Card.Error ?? "Something went wrong.",
        _ when Card.Kind == CardKind.Answer && Card.FirstWordAfter is { } seconds => $"First words in {seconds:0.0} s · {Card.Model}",
        _ when Card.Kind == CardKind.Answer => Card.Model,
        _ => "",
    };

    public bool HasFooter => Footer.Length > 0;

    /// <summary>The text the Copy button copies.</summary>
    public string CopyText => Card.Kind switch
    {
        CardKind.Answer when HasParts => string.Join("\n", new[] { Say }.Concat(Points.Select(p => "- " + p)).Concat(HasCheck ? [$"Check: {Check}"] : [])),
        CardKind.Explainer or CardKind.Glossary => HasDetail ? $"{Card.Title}: {Card.Body}\n{Card.Detail}" : $"{Card.Title}: {Card.Body}",
        _ => Body.Length > 0 ? Body : Card.Title,
    };

    public void Apply(LiveCard card)
    {
        if (ReferenceEquals(card, Card)) return;
        Card = card;
        if (card.Kind == CardKind.Answer)
        {
            var parts = card.AnswerParts;
            Say = parts.Say;
            Points = parts.Points;
            Check = parts.Check;
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// <summary>A line of the live transcript.</summary>
public sealed record TranscriptLine(Guid Id, string Speaker, string Time, string Text, Brush SpeakerBrush);
