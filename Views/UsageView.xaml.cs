using System.Windows;
using PressViewer.ViewModels;

namespace PressViewer.Views;

public partial class UsageView
{
    public UsageView()
    {
        InitializeComponent();
        IsVisibleChanged += OnVisibleChanged;
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (DataContext is UsageViewModel vm)
        {
            vm.SetActive(e.NewValue is true);
        }
    }
}
