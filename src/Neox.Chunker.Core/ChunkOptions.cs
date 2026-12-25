namespace Neox.Chunker.Core;

public sealed record ChunkOptions
{
    /// <summary>Shortest length of a chunk. A chunk always ends just before a keyframe, so real ones run a little longer.</summary>
    public int ChunkSeconds { get; init; } = 6;

    /// <summary>
    /// Adds an AAC copy of every sound track that isn't AAC, for the browsers and TVs that can't play the original,
    /// such as AC3 and DTS. The original is always kept.
    /// </summary>
    public bool AddCompatibleAudio { get; init; } = true;
}

/// <summary>What the title is called on the platform.</summary>
public sealed record TitleInfo
{
    public required string Title { get; init; }
    public string? Description { get; init; }
    public int? Year { get; init; }
    public string? Series { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
}
