using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using YukkuriMovieMaker.Commons;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS.EmojiPalette;

public partial class IrodoriTTSEmojiPaletteView : UserControl, IPropertyEditorControl2
{
    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;

    public IrodoriTTSEmojiPaletteView()
    {
        InitializeComponent();
    }

    public void SetEditorInfo(IEditorInfo? info)
    {
        // EditorInfoはプレビュー再生や履歴変化のたびに更新されるため、VMは初回のみ生成して以降は差し替えのみ行う
        if (DataContext is IrodoriTTSEmojiPaletteViewModel currentVm)
        {
            currentVm.SetEditorInfo(info);
            return;
        }

        var vm = new IrodoriTTSEmojiPaletteViewModel(info?.VoiceItemEdit, info);
        vm.GetCaretIndex = () => HatsuonTextBox.CaretIndex;
        vm.GetSelection = () => (HatsuonTextBox.SelectionStart, HatsuonTextBox.SelectionLength);
        vm.SetCaretIndex = index =>
        {
            HatsuonTextBox.CaretIndex = index;
            HatsuonTextBox.Focus();
        };
        DataContext = vm;
    }

    public void ClearViewModel()
    {
        if (DataContext is IrodoriTTSEmojiPaletteViewModel vm)
            vm.Close();
        DataContext = null;
    }

    void PopupButton_BeginEdit(object sender, EventArgs e)
    {
        if (DataContext is IrodoriTTSEmojiPaletteViewModel vm)
        {
            vm.RefreshPaletteKind();
            vm.RefreshTagGroups();
        }
        BeginEdit?.Invoke(this, EventArgs.Empty);
    }

    void TagEditor_Loaded(object sender, RoutedEventArgs e) => FocusTagEditor(sender);

    // 入力欄を出したまま別の入力欄を開くと、ContentPresenter は表示を使い回して DataContext だけを差し替えるので Loaded が来ない
    void TagEditor_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => FocusTagEditor(sender);

    void FocusTagEditor(object sender)
    {
        if (sender is not FrameworkElement root)
            return;
        // 開いたらすぐ入力できるように、最初の入力欄（確認だけのときは実行するボタン）にフォーカスを移す。
        // 欄の表示・非表示は DataContext のバインディングで決まるので、それが反映されてから探す
        Dispatcher.BeginInvoke(() =>
        {
            if (!root.IsVisible)
                return;
            var target = FindVisible<TextBox>(root) ?? (UIElement?)FindVisible<Button>(root);
            target?.Focus();
        }, DispatcherPriority.Loaded);
    }

    void TagEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TagPaletteEditor editor)
            return;
        // IME の変換を確定する Enter は Key.ImeProcessed で届くので、ここには来ない。
        // ボタンにフォーカスがあるときは、そのボタン自身に任せる（キャンセルで Enter を押して削除しないように）
        if (e.Key == Key.Return && e.OriginalSource is TextBox)
        {
            e.Handled = true;
            if (!e.IsRepeat && editor.ApplyCommand.CanExecute(null))
                editor.ApplyCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            editor.CancelCommand.Execute(null);
        }
    }

    static T? FindVisible<T>(DependencyObject parent) where T : UIElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is UIElement { IsVisible: false })
                continue;
            if (child is T found)
                return found;
            if (FindVisible<T>(child) is { } descendant)
                return descendant;
        }
        return null;
    }

    void HatsuonTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // IME の変換を確定する Enter は Key.ImeProcessed で届くので、ここには来ない
        if (e.Key != Key.Return)
            return;
        e.Handled = true;
        // 押し続けたときのキーリピートで、再生が何度も頭から始まり直さないようにする
        if (!e.IsRepeat && DataContext is IrodoriTTSEmojiPaletteViewModel vm && vm.PlayCommand.CanExecute(null))
            vm.PlayCommand.Execute(null);
    }

    void PopupButton_EndEdit(object sender, EventArgs e)
    {
        // ポップアップを閉じたら再生を停止する（VoiSonaTalkEditorと同じ挙動）
        if (DataContext is IrodoriTTSEmojiPaletteViewModel vm)
        {
            vm.StopPlayback();
            vm.CloseTagEditor();
        }
        EndEdit?.Invoke(this, EventArgs.Empty);
    }
}
