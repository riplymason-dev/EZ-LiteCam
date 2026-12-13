using System.Windows;

namespace EzLiteCam;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = "Версия " + App.VersionText;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
