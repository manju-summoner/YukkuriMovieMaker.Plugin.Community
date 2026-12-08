using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS.EmojiPalette;

/// <summary>ユーザーがパレットに追加したタグ</summary>
internal record UserTagSetting
{
    /// <summary>括弧を除いたタグの中身</summary>
    public string Tag { get; init; } = string.Empty;
    /// <summary>ボタンに出す名前。空ならタグの中身を出す</summary>
    public string? Label { get; init; }
}

internal record TagGroupSetting
{
    /// <summary>既定のグループなら <see cref="TagGroup.Id"/>。ユーザーが追加したグループなら null</summary>
    public string? BuiltinId { get; init; }
    /// <summary>既定のグループでは、名前を変えたときだけ入れる（入れなければ表示の言語に合わせた既定の名前を出す）</summary>
    public string? Name { get; init; }
    /// <summary>削除した既定のタグ（<see cref="TagItem.OpenTag"/>）。既定のタグを編集したときも、元のタグをここに入れて <see cref="AddedTags"/> に足す</summary>
    public ImmutableList<string> HiddenBuiltinTags { get; init; } = [];
    public ImmutableList<UserTagSetting> AddedTags { get; init; } = [];
}

/// <summary>
/// タグのパレットに対してユーザーが変えた内容。
/// 既定のタグ・グループそのものは保存せず、差分だけを持つ（表示名を表示の言語に合わせ、今後のバージョンで増えた既定のタグも出すため）
/// </summary>
internal record IrodoriTTSTagPaletteSettings
{
    /// <summary>グループの表示順。ここに無い既定のグループは、<see cref="HiddenBuiltinGroups"/> に無ければ既定の順で末尾に出す</summary>
    public ImmutableList<TagGroupSetting> Groups { get; init; } = [];
    public ImmutableList<string> HiddenBuiltinGroups { get; init; } = [];
    /// <summary>お気に入りに登録したタグ（<see cref="TagItem.OpenTag"/>）</summary>
    public ImmutableList<string> Favorites { get; init; } = [];
}

/// <param name="Label">編集欄に出す表示名。ユーザーが表示名を入れずに追加したタグでは null</param>
internal record PaletteTag(TagItem Item, bool IsBuiltin, bool IsFavorite, string? Label)
{
    /// <summary>範囲を囲むタグはモデルが知っている種類しか効かないので、書き換えさせない</summary>
    public bool CanEdit => Item.CloseTag is null;
}

/// <param name="Index">保存する設定の <see cref="IrodoriTTSTagPaletteSettings.Groups"/> での位置（編集の操作に渡す）</param>
internal record PaletteGroup(int Index, string Header, bool IsBuiltin, bool CanAddTags, IReadOnlyList<PaletteTag> Tags);

/// <summary>
/// タグのパレットの設定から表示するグループを組み立て、編集の操作を設定に反映する。
/// 操作はどれも、既定のグループを並びに書き出した設定（<see cref="Materialize"/>）に対して行い、新しい設定を返す
/// </summary>
internal static class IrodoriTTSTagPalette
{
    const CompareOptions SortOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth;

    static TagGroup? FindBuiltin(string? id) => id is null ? null : IrodoriTTSTagDefinitions.Groups.FirstOrDefault(g => g.Id == id);

    static TagItem ToItem(UserTagSetting tag) => new($"[{tag.Tag}]", null, tag.Label ?? tag.Tag);

    /// <summary>
    /// 表示するグループを、すべて <see cref="IrodoriTTSTagPaletteSettings.Groups"/> に並べた設定を返す。
    /// 初めて編集するときに既定のグループの並びを書き出しておかないと、並べ替えた後に既定のグループの位置がずれる
    /// </summary>
    public static IrodoriTTSTagPaletteSettings Materialize(IrodoriTTSTagPaletteSettings settings)
    {
        var seen = new HashSet<string>();
        // 今のバージョンに無い既定のグループと、重なった既定のグループは出さない
        var groups = settings.Groups.Where(g => g.BuiltinId is null || (FindBuiltin(g.BuiltinId) is not null && seen.Add(g.BuiltinId))).ToList();
        foreach (var builtin in IrodoriTTSTagDefinitions.Groups)
        {
            if (!seen.Contains(builtin.Id) && !settings.HiddenBuiltinGroups.Contains(builtin.Id))
                groups.Add(new TagGroupSetting { BuiltinId = builtin.Id });
        }
        return settings with { Groups = [.. groups] };
    }

