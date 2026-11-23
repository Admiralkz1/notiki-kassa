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

        /// <summary>Запрос пароля: символы скрыты (PasswordBox). null — отмена.</summary>
        public static string AskPassword(string title, string text)
        {
            var label = new TextBlock { Text = text, Margin = new Thickness(12, 12, 12, 0), TextWrapping = TextWrapping.Wrap, FontSize = 14 };
            var box = new PasswordBox { Margin = new Thickness(12), FontSize = 16, Padding = new Thickness(6) };
            var ok = new Button { Content = "OK", IsDefault = true, Margin = new Thickness(12), Padding = new Thickness(16, 8, 16, 8) };
            var panel = new StackPanel(); panel.Children.Add(label); panel.Children.Add(box); panel.Children.Add(ok);
            var win = new Window { Title = title, Content = panel, Width = 400, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Application.Current.MainWindow, ResizeMode = ResizeMode.NoResize };
            ok.Click += (s, e) => win.DialogResult = true;
            win.Loaded += (s, e) => box.Focus();
            return win.ShowDialog() == true ? box.Password : null;
        }
    }
}
