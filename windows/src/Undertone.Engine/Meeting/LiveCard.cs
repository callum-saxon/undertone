using Undertone.Core;

namespace Undertone.Engine.Meeting;

public enum CardKind
{
    /// <summary>A suggested answer to a question asked in the meeting.</summary>
    Answer,
    /// <summary>A word or idea explained in plain English by the AI.</summary>
    Explainer,
    /// <summary>A word explained straight from your glossary files (no AI call).</summary>
    Glossary,
    /// <summary>A note from the app, such as a reminder or a problem.</summary>
    Notice,
}

public enum CardStatus { Streaming, Done, Failed }

/// <summary>A card in the live panel. Cards are replaced, never changed in place, so the UI can read them from any thread.</summary>
public sealed record LiveCard
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public CardKind Kind { get; init; }
    /// <summary>The question (answers), the term (explainers) or a short heading.</summary>
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    /// <summary>Explainers: how the term links to the company.</summary>
    public string Detail { get; init; } = "";
    public CardStatus Status { get; init; } = CardStatus.Done;
    public string? Error { get; init; }
    /// <summary>Seconds from the start of the meeting.</summary>
    public double At { get; init; }
    /// <summary>Answers: seconds until the first word arrived.</summary>
    public double? FirstWordAfter { get; init; }
    public string Model { get; init; } = "";

    public AnswerParts AnswerParts => AnswerParts.Parse(ModelText.Visible(Body));

    /// <summary>The name saved in meeting.json, the same as on the Mac.</summary>
    public string KindName => Kind switch
    {
        CardKind.Answer => "answer",
        CardKind.Explainer => "explainer",
        CardKind.Glossary => "glossary",
        _ => "notice",
    };
}
