using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using PressViewer.Services;
using PressViewer.ViewModels;
using UserControl = System.Windows.Controls.UserControl;

namespace PressViewer.Views;

public partial class HeatmapView : UserControl
{
    public HeatmapView()
    {
        InitializeComponent();
        IsVisibleChanged += OnVisibleChanged;
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (DataContext is HeatmapViewModel vm)
        {
            vm.SetActive(e.NewValue is true);
        }
    }

    private void OnApplyCustomRange(object sender, RoutedEventArgs e) =>
        (DataContext as HeatmapViewModel)?.ApplyCustomRange();

    // 热力图上的按键点了就跳到趋势页，并把这条线加进/移出对比
    private void OnKeyboardKeyInvoked(object? sender, string id) =>
        OpenTrend(KeyRef.ForKeyboard(id));

    private void OnMouseKeyInvoked(object? sender, string id) => OpenTrend(KeyRef.ForMouse(id));

    private void OnGamepadKeyInvoked(object? sender, string id) =>
        OpenTrend(KeyRef.ForGamepad(id));

    private static void OpenTrend(KeyRef key)
    {
        App.Services.GetRequiredService<KeyTrendViewModel>().ShowKey(key);
        App.Services.GetRequiredService<MainWindowViewModel>().Navigate("KeyTrend");
    }
}
