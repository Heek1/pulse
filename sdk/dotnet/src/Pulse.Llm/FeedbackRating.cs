namespace Pulse.Llm;

/// <summary>What a person thought of an answer, for <see cref="PulseSdk.Feedback"/>.</summary>
public enum FeedbackRating
{
    /// <summary>Takes the trace's feedback back, with its comment.</summary>
    None = 0,

    /// <summary>The answer helped.</summary>
    Up = 1,

    /// <summary>The answer did not help.</summary>
    Down = 2,
}
