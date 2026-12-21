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
    /// <summary>A file the writer's PC offers to the other one (fetched from there with Download).</summary>
    public ChatFileDto? File { get; set; }
    /// <summary>Mine, with a file: where it is on this PC (never sent).</summary>
    public string? FilePath { get; set; }
    /// <summary>The writer's screen, shared with the other PC (a card: Watch).</summary>
    public ChatScreenDto? Screen { get; set; }
    /// <summary>
    /// A sticker, by id (<see cref="ChatLimits.IsStickerId"/>): one of the app's (both PCs have its pictures), or one
    /// someone made (<see cref="StickerFile"/>: the PC without it fetches it from the sender).
    /// </summary>
    public string? Sticker { get; set; }
    /// <summary>Mine only: <see cref="ChatStates"/>.</summary>
    public string State { get; set; } = "";
    /// <summary>Mine, waiting: why it hasn't gone yet ("offline", "unreachable", "old", "bridge": the PC in between can't pass messages on).</summary>
    public string? Reason { get; set; }
    /// <summary>Theirs only: I have seen it.</summary>
    public bool Read { get; set; }
    /// <summary>The message this one answers, as it was quoted (null: none).</summary>
    public ChatReplyDto? ReplyTo { get; set; }
    /// <summary>My reaction to it (one emoji, null: none), and theirs.</summary>
    public string? MyReaction { get; set; }
    public string? TheirReaction { get; set; }
}

/// <summary>
/// The message a reply answers, quoted: its id (the same on both PCs), whose it is, and a line of it, so the quote
/// shows even where the message itself was cleared.
/// </summary>
public sealed class ChatReplyDto
{
    public string Id { get; set; } = "";
    /// <summary>Mine (for the app); on the wire: the sender's own.</summary>
    public bool Mine { get; set; }
    /// <summary>A line of it: its words, or what it carries ("Video: …").</summary>
    public string Text { get; set; } = "";
    /// <summary>It was a sticker: its id (the quote shows it small).</summary>
    public string? Sticker { get; set; }
}

/// <summary>A reaction of the calling PC's to a message (either one's): an emoji, or null to take it back.</summary>
public sealed class ChatReactDto
{
    public string Id { get; set; } = "";
    public string? Emoji { get; set; }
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

/// <summary>
/// A file in a message. It stays where it is on the writer's PC: the other PC fetches it from there
/// (<c>GET /p/chat/file/{message id}</c>), only that PC, and only while the message is still kept there.
/// </summary>
public sealed class ChatFileDto
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    /// <summary>
    /// A picture or a video (<see cref="Media.MediaKinds.Image"/>, <see cref="Media.MediaKinds.Video"/>) with a preview: the
    /// message shows it, not a file card. Null: any other file (or one Windows has no preview of).
    /// </summary>
    public string? Kind { get; set; }
    /// <summary>
    /// Its preview's hash (<see cref="ChatPreview"/>): a small JPEG made by the sender's PC from the file, which travels
    /// inside the message (<see cref="ChatWireDto.Preview"/>), so the other PC shows it without fetching the file.
    /// </summary>
    public string? Preview { get; set; }
    /// <summary>The preview's pixels (its shape, for the message's layout before it is drawn).</summary>
    public int? Width { get; set; }
    public int? Height { get; set; }
    /// <summary>A video's length.</summary>
    public long? DurationMs { get; set; }
}

/// <summary>
/// The preview of a picture or a video in a message: a JPEG at most <see cref="MaxSide"/> pixels a side, named by
/// its SHA-256 (64 hex digits). An Ocean before previews ignores it and shows the file card.
/// </summary>
public static class ChatPreview
{
    public const int MaxSide = 480;
    /// <summary>Far above what a 480-pixel JPEG takes (~20–60 KB): anything bigger isn't one.</summary>
    public const int MaxBytes = 192 * 1024;

    public static string Hash(ReadOnlySpan<byte> jpeg) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(jpeg)).ToLowerInvariant();

    public static bool IsHash(string? hash) => hash is not null && StickerFile.IsHash(hash);

    /// <summary>A JPEG of a sensible size (by its first bytes).</summary>
    public static bool LooksRight(byte[]? b) => b is { Length: >= 64 and <= MaxBytes } && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;
}

/// <summary>A screen in a message: the writer's sharing the other PC is invited to.</summary>
public sealed class ChatScreenDto
{
    public string SessionId { get; set; } = "";
    /// <summary>What is shared (a monitor's or a window's name).</summary>
    public string Title { get; set; } = "";
}

