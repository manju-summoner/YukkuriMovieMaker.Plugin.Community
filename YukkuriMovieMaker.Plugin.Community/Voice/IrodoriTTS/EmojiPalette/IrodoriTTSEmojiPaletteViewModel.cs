using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Audio;
using YukkuriMovieMaker.Player.Audio.Effects;
using YukkuriMovieMaker.Plugin.Community.Commons;
using YukkuriMovieMaker.Settings;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS.EmojiPalette;

internal class IrodoriTTSEmojiPaletteViewModel : Bindable
{
    IVoiceItemEditService? voiceItemEdit;
    IEditorInfo? editorInfo;
    readonly SemaphoreSlim semaphore = new(1, 1);
    string? lastGeneratedHatsuon;
    string? lastNotifiedHatsuon;
    bool isClosed;
    // StopPlaybackのたびに進める世代番号（UIスレッド専用）。CreateVoiceFileAsyncのawait中に停止・差し替えが起きた場合、
    // 復帰後の世代照合で古い再生開始処理を打ち切るために使う
    int playbackGeneration;

    IAudioStream? stream;
    AudioPlayer? player;

    readonly IrodoriTTSSettings settings;

    public IReadOnlyList<EmojiItem> Emojis { get; } = IrodoriTTSEmojiDefinitions.All;
    public IReadOnlyList<TagPaletteGroupViewModel> TagGroups { get; private set => Set(ref field, value); } = [];
    /// <summary>タグのタブの下に出している入力欄。出していなければ null</summary>
    public TagPaletteEditor? TagEditor { get; private set => Set(ref field, value); }
    public ICommand AddTagGroupCommand { get; }
    public ICommand ResetTagPaletteCommand { get; }

    /// <summary>選んでいるタブ（<see cref="IrodoriTTSPaletteKind"/> の値）。ユーザーが選び直したら次に開くときのために覚えておく</summary>
    public int SelectedPaletteIndex
    {
        get => selectedPaletteIndex;
        set
        {
            if (!Set(ref selectedPaletteIndex, value))
                return;
            isPaletteChosenByUser = true;
            if (Enum.IsDefined((IrodoriTTSPaletteKind)value))
                IrodoriTTSSettings.Default.LastPaletteKind = (IrodoriTTSPaletteKind)value;
        }
    }
    int selectedPaletteIndex;
    bool isPaletteChosenByUser;

    public string Hatsuon
    {
        get => voiceItemEdit?.Hatsuon ?? string.Empty;
        set
        {
            voiceItemEdit?.Hatsuon = value;
            lastNotifiedHatsuon = voiceItemEdit?.Hatsuon;
            OnPropertyChanged();
        }
    }

    public bool IsBusy { get; set { if (Set(ref field, value)) UpdateCommands(); } }
    public bool IsPlaying { get; set => Set(ref field, value); }

    // View からキャレット位置・選択範囲を受け取るための Func
    public Func<int>? GetCaretIndex { get; set; }
    public Func<(int Start, int Length)>? GetSelection { get; set; }
    public Action<int>? SetCaretIndex { get; set; }

    public ICommand InsertEmojiCommand { get; }
    public ICommand InsertTagCommand { get; }
    public ICommand RegenerateCommand { get; }
    public ICommand TogglePlayCommand { get; }
    /// <summary>
    /// 発音欄の Enter で実行する。再生ボタンと違って再生中でも止めずに最初から再生し直す
    /// （発音を直して Enter を押すたびに聞き直せるように）
    /// </summary>
    public ICommand PlayCommand { get; }

