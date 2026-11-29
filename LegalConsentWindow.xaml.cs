using System.Windows;

namespace DeWebPcShellPoc;

public partial class LegalConsentWindow : Window
{
    public LegalConsentWindow()
    {
        InitializeComponent();
    }

    private void OpenLegal_Click(object sender, RoutedEventArgs e)
    {
        new LegalWindow { Owner = this }.ShowDialog();
    }

    private void Agree_Checked(object sender, RoutedEventArgs e)
    {
        if (AgreeButton is not null)
            AgreeButton.IsEnabled = AgreeCheck.IsChecked == true;
    }

    private void Agree_Click(object sender, RoutedEventArgs e)
    {
        if (AgreeCheck.IsChecked != true) return;
        DialogResult = true;
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
