using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

namespace YukkuriMovieMaker.Plugin.Community.Effect.Video.Container;

public partial class EffectTabManagerControl : UserControl, IPropertyEditorControl2
{
    public event EventHandler? BeginEdit;
    public event EventHandler? EndEdit;

    private TabDragDropService? _dragDropService;
    private ItemProperty[] _containerItemProperties = [];
    private static readonly PropertyInfo EffectTabEffectsProperty =
        typeof(EffectTab).GetProperty(nameof(EffectTab.Effects))
            ?? throw new InvalidOperationException("EffectTab.Effects not found");

    public EffectTabManagerControl()
    {
        InitializeComponent();
        DataContextChanged += EffectTabManagerControl_DataContextChanged;
        EffectSelector.BeginEdit += OnEffectSelectorBeginEdit;
        EffectSelector.EndEdit += OnEffectSelectorEndEdit;
    }

    public void SetProperties(ItemProperty[] itemProperties)
    {
        if (DataContext is IDisposable old)
            old.Dispose();
        _containerItemProperties = itemProperties;
        DataContext = new EffectTabManagerViewModel(itemProperties);
    }

    public void ClearProperties()
    {
        if (DataContext is IDisposable disposable)
            disposable.Dispose();
        DataContext = null;
        _containerItemProperties = [];
        ClearEffectSelectorBinding();
    }

    // 内側のエフェクトの中間点ガイドや時間の入力欄は、再生位置などの編集情報を使う。
    // 編集情報は VideoEffectSelector の中の PropertiesEditor が保持してエディタを作り直すたびに渡すので、タブを切り替えても渡し直す必要はない。
    public void SetEditorInfo(IEditorInfo? info) => EffectSelector.SetEditorInfo(info);

