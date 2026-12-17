using System.Globalization;
using System.Text;

namespace Ocean.App.ViewModels;

/// <summary>The emoji the chat's picker offers, by group (the ones used last come first, see <see cref="ChatPrefs"/>).</summary>
public static class EmojiSet
{
    public sealed record Group(string Name, IReadOnlyList<string> Items);

    private static string[] Split(string list) => list.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public static readonly IReadOnlyList<Group> All = new Group[]
    {
        new("Smileys", Split("😀 😃 😄 😁 😆 😅 😂 🤣 😊 😇 🙂 😉 😌 😍 🥰 😘 😋 😛 😜 🤪 😎 🤩 🥳 😏 😒 😞 😔 😟 😕 🙁 😣 😖 😫 😩 🥺 😢 😭 😤 😠 😡 🤯 😳 😱 😨 😰 😓 🤗 🤔 🤭 🤫 😶 😐 😑 😬 🙄 😯 😮 😲 🥱 😴 🤤 😵 🤐 🥴 🤢 🤮 🤧 😷 🤒 🤕 🤑 🤠 😈 👻 💀 🤖 👽 💩")),
        new("Hands and people", Split("👍 👎 👌 ✌️ 🤞 🤟 🤘 🤙 👈 👉 👆 👇 ☝️ ✋ 🤚 🖐️ 🖖 👋 👏 🙌 👐 🤲 🙏 🤝 💪 ✍️ 🤳 👀 🧠 🙋 🙅 🙆 🤷 🤦 🙇")),
        new("Hearts and signs", Split("❤️ 🧡 💛 💚 💙 💜 🖤 🤍 🤎 💔 💕 💞 💓 💗 💖 💘 💝 ✨ ⭐ 🌟 💫 🔥 💯 ✅ ❌ ❗ ❓ ⚠️ 💤 💬 💭 🎵 🎶 ➕ ➖ 🆗 🆒 🆕")),
        new("Things", Split("🎉 🎊 🎈 🎁 🏆 🥇 🎯 🎮 🎬 📺 🎧 📷 💻 📱 ⏰ 📌 📎 💡 🔑 🔒 📁 📝 📅 📢 🚀 ⚽ 🏀 🎸")),
        new("Food and drink", Split("☕ 🍵 🍺 🍻 🥂 🍷 🍕 🍔 🍟 🌭 🌮 🍿 🍩 🍪 🍰 🎂 🍫 🍦 🍎 🍌 🍉 🍓")),
        new("Nature", Split("🐶 🐱 🐭 🐰 🦊 🐻 🐼 🐨 🐯 🦁 🐮 🐷 🐸 🐵 🐔 🐧 🐦 🦄 🐝 🦋 🐢 🐍 🐙 🐬 🐳 🌸 🌹 🌻 🌲 🌵 🍀 🌈 ☀️ 🌙 ⛄ ⚡ 🌊")),
    };

    /// <summary>The groups, with the emoji used last on top (when there are any).</summary>
    public static IReadOnlyList<Group> WithRecent(IReadOnlyList<string> recent)
        => recent.Count == 0 ? All : new[] { new Group("Used lately", recent) }.Concat(All).ToList();

    /// <summary>
    /// Only a few emoji and nothing else ("👍", "😂😂"): shown big, as messengers do. Spaces don't count; a letter,
    /// a digit or a punctuation mark makes it an ordinary message.
    /// </summary>
    public static bool IsOnlyEmoji(string text, int most = 3)
    {
        var t = text.Trim();
        if (t.Length == 0) return false;
        var count = 0;
        var e = StringInfo.GetTextElementEnumerator(t);
        while (e.MoveNext())
        {
            var el = (string)e.Current;
            if (string.IsNullOrWhiteSpace(el)) continue;
            if (++count > most) return false;
            var first = Rune.GetRuneAt(el, 0);
            // a pictograph (So), or one of the older signs that take the emoji form with U+FE0F (❤️, ☀️, ✌️)
            if (Rune.GetUnicodeCategory(first) != UnicodeCategory.OtherSymbol && !el.Contains('️')) return false;
        }
        return count > 0;
    }
}
