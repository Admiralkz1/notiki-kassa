using System;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Notikikassa.Desktop.Services
{
    // Keep commands and logout unavailable while the worker owns the database.
    // ShowDialog continues pumping WPF messages. Never wait on a Task on the dispatcher.
    internal static class OperationDialog
    {
        public static T Run<T>(string title, Func<T> work)
        {
            var app = Application.Current;
            app.Dispatcher.VerifyAccess();
            var owner = app.MainWindow;
            var shutdown = app.ShutdownMode;
            if (owner == null) app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var panel = new StackPanel { Margin = new Thickness(24) };
                panel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(new ProgressBar { Height = 6, IsIndeterminate = true, Margin = new Thickness(0, 16, 0, 0) });
                var dialog = new Window
                {
                    Title = "Notiki kassa", Content = panel, Width = 380, SizeToContent = SizeToContent.Height,
                    ResizeMode = ResizeMode.NoResize, ShowInTaskbar = owner == null,
                    WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
                };
                if (owner != null) dialog.Owner = owner;
                bool finished = false;
                T result = default(T);
                ExceptionDispatchInfo failure = null;
                dialog.Closing += (sender, args) => args.Cancel = !finished;
                dialog.ContentRendered += Start;
                async void Start(object sender, EventArgs args)
                {
                    dialog.ContentRendered -= Start;

                    try { result = await Task.Run(work); }
                    catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
                    finally { finished = true; dialog.Close(); }
                }
                dialog.ShowDialog();
                if (!finished) throw new OperationCanceledException();
                failure?.Throw();
                return result;
            }
            finally
            {
                if (owner == null) { app.MainWindow = null; app.ShutdownMode = shutdown; }
            }
        }
    }
}
