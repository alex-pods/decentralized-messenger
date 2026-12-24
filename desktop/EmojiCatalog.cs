using System.Globalization;
using System.Text;

namespace MessengerDesktop;

/// <summary>Picker groups are independent of the smaller set of server reactions.</summary>
internal static class EmojiCatalog
{
    internal static readonly (string Name, string Symbols)[] Groups =
    [
        ("Смайлики", "😀 😃 😄 😁 😆 😅 😂 🤣 😊 😇 🙂 🙃 😉 😌 😍 🥰 😘 😋 😜 🤪 🤗 🤭 🤔 🫡 😎 🥳 🥹 🥺 😭 😢 😮 😡"),
        ("Жесты и люди", "👍 👎 👏 🙌 🤝 🙏 🫶 👋 ✌️ 🤞 🤟 🤘 🤙 👌 🤌 🤏 👈 👉 👆 👇 ☝️ ✋ 🤚 💪 👊 ✊ 👀 🧠 🫂 🤷 🤦 🧑‍💻"),
        ("Сердца и символы", "❤️ 🧡 💛 💚 💙 💜 🖤 🤍 🩷 💔 ❤️‍🔥 💕 💖 💘 💯 💬 🔥 ✨ ⭐ 💫 💥 ⚡ ✅ ❌ ❗ ❓ 💡 🔔 📌 🚀 🎉 🎁"),
        ("Животные и природа", "🐶 🐱 🐭 🐹 🐰 🦊 🐻 🐼 🐨 🐯 🦁 🐮 🐷 🐸 🐵 🙈 🐧 🐥 🦆 🦉 🦋 🐝 🐢 🐳 🌸 🌹 🌻 🌿 🌈 ☀️ 🌙 ❄️"),
        ("Еда и напитки", "🍏 🍎 🍐 🍊 🍋 🍌 🍉 🍇 🍓 🫐 🍒 🍑 🥭 🍍 🥝 🥑 🍕 🍔 🍟 🌮 🍿 🍣 🍜 🍩 🍪 🎂 🍫 🍦 ☕ 🍵 🧋 🥂"),
        ("Ещё эмоции", "😐 😑 😶 🫠 🙄 😏 😬 😮‍💨 😔 😞 😤 🤯 😱 🥶 🥵 🤒 🤢 🤧 😴 🥱 🫣 🫢 🤫 🧐 🤓 🥲 🤩 😈 👻 💀 🤡 🤖")
    ];

    static readonly HashSet<string> Artwork = Groups.SelectMany(group => group.Symbols.Split(' '))
        .Select(AssetKey).ToHashSet(StringComparer.Ordinal);

    // Twemoji keeps variation selectors in joined sequences, but omits them on single symbols.
    internal static string AssetKey(string emoji) => emoji.Contains('\u200d') ? emoji : emoji.Replace("\uFE0F", "");
    internal static bool HasArtwork(string emoji) => Artwork.Contains(AssetKey(emoji));

    // Count text elements, not UTF-16 code units: a flag or a family is one glyph.
    internal static string[] Standalone(string text)
    {
        if (text.Length is 0 or > 128) return [];
        var elements = StringInfo.GetTextElementEnumerator(text);
        List<string>? result = null;
        while (elements.MoveNext())
        {
            var glyph = elements.GetTextElement();
            if (string.IsNullOrWhiteSpace(glyph)) continue;
            if (result?.Count == 3 || !IsEmoji(glyph)) return [];
            (result ??= []).Add(glyph);
        }
        return result?.ToArray() ?? [];
    }

    static bool IsEmoji(string glyph)
    {
        if (HasArtwork(glyph)) return true;
        // Pasted emoji outside the palette use the system font.
        if (!Rune.TryGetRuneAt(glyph, 0, out var rune) || glyph.EndsWith('\uFE0E')) return false;
        var first = rune.Value;
        return first is >= 0x1F300 and <= 0x1F6FF or >= 0x1F900 and <= 0x1FAFF
            or >= 0x1F1E6 and <= 0x1F1FF or >= 0x1F7E0 and <= 0x1F7EB
            || (first is >= 0x2300 and <= 0x2BFF && glyph.EndsWith('\uFE0F'))
            || (first is 0x231A or 0x231B or 0x23F0 or 0x23F3 or 0x2614 or 0x2615 or 0x26BD or 0x26BE
                or 0x26C4 or 0x26F5 or 0x2705 or 0x270A or 0x270B or 0x2728 or 0x274C or 0x2B50)
            || (glyph[0] is '#' or '*' or >= '0' and <= '9' && glyph.EndsWith('\u20E3'));
    }
}
