using System;
using System.Collections.Generic;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS.EmojiPalette;

/// <summary>
/// v5 以降の発音に入れるタグ。CloseTag があるもの（スコープタグ）は選択範囲を囲み、無いもの（自由記述タグ）はキャレットの位置に入れる
/// </summary>
internal record TagItem(string OpenTag, string? CloseTag, string Description)
{
    public string ToolTip => CloseTag is null ? OpenTag : OpenTag + "…" + CloseTag;

    /// <summary>
    /// テキストにタグを入れた結果と、入れた後のキャレットの位置を返す。
    /// 範囲を囲むタグは、選択範囲が無いときは空のペアを入れて、その間にキャレットを置く。
    /// 自由記述タグは、キャレットが [ の中にあるときは括弧を付けずに説明だけをカンマ区切りで足す
    /// （書きかけのタグの中で押したときに [shy[calm]] にしないため。上流は1つの括弧に [shy, breathy] と並べる書き方を勧めている）
    /// </summary>
    public (string Text, int CaretIndex) InsertInto(string text, int selectionStart, int selectionLength)
    {
        var start = Math.Clamp(selectionStart, 0, text.Length);
        var length = Math.Clamp(selectionLength, 0, text.Length - start);

        if (CloseTag is null)
        {
            var open = start > 0 ? text.LastIndexOf('[', start - 1) : -1;
            if (open >= 0 && text.IndexOf(']', open, start - open) < 0)
            {
                var close = text.IndexOf(']', start);
                var before = text[(open + 1)..start];
                var after = close >= 0 ? text[start..close] : text[start..];
                var prefix = before.Trim().Length == 0 ? ""
                    : before.TrimEnd().EndsWith(',') ? (char.IsWhiteSpace(before[^1]) ? "" : " ")
                    : ", ";
                var suffix = after.Trim().Length == 0 || after.TrimStart().StartsWith(',') ? "" : ", ";
                var inserted = prefix + OpenTag[1..^1] + suffix;
                return (text.Insert(start, inserted), start + prefix.Length + OpenTag.Length - 2);
            }
            return (text.Insert(start, OpenTag), start + OpenTag.Length);
        }

        var wrapped = text[..start] + OpenTag + text.Substring(start, length) + CloseTag + text[(start + length)..];
        var caret = length > 0
            ? start + OpenTag.Length + length + CloseTag.Length
            : start + OpenTag.Length;
        return (wrapped, caret);
    }
}

/// <param name="Id">ユーザーが編集したパレットを、既定のグループと結び付けて保存するためのキー（表示名は言語で変わるので使えない）</param>
internal record TagGroup(string Id, string Header, IReadOnlyList<TagItem> Items)
{
    /// <summary>範囲を囲むタグはモデルが知っている種類しか効かないので、そのグループには追加させない</summary>
    public bool CanAddTags => Id != IrodoriTTSTagDefinitions.ScopedGroupId;
}

/// <summary>
/// タグのパレットに並べるタグ。
/// 自由記述タグは上流の推論ガイド（docs/inference.md の Frequent tags）が挙げているもので、
/// 学習データによく出てきて安定して効くものと、作者が書けると明記している咳・あくびなど。
/// docs/tags.csv は選別されていない（性的な発声の表現を含む）ため、そこからは選ばない
/// </summary>
internal static class IrodoriTTSTagDefinitions
{
    public const string ScopedGroupId = "scoped";

    static TagItem Scoped(string name, string description) => new($"<{name}>", $"</{name}>", description);
    static TagItem Free(string tag, string description) => new($"[{tag}]", null, description);

    public static readonly IReadOnlyList<TagGroup> Groups =
    [
        // v5 の gradio_app.py の SCOPED_TAGS の 7 種類
        new(ScopedGroupId, Texts.TagGroup_Scoped,
        [
            Scoped("whisper", Texts.Tag_Whisper),
            Scoped("soft", Texts.Tag_Soft),
            Scoped("slow", Texts.Tag_Slow),
            Scoped("fast", Texts.Tag_Fast),
            Scoped("forceful", Texts.Tag_Forceful),
            Scoped("emphasis", Texts.Tag_Emphasis),
            Scoped("stress", Texts.Tag_Stress),
        ]),
        new("emotion", Texts.TagGroup_Emotion,
        [
            Free("calm", Texts.Tag_Calm),
            Free("cheerful", Texts.Tag_Cheerful),
            Free("flustered", Texts.Tag_Flustered),
            Free("gentle", Texts.Tag_Gentle),
            Free("playful", Texts.Tag_Playful),
            Free("serious", Texts.Tag_Serious),
            Free("shy", Texts.Tag_Shy),
            Free("teasing", Texts.Tag_Teasing),
        ]),
        new("voice-quality", Texts.TagGroup_VoiceQuality,
        [
            Free("breathy", Texts.Tag_Breathy),
            Free("breathless", Texts.Tag_Breathless),
            Free("hesitant", Texts.Tag_Hesitant),
            Free("hushed", Texts.Tag_Hushed),
            Free("strained", Texts.Tag_Strained),
            Free("trembling", Texts.Tag_Trembling),
        ]),
        new("narration", Texts.TagGroup_Narration,
        [
            Free("calm narrative tone", Texts.Tag_CalmNarrativeTone),
            Free("measured narration", Texts.Tag_MeasuredNarration),
            Free("reflective narration", Texts.Tag_ReflectiveNarration),
        ]),
        new("breath", Texts.TagGroup_Breath,
        [
            Free("audible breath", Texts.Tag_AudibleBreath),
            Free("sharp inhale", Texts.Tag_SharpInhale),
            Free("soft breath", Texts.Tag_SoftBreath),
            Free("soft exhale", Texts.Tag_SoftExhale),
            Free("soft inhalation", Texts.Tag_SoftInhalation),
        ]),
        new("gasp-and-sigh", Texts.TagGroup_GaspAndSigh,
        [
            Free("breathy sigh", Texts.Tag_BreathySigh),
            Free("gasp", Texts.Tag_Gasp),
            Free("sharp gasp", Texts.Tag_SharpGasp),
            Free("soft breathy sigh", Texts.Tag_SoftBreathySigh),
            Free("soft sigh", Texts.Tag_SoftSigh),
        ]),
        new("pause", Texts.TagGroup_Pause,
        [
            Free("brief pause", Texts.Tag_BriefPause),
            Free("short pause", Texts.Tag_ShortPause),
            Free("pause", Texts.Tag_Pause),
            Free("long pause", Texts.Tag_LongPause),
        ]),
        new("laughter", Texts.TagGroup_Laughter,
        [
            Free("breathy chuckle", Texts.Tag_BreathyChuckle),
            Free("laughing", Texts.Tag_Laughing),
            Free("soft breathy chuckle", Texts.Tag_SoftBreathyChuckle),
            Free("soft breathy giggle", Texts.Tag_SoftBreathyGiggle),
        ]),
        new("other", Texts.TagGroup_Other,
        [
            Free("coughing", Texts.Tag_Coughing),
            Free("yawning", Texts.Tag_Yawning),
            Free("throat clear", Texts.Tag_ThroatClear),
            Free("mouth click", Texts.Tag_MouthClick),
        ]),
    ];
}
