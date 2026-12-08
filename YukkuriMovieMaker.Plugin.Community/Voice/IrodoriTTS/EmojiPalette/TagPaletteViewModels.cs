using System;
using System.Collections.Generic;
using System.Windows.Input;
using YukkuriMovieMaker.Commons;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS.EmojiPalette;

internal class TagPaletteTagViewModel(PaletteTag tag, ICommand insertCommand, ICommand toggleFavoriteCommand, ICommand editCommand, ICommand deleteCommand)
{
    public TagItem Item => tag.Item;
    public string Description => tag.Item.Description;
    public string ToolTip => tag.Item.ToolTip;
    public bool IsFavorite => tag.IsFavorite;
    public string FavoriteMenuHeader => tag.IsFavorite ? Texts.TagPalette_RemoveFavorite : Texts.TagPalette_AddFavorite;

    public ICommand InsertCommand { get; } = insertCommand;
    public ICommand ToggleFavoriteCommand { get; } = toggleFavoriteCommand;
    public ICommand EditCommand { get; } = editCommand;
    public ICommand DeleteCommand { get; } = deleteCommand;
}

/// <summary>グループのタグの末尾に置く「タグを追加」のボタン</summary>
internal record TagPaletteAddTagEntry(ICommand AddTagCommand);

internal class TagPaletteGroupViewModel
{
    public string Header { get; }
    public IReadOnlyList<TagPaletteTagViewModel> Items { get; }
    /// <summary>ボタンとして並べるもの。タグと、追加できるグループでは末尾の <see cref="TagPaletteAddTagEntry"/></summary>
    public IReadOnlyList<object> Entries { get; }

    public ICommand AddTagCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand MoveUpCommand { get; }
    public ICommand MoveDownCommand { get; }
    public ICommand DeleteCommand { get; }

    public TagPaletteGroupViewModel(string header, IReadOnlyList<TagPaletteTagViewModel> items, bool canAddTags,
        ICommand addTagCommand, ICommand renameCommand, ICommand moveUpCommand, ICommand moveDownCommand, ICommand deleteCommand)
    {
        Header = header;
        Items = items;
        AddTagCommand = addTagCommand;
        RenameCommand = renameCommand;
        MoveUpCommand = moveUpCommand;
        MoveDownCommand = moveDownCommand;
        DeleteCommand = deleteCommand;
        Entries = canAddTags ? [.. items, new TagPaletteAddTagEntry(addTagCommand)] : [.. items];
    }
}

internal enum TagPaletteEditKind
{
    AddTag,
    EditTag,
    AddGroup,
    RenameGroup,
    DeleteGroup,
    Reset,
}

/// <summary>
/// タグのタブの下に出す入力欄（タグ・グループの追加と編集、削除と既定に戻すときの確認）。
/// ダイアログを開くとポップアップが閉じてしまうので、ポップアップの中に出す
/// </summary>
internal class TagPaletteEditor : Bindable
{
    readonly Func<TagPaletteEditor, bool> canApply;

    public TagPaletteEditKind Kind { get; }
    public string Title { get; }
    public bool HasTagFields => Kind is TagPaletteEditKind.AddTag or TagPaletteEditKind.EditTag;
    public bool HasNameField => Kind is TagPaletteEditKind.AddGroup or TagPaletteEditKind.RenameGroup;
    public string ApplyText => Kind switch
    {
        TagPaletteEditKind.DeleteGroup => Texts.TagPalette_Delete,
        TagPaletteEditKind.Reset => Texts.TagPalette_ResetToDefault,
        _ => Texts.TagPalette_OK,
    };

    public string Tag { get; set { if (Set(ref field, value)) UpdateCommands(); } } = string.Empty;
    public string Label { get; set => Set(ref field, value); } = string.Empty;
    public string Name { get; set { if (Set(ref field, value)) UpdateCommands(); } } = string.Empty;

    public ICommand ApplyCommand { get; }
    public ICommand CancelCommand { get; }

    public TagPaletteEditor(TagPaletteEditKind kind, string title, Func<TagPaletteEditor, bool> canApply, Action<TagPaletteEditor> apply, Action cancel)
    {
        Kind = kind;
        Title = title;
        this.canApply = canApply;
        ApplyCommand = new ActionCommand(_ => this.canApply(this), _ => apply(this));
        CancelCommand = new ActionCommand(_ => true, _ => cancel());
    }

    void UpdateCommands() => (ApplyCommand as ActionCommand)?.RaiseCanExecuteChanged();
}