    /// <summary>
    /// 表示するグループを返す。グループの中は、お気に入りを先に、それぞれ表示名の順（<paramref name="sortKeyOf"/> で読みにしてから比べる）に並べる
    /// </summary>
    public static IReadOnlyList<PaletteGroup> Resolve(IrodoriTTSTagPaletteSettings settings, Func<string, string> sortKeyOf, CultureInfo culture)
    {
        var materialized = Materialize(settings);
        var favorites = materialized.Favorites.ToHashSet();
        var comparer = Comparer<string>.Create((x, y) => culture.CompareInfo.Compare(x, y, SortOptions));

        return [.. materialized.Groups.Select((group, index) =>
        {
            var builtin = FindBuiltin(group.BuiltinId);
            var builtinTags = builtin?.Items
                .Where(t => !group.HiddenBuiltinTags.Contains(t.OpenTag))
                .Select(t => new PaletteTag(t, true, favorites.Contains(t.OpenTag), t.Description)) ?? [];
            var addedTags = group.AddedTags
                .Select(t =>
                {
                    var item = ToItem(t);
                    return new PaletteTag(item, false, favorites.Contains(item.OpenTag), t.Label);
                });
            var tags = builtinTags.Concat(addedTags)
                .OrderBy(t => t.IsFavorite ? 0 : 1)
                .ThenBy(t => sortKeyOf(t.Item.Description), comparer)
                .ThenBy(t => t.Item.OpenTag, StringComparer.Ordinal)
                .ToList();
            return new PaletteGroup(index, group.Name ?? builtin?.Header ?? string.Empty, builtin is not null, builtin?.CanAddTags ?? true, tags);
        })];
    }

    /// <summary>入力されたタグを、括弧を除いた中身にして返す。タグとして使えないときは null</summary>
    public static string? NormalizeTag(string? input)
    {
        var tag = input?.Trim() ?? string.Empty;
        if (tag.Length >= 2 && tag[0] == '[' && tag[^1] == ']')
            tag = tag[1..^1].Trim();
        // 括弧が残っていると、発音に入れたときにタグの区切りが崩れる
        if (tag.Length == 0 || tag.IndexOfAny(['[', ']', '<', '>', '\r', '\n']) >= 0)
            return null;
        return tag;
    }

    static string? NormalizeLabel(string? label) => string.IsNullOrWhiteSpace(label) ? null : label.Trim();

    static ImmutableList<TagGroupSetting> ReplaceGroup(IrodoriTTSTagPaletteSettings materialized, int groupIndex, Func<TagGroupSetting, TagGroupSetting> update) =>
        materialized.Groups.SetItem(groupIndex, update(materialized.Groups[groupIndex]));

    /// <summary>
    /// グループに <paramref name="input"/> のタグを追加（<paramref name="editingOpenTag"/> を指定したときはそのタグを書き換え）できるか。
    /// 同じグループに同じタグを2つ並べない
    /// </summary>
    public static bool CanUseTag(IrodoriTTSTagPaletteSettings settings, int groupIndex, string? input, string? editingOpenTag)
    {
        if (NormalizeTag(input) is not { } tag)
            return false;
        var group = Resolve(settings, x => x, CultureInfo.InvariantCulture)[groupIndex];
        if (editingOpenTag is null && !group.CanAddTags)
            return false;
        var openTag = $"[{tag}]";
        return openTag == editingOpenTag || group.Tags.All(t => t.Item.OpenTag != openTag);
    }

    public static IrodoriTTSTagPaletteSettings AddTag(IrodoriTTSTagPaletteSettings settings, int groupIndex, string input, string? label)
    {
        var tag = NormalizeTag(input) ?? throw new ArgumentException("タグとして使えない文字列です", nameof(input));
        var s = Materialize(settings);
        return s with { Groups = ReplaceGroup(s, groupIndex, g => g with { AddedTags = g.AddedTags.Add(new() { Tag = tag, Label = NormalizeLabel(label) }) }) };
    }

    public static IrodoriTTSTagPaletteSettings EditTag(IrodoriTTSTagPaletteSettings settings, int groupIndex, string openTag, string input, string? label)
    {
        var tag = NormalizeTag(input) ?? throw new ArgumentException("タグとして使えない文字列です", nameof(input));
        var edited = new UserTagSetting { Tag = tag, Label = NormalizeLabel(label) };
        var s = Materialize(settings);
        var group = s.Groups[groupIndex];
        var addedIndex = group.AddedTags.FindIndex(t => $"[{t.Tag}]" == openTag);
        var hiddenBuiltin = FindBuiltin(group.BuiltinId)?.Items.FirstOrDefault(t => t.OpenTag == ToItem(edited).OpenTag && group.HiddenBuiltinTags.Contains(t.OpenTag));
        if (addedIndex >= 0 && hiddenBuiltin is not null && edited.Label == hiddenBuiltin.Description)
        {
            // 編集した既定のタグを元のタグと表示名に戻したときは、既定のタグに戻す（表示名が表示の言語に合わせて変わるように）
            group = group with { AddedTags = group.AddedTags.RemoveAt(addedIndex), HiddenBuiltinTags = group.HiddenBuiltinTags.Remove(hiddenBuiltin.OpenTag) };
        }
        else if (addedIndex >= 0)
        {
            group = group with { AddedTags = group.AddedTags.SetItem(addedIndex, edited) };
        }
        else
        {
            var builtin = FindBuiltin(group.BuiltinId)?.Items.FirstOrDefault(t => t.OpenTag == openTag);
            if (builtin is null)
                return s;
            // 何も変えずに OK を押しただけなら、既定のタグのままにしておく（表示名が表示の言語に合わせて変わるように）。
            // 編集欄には既定の表示名を入れて開くので、表示名が空なのはユーザーが消したとき（タグをそのまま表示する）
            if (builtin.OpenTag == ToItem(edited).OpenTag && edited.Label == builtin.Description)
                return s;
            group = group with { HiddenBuiltinTags = group.HiddenBuiltinTags.Add(openTag), AddedTags = group.AddedTags.Add(edited) };
        }

        var newOpenTag = ToItem(edited).OpenTag;
        var result = s with { Groups = s.Groups.SetItem(groupIndex, group) };
        if (newOpenTag == openTag || !s.Favorites.Contains(openTag))
            return result;

        // お気に入りはタグの文字列で全グループに共通なので、元のタグがほかのグループに残っていれば、そちらの登録は残す
        var favorites = s.Favorites;
        if (!Resolve(result, x => x, CultureInfo.InvariantCulture).Any(g => g.Tags.Any(t => t.Item.OpenTag == openTag)))
            favorites = favorites.Remove(openTag);
        if (!favorites.Contains(newOpenTag))
            favorites = favorites.Add(newOpenTag);
        return result with { Favorites = favorites };
    }

