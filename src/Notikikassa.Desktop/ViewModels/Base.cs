using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Notikikassa.Desktop.ViewModels
{
    public interface IPasswordReceiver { string Password { get; set; } }

    public abstract class ViewModelBase : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = null)
        {
            if (Equals(field, value)) return false;
            field = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)); return true;
        }
        protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>Команда с параметром (CommandParameter из XAML), например быстрые кнопки скидки.</summary>
    public class ParamCommand : ICommand
    {
        private readonly Action<object> _run; private readonly Func<object, bool> _can;
        public ParamCommand(Action<object> run, Func<object, bool> can = null) { _run = run; _can = can; }
        public event EventHandler CanExecuteChanged { add { CommandManager.RequerySuggested += value; } remove { CommandManager.RequerySuggested -= value; } }
        public bool CanExecute(object p) => _can == null || _can(p);
        public void Execute(object p) => _run(p);
    }

    public class RelayCommand : ICommand
    {
        private readonly Action _run; private readonly Func<bool> _can;
        public RelayCommand(Action run, Func<bool> can = null) { _run = run; _can = can; }
        public event EventHandler CanExecuteChanged { add { CommandManager.RequerySuggested += value; } remove { CommandManager.RequerySuggested -= value; } }
        public bool CanExecute(object p) => _can == null || _can();
        public void Execute(object p) => _run();
    }
}