    /// <param name="settings">タグのパレットの編集内容を読み書きする設定。省略すると <see cref="IrodoriTTSSettings.Default"/></param>
    public IrodoriTTSEmojiPaletteViewModel(IVoiceItemEditService? voiceItemEdit, IEditorInfo? editorInfo, IrodoriTTSSettings? settings = null)
    {
        this.settings = settings ?? IrodoriTTSSettings.Default;
        this.voiceItemEdit = voiceItemEdit;
        this.editorInfo = editorInfo;
        lastGeneratedHatsuon = voiceItemEdit?.Hatsuon;
        lastNotifiedHatsuon = voiceItemEdit?.Hatsuon;
        selectedPaletteIndex = ResolvePaletteIndex();

        InsertTagCommand = new ActionCommand(
            _ => this.voiceItemEdit is not null,
            param =>
            {
                if (param is not TagItem tag || this.voiceItemEdit is not { } edit)
                    return;

                var hatsuon = edit.Hatsuon ?? "";
                var (start, length) = GetSelection?.Invoke() ?? (hatsuon.Length, 0);
                var (text, caretIndex) = tag.InsertInto(hatsuon, start, length);

                edit.Hatsuon = text;
                lastNotifiedHatsuon = edit.Hatsuon;
                OnPropertyChanged(nameof(Hatsuon));

                SetCaretIndex?.Invoke(caretIndex);
            });

        InsertEmojiCommand = new ActionCommand(
            _ => this.voiceItemEdit is not null,
            param =>
            {
                if (param is not EmojiItem emoji || this.voiceItemEdit is not { } edit)
                    return;

                var hatsuon = edit.Hatsuon ?? "";
                var caretIndex = GetCaretIndex?.Invoke() ?? hatsuon.Length;
                caretIndex = Math.Clamp(caretIndex, 0, hatsuon.Length);

                edit.Hatsuon = hatsuon.Insert(caretIndex, emoji.Emoji);
                lastNotifiedHatsuon = edit.Hatsuon;
                OnPropertyChanged(nameof(Hatsuon));

                SetCaretIndex?.Invoke(caretIndex + emoji.Emoji.Length);
            });

        RegenerateCommand = new ActionCommand(
            _ => this.voiceItemEdit is not null && !IsBusy,
            async _ => await PlayAsync(forceRegenerate: true));

        TogglePlayCommand = new ActionCommand(
            _ => this.voiceItemEdit is not null && (!IsBusy || IsPlaying),
            async _ =>
            {
                if (IsPlaying)
                    StopPlayback();
                else
                    await PlayAsync(forceRegenerate: false);
            });

        PlayCommand = new ActionCommand(
            _ => this.voiceItemEdit is not null && !IsBusy,
            async _ => await PlayAsync(forceRegenerate: false));

        AddTagGroupCommand = new ActionCommand(
            _ => true,
            _ => OpenTagEditor(TagPaletteEditKind.AddGroup, Texts.TagPalette_AddGroup,
                e => e.Name.Trim().Length > 0,
                e => IrodoriTTSTagPalette.AddGroup(TagPalette, e.Name)));

        ResetTagPaletteCommand = new ActionCommand(
            _ => true,
            _ => OpenTagEditor(TagPaletteEditKind.Reset, Texts.TagPalette_ConfirmReset,
                _ => true,
                _ => IrodoriTTSTagPalette.ResetToDefault(TagPalette)));

        RefreshTagGroups();
    }

    IrodoriTTSTagPaletteSettings TagPalette => settings.TagPalette;

    /// <summary>
    /// 設定からタグのグループを組み立て直す。パレットを開くときにも呼ぶ（別のアイテムのパレットで編集した内容を反映するため）
    /// </summary>
    public void RefreshTagGroups()
    {
        var culture = CultureInfo.CurrentUICulture;
        // 漢字の読みで並べるのは日本語の表示名のときだけ（中国語の表示名を日本語の読みで並べないように）
        Func<IEnumerable<string>, Func<string, string>> sortKeys = culture.TwoLetterISOLanguageName == "ja"
            ? JapaneseReading.Create
            : _ => x => x;
        var labels = IrodoriTTSTagPalette.Resolve(TagPalette, x => x, culture).SelectMany(g => g.Tags).Select(t => t.Item.Description);
        var groups = IrodoriTTSTagPalette.Resolve(TagPalette, sortKeys(labels), culture);

        TagGroups = [.. groups.Select(group =>
        {
            var items = group.Tags.Select(tag => new TagPaletteTagViewModel(
                tag,
                InsertTagCommand,
                new ActionCommand(_ => true, _ => ApplyTagPalette(IrodoriTTSTagPalette.ToggleFavorite(TagPalette, tag.Item.OpenTag), keepEditor: true)),
                new ActionCommand(_ => tag.CanEdit, _ => OpenEditTag(group, tag)),
                new ActionCommand(_ => true, _ => ApplyTagPalette(IrodoriTTSTagPalette.DeleteTag(TagPalette, group.Index, tag.Item.OpenTag))))).ToList();

            return new TagPaletteGroupViewModel(group.Header, items, group.CanAddTags,
                new ActionCommand(_ => group.CanAddTags, _ => OpenTagEditor(TagPaletteEditKind.AddTag, string.Format(Texts.TagPalette_AddTagTitle, group.Header),
                    e => IrodoriTTSTagPalette.CanUseTag(TagPalette, group.Index, e.Tag, null),
                    e => IrodoriTTSTagPalette.AddTag(TagPalette, group.Index, e.Tag, e.Label))),
                new ActionCommand(_ => true, _ => OpenTagEditor(TagPaletteEditKind.RenameGroup, Texts.TagPalette_RenameGroup,
                    e => e.Name.Trim().Length > 0,
                    e => IrodoriTTSTagPalette.RenameGroup(TagPalette, group.Index, e.Name),
                    e => e.Name = group.Header)),
                new ActionCommand(_ => group.Index > 0, _ => ApplyTagPalette(IrodoriTTSTagPalette.MoveGroup(TagPalette, group.Index, -1))),
                new ActionCommand(_ => group.Index < groups.Count - 1, _ => ApplyTagPalette(IrodoriTTSTagPalette.MoveGroup(TagPalette, group.Index, 1))),
                new ActionCommand(_ => true, _ =>
                {
                    // 空のグループは確認せずに消す
                    if (group.Tags.Count == 0)
                        ApplyTagPalette(IrodoriTTSTagPalette.DeleteGroup(TagPalette, group.Index));
                    else
                        OpenTagEditor(TagPaletteEditKind.DeleteGroup, string.Format(Texts.TagPalette_ConfirmDeleteGroup, group.Header),
                            _ => true,
                            _ => IrodoriTTSTagPalette.DeleteGroup(TagPalette, group.Index));
                }));
        })];
    }

