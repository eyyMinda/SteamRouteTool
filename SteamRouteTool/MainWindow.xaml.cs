using System.Windows;
using System.Windows.Input;
using SteamRouteTool.Services;
using SteamRouteTool.ViewModels;

namespace SteamRouteTool;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.F5 && DataContext is AppPages pages && pages.Diagnostics.MeasureCommand.CanExecute(null))
            {
                pages.Diagnostics.MeasureCommand.Execute(null);
                args.Handled = true;
            }
        };
    }

    void OpenProject(object sender, RoutedEventArgs args) => Shell.Open("https://github.com/zyk1172/Dota2RouteTool");
}