    public static IrodoriTTSTagPaletteSettings DeleteTag(IrodoriTTSTagPaletteSettings settings, int groupIndex, string openTag)
    {
        var s = Materialize(settings);
        return s with
        {
            Groups = ReplaceGroup(s, groupIndex, g => g.AddedTags.FindIndex(t => $"[{t.Tag}]" == openTag) is var i and >= 0
                ? g with { AddedTags = g.AddedTags.RemoveAt(i) }
                : g with { HiddenBuiltinTags = g.HiddenBuiltinTags.Add(openTag) }),
        };
    }

    public static IrodoriTTSTagPaletteSettings ToggleFavorite(IrodoriTTSTagPaletteSettings settings, string openTag) =>
        settings with { Favorites = settings.Favorites.Contains(openTag) ? settings.Favorites.Remove(openTag) : settings.Favorites.Add(openTag) };

    public static IrodoriTTSTagPaletteSettings AddGroup(IrodoriTTSTagPaletteSettings settings, string name)
    {
        var s = Materialize(settings);
        return s with { Groups = s.Groups.Add(new() { Name = name.Trim() }) };
    }

    public static IrodoriTTSTagPaletteSettings RenameGroup(IrodoriTTSTagPaletteSettings settings, int groupIndex, string name)
    {
        var s = Materialize(settings);
        var trimmed = name.Trim();
        return s with
        {
            // 既定の名前に戻したときは、表示の言語に合わせて変わる既定の名前に戻す
            Groups = ReplaceGroup(s, groupIndex, g => g with { Name = FindBuiltin(g.BuiltinId)?.Header == trimmed ? null : trimmed }),
        };
    }

    public static IrodoriTTSTagPaletteSettings MoveGroup(IrodoriTTSTagPaletteSettings settings, int groupIndex, int offset)
    {
        var s = Materialize(settings);
        var target = groupIndex + offset;
        if (target < 0 || target >= s.Groups.Count)
            return s;
        var group = s.Groups[groupIndex];
        return s with { Groups = s.Groups.RemoveAt(groupIndex).Insert(target, group) };
    }

    public static IrodoriTTSTagPaletteSettings DeleteGroup(IrodoriTTSTagPaletteSettings settings, int groupIndex)
    {
        var s = Materialize(settings);
        var group = s.Groups[groupIndex];
        return s with
        {
            Groups = s.Groups.RemoveAt(groupIndex),
            HiddenBuiltinGroups = group.BuiltinId is { } id && !s.HiddenBuiltinGroups.Contains(id) ? s.HiddenBuiltinGroups.Add(id) : s.HiddenBuiltinGroups,
        };
    }

    /// <summary>
    /// 既定のグループとタグを、名前・並び順も含めて元に戻す。ユーザーが追加したタグ・グループとお気に入りは残す。
    /// 既定のタグを編集して足したタグのうち、元と同じタグのものは除く（元の既定のタグが戻るので、同じタグが2つ並ばないように）
    /// </summary>
    public static IrodoriTTSTagPaletteSettings ResetToDefault(IrodoriTTSTagPaletteSettings settings)
    {
        var builtinGroups = IrodoriTTSTagDefinitions.Groups.Select(builtin =>
        {
            var added = settings.Groups.FirstOrDefault(g => g.BuiltinId == builtin.Id)?.AddedTags ?? [];
            var builtinTags = builtin.Items.Select(t => t.OpenTag).ToHashSet();
            return new TagGroupSetting { BuiltinId = builtin.Id, AddedTags = added.RemoveAll(t => builtinTags.Contains($"[{t.Tag}]")) };
        });
        return settings with
        {
            Groups = [.. builtinGroups, .. settings.Groups.Where(g => g.BuiltinId is null)],
            HiddenBuiltinGroups = [],
        };
    }
}
