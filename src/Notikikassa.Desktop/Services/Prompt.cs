using System.Windows;
using System.Windows.Controls;

namespace Notikikassa.Desktop.Services
{
    public static class Prompt
    {
        public static string Ask(string title)
        {
            var box = new TextBox { Margin = new Thickness(12), FontSize = 16, Padding = new Thickness(6) };
            var ok = new Button { Content = "OK", IsDefault = true, Margin = new Thickness(12), Padding = new Thickness(16, 8, 16, 8) };
            var panel = new StackPanel(); panel.Children.Add(box); panel.Children.Add(ok);
            var win = new Window { Title = title, Content = panel, Width = 360, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Application.Current.MainWindow, ResizeMode = ResizeMode.NoResize };
            ok.Click += (s, e) => win.DialogResult = true;
            return win.ShowDialog() == true ? box.Text : null;
        }
    }
}
