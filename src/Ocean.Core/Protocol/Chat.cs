namespace Ocean.Core.Protocol;

/// <summary>
/// Chat: messages between two PCs. A conversation is kept on both PCs only (<c>chat\{node}.json</c>), never by a third
/// one; a message to a PC that is offline waits on the sender's PC and goes when that PC is back. Delivered over the
/// peer API (<c>POST /p/chat</c>), so it gets the same identity, secret and bridges as everything else.
/// </summary>
public sealed class ChatMessageDto
{
    /// <summary>Chosen by the sender; the same on both PCs (a message delivered twice is kept once).</summary>
    public string Id { get; set; } = "";
    /// <summary>The other PC of the conversation (its node id).</summary>
    public string PeerId { get; set; } = "";
    /// <summary>Written on this PC.</summary>
    public bool Mine { get; set; }
    public string Text { get; set; } = "";
    /// <summary>When it was written (the writer's clock).</summary>
    public DateTimeOffset SentAt { get; set; }
    /// <summary>A video it points at (a card: Play, Download), or a moment of it.</summary>
    public ChatVideoDto? Video { get; set; }
    /// <summary>Mine only: <see cref="ChatStates"/>.</summary>
    public string State { get; set; } = "";
    /// <summary>Mine, waiting: why it hasn't gone yet ("offline", "unreachable", "old").</summary>
    public string? Reason { get; set; }
    /// <summary>Theirs only: I have seen it.</summary>
    public bool Read { get; set; }
}

public static class ChatStates
{
    /// <summary>Kept on this PC until the other PC can take it.</summary>
    public const string Waiting = "waiting";
    /// <summary>On the other PC.</summary>
    public const string Delivered = "delivered";
    /// <summary>The other PC opened the conversation since (it tells, unless it turned read receipts off).</summary>
    public const string Seen = "seen";
}

/// <summary>A video in a message: whose it is, which one, and optionally the moment to start at.</summary>
public sealed class ChatVideoDto
{
    /// <summary>The node that shares it (the sender, or a third PC whose video is passed on).</summary>
    public string OwnerId { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public long? DurationMs { get; set; }
    /// <summary>A moment of it (seconds), or null for the video as a whole.</summary>
    public double? AtSeconds { get; set; }
}

/// <summary>A message as it travels from PC to PC (the sender is the calling PC, from its certificate).</summary>
public sealed class ChatWireDto
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset SentAt { get; set; }
    public ChatVideoDto? Video { get; set; }
}

/// <summary>"I have seen your messages up to this one" (a read receipt).</summary>
public sealed class ChatSeenDto
{
    public string UpTo { get; set; } = "";
}

/// <summary>What the app writes.</summary>
public sealed class ChatSendDto
{
    public string Text { get; set; } = "";
    public ChatVideoDto? Video { get; set; }
}

/// <summary>One conversation in the list.</summary>
public sealed class ChatConversationDto
{
    public string PeerId { get; set; } = "";
    /// <summary>How the other PC is called (its user, else the PC's name), as last known.</summary>
    public string Name { get; set; } = "";
    public ChatMessageDto? Last { get; set; }
    public int Unread { get; set; }
    /// <summary>My messages still waiting for that PC.</summary>
    public int Waiting { get; set; }
}

/// <summary>Event to the app: a message arrived, was written, or changed state.</summary>
public sealed class ChatEventDto
{
    public string PeerId { get; set; } = "";
    public string Name { get; set; } = "";
    public ChatMessageDto? Message { get; set; }
    /// <summary>For a change of state: the messages it applies to.</summary>
    public List<string>? Ids { get; set; }
    public string? State { get; set; }
    public string? Reason { get; set; }
    public int Unread { get; set; }
}

public static class ChatLimits
{
    public const int MaxLength = 4000;
    /// <summary>A conversation keeps at most this many messages (the oldest go).</summary>
    public const int MaxPerConversation = 5000;
    /// <summary>One PC may send at most this many messages to me per <see cref="BurstSeconds"/>.</summary>
    public const int Burst = 30;
    public const int BurstSeconds = 10;
    /// <summary>"Typing…" shows this long after the last sign of it.</summary>
    public const int TypingSeconds = 6;
}
