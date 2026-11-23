using System;
using System.IO;
using System.Text;
using Notikikassa.Core.Backup;

namespace Notikikassa.Data
{
    /// <summary>Настройки в %ProgramData%\Notikikassa\settings.ini; запись через временный файл.</summary>
    public class SettingsStore
    {
        private readonly string _file;
        public SettingsStore(string file) { _file = file; }
        public string FilePath => _file;

        public AppSettings Load()
        {
            try { return File.Exists(_file) ? AppSettings.Parse(File.ReadAllText(_file, Encoding.UTF8)) : new AppSettings(); }
            catch (IOException) { return new AppSettings(); }
        }

        public void Save(AppSettings s)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file));
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, s.ToText(), new UTF8Encoding(false));
            if (File.Exists(_file)) File.Delete(_file);
            File.Move(tmp, _file);
        }
    }
}
