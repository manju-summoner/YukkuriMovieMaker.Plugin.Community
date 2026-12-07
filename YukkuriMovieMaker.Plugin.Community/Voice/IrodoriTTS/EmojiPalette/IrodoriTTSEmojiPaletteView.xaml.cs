using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
        vm.SetCaretIndex = index =>
        {
            HatsuonTextBox.CaretIndex = index;
            // キーボードで挿入した直後の入力をテキストボックスで受けるため、すぐにフォーカスを当てる。
            // マウスのクリックでは、YMM4がショートカットを効かせるためにフォーカスをウィンドウへ移す処理を遅らせて（Normalの優先度で）行い、
            // ここで当てたフォーカスが外されるため、それより低い優先度でもう一度当てる。
            // Input以下の優先度は入力がキューに残っている間は実行されず、クリックの直後に打ったキーがウィンドウのショートカットとして処理されるため、Loadedにする。
            // Popupの中で別の要素へ移ったフォーカスは奪わないように、フォーカスがPopupの外へ移されたときだけ当てる
            HatsuonTextBox.Focus();
            Dispatcher.InvokeAsync(() =>
            {
                if (Keyboard.FocusedElement is not DependencyObject focused || PresentationSource.FromDependencyObject(focused) != PresentationSource.FromVisual(HatsuonTextBox))
                    HatsuonTextBox.Focus();
            }, DispatcherPriority.Loaded);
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
        BeginEdit?.Invoke(this, EventArgs.Empty);
    }

    void PopupButton_EndEdit(object sender, EventArgs e)
    {
        // ポップアップを閉じたら再生を停止する（VoiSonaTalkEditorと同じ挙動）
        if (DataContext is IrodoriTTSEmojiPaletteViewModel vm)
            vm.StopPlayback();
        EndEdit?.Invoke(this, EventArgs.Empty);
    }
}