/// <summary>A message as it travels from PC to PC (the sender is the calling PC, from its certificate).</summary>
public sealed class ChatWireDto
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset SentAt { get; set; }
    public ChatVideoDto? Video { get; set; }
    public ChatFileDto? File { get; set; }
    /// <summary>The preview <see cref="ChatFileDto.Preview"/> names (the JPEG itself, base64 in JSON).</summary>
    public byte[]? Preview { get; set; }
    public ChatScreenDto? Screen { get; set; }
    public string? Sticker { get; set; }
    /// <summary>The message it answers (an Ocean without replies leaves it out and shows the words alone).</summary>
    public ChatReplyDto? ReplyTo { get; set; }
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
    /// <summary>A file on this PC to offer with it (its full path).</summary>
    public string? FilePath { get; set; }
    /// <summary>My screen sharing they are invited to.</summary>
    public ChatScreenDto? Screen { get; set; }
    public string? Sticker { get; set; }
    /// <summary>The message it answers (its id).</summary>
    public string? ReplyToId { get; set; }
}

/// <summary>
/// The app asks for the preview of a message's picture or video that has none (sent before previews): from its file
/// here. Mine: where I sent it from; theirs: <see cref="Path"/>, where it was downloaded.
/// </summary>
public sealed class ChatPreviewAskDto
{
    public string? Path { get; set; }
}

/// <summary>What the app sends to react: an emoji to a message, or null to take mine back.</summary>
public sealed class ChatReactSendDto
{
    public string Id { get; set; } = "";
    public string? Emoji { get; set; }
}

/// <summary>A message a search found (GET /api/chat/search), with who the conversation is with.</summary>
public sealed class ChatSearchHitDto
{
    /// <summary>How the other PC is called, as last known.</summary>
    public string Name { get; set; } = "";
    public ChatMessageDto Message { get; set; } = new();
}

/// <summary>
/// Searching messages by words, as the service finds them and the app shows them: every word must be in the message (in
/// its words, or the name of its file or video), case, accents and width set aside.
/// </summary>
public static class ChatSearch
{
    public const int MaxHits = 200;
    private const System.Globalization.CompareOptions Loose =
        System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace | System.Globalization.CompareOptions.IgnoreWidth;

    public static string[] Words(string query) => query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Where <paramref name="word"/> is in <paramref name="text"/> (-1: not), and how long it is there.</summary>
    public static int Find(string? text, string word, out int length)
    {
        length = 0;
        return string.IsNullOrEmpty(text) ? -1 : System.Globalization.CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, word, Loose, out length);
    }

    public static bool HasAll(string? text, IReadOnlyList<string> words) => words.Count > 0 && words.All(w => Find(text, w, out _) >= 0);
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

    /// <summary>A reply's quote keeps at most this much of the message it answers.</summary>
    public const int ReplyTextLength = 160;

    /// <summary>
    /// A reaction: one emoji, nothing else ("👍", "❤️"; a letter, a digit, a space or two emoji are not).
    /// </summary>
    public static bool IsReaction(string? emoji)
    {
        if (emoji is not { Length: > 0 and <= 32 }) return false;
        if (System.Globalization.StringInfo.GetNextTextElementLength(emoji) != emoji.Length) return false;
        var first = System.Text.Rune.GetRuneAt(emoji, 0);
        return System.Text.Rune.GetUnicodeCategory(first) == System.Globalization.UnicodeCategory.OtherSymbol || emoji.Contains('\uFE0F');
    }

    /// <summary>
    /// A sticker's id: one of the app's, its pack and its name there ("noto/1f602", "noto/2764_fe0f"), or one someone
    /// made, <c>c/</c> and its file's hash (<see cref="StickerFile"/>; 66 long: an Ocean before them refuses it).
    /// </summary>
    public static bool IsStickerId(string? id) =>
        StickerFile.IsId(id)
        || (id is { Length: > 3 and <= 64 } && System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-z0-9]{1,16}/[0-9a-f_]{1,40}$"));
}

public static class ChatFiles
{
    /// <summary>A file of a message, as the downloads list knows it (its item id): <c>chat:</c> and the message's id.</summary>
    public const string Prefix = "chat:";
    public static string ItemId(string messageId) => Prefix + messageId;
    /// <summary>The message's id of a download's item id, or null when it isn't a file of a message.</summary>
    public static string? MessageId(string itemId) => itemId.StartsWith(Prefix, StringComparison.Ordinal) ? itemId[Prefix.Length..] : null;
}