    void OpenEditTag(PaletteGroup group, PaletteTag tag) =>
        OpenTagEditor(TagPaletteEditKind.EditTag, Texts.TagPalette_EditTag,
            e => IrodoriTTSTagPalette.CanUseTag(TagPalette, group.Index, e.Tag, tag.Item.OpenTag),
            e => IrodoriTTSTagPalette.EditTag(TagPalette, group.Index, tag.Item.OpenTag, e.Tag, e.Label),
            e =>
            {
                e.Tag = tag.Item.OpenTag[1..^1];
                e.Label = tag.Label ?? string.Empty;
            });

    void OpenTagEditor(TagPaletteEditKind kind, string title, Func<TagPaletteEditor, bool> canApply, Func<TagPaletteEditor, IrodoriTTSTagPaletteSettings> apply, Action<TagPaletteEditor>? initialize = null)
    {
        var editor = new TagPaletteEditor(kind, title, canApply,
            e =>
            {
                if (!canApply(e))
                    return;
                TagEditor = null;
                ApplyTagPalette(apply(e));
            },
            CloseTagEditor);
        initialize?.Invoke(editor);
        TagEditor = editor;
    }

    public void CloseTagEditor() => TagEditor = null;

    void ApplyTagPalette(IrodoriTTSTagPaletteSettings palette, bool keepEditor = false)
    {
        // 入力欄は開いたときのグループの位置とタグを対象にしているので、右クリックのメニューで並びや中身が変わったら閉じる
        // （開いたままにすると、確定したときに別のグループを削除してしまう）。
        // お気に入りの切り替えはグループの位置もタグも変えないので、入力中の内容を残す
        if (!keepEditor)
            TagEditor = null;
        settings.TagPalette = palette;
        RefreshTagGroups();
    }

    /// <summary>
    /// EditorInfoの更新を既存のViewModelに反映する。
    /// VMを作り直すとバインディング再評価やTextBoxのUndoスタックのリセットが起きるため、差し替えのみ行う。
    /// </summary>
    public void SetEditorInfo(IEditorInfo? info)
    {
        if (info is null)
            StopPlayback();

        var hadVoiceItemEdit = voiceItemEdit is not null;

        voiceItemEdit = info?.VoiceItemEdit;
        editorInfo = info;

        // ポップアップ表示外（EndEdit時など）に音声が再生成されていた場合に備え、
        // 発音の変更が確定済み（IsHatsuonChanged == false）なら生成済み発音の追跡値を現在値へ同期する
        if (voiceItemEdit is { IsHatsuonChanged: false } edit)
            lastGeneratedHatsuon = edit.Hatsuon;

        // EditorInfoはプレビュー再生中フレーム毎に更新されるため、値が変わったときだけ通知する。
        // VoiceItemEditはアクセス毎に同一アイテムへの新しいラッパーが返るため、
        // 直前のインスタンスから読んだ値ではなく「最後に通知した値」と比較する
        var newHatsuon = voiceItemEdit?.Hatsuon;
        if (lastNotifiedHatsuon != newHatsuon)
        {
            lastNotifiedHatsuon = newHatsuon;
            OnPropertyChanged(nameof(Hatsuon));
        }
        if (hadVoiceItemEdit != (voiceItemEdit is not null))
            UpdateCommands();
    }

    // 自動で決めたタブは覚えない（覚えるのはユーザーが選び直したときだけ）ので、プロパティを通さずにフィールドへ入れる
    static int ResolvePaletteIndex() =>
        (int)IrodoriTTSPaletteSelector.ResolveInitialKind(
            IrodoriTTSSettings.Default.GradioAppPath,
            IrodoriTTSAPI.LastDetectedFormat,
            IrodoriTTSSettings.Default.LastPaletteKind);

