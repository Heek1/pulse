namespace Pulse.Llm;

/// <summary>What a step of a trace does; shown in the waterfall.</summary>
public enum PulseSpanKind
{
    /// <summary>Code that ties other steps together (the default).</summary>
    Chain,

    /// <summary>A call to a model.</summary>
    Llm,

    /// <summary>A tool or function the model asked for.</summary>
    Tool,

    /// <summary>A search, such as for documents to put in a prompt.</summary>
    Retrieval,

    /// <summary>An agent's run.</summary>
    Agent,
}
