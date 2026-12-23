using System.Windows;
using System.Windows.Controls;
using BetterRPF7.Core.Model;

namespace BetterRPF7;

/// <summary>Asks which platform the new, empty RPF is for.</summary>
public sealed class NewRpfWindow : Window
{
    private readonly RadioButton _legacy = new() { Content = "PC Legacy (.rpf, unencrypted)", IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
    private readonly RadioButton _enhanced = new() { Content = "PC Enhanced (.rpf, unencrypted)", Margin = new Thickness(0, 4, 0, 4) };
    private readonly RadioButton _xbox = new() { Content = "Xbox 360 (RPF7, AES)", Margin = new Thickness(0, 4, 0, 4) };
    private readonly RadioButton _ps3 = new() { Content = "PlayStation 3 (RPF7, AES)", Margin = new Thickness(0, 4, 0, 4) };

    private NewRpfWindow()
    {
        Title = "New RPF"; Width = 320; SizeToContent = SizeToContent.Height; WindowStartupLocation = WindowStartupLocation.CenterOwner; ResizeMode = ResizeMode.NoResize;
        var ok = new Button { Content = "Next…", Width = 80, IsDefault = true, Margin = new Thickness(0, 10, 8, 0) };
        var cancel = new Button { Content = "Cancel", Width = 80, IsCancel = true, Margin = new Thickness(0, 10, 0, 0) };
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = "Create an empty RPF for:", Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(_legacy); panel.Children.Add(_enhanced); panel.Children.Add(_xbox); panel.Children.Add(_ps3);
        panel.Children.Add(buttons);
        Content = panel;
    }

    public static GamePlatform? Ask(Window owner)
    {
        var w = new NewRpfWindow { Owner = owner };
        if (w.ShowDialog() != true) return null;
        return w._enhanced.IsChecked == true ? GamePlatform.PcEnhanced : w._xbox.IsChecked == true ? GamePlatform.Xbox360 : w._ps3.IsChecked == true ? GamePlatform.PS3 : GamePlatform.PcLegacy;
    }
}