    /// <summary>
    /// パレットを開くときに呼ぶ。VM は同じアイテムを選んでいる間使い回されるので、
    /// 前回開いた後に合成して世代が分かったときなどに、自動で選ぶタブを決め直す。
    /// ユーザーがこの VM でタブを選び直していたら、その選択を残す
    /// </summary>
    public void RefreshPaletteKind()
    {
        if (isPaletteChosenByUser)
            return;
        var index = ResolvePaletteIndex();
        if (index == selectedPaletteIndex)
            return;
        selectedPaletteIndex = index;
        OnPropertyChanged(nameof(SelectedPaletteIndex));
    }

    /// <summary>
    /// エディタから切り離されるときに呼ぶ。再生を停止し、進行中の再生開始処理も打ち切る。
    /// </summary>
    public void Close()
    {
        isClosed = true;
        StopPlayback();
    }

    void UpdateCommands()
    {
        // ActionCommandのRaiseCanExecuteChangedはCommandManager経由のグローバル通知のため実質1回で足りるが、
        // 対象コマンドの明示のため個別に呼んでいる
        (InsertEmojiCommand as ActionCommand)?.RaiseCanExecuteChanged();
        (InsertTagCommand as ActionCommand)?.RaiseCanExecuteChanged();
        (RegenerateCommand as ActionCommand)?.RaiseCanExecuteChanged();
        (TogglePlayCommand as ActionCommand)?.RaiseCanExecuteChanged();
        (PlayCommand as ActionCommand)?.RaiseCanExecuteChanged();
    }

    async Task PlayAsync(bool forceRegenerate)
    {
        await semaphore.WaitAsync();
        try
        {
            if (isClosed)
                return;

            StopPlayback();
            var generation = playbackGeneration;

            IsBusy = true;
            try
            {
                // await中にSetEditorInfoで参照が差し替わっても、同一アイテムの組で処理を続けるためローカルに捕捉する
                var edit = voiceItemEdit;
                var info = editorInfo;
                var currentHatsuon = edit?.Hatsuon;
                // 発音テキストの編集だけではforce:falseの再生成条件を満たさない場合があるため、
                // IsHatsuonChangedが立っているときはテキストが一致していても再生成する
                var needsRegenerate = forceRegenerate || currentHatsuon != lastGeneratedHatsuon || edit?.IsHatsuonChanged is true;
                await (edit?.CreateVoiceFileAsync(force: needsRegenerate) ?? Task.CompletedTask);
                // 生成処理が例外なく完了した場合は、この後停止・差し替えで再生を打ち切るときでも生成済み状態を確定させる。
                // ただしawait中に発音が編集されていた場合、その変更はまだ音声に反映されていないためフラグを維持する
                if (edit is not null && edit.Hatsuon == currentHatsuon)
                {
                    edit.IsHatsuonChanged = false;
                    // アイテム差し替え後はSetEditorInfoが同期した新アイテムの値を上書きしない
                    if (voiceItemEdit?.Hatsuon == currentHatsuon)
                        lastGeneratedHatsuon = currentHatsuon;
                }
                if (isClosed || generation != playbackGeneration)
                    return;

                stream = info?.CreateItemAudioSource(new ItemAudioSourceCreationParameter(AudioEffectSelection.None) { RangeMode = ItemAudioSourceRangeMode.FullContentRange });
                if (stream is null)
                    return;
                try
                {
                    player = new AudioPlayer(stream) { Volume = YMMSettings.Default.Volume / 100d };
                    player.StreamEnded += Player_StreamEnded;
                    player.Play();
                }
                catch (Exception ex)
                {
                    //再生デバイスを開けない等の失敗は音声生成の失敗と違って利用者側で対処できるため、ログだけでなく知らせる。
                    //ダイアログ表示中に半端な再生状態が残らないよう後始末してから知らせる（ログは外側の catch が書く）。
                    //後始末が失敗しても通知は必ず出す
                    try { StopPlayback(); } catch (Exception cleanupEx) { Log.Default.Write("Irodori-TTS emoji palette playback cleanup failed", cleanupEx); }
                    PlaybackFailureNotifier.Notify(string.Format(Texts.PlaybackFailed, ex.Message), "Irodori-TTS");
                    throw;
                }
                IsPlaying = true;
            }
            finally
            {
                IsBusy = false;
            }
        }
        catch (Exception ex)
        {
            Log.Default.Write("Irodori-TTS emoji palette playback failed", ex);
        }
        finally
        {
            semaphore.Release();
        }
    }

    void Player_StreamEnded(object? sender, EventArgs e)
    {
        StopPlayback();
    }

    public void StopPlayback()
    {
        playbackGeneration++;
        player?.StreamEnded -= Player_StreamEnded;
        player?.Dispose();
        player = null;
        stream?.Dispose();
        stream = null;
        IsPlaying = false;
    }
}