    private void EffectTabManagerControl_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is EffectTabManagerViewModel oldVm)
        {
            oldVm.PropertyChanged -= OnViewModelPropertyChanged;
            oldVm.BeginEdit -= OnBeginEdit;
            oldVm.EndEdit -= OnEndEdit;
            oldVm.ConfirmationRequested -= OnConfirmationRequested;
            oldVm.TemplateDialogRequested -= OnTemplateDialogRequested;
        }

        _dragDropService?.Dispose();
        _dragDropService = null;

        if (e.NewValue is EffectTabManagerViewModel newVm)
        {
            newVm.PropertyChanged += OnViewModelPropertyChanged;
            newVm.BeginEdit += OnBeginEdit;
            newVm.EndEdit += OnEndEdit;
            newVm.ConfirmationRequested += OnConfirmationRequested;
            newVm.TemplateDialogRequested += OnTemplateDialogRequested;
            _dragDropService = new TabDragDropService(TabListBox, newVm);

            UpdateEffectSelectorBinding();
        }
        else
        {
            ClearEffectSelectorBinding();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EffectTabManagerViewModel.SelectedTab))
            UpdateEffectSelectorBinding();
    }

    private void UpdateEffectSelectorBinding()
    {
        if (DataContext is not EffectTabManagerViewModel vm)
        {
            ClearEffectSelectorBinding();
            return;
        }

        var tab = vm.SelectedTab?.Model;
        if (tab is null || _containerItemProperties.Length == 0)
        {
            ClearEffectSelectorBinding();
            return;
        }

        // VideoEffectSelector には VM 上の SelectedTab.Model 1 個ぶんの ItemProperty だけを渡す。
        // マルチセレクト中の他 Container への分配は EffectTabManagerViewModel.NotifyEffectsEdited
        // 経由で PersistState がまとめて行う（ApplyToAllSelectedContainers が deep clone も担当する）。
        var item = _containerItemProperties[0].Item;
        var itemProp = new ItemProperty(item, tab, EffectTabEffectsProperty, null);

        EffectSelector.SetBinding(
            VideoEffectSelector.EffectsProperty,
            new Binding(nameof(EffectTab.Effects)) { Source = tab, Mode = BindingMode.TwoWay });
        EffectSelector.ItemProperties = [itemProp];
        EffectSelector.SelectFirstItem();
    }

    private void ClearEffectSelectorBinding()
    {
        EffectSelector.ItemProperties = null;
        BindingOperations.ClearBinding(EffectSelector, VideoEffectSelector.EffectsProperty);
    }

    private void OnEffectSelectorBeginEdit(object? sender, EventArgs e)
        => BeginEdit?.Invoke(this, EventArgs.Empty);

    private void OnEffectSelectorEndEdit(object? sender, EventArgs e)
    {
        // VideoEffectSelector が EffectTab.Effects を直接書き換えても ContainerEffect.Tabs の参照は
        // 変わらないので、Tabs を新インスタンスとして代入し直して Label 更新と外部監視を発火させる。
        // マルチセレクト時の他 Container への deep clone もここで実施される。
        if (DataContext is EffectTabManagerViewModel vm)
            vm.NotifyEffectsEdited();

        EndEdit?.Invoke(this, EventArgs.Empty);
    }

    private void OnBeginEdit(object? sender, EventArgs e) => BeginEdit?.Invoke(this, EventArgs.Empty);

    private void OnEndEdit(object? sender, EventArgs e) => EndEdit?.Invoke(this, EventArgs.Empty);

    private void OnConfirmationRequested(object? sender, ConfirmationEventArgs e)
    {
        e.Confirmed = MessageBox.Show(e.Message, e.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private void OnTemplateDialogRequested(object? sender, TemplateDialogEventArgs e)
    {
        var window = new TemplateNameWindow(e.InitialName, e.IsEditMode)
        {
            Owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(x => x.IsActive) ?? Application.Current.MainWindow
        };
        window.ShowDialog();
        e.Result = window.Result;
        e.TemplateName = window.TemplateName ?? string.Empty;
    }

    private void RenameTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (DataContext is not EffectTabManagerViewModel vm) return;
        if (sender is not FrameworkElement fe) return;
        if (fe.DataContext is not EffectTabItemViewModel tab) return;

        if (vm.CommitEditCommand.CanExecute(tab))
            vm.CommitEditCommand.Execute(tab);
    }

    private void RenameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not EffectTabManagerViewModel vm) return;
        if (sender is not FrameworkElement fe) return;
        if (fe.DataContext is not EffectTabItemViewModel tab) return;

        if (e.Key == Key.Enter)
        {
            if (vm.CommitEditCommand.CanExecute(tab))
                vm.CommitEditCommand.Execute(tab);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (vm.CancelEditCommand.CanExecute(tab))
                vm.CancelEditCommand.Execute(tab);
            e.Handled = true;
        }
    }

    private void TabListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // ListBox を OneWay バインドにしているため、ユーザー操作による選択変更は SelectionChanged を介して
        // SelectTabCommand に変換する。VM 側からの SelectedTab 変更（SyncFromModel 経由）でも本イベントは飛ぶが、
        // その場合は VM.SelectedTab と一致するので Command を発火させない。
        if (DataContext is not EffectTabManagerViewModel vm) return;
        if (TabListBox.SelectedItem is not EffectTabItemViewModel tab) return;
        if (ReferenceEquals(tab, vm.SelectedTab)) return;
        if (vm.SelectTabCommand.CanExecute(tab))
            vm.SelectTabCommand.Execute(tab);
    }

    private void TabListBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Handled) return;

        e.Handled = true;
        var eventArg = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = MouseWheelEvent,
            Source = sender
        };
        (VisualTreeHelper.GetParent((DependencyObject)sender) as UIElement)?.RaiseEvent(eventArg);
    }

    private void ClearStashesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not EffectTabManagerViewModel vm) return;
        if (vm.ClearStashesCommand.CanExecute(null))
            vm.ClearStashesCommand.Execute(null);
    }

}
