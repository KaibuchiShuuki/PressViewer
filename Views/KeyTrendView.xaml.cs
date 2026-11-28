using System;
using System.Windows;
using System.Windows.Controls;
using PressViewer.Services;
using PressViewer.ViewModels;
using UserControl = System.Windows.Controls.UserControl;

namespace PressViewer.Views;

/// <summary>按键趋势页：折线图 + 按键选择面板。</summary>
public partial class KeyTrendView : UserControl
{
    public KeyTrendView()
    {
        InitializeComponent();
        Loaded += (_, _) => SyncPickerSources();
        DataContextChanged += (_, _) => SyncPickerSources();
    }

    private KeyTrendViewModel? Vm => DataContext as KeyTrendViewModel;

    /// <summary>选择面板里三张图的数据源跟着页面走（和热力图用的是同一份计数）。</summary>
    private void SyncPickerSources()
    {
        if (Vm is null)
            return;

        PickerKeyboard.ItemsSource = Vm.PickerKeys;
        PickerMouse.ItemsSource = Vm.PickerMouse;
        PickerGamepad.ItemsSource = Vm.PickerGamepad;

        PickerKeyboard.SelectedKeys = Vm.PickerSelectedIds;
        PickerMouse.SelectedKeys = Vm.PickerSelectedIds;
        PickerGamepad.SelectedKeys = Vm.PickerSelectedIds;
    }

    private void OnOpenPicker(object sender, RoutedEventArgs e)
    {
        if (Vm is null)
            return;
        SyncPickerSources();
        // 打开时就把已选中的键刷出来，否则看不出哪些已经加进来了
        SyncPickerSelection();
        Vm.IsPickerOpen = true;
    }

    private void OnClosePicker(object sender, RoutedEventArgs e)
    {
        if (Vm is not null)
            Vm.IsPickerOpen = false;
    }

    private void OnClearKeys(object sender, RoutedEventArgs e) => Vm?.ClearKeysCommand.Execute(null);

    private void OnApplyCustomRange(object sender, RoutedEventArgs e) => Vm?.ApplyCustomRange();

    private void OnKeyboardKeyInvoked(object? sender, string id)
    {
        if (Vm is null)
            return;
        Vm.ToggleKey(KeyRef.ForKeyboard(id));
        SyncPickerSelection();
    }

    private void OnMouseKeyInvoked(object? sender, string id)
    {
        if (Vm is null)
            return;
        Vm.ToggleKey(KeyRef.ForMouse(id));
        SyncPickerSelection();
    }

    private void OnGamepadKeyInvoked(object? sender, string id)
    {
        if (Vm is null)
            return;
        Vm.ToggleKey(KeyRef.ForGamepad(id));
        SyncPickerSelection();
    }

    /// <summary>把最新的选中集合推给三张图（DP 换新实例才会触发重绘）。</summary>
    private void SyncPickerSelection()
    {
        if (Vm is null)
            return;

        var ids = Vm.PickerSelectedIds;
        PickerKeyboard.SelectedKeys = ids;
        PickerMouse.SelectedKeys = ids;
        PickerGamepad.SelectedKeys = ids;
    }
}
