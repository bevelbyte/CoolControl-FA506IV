using System.Windows;

namespace CoolControl;

/// <summary>Interaction logic for App.xaml.</summary>
public partial class App : System.Windows.Application
{
    public App()
    {
        InitializeComponent();
        DispatcherUnhandledException += (s, e) =>
        {
            CoolControl.Core.Log.W("UI crash: " + e.Exception.GetType().Name + ": " + e.Exception.Message);
            e.Handled = true;
        };
    }
}
